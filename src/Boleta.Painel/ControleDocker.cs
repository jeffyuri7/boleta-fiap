using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Boleta.Comum;
using Dapper;
using Npgsql;

namespace Boleta.Painel;

/// <summary>
/// No Docker: fala com as peças de verdade, todas pela rede de gestão (10.85.9.0/24). O Toxiproxy (a entrada do site A, o
/// endereço do banco e o link entre os sites, pela API dele), os três HAProxy (a API de runtime, porta 9999), o CoreDNS (o
/// arquivo da zona, no volume compartilhado), cada instância (a porta de gestão, 8009), a bolsa, os PostgreSQL (SQL) e o
/// Docker (só os contêineres do projeto boleta, veja DockerApi).
/// </summary>
public sealed class ControleDocker : IControle
{
    private const string Toxi = "http://10.85.9.10:8474";
    private const string LbA = "10.85.9.11", LbFixo = "10.85.9.12", LbB = "10.85.9.13";
    private const string Mapa = "/usr/local/etc/haproxy/rota.map";
    private const string Bolsa = "http://10.85.9.50:9000";
    private static readonly string[] Checks = ["be_l4", "be_l7", "be_profundo"];
    private static readonly string[] BackendsDasCelulas = ["be_robos", "be_varejo", "be_assessorias"];
    private static readonly Dictionary<string, string> Gestao = new()
    {
        ["api1"] = "10.85.9.21", ["api2"] = "10.85.9.22", ["api3"] = "10.85.9.23", ["api4"] = "10.85.9.24",
        ["api5"] = "10.85.9.25", ["api6"] = "10.85.9.26", ["api7"] = "10.85.9.27", ["api8"] = "10.85.9.28",
        ["apib1"] = "10.85.9.31", ["apib2"] = "10.85.9.32",
    };
    /// <summary>
    /// Os nós do banco: o endereço de gestão (o painel) e, quando o nó é standby, de onde ele recebe o WAL (o link entre os
    /// sites, no Toxiproxy: repl_a leva ao pg-a, repl_b leva ao pg-b). O Toxiproxy nunca troca o destino de um proxy (com
    /// conexões abertas, trocar o destino travou o Toxiproxy 2.12): cada nó tem os seus proxies, e as instâncias acham o
    /// primário sozinhas (Npgsql com dois hosts e Target Session Attributes=read-write).
    /// </summary>
    private static readonly Dictionary<string, (string Gestao, string Proxy)> Nos = new()
    {
        ["pg-a"] = ("10.85.9.40", "10.85.2.10:15433"),   // o A, quando standby, recebe do B
        ["pg-b"] = ("10.85.9.41", "10.85.3.10:15432"),   // o B, quando standby, recebe do A
    };
    private static readonly string[] ProxiesDoBanco = ["banco_a", "banco_b"], ProxiesDoLink = ["repl_a", "repl_b"];
    private const string Pitr = "10.85.9.45";
    /// <summary>A instância até o banco: 1 ms em cada sentido (os proxies banco_a e banco_b do Toxiproxy), como de um andar a outro do datacenter.</summary>
    public const int AppAteOBancoMs = 1;

    private readonly DockerApi _docker = new();
    private readonly ZonaDoCoreDns _zona = new("/dns/db.boleta");
    private string _primario = "pg-a";
    private bool _sincrono, _link = true;
    private int _km = 400;

    public string Modo => "docker";
    public string Rotulo => "Docker: HAProxy · PostgreSQL (streaming + WAL arquivado) · Toxiproxy · CoreDNS";
    public string Entrada => "http://10.85.1.12";
    public Endereco SiteA => new("10.85.1.10", 80);
    public Endereco SiteB => new("10.85.1.30", 80);
    public IDnsDaBoleta Dns { get; } = new DnsNoCoreDns("10.85.1.13");
    public IReadOnlyList<string> InstanciasA { get; } = ["api1", "api2", "api3", "api4", "api5", "api6", "api7", "api8"];
    public IReadOnlyList<string> InstanciasB { get; } = ["apib1", "apib2"];

