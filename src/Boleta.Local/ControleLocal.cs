using Boleta.Api;
using Boleta.Comum;
using Boleta.Painel;
using Microsoft.AspNetCore.Builder;

namespace Boleta.Local;

/// <summary>As portas do plano B, todas em 127.0.0.1 (o painel fica na 8085; o resto, na faixa 185xx).</summary>
public static class Portas
{
    public const string Host = "127.0.0.1";
    public const int Painel = 8085, Fixo = 18500, SiteA = 18501, SiteB = 18502, Bolsa = 18550;
    public static int Api(string nome) => nome.StartsWith("apib") ? 18530 + int.Parse(nome[4..]) - 1 : 18510 + int.Parse(nome[3..]) - 1;
}

/// <summary>Uma instância no mesmo processo: a Boleta.Api de verdade (o mesmo código), com a porta da API aberta.</summary>
public sealed class InstanciaLocal(string nome, string site, ClusterSimulado cluster)
{
    private WebApplication? _app;
    public Instancia? Inst { get; private set; }
    public int Cpus { get; private set; } = 1;
    public string Nome => nome;

    public async Task SubirAsync(int? cpus = null)
    {
        if (Inst is not null) return;
        Cpus = cpus ?? Cpus;
        var inst = new Instancia(nome, site, Cpus, new BancoSimulado(cluster), $"http://{Portas.Host}:{Portas.Bolsa}");
        var app = ApiWeb.CriarApi(inst, Portas.Host, Portas.Api(nome));
        await app.StartAsync();
        (Inst, _app) = (inst, app);
    }

    public async Task DerrubarAsync()
    {
        var (app, inst) = (_app, Inst);
        (_app, Inst) = (null, null);
        if (app is not null)
        {
            using var prazo = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            try { await app.StopAsync(prazo.Token); } catch { }
            await app.DisposeAsync();
        }
        inst?.Dispose();
    }
}

