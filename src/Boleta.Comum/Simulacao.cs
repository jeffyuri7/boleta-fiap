using System.Diagnostics;

namespace Boleta.Comum;

// O banco do plano B (sem Docker) e dos testes: dois nós em memória com a replicação, o arquivo de WAL e o PITR.
// Não é um PostgreSQL: é o mesmo comportamento que a demonstração mede, com os mesmos tempos.
//   - cada ida e volta da instância ao banco custa RttAppMs (1 ms em cada sentido, como o Toxiproxy do Docker);
//   - a linha do limite total é uma trava (SemaphoreSlim) que vale do UPDATE até o fim do COMMIT, como no PostgreSQL;
//   - cada COMMIT vira um registro de WAL: vai para o arquivo (o PITR) e para o link até o standby, que o recebe depois de
//     IdaMs (a distância). Na assíncrona, o COMMIT não espera; na síncrona, espera o standby receber e o aviso voltar;
//   - derrubar o primário perde o que estava no link; promover o standby faz dele o primário com o que ele recebeu.

/// <summary>Os dados de um nó: o limite total, o de cada cliente e as ordens.</summary>
public sealed class DadosDoNo
{
    public long Total, Usado;
    public Dictionary<string, (long Total, long Usado)> Clientes = new();
    public Dictionary<Guid, (OrdemGravada O, DateTime Em, DateOnly Dia, string Status)> Ordens = new();

    public DadosDoNo Copiar() => new()
    {
        Total = Total, Usado = Usado, Clientes = new(Clientes),
        Ordens = new(Ordens),
    };
}

/// <summary>Um registro de WAL: o LSN, a hora do COMMIT e a mudança (que se aplica a qualquer cópia dos dados).</summary>
public sealed class RegistroWal(long lsn, DateTime em, Action<DadosDoNo> aplicar)
{
    public long Lsn { get; } = lsn;
    public DateTime Em { get; } = em;
    public Action<DadosDoNo> Aplicar { get; } = aplicar;
    public long EnviarEm;                                   // quando ele sai para o link (ticks do Stopwatch)
    public TaskCompletionSource? Recebido;                  // a síncrona espera por este
}

/// <summary>Um nó do banco: os dados, o último LSN aplicado e a trava da linha do limite total.</summary>
public sealed class NoSimulado(string nome, DadosDoNo dados)
{
    public string Nome { get; } = nome;
    public volatile bool Vivo = true;
    public volatile bool Primario;
    public DadosDoNo Dados = dados;
    public long Lsn;
    public readonly object Trava = new();
    public SemaphoreSlim LinhaDoLimite { get; private set; } = new(1, 1);
    public int NaFilaDaLinha;
    public void NovaTrava() => LinhaDoLimite = new SemaphoreSlim(1, 1);
}

public sealed class BancoForaDoAr(string m) : Exception(m);

/// <summary>Os dois nós (o site A e o site B), o link entre eles, o arquivo de WAL e a cópia restaurada (PITR).</summary>
public sealed class ClusterSimulado
{
    public const double RttAppMs = 2.0;           // a instância até o banco: 1 ms em cada sentido (como o Toxiproxy no Docker)

    private readonly object _trava = new();
    private readonly List<RegistroWal> _link = new();        // o que está a caminho do standby, em ordem
    private readonly SemaphoreSlim _sinal = new(0);
    private List<RegistroWal> _arquivo = new();             // o WAL arquivado desde o backup base
    private DadosDoNo _base;                                 // o backup base
    private long _proximoLsn = 1;

    public NoSimulado A { get; private set; }
    public NoSimulado B { get; private set; }
    public NoSimulado? Restaurado { get; private set; }
    /// <summary>O nó que as instâncias usam (no Docker, a instância acha sozinha o primário entre banco_a e banco_b).</summary>
    public NoSimulado Endereco { get; set; }
    public volatile bool Sincrono;
    public volatile int DistanciaKm = 400;
    public volatile bool LinkAtivo = true;
    public DateTime BaseEm { get; private set; }
    public double IdaMs => Atraso.IdaMs(DistanciaKm);

    public ClusterSimulado(long limiteTotal, IEnumerable<(string Cliente, long Total)> clientes)
    {
        var d = new DadosDoNo { Total = limiteTotal };
        foreach (var (c, t) in clientes) d.Clientes[c] = (t, 0);
        A = new NoSimulado("pg-a", d) { Primario = true };
        B = new NoSimulado("pg-b", d.Copiar());
        Endereco = A;
        _base = d.Copiar();
        BaseEm = DateTime.UtcNow;
        _ = Task.Run(BombearAsync);
    }