    /// <summary>Espera o Toxiproxy e os HAProxy responderem e descobre quem é o primário (o painel pode ter sido reiniciado).</summary>
    public static async Task<ControleDocker> CriarAsync()
    {
        var c = new ControleDocker();
        while (true)
        {
            try
            {
                await Http.GetAsync($"{Toxi}/proxies", 3);
                foreach (var h in new[] { LbA, LbFixo, LbB }) await HaproxyAsync(h, "show info");
                foreach (var no in Nos.Keys)
                    if (await NoEmRecuperacaoAsync(no) == false) { c._primario = no; break; }
                foreach (var p in ProxiesDoBanco) await LatenciaAsync(p, AppAteOBancoMs);   // o caminho das instâncias até o banco
                return c;
            }
            catch (Exception e)
            {
                Console.WriteLine($"esperando o Toxiproxy, os HAProxy e o banco: {Motivo.De(e)}");
                await Task.Delay(2000);
            }
        }
    }

    // ───────────── as instâncias
    public async Task<StatusDaInstancia> InstanciaAsync(string nome, ControleDaInstancia? controle = null)
    {
        var url = $"http://{Gestao[nome]}:8009";
        var r = controle is null ? await Http.GetAsync($"{url}/status", 1.5) : await Http.PostAsync($"{url}/controle", 5, controle);
        return System.Text.Json.JsonSerializer.Deserialize<StatusDaInstancia>(r.Corpo?.ToJsonString() ?? "{}", Json.Opcoes)
               ?? new StatusDaInstancia { Instancia = nome, Erro = $"HTTP {r.Status}" };
    }

    public Task DerrubarInstanciaAsync(string nome) => _docker.MatarAsync(nome);
    public Task SubirInstanciaAsync(string nome) => _docker.IniciarAsync(nome);

    public async Task RedimensionarAsync(string nome, int cpus)
    {
        await _docker.PararAsync(nome, 2);
        await _docker.CpusAsync(nome, cpus);
        await _docker.IniciarAsync(nome);
    }

    // ───────────── os HAProxy (a API de runtime, só na rede de gestão)
    private static async Task<string> HaproxyAsync(string host, string comando)
    {
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await s.ConnectAsync(host, 9999, prazo.Token);
        await s.SendAsync(Encoding.ASCII.GetBytes(comando + "\n"), SocketFlags.None, prazo.Token);
        var saida = new MemoryStream();
        var buffer = new byte[65536];
        int n;
        while ((n = await s.ReceiveAsync(buffer, SocketFlags.None, prazo.Token)) > 0) saida.Write(buffer, 0, n);
        return Encoding.UTF8.GetString(saida.ToArray());
    }

    private static IEnumerable<string> BackendsDa(string instancia) =>
        Checks.Concat(BackendsDasCelulas.Where(b => Celulas.InstanciasDaCelula[b[3..]].Contains(instancia)));

    public async Task NaRodaAsync(IReadOnlyCollection<string> ativas)
    {
        var cmds = InstanciasA.SelectMany(i => BackendsDa(i).Select(b => $"set server {b}/{i} state {(ativas.Contains(i) ? "ready" : "maint")}"));
        await HaproxyAsync(LbA, string.Join(";", cmds));
    }

    public async Task CheckAsync(string modo, bool celulas)
    {
        var ligar = celulas ? BackendsDasCelulas : [$"be_{modo}"];
        var cmds = new List<string>();
        foreach (var b in Checks.Concat(BackendsDasCelulas))
            foreach (var s in InstanciasA.Where(i => BackendsDa(i).Contains(b)))
            {
                // o check fica ligado em todos os backends (só o que está no mapa recebe tráfego). Desligar o check e depois tirar a
                // instância de "maint" deixa o check dela pausado no HAProxy 3.2 (ela nunca mais sai da roda): por isso não desligamos.
                cmds.Add($"enable health {b}/{s}");
                if (ligar.Contains(b)) cmds.Add($"set server {b}/{s} health up");   // o check que entra começa do zero: o painel mede a detecção
            }
        foreach (var t in Celulas.Tipos) cmds.Add($"set map {Mapa} {t} {Celulas.Backend(t, celulas, $"be_{modo}")}");
        await HaproxyAsync(LbA, string.Join(";", cmds));
    }