/// <summary>
/// Plano B: o painel controla as peças em memória, no mesmo processo. O load balancer, o endereço fixo e o buraco negro do
/// site A são o BalanceadorLocal; o banco é o ClusterSimulado (a replicação, o link, o arquivo de WAL e o PITR em memória);
/// o DNS é uma tabela em memória com TTL; a bolsa e as instâncias são o mesmo código do Docker, em portas locais.
/// </summary>
public sealed class ControleLocal(
    IReadOnlyDictionary<string, InstanciaLocal> instancias, BalanceadorLocal lbA, BalanceadorLocal lbB, BalanceadorLocal fixo,
    Boleta.Bolsa.Bolsa bolsa, ClusterSimulado cluster) : IControle
{
    private static readonly string[] Checks = ["be_l4", "be_l7", "be_profundo"];
    private readonly BalanceadorLocal _lbB = lbB;   // o load balancer do site B (check L7) não muda: só recebe quando o A cai
    private readonly TabelaDnsEmMemoria _dns = new(new Endereco(Portas.Host, Portas.SiteA), 30);

    public string Modo => "local";
    public string Rotulo => "sem Docker (plano B): tudo num processo só, o banco em memória";
    public string Entrada => $"http://{Portas.Host}:{Portas.Fixo}";
    public Endereco SiteA => new(Portas.Host, Portas.SiteA);
    public Endereco SiteB => new(Portas.Host, Portas.SiteB);
    public IDnsDaBoleta Dns => _dns;
    public IReadOnlyList<string> InstanciasA { get; } = ["api1", "api2", "api3", "api4", "api5", "api6", "api7", "api8"];
    public IReadOnlyList<string> InstanciasB { get; } = ["apib1", "apib2"];

    // ───────────── as instâncias
    public async Task<StatusDaInstancia> InstanciaAsync(string nome, ControleDaInstancia? controle = null)
    {
        var inst = instancias[nome].Inst ?? throw new InvalidOperationException($"{nome} fora do ar (conexão recusada)");
        if (controle is not null) await inst.ControlarAsync(controle);
        return inst.Status();
    }

    public Task DerrubarInstanciaAsync(string nome) => instancias[nome].DerrubarAsync();
    public Task SubirInstanciaAsync(string nome) => instancias[nome].SubirAsync();

    public async Task RedimensionarAsync(string nome, int cpus)
    {
        await instancias[nome].DerrubarAsync();
        await Task.Delay(300);   // o processo sobe de novo (no Docker: docker stop, update --cpus, start)
        await instancias[nome].SubirAsync(cpus);
    }

    // ───────────── os load balancers
    public Task NaRodaAsync(IReadOnlyCollection<string> ativas) { lbA.NaRoda(ativas); return Task.CompletedTask; }

    public Task CheckAsync(string modo, bool celulas)
    {
        lbA.Modo(celulas ? "l7" : modo);
        lbA.Celulas(celulas ? Celulas.Tipos.ToDictionary(t => t, t => Celulas.InstanciasDaCelula[Celulas.CelulaDoTipo[t]]) : null);
        return Task.CompletedTask;
    }

    public Task<Dictionary<string, Dictionary<string, string>>> LbAsync()
    {
        var e = lbA.Estado;
        var r = Checks.ToDictionary(b => b, _ => new Dictionary<string, string>(e));
        foreach (var (celula, nomes) in Celulas.InstanciasDaCelula) r[$"be_{celula}"] = nomes.ToDictionary(n => n, n => e[n]);
        return Task.FromResult(r);
    }

    public Task<Dictionary<string, string>> FixoAsync() => Task.FromResult(fixo.Estado);
    public Task SiteACaiAsync(bool caiu) { lbA.Buraco = caiu; return Task.CompletedTask; }
    public Task DnsApontarAsync(string site, int ttlS) { _dns.Apontar(site == "A" ? SiteA : SiteB, ttlS); return Task.CompletedTask; }

    public Task<StatusDaBolsa> BolsaAsync(bool? oscila = null)
    {
        if (oscila is { } o) bolsa.Oscila = o;
        return Task.FromResult(bolsa.Status());
    }

    // ───────────── o banco
    private NoSimulado No(string no) => no switch
    {
        "primario" => cluster.Primario ?? cluster.Endereco,
        "standby" => cluster.Standby ?? cluster.Outro(cluster.Endereco),
        "restaurado" => cluster.Restaurado ?? throw new InvalidOperationException("não há cópia restaurada"),
        "pg-a" => cluster.A,
        _ => cluster.B,
    };

    public Task<EstadoDoBanco> BancoAsync()
    {
        var hoje = DateOnly.FromDateTime(DateTime.Now);
        int? Ordens(NoSimulado n) { if (!n.Vivo) return null; lock (n.Trava) return n.Dados.Ordens.Values.Count(o => o.Dia == hoje); }
        NoDoBanco Estado(NoSimulado n, string site) => new(n.Nome, site, n.Vivo, !n.Vivo ? "fora do ar" : n.Primario ? "primário" : "standby", null, Ordens(n));
        var p = cluster.Primario;
        Replicacao? rep = p is not null && cluster.Standby is not null && cluster.LinkAtivo
            ? new Replicacao("streaming", cluster.Sincrono ? "sync" : "async", Math.Round(2 * cluster.IdaMs + 0.3, 2), Math.Round(2 * cluster.IdaMs + 0.3, 2), cluster.NoLink)
            : null;
        return Task.FromResult(new EstadoDoBanco(Estado(cluster.A, "A"), Estado(cluster.B, "B"), p?.Nome, cluster.Sincrono, cluster.DistanciaKm,
            cluster.LinkAtivo, rep, $"{cluster.ArquivoRegistros} registros", 0, cluster.BaseEm.ToString("yyyy-MM-dd HH:mm:ss"),
            cluster.Restaurado is null ? "parado" : "a cópia restaurada responde"));
    }

    public Task ReplicacaoAsync(bool sincrono, int km)
    {
        (cluster.Sincrono, cluster.DistanciaKm) = (sincrono, km);
        return Task.CompletedTask;
    }

    public Task LinkAsync(bool ativo) { cluster.Link(ativo); return Task.CompletedTask; }

    public Task DerrubarPrimarioAsync()
    {
        cluster.Derrubar(cluster.Primario ?? throw new InvalidOperationException("não há primário"));
        return Task.CompletedTask;
    }

    public Task PromoverAsync()
    {
        cluster.Endereco = cluster.Promover();
        cluster.Sincrono = false;
        return Task.CompletedTask;
    }

    public Task VoltarAoInicioAsync(Action<string> progresso)
    {
        progresso("o primário volta ao site A; o standby do site B é refeito a partir dele; um backup base novo");
        lbA.Buraco = false;
        cluster.VoltarAoInicio();
        (cluster.Sincrono, cluster.DistanciaKm) = (false, 400);
        progresso("pronto");
        return Task.CompletedTask;
    }

    public Task<int> ContarAsync(string no, IReadOnlyCollection<Guid> ids) => Task.FromResult(ClusterSimulado.Contar(No(no), ids));

    public Task<int> OrdensDoDiaAsync(string no, DateTime? ate = null)
    {
        var n = No(no);
        var hoje = DateOnly.FromDateTime(DateTime.Now);
        lock (n.Trava) return Task.FromResult(n.Dados.Ordens.Values.Count(o => o.Dia == hoje && (ate is null || o.Em <= ate)));
    }

    public async Task<Apagamento> ApagarOrdensDoDiaAsync()
    {
        var p = cluster.Primario ?? throw new InvalidOperationException("não há primário");
        var hoje = DateOnly.FromDateTime(DateTime.Now);
        var antes = DateTime.UtcNow;
        long lsnAntes = 0;
        var n = await cluster.CommitAsync<int>(p, d =>
        {
            lsnAntes = p.Lsn;   // dentro da trava do primário: o próximo registro de WAL é o DELETE
            var apagar = d.Ordens.Where(o => o.Value.Dia == hoje).Select(o => o.Key).ToList();
            return (apagar.Count, x => { foreach (var id in x.Ordens.Where(o => o.Value.Dia == hoje).Select(o => o.Key).ToList()) x.Ordens.Remove(id); });
        });
        var comecou = Relogio.Agora();
        return new Apagamento(n, antes, DateTime.UtcNow, p.Lsn.ToString(), comecou, lsnAntes.ToString());
    }

    public async Task<double?> StandbyRecebeuEmMsAsync(string lsnTexto, double comecouEm)
    {
        var s = cluster.Standby;
        if (s is null) return null;
        var lsn = long.Parse(lsnTexto);
        var fim = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < fim)
        {
            if (Interlocked.Read(ref s.Lsn) >= lsn) return Math.Round((Relogio.Agora() - comecouEm) * 1000, 1);
            await Task.Delay(1);
        }
        return null;
    }

    public async Task RestaurarAsync(DateTime alvoUtc, Action<string> progresso)
    {
        progresso("o cofre copia o backup base e aplica o WAL arquivado até a hora escolhida (em memória)");
        await Task.Run(() => cluster.Restaurar(alvoUtc));
    }

    public async Task<string> RestaurarAntesDoApagamentoAsync(Apagamento a, Action<string> progresso)
    {
        progresso("o cofre acha o DELETE no WAL arquivado e aplica tudo até logo antes dele (em memória)");
        var lsnDoDelete = long.Parse(a.LsnAntes ?? throw new InvalidOperationException("apague de novo")) + 1;
        await Task.Run(() => cluster.RestaurarAntesDoLsn(lsnDoDelete));
        return $"transação do DELETE (o registro {lsnDoDelete} do WAL)";
    }

    public Task DescartarRestauradoAsync() { cluster.DescartarRestaurado(); return Task.CompletedTask; }

    /// <summary>A volta à produção: as ordens de hoje da cópia restaurada que faltam no primário entram num COMMIT (e vão ao standby pelo WAL).</summary>
    public async Task<Devolucao> DevolverAsync()
    {
        var p = cluster.Primario ?? throw new InvalidOperationException("não há primário");
        var r = cluster.Restaurado ?? throw new InvalidOperationException("primeiro: Restaurar até antes do apagamento (não há cópia restaurada)");
        var hoje = DateOnly.FromDateTime(DateTime.Now);
        KeyValuePair<Guid, (OrdemGravada O, DateTime Em, DateOnly Dia, string Status)>[] copia;
        lock (r.Trava) copia = r.Dados.Ordens.Where(o => o.Value.Dia == hoje).ToArray();
        var n = await cluster.CommitAsync<int>(p, d =>
            (copia.Count(o => !d.Ordens.ContainsKey(o.Key)), x => { foreach (var o in copia) x.Ordens.TryAdd(o.Key, o.Value); }));
        var comecou = Relogio.Agora();
        return new Devolucao(n, p.Lsn.ToString(), comecou);
    }

    public async Task ZerarLimitesAsync()
    {
        var p = cluster.Primario ?? throw new InvalidOperationException("não há primário");
        await cluster.CommitAsync<int>(p, _ => (0, d =>
        {
            d.Usado = 0;
            foreach (var c in d.Clientes.Keys.ToList()) d.Clientes[c] = (d.Clientes[c].Total, 0);
        }));
    }
}