    public NoSimulado? Primario => A.Vivo && A.Primario ? A : B.Vivo && B.Primario ? B : null;
    public NoSimulado? Standby => Primario is { } p && Outro(p) is { Vivo: true, Primario: false } s ? s : null;
    public NoSimulado Outro(NoSimulado n) => n == A ? B : A;
    public int NoLink { get { lock (_trava) return _link.Count; } }
    public long ArquivoRegistros { get { lock (_trava) return _arquivo.Count; } }

    /// <summary>
    /// O COMMIT: valida e aplica a mudança no primário (atômico), arquiva e manda para o link. Na síncrona, espera o standby receber
    /// e o aviso voltar (a ida e a volta da distância). Devolve o que a mudança devolveu.
    /// </summary>
    public async Task<T> CommitAsync<T>(NoSimulado no, Func<DadosDoNo, (T Resultado, Action<DadosDoNo>? Mudanca)> transacao)
    {
        RegistroWal? r = null;
        T resultado;
        lock (no.Trava)
        {
            Checar(no);
            var (res, mudanca) = transacao(no.Dados);
            resultado = res;
            if (mudanca is not null)
            {
                lock (_trava)
                {
                    r = new RegistroWal(_proximoLsn++, DateTime.UtcNow, mudanca) { EnviarEm = Stopwatch.GetTimestamp() };
                    if (Sincrono) r.Recebido = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _arquivo.Add(r);
                    _link.Add(r);
                }
                mudanca(no.Dados);
                no.Lsn = r.Lsn;
            }
        }
        if (r is null) return resultado;
        _sinal.Release();
        if (r.Recebido is { } recebido)
        {
            await recebido.Task;               // sem standby (ou sem link), espera para sempre: é a síncrona
            await Atraso.EsperarAsync(IdaMs);  // o aviso do standby volta
        }
        return resultado;
    }

    public static void Checar(NoSimulado no)
    {
        if (!no.Vivo) throw new BancoForaDoAr($"{no.Nome} fora do ar (conexão recusada)");
        if (!no.Primario) throw new BancoForaDoAr($"{no.Nome} é standby: só leitura");
    }

    /// <summary>O link: entrega cada registro ao standby IdaMs depois de ele sair do primário, em ordem.</summary>
    private async Task BombearAsync()
    {
        while (true)
        {
            RegistroWal? r;
            lock (_trava) r = _link.Count > 0 ? _link[0] : null;
            var standby = Standby;
            if (r is null || !LinkAtivo || standby is null)
            {
                await _sinal.WaitAsync(20);
                continue;
            }
            var falta = IdaMs - Stopwatch.GetElapsedTime(r.EnviarEm).TotalMilliseconds;
            if (falta > 0) await Atraso.EsperarAsync(falta);
            lock (_trava)
            {
                if (_link.Count == 0 || _link[0] != r || !LinkAtivo) continue;
                _link.RemoveAt(0);
            }
            lock (standby.Trava)
            {
                if (standby.Vivo && !standby.Primario && r.Lsn > standby.Lsn)
                {
                    r.Aplicar(standby.Dados);
                    standby.Lsn = r.Lsn;
                }
            }
            r.Recebido?.TrySetResult();
        }
    }

    /// <summary>O link entre os sites cai ou volta. Caído, nada passa; ao voltar, o standby recebe o que ficou para trás.</summary>
    public void Link(bool ativo)
    {
        lock (_trava)
        {
            LinkAtivo = ativo;
            if (ativo) foreach (var r in _link) r.EnviarEm = Stopwatch.GetTimestamp();
        }
        _sinal.Release();
    }

    /// <summary>O primário morre de uma vez: o que estava no link se perde; quem esperava a síncrona recebe erro.</summary>
    public void Derrubar(NoSimulado no)
    {
        no.Vivo = false;
        lock (_trava)
        {
            foreach (var r in _link) r.Recebido?.TrySetException(new BancoForaDoAr($"{no.Nome} caiu"));
            _link.Clear();
        }
    }

    /// <summary>pg_promote(): o standby vira primário com o que recebeu. O que o primário velho tinha a mais fica para trás.</summary>
    public NoSimulado Promover()
    {
        var p = Primario;
        var s = p is null ? (A.Vivo && !A.Primario ? A : B) : Standby ?? throw new InvalidOperationException("não há standby");
        lock (_trava)
        {
            _arquivo = _arquivo.Where(r => r.Lsn <= s.Lsn).ToList();   // a outra linha do tempo não vale mais
            _proximoLsn = s.Lsn + 1;
            foreach (var r in _link) r.Recebido?.TrySetException(new BancoForaDoAr("promovido"));
            _link.Clear();
        }
        if (p is not null) p.Primario = false;
        s.Primario = true;
        s.NovaTrava();
        return s;
    }