    private static async Task<Dictionary<string, Dictionary<string, string>>> EstadoAsync(string host)
    {
        var saida = new Dictionary<string, Dictionary<string, string>>();
        var linhas = (await HaproxyAsync(host, "show stat")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var cab = linhas[0].TrimStart('#', ' ').Split(',');
        int px = Array.IndexOf(cab, "pxname"), sv = Array.IndexOf(cab, "svname"), st = Array.IndexOf(cab, "status");
        foreach (var linha in linhas.Skip(1))
        {
            var v = linha.Split(',');
            if (v.Length <= st || v[sv] is "FRONTEND" or "BACKEND") continue;
            if (!saida.TryGetValue(v[px], out var d)) saida[v[px]] = d = new();
            d[v[sv]] = v[st].Split(' ')[0];
        }
        return saida;
    }

    public Task<Dictionary<string, Dictionary<string, string>>> LbAsync() => EstadoAsync(LbA);
    public async Task<Dictionary<string, string>> FixoAsync() => (await EstadoAsync(LbFixo)).GetValueOrDefault("be_sites") ?? new();

    // ───────────── o Toxiproxy
    private static async Task ToxicoAsync(string proxy, string nome, string tipo, object atributos, string sentido)
    {
        await Http.ChamarAsync(HttpMethod.Delete, $"{Toxi}/proxies/{proxy}/toxics/{nome}", 3);
        var r = await Http.PostAsync($"{Toxi}/proxies/{proxy}/toxics", 3, new { name = nome, type = tipo, stream = sentido, toxicity = 1.0, attributes = atributos });
        if (r.Status >= 300) throw new InvalidOperationException($"toxiproxy {r.Status}: {r.Corpo?.ToJsonString()}");
    }

    private static Task SemToxicoAsync(string proxy, string nome) => Http.ChamarAsync(HttpMethod.Delete, $"{Toxi}/proxies/{proxy}/toxics/{nome}", 3);


    /// <summary>
    /// O site A cai (3.6): a entrada dele vira um buraco negro (o toxic "timeout" com prazo 0: aceita a conexão e não responde).
    /// Ao voltar, o toxic sai (o que estava preso é entregue ou cai).
    /// </summary>
    public async Task SiteACaiAsync(bool caiu)
    {
        foreach (var s in new[] { "downstream", "upstream" })
            if (caiu) await ToxicoAsync("site_a", $"buraco_{s}", "timeout", new { timeout = 0 }, s);
            else await SemToxicoAsync("site_a", $"buraco_{s}");
    }

    /// <summary>
    /// O caminho até o banco (1 ms em cada sentido) e a distância do link entre os sites (km/200 ms em cada sentido; o Toxiproxy só
    /// aceita milissegundos inteiros: 400 km = 2 ms; 30 km fica sem atraso extra, só o da rede Docker e o do proxy, ~0,1 a 0,3 ms).
    /// </summary>
    private static async Task LatenciaAsync(string proxy, int ms)
    {
        foreach (var s in new[] { "downstream", "upstream" })
            if (ms > 0) await ToxicoAsync(proxy, $"lat_{s}", "latency", new { latency = ms, jitter = 0 }, s);
            else await SemToxicoAsync(proxy, $"lat_{s}");
    }

    public Task DnsApontarAsync(string site, int ttlS)
    {
        _zona.Escrever(site == "A" ? SiteA.Host : SiteB.Host, ttlS);
        return Task.CompletedTask;
    }

    public async Task<StatusDaBolsa> BolsaAsync(bool? oscila = null)
    {
        var r = oscila is { } o ? await Http.PostAsync($"{Bolsa}/controle", 2, new { oscila = o }) : await Http.GetAsync($"{Bolsa}/status", 1.5);
        return System.Text.Json.JsonSerializer.Deserialize<StatusDaBolsa>(r.Corpo?.ToJsonString() ?? "{}", Json.Opcoes) ?? new(false, 0, 0);
    }

    // ───────────── o banco
    private static NpgsqlConnection Conexao(string host, double prazoS = 2) =>
        new($"Host={host};Port=5432;Username=boleta;Password=boleta;Database=boleta;Timeout={(int)Math.Ceiling(prazoS)};Command Timeout=10;Pooling=false");

    private static string HostDe(string no) => no switch { "restaurado" => Pitr, _ => Nos[no].Gestao };

    private static async Task<bool?> NoEmRecuperacaoAsync(string no)
    {
        try
        {
            await using var c = Conexao(HostDe(no), 1);
            await c.OpenAsync();
            return await c.ExecuteScalarAsync<bool>("SELECT pg_is_in_recovery()");
        }
        catch { return null; }
    }

    private string Standby => _primario == "pg-a" ? "pg-b" : "pg-a";

    public async Task<EstadoDoBanco> BancoAsync()
    {
        async Task<NoDoBanco> No(string nome)
        {
            var site = nome == "pg-a" ? "A" : "B";
            var rec = await NoEmRecuperacaoAsync(nome);
            int? ordens = null;
            if (rec is not null)
                try { ordens = await OrdensDoDiaAsync(nome); } catch { /* fica sem o número neste segundo */ }   // índice em dia: ~4 ms
            return new NoDoBanco(nome, site, rec is not null, rec switch { true => "standby", false => "primário", _ => "fora do ar" }, null, ordens);
        }
        var nos = await Task.WhenAll(No("pg-a"), No("pg-b"));
        Replicacao? rep = null;
        string? ultimo = null;
        long falhas = 0;
        try
        {
            await using var c = Conexao(HostDe(_primario), 1);
            await c.OpenAsync();
            var r = await c.QueryFirstOrDefaultAsync<(string estado, string sync, double? flush, double? replay, long? atraso)>(
                "SELECT state, sync_state, extract(epoch FROM flush_lag) * 1000, extract(epoch FROM replay_lag) * 1000, " +
                "pg_wal_lsn_diff(pg_current_wal_lsn(), replay_lsn)::bigint FROM pg_stat_replication LIMIT 1");
            if (r.estado is not null) rep = new Replicacao(r.estado, r.sync, r.flush, r.replay, r.atraso);
            (ultimo, falhas) = await c.QueryFirstAsync<(string?, long)>("SELECT last_archived_wal, failed_count FROM pg_stat_archiver");
        }
        catch { /* o primário fora do ar */ }
        var primario = nos.FirstOrDefault(n => n.Papel == "primário")?.Nome;
        return new EstadoDoBanco(nos[0], nos[1], primario, _sincrono, _km, _link, rep, ultimo, falhas, Ler("pitr.base-em"), Ler("pitr.estado") ?? "—");
    }

    private static string? Ler(string arquivo)
    {
        try { return File.ReadAllText($"/controle/{arquivo}").Trim(); } catch { return null; }
    }

    private async Task NoPrimarioAsync(string sql, object? p = null)
    {
        await using var c = Conexao(HostDe(_primario));
        await c.OpenAsync();
        await c.ExecuteAsync(sql, p);
    }

    public async Task ReplicacaoAsync(bool sincrono, int km)
    {
        foreach (var p in ProxiesDoLink) await LatenciaAsync(p, (int)Math.Round(Atraso.IdaMs(km)));
        await NoPrimarioAsync($"ALTER SYSTEM SET synchronous_standby_names = '{(sincrono ? "*" : "")}'");
        await NoPrimarioAsync("SELECT pg_reload_conf()");
        (_sincrono, _km) = (sincrono, km);
    }

    public async Task LinkAsync(bool ativo)
    {
        foreach (var p in ProxiesDoLink) await Http.PostAsync($"{Toxi}/proxies/{p}", 5, new { enabled = ativo });
        _link = ativo;
    }

    public Task DerrubarPrimarioAsync() => _docker.MatarAsync(_primario);

    /// <summary>
    /// pg_promote() no standby; as instâncias jogam fora as conexões velhas e acham o novo primário sozinhas (das duas
    /// entradas do banco, só ele aceita escrita). O nó velho fica marcado para ser refeito como standby se subir de novo (nunca dois primários).
    /// </summary>
    public async Task PromoverAsync()
    {
        var novo = Standby;
        await using (var c = Conexao(HostDe(novo), 2))
        {
            await c.OpenAsync();
            await c.ExecuteAsync("SELECT pg_promote(true, 60)");
            await c.ExecuteAsync("ALTER SYSTEM SET synchronous_standby_names = ''");
            await c.ExecuteAsync("SELECT pg_reload_conf()");
        }
        var velho = _primario;
        _primario = novo;
        _sincrono = false;
        File.WriteAllText($"/controle/{novo}.papel", "primario");
        File.WriteAllText($"/controle/{velho}.papel", $"standby:{Nos[velho].Proxy}");
        File.WriteAllText($"/controle/{velho}.refazer", "");
        await RefazerConexoesAsync();
    }

    private async Task RefazerConexoesAsync()
    {
        await Task.WhenAll(InstanciasA.Concat(InstanciasB).Select(async i =>
        {
            try { await InstanciaAsync(i, new ControleDaInstancia { RefazerConexoes = true, Primario = _primario == "pg-a" ? "a" : "b" }); }
            catch { /* fora do ar */ }
        }));
    }

    private async Task EsperarAsync(Func<Task<bool>> condicao, double prazoS, string oQue)
    {
        var fim = DateTime.UtcNow.AddSeconds(prazoS);
        while (DateTime.UtcNow < fim)
        {
            try { if (await condicao()) return; } catch { /* ainda não */ }
            await Task.Delay(300);
        }
        throw new TimeoutException($"{oQue}: não aconteceu em {prazoS:0} s");
    }

    private async Task<bool> StandbyEmDiaAsync(string primario)
    {
        await using var c = Conexao(HostDe(primario), 1);
        await c.OpenAsync();
        return await c.ExecuteScalarAsync<bool?>("SELECT state = 'streaming' AND pg_wal_lsn_diff(pg_current_wal_lsn(), replay_lsn) < 65536 FROM pg_stat_replication LIMIT 1") == true;
    }

    /// <summary>
    /// Volta ao estado inicial (o primário no site A, o standby no site B, assíncrono a 400 km, um backup base novo).
    /// Se o primário está no site B (depois da promoção), é o failback planejado: refaz o site A como standby do B, espera ele
    /// ficar em dia, para o B (a parada rápida entrega todo o WAL ao standby), promove o A e refaz o B como standby do A.
    /// </summary>
    public async Task VoltarAoInicioAsync(Action<string> progresso)
    {
        await SiteACaiAsync(false);
        await LinkAsync(true);
        // O primário pode estar derrubado (4.4: "Derrubar o primário" sem "Promover o standby"). Todo o resto copia dele:
        // religa e espera ele aceitar escrita (no ar, o start não faz nada).
        if (await NoEmRecuperacaoAsync(_primario) != false)
        {
            progresso($"religando o primário ({_primario}), que estava fora do ar");
            await _docker.IniciarAsync(_primario);
            await EsperarAsync(async () => await NoEmRecuperacaoAsync(_primario) == false, 90, $"o primário ({_primario}) voltar");
            await RefazerConexoesAsync();
        }
        if (_primario == "pg-b")
        {
            await ReplicacaoAsync(false, _km);
            progresso("refazendo o site A como standby do B (pg_basebackup)");
            File.WriteAllText("/controle/pg-a.papel", $"standby:{Nos["pg-a"].Proxy}");
            File.WriteAllText("/controle/pg-a.refazer", "");
            await _docker.PararAsync("pg-a", 1);
            await _docker.IniciarAsync("pg-a");
            await EsperarAsync(() => StandbyEmDiaAsync("pg-b"), 120, "o site A ficar em dia");
            progresso("failback: parando o B (a parada rápida entrega o WAL ao A) e promovendo o A");
            await _docker.PararAsync("pg-b", 20);
            await using (var c = Conexao(HostDe("pg-a"), 2))
            {
                await c.OpenAsync();
                await c.ExecuteAsync("SELECT pg_promote(true, 60)");
                await c.ExecuteAsync("ALTER SYSTEM SET synchronous_standby_names = ''");
                await c.ExecuteAsync("SELECT pg_reload_conf()");
            }
            _primario = "pg-a";
            File.WriteAllText("/controle/pg-a.papel", "primario");
            await RefazerConexoesAsync();
        }
        if (await NoEmRecuperacaoAsync("pg-b") != true || !await StandbyEmDiaAsync("pg-a").ContinueWith(t => t.IsCompletedSuccessfully && t.Result))
        {
            progresso("refazendo o standby do site B a partir do A (pg_basebackup)");
            File.WriteAllText("/controle/pg-b.papel", $"standby:{Nos["pg-b"].Proxy}");
            File.WriteAllText("/controle/pg-b.refazer", "");
            await _docker.PararAsync("pg-b", 5);
            await _docker.IniciarAsync("pg-b");
            await EsperarAsync(() => StandbyEmDiaAsync("pg-a"), 120, "o standby do site B ficar em dia");
            progresso("um backup base novo para o PITR");
            File.WriteAllText("/controle/pitr.origem", Nos["pg-a"].Gestao);
            File.WriteAllText("/controle/pitr.novo-base", "");
            File.Delete("/controle/pitr.alvo");
            await _docker.ReiniciarAsync("pg-pitr");
        }
        await ReplicacaoAsync(false, 400);
        progresso("pronto");
    }

    public async Task<int> ContarAsync(string no, IReadOnlyCollection<Guid> ids)
    {
        await using var c = Conexao(HostDe(no == "primario" ? _primario : no));
        await c.OpenAsync();
        var total = 0;
        foreach (var lote in ids.Chunk(5000))
            total += await c.ExecuteScalarAsync<int>("SELECT count(*) FROM ordens WHERE id = ANY(@lote)", new { lote });
        return total;
    }

    public async Task<int> OrdensDoDiaAsync(string no, DateTime? ate = null)
    {
        await using var c = Conexao(HostDe(no switch { "primario" => _primario, "standby" => Standby, _ => no }), 1);
        await c.OpenAsync();
        return ate is { } a
            ? await c.ExecuteScalarAsync<int>("SELECT count(*) FROM ordens WHERE dia = current_date AND criada_em <= @a", new { a = DateTime.SpecifyKind(a, DateTimeKind.Utc) })
            : await c.ExecuteScalarAsync<int>("SELECT count(*) FROM ordens WHERE dia = current_date");
    }

    /// <summary>O DELETE errado, no primário: a hora (no relógio do banco) logo antes, quantas apagou e o LSN do COMMIT.</summary>
    public async Task<Apagamento> ApagarOrdensDoDiaAsync()
    {
        await using var c = Conexao(HostDe(_primario));
        await c.OpenAsync();
        var (antes, lsnAntes) = await c.QueryFirstAsync<(DateTime, string)>("SELECT clock_timestamp(), pg_current_wal_lsn()::text");
        var n = await c.ExecuteAsync("DELETE FROM ordens WHERE dia = current_date");
        var comecou = Relogio.Agora();
        var (depois, lsn) = await c.QueryFirstAsync<(DateTime, string)>("SELECT clock_timestamp(), pg_current_wal_lsn()::text");
        return new Apagamento(n, antes.ToUniversalTime(), depois.ToUniversalTime(), lsn, comecou, lsnAntes);
    }

    /// <summary>Quanto tempo depois do COMMIT do DELETE o standby já tinha aplicado o apagamento (consulta a cada ~2 ms).</summary>
    public async Task<double?> StandbyRecebeuEmMsAsync(string lsn, double comecouEm)
    {
        await using var c = Conexao(HostDe(Standby), 1);
        await c.OpenAsync();
        var fim = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < fim)
        {
            if (await c.ExecuteScalarAsync<bool>("SELECT coalesce(pg_last_wal_replay_lsn() >= @lsn::pg_lsn, false)", new { lsn }))
                return Math.Round((Relogio.Agora() - comecouEm) * 1000, 1);
            await Task.Delay(2);
        }
        return null;
    }

    /// <summary>
    /// O PITR: força a troca do segmento de WAL no primário (o apagamento entra no arquivo), espera o arquivamento, e manda o
    /// cofre subir uma cópia a partir do backup base + o WAL arquivado até a hora escolhida. Volta quando a cópia responde.
    /// </summary>
    public Task RestaurarAsync(DateTime alvoUtc, Action<string> progresso) =>
        RestaurarComAsync(alvoUtc.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture), "até a hora escolhida", progresso);

    /// <summary>
    /// O PITR sem perda: o cofre procura o DELETE no WAL arquivado (pg_waldump, entre o LSN de logo antes e o do COMMIT; a
    /// tabela pelo arquivo dela no disco) e restaura até logo antes daquela transação (recovery_target_xid, inclusive = false).
    /// </summary>
    public async Task<string> RestaurarAntesDoApagamentoAsync(Apagamento a, Action<string> progresso)
    {
        if (a.LsnAntes is null) throw new InvalidOperationException("o apagamento não guardou o LSN de antes: apague de novo");
        string tabela; int linhaDoTempo;
        await using (var c = Conexao(HostDe(_primario)))
        {
            await c.OpenAsync();
            tabela = await c.ExecuteScalarAsync<string>(
                "SELECT (SELECT oid FROM pg_tablespace WHERE spcname = 'pg_default') || '/' || " +
                "(SELECT oid FROM pg_database WHERE datname = current_database()) || '/' || pg_relation_filenode('ordens')") ?? "";
            linhaDoTempo = await c.ExecuteScalarAsync<int>("SELECT timeline_id FROM pg_control_checkpoint()");
        }
        File.Delete("/controle/pitr.achado");
        await RestaurarComAsync($"delete {linhaDoTempo} {a.LsnAntes} {a.Lsn} {tabela}", "até logo antes do DELETE, achado no WAL", progresso);
        var achado = (Ler("pitr.achado") ?? "").Split(' ');
        return achado.Length == 2
            ? $"transação {achado[0]}, que apagou {int.Parse(achado[1]).ToString("N0", CultureInfo.InvariantCulture).Replace(',', '.')} linhas"
            : "transação do DELETE";
    }

    private async Task RestaurarComAsync(string alvo, string ate, Action<string> progresso)
    {
        progresso("pg_switch_wal(): o segmento com o apagamento vai para o arquivo");
        string segmento;
        await using (var c = Conexao(HostDe(_primario)))
        {
            await c.OpenAsync();
            segmento = await c.ExecuteScalarAsync<string>("SELECT pg_walfile_name(pg_switch_wal())") ?? "";
            var prazoDoArquivo = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < prazoDoArquivo && string.CompareOrdinal(await c.ExecuteScalarAsync<string>("SELECT coalesce(last_archived_wal, '') FROM pg_stat_archiver"), segmento) < 0)
                await Task.Delay(100);
        }
        progresso($"o cofre copia o backup base e lê o WAL arquivado {ate}");
        File.WriteAllText("/controle/pitr.alvo", alvo);
        await _docker.ReiniciarAsync("pg-pitr");
        var fim = DateTime.UtcNow.AddSeconds(300);
        while (true)
        {
            if (Ler("pitr.estado") is { } e) progresso(e);
            try { if (await NoEmRecuperacaoAsync("restaurado") == false) return; } catch { /* ainda não */ }
            if (!await _docker.NoArAsync("pg-pitr"))
                throw new InvalidOperationException("o cofre do PITR parou no meio da restauração (docker compose -p boleta logs pg-pitr)");
            if (DateTime.UtcNow > fim) throw new TimeoutException("a cópia restaurada não respondeu em 300 s");
            await Task.Delay(300);
        }
    }

    public async Task DescartarRestauradoAsync()
    {
        File.Delete("/controle/pitr.alvo");
        await _docker.ReiniciarAsync("pg-pitr");
    }

    /// <summary>
    /// A volta à produção: copia as ordens de hoje da cópia restaurada (COPY binário) para uma tabela temporária no primário e
    /// insere só as que faltam (ON CONFLICT DO NOTHING): as ordens novas, que chegaram depois do apagamento, ficam como estão.
    /// O INSERT é uma gravação comum no primário: vai para o WAL, e o standby a recebe pela replicação.
    /// </summary>
    public async Task<Devolucao> DevolverAsync()
    {
        await using var origem = Conexao(Pitr, 2);
        try
        {
            await origem.OpenAsync();
            if (await origem.ExecuteScalarAsync<bool>("SELECT pg_is_in_recovery()")) throw new InvalidOperationException();
        }
        catch { throw new InvalidOperationException("primeiro: Restaurar até antes do apagamento (não há cópia restaurada respondendo)"); }
        await using var destino = Conexao(HostDe(_primario), 2);
        await destino.OpenAsync();
        await destino.ExecuteAsync("CREATE TEMP TABLE volta (LIKE ordens)");
        await using (var sai = await origem.BeginRawBinaryCopyAsync("COPY (SELECT * FROM ordens WHERE dia = current_date) TO STDOUT (FORMAT binary)"))
        await using (var entra = await destino.BeginRawBinaryCopyAsync("COPY volta FROM STDIN (FORMAT binary)"))
            await sai.CopyToAsync(entra);
        var n = await destino.ExecuteAsync("INSERT INTO ordens SELECT * FROM volta ON CONFLICT (id) DO NOTHING");
        var comecou = Relogio.Agora();
        var lsn = await destino.ExecuteScalarAsync<string>("SELECT pg_current_wal_lsn()::text") ?? "0/0";
        return new Devolucao(n, lsn, comecou);
    }

    public async Task ZerarLimitesAsync()
    {
        await NoPrimarioAsync("UPDATE limite SET usado = 0 WHERE id = 1");
        await NoPrimarioAsync("UPDATE limite_cliente SET usado = 0 WHERE usado <> 0");
    }

    /// <summary>A zona inicial do DNS (home.boleta → o site A, TTL 30 s), antes de o CoreDNS subir: o contêiner dns-init.</summary>
    public static void EscreverZonaInicial(string caminho = "/dns/db.boleta")
    {
        new ZonaDoCoreDns(caminho).Escrever("10.85.1.10", 30);
        Console.WriteLine("zona inicial escrita");
    }
}