    /// <summary>
    /// Voltar ao estado inicial: o site A volta como primário com os dados do primário atual, o site B é refeito como standby a
    /// partir dele, e um backup base novo é tirado (o arquivo recomeça).
    /// </summary>
    public void VoltarAoInicio()
    {
        var p = Primario ?? throw new InvalidOperationException("não há primário");
        DadosDoNo dados;
        long lsn;
        lock (p.Trava) { dados = p.Dados.Copiar(); lsn = p.Lsn; }
        lock (_trava)
        {
            foreach (var r in _link) r.Recebido?.TrySetException(new BancoForaDoAr("refeito"));
            _link.Clear();
            A = new NoSimulado("pg-a", dados) { Primario = true, Lsn = lsn };
            B = new NoSimulado("pg-b", dados.Copiar()) { Lsn = lsn };
            Endereco = A;
            LinkAtivo = true;
            _base = dados.Copiar();
            BaseEm = DateTime.UtcNow;
            _arquivo = new();
            _proximoLsn = lsn + 1;
            Restaurado = null;
        }
    }

    /// <summary>O PITR: o backup base mais o WAL arquivado, até a hora escolhida (recovery_target_time). Devolve o nó restaurado.</summary>
    public NoSimulado Restaurar(DateTime alvo) => RestaurarAte(r => r.Em <= alvo);

    /// <summary>O PITR até logo antes de um registro de WAL (recovery_target_xid com inclusive = false): o DELETE fica de fora.</summary>
    public NoSimulado RestaurarAntesDoLsn(long lsn) => RestaurarAte(r => r.Lsn < lsn);

    private NoSimulado RestaurarAte(Func<RegistroWal, bool> antes)
    {
        DadosDoNo d;
        List<RegistroWal> wal;
        lock (_trava) { d = _base.Copiar(); wal = _arquivo.ToList(); }
        var n = new NoSimulado("restaurado", d) { Primario = true };
        foreach (var r in wal)
        {
            if (!antes(r)) break;
            r.Aplicar(d);
            n.Lsn = r.Lsn;
        }
        Restaurado = n;
        return n;
    }

    public void DescartarRestaurado() => Restaurado = null;

    public static int Contar(NoSimulado no, IEnumerable<Guid> ids)
    {
        lock (no.Trava) return ids.Count(no.Dados.Ordens.ContainsKey);
    }

    public static int OrdensDoDia(NoSimulado no)
    {
        var hoje = DateOnly.FromDateTime(DateTime.Now);
        lock (no.Trava) return no.Dados.Ordens.Values.Count(o => o.Dia == hoje);
    }
}

/// <summary>A instância falando com o banco simulado: as mesmas idas e voltas da transação do PostgreSQL (veja IBanco).</summary>
public sealed class BancoSimulado(ClusterSimulado c) : IBanco
{
    private static Task Ida() => Atraso.EsperarAsync(ClusterSimulado.RttAppMs / 2);

    public async Task<Gravacao> GravarAsync(OrdemGravada o, bool linhaUnica)
    {
        var inicio = Stopwatch.GetTimestamp();
        var no = c.Endereco;
        await Ida();                                   // o primeiro comando (BEGIN + UPDATE) chega ao banco
        ClusterSimulado.Checar(no);
        var trava = linhaUnica ? no.LinhaDoLimite : null;
        if (trava is not null)
        {
            Interlocked.Increment(ref no.NaFilaDaLinha);
            await trava.WaitAsync();                   // a fila da linha do limite total
            Interlocked.Decrement(ref no.NaFilaDaLinha);
        }
        Gravacao g;
        try
        {
            ClusterSimulado.Checar(no);
            var v = o.Valor;
            if (linhaUnica)
            {
                long livre;
                lock (no.Trava) livre = no.Dados.Total - no.Dados.Usado;
                if (livre < v) { await Ida(); return new Gravacao(ResultadoDaGravacao.SemLimiteDaCorretora, 0, BancoNoPostgres.Ms(inicio)); }
            }
            await Ida();                               // volta o resultado do UPDATE
            await Atraso.EsperarAsync(ClusterSimulado.RttAppMs);   // UPDATE limite_cliente
            await Atraso.EsperarAsync(ClusterSimulado.RttAppMs);   // INSERT ordens
            await Ida();                               // o COMMIT chega
            var antes = Stopwatch.GetTimestamp();
            var dia = DateOnly.FromDateTime(DateTime.Now);
            var res = await c.CommitAsync(no, d =>
            {
                if (linhaUnica && d.Usado + v > d.Total) return (ResultadoDaGravacao.SemLimiteDaCorretora, (Action<DadosDoNo>?)null);
                if (!d.Clientes.TryGetValue(o.Cliente, out var cl) || cl.Usado + v > cl.Total) return (ResultadoDaGravacao.SemLimiteDoCliente, null);
                return (ResultadoDaGravacao.Ok, x =>
                {
                    if (linhaUnica) x.Usado += v;
                    var k = x.Clientes.TryGetValue(o.Cliente, out var y) ? y : (0, 0);
                    x.Clientes[o.Cliente] = (k.Total, k.Usado + v);
                    x.Ordens[o.Id] = (o, DateTime.UtcNow, dia, "aceita");
                });
            });
            g = new Gravacao(res, res == ResultadoDaGravacao.Ok ? BancoNoPostgres.Ms(antes) : 0, 0);
        }
        finally { trava?.Release(); }
        await Ida();                                   // a resposta do COMMIT volta
        return g with { BancoMs = BancoNoPostgres.Ms(inicio) };
    }

    public async Task<long> ReservarLoteAsync(long valor)
    {
        var no = c.Endereco;
        await Ida();
        ClusterSimulado.Checar(no);
        var trava = no.LinhaDoLimite;
        await trava.WaitAsync();
        try
        {
            return await c.CommitAsync<long>(no, d =>
            {
                var veio = Math.Max(0, Math.Min(valor, d.Total - d.Usado));
                return (veio, veio > 0 ? x => x.Usado += veio : (Action<DadosDoNo>?)null);
            });
        }
        finally
        {
            trava.Release();
            await Ida();
        }
    }

    public async Task DevolverAsync(long valor)
    {
        var no = c.Endereco;
        await Ida();
        await c.CommitAsync<int>(no, _ => (0, x => x.Usado = Math.Max(0, x.Usado - valor)));
        await Ida();
    }

    public async Task MarcarAsync(Guid id, string status)
    {
        var no = c.Endereco;
        await Ida();
        await c.CommitAsync<int>(no, d => (0, d.Ordens.ContainsKey(id)
            ? x => { if (x.Ordens.TryGetValue(id, out var o)) x.Ordens[id] = o with { Status = status }; }
            : (Action<DadosDoNo>?)null));
        await Ida();
    }

    public async Task<object?> CarteiraAsync(string cliente)
    {
        var no = c.Endereco;
        await Atraso.EsperarAsync(ClusterSimulado.RttAppMs);
        if (!no.Vivo) throw new BancoForaDoAr($"{no.Nome} fora do ar");
        lock (no.Trava)
            return no.Dados.Clientes.TryGetValue(cliente, out var cl) ? new { cliente, total = cl.Total, usado = cl.Usado } : null;
    }

    public async Task<double> PingAsync()
    {
        var inicio = Stopwatch.GetTimestamp();
        await Atraso.EsperarAsync(ClusterSimulado.RttAppMs);
        if (!c.Endereco.Vivo) throw new BancoForaDoAr($"{c.Endereco.Nome} fora do ar");
        return BancoNoPostgres.Ms(inicio);
    }

    public void RefazerConexoes(string? primario = null) { }
}

/// <summary>Os clientes da Boleta (os mesmos do db/schema.sql): 1.000 do varejo, 100 assessorias e 20 robôs.</summary>
public static class Clientes
{
    public const long LimiteTotal = 50_000_000_000_00;          // R$ 50 bilhões, em centavos: o limite de risco total da corretora
    public const int Varejo = 1000, Assessorias = 100, Robos = 20;

    public static string Nome(string tipo, int i) => tipo switch
    {
        "varejo" => $"varejo-{i:0000}", "assessoria" => $"assessoria-{i:000}", _ => $"robo-{i:00}",
    };

    public static IEnumerable<(string Cliente, long Total)> Todos()
    {
        for (var i = 1; i <= Varejo; i++) yield return (Nome("varejo", i), 500_000_000_00);        // R$ 500 milhões cada (folga: o limite do cliente não é o assunto)
        for (var i = 1; i <= Assessorias; i++) yield return (Nome("assessoria", i), 5_000_000_000_00);
        for (var i = 1; i <= Robos; i++) yield return (Nome("robo", i), 5_000_000_000_00);
    }
}
