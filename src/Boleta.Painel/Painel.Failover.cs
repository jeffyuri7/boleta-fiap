using System.Diagnostics;
using Boleta.Comum;

namespace Boleta.Painel;

/// <summary>Um servidor que saiu (ou voltou) da roda do load balancer, e quanto tempo depois do clique.</summary>
public sealed record SaidaDaRoda(string Servidor, string Check, bool Saiu, double S, string Clique, string Quando);

/// <summary>Um evento do relógio da troca (3.6): o que aconteceu e quantos segundos depois da queda do site A.</summary>
public sealed record EventoDaTroca(string O, double S);

/// <summary>Um cliente do relógio da troca, com o seu relógio.</summary>
public sealed class ClienteDaTroca
{
    public string Rotulo { get; set; } = "";
    public string? Onde { get; set; }          // o site que respondeu a última ordem
    public string Estado { get; set; } = "…";
    public string? Detalhe { get; set; }
    public int Ok { get; set; }
    public int Falhas { get; set; }
    public double? VoltouS { get; set; }       // a primeira ordem aceita no site B, depois da queda
}

/// <summary>O relógio da troca (3.6): o modo (DNS com TTL ou endereço fixo), a queda do site A e os clientes.</summary>
public sealed class Troca
{
    public string? Modo { get; set; }          // "dns" ou "fixo"
    public bool Caiu { get; set; }
    public double? CaiuEm { get; set; }
    public string DnsAponta { get; set; } = "A";
    public int Ttl { get; set; } = 30;
    public ListaSegura<EventoDaTroca> ListaDeEventos { get; } = new();
    public ClienteDaTroca[] ListaDeClientes { get; set; } = [];
    public EventoDaTroca[] Eventos => ListaDeEventos.Itens;
    public ClienteDaTroca[] Clientes => ListaDeClientes;
    public double? DecorridoS => CaiuEm is { } c ? Math.Round(Relogio.Agora() - c, 1) : null;
}

// 3.6 · o roteador travado (check raso × L7), o check profundo que tira todos, e a troca de site (DNS com TTL × endereço fixo)
public sealed partial class Painel
{
    public static readonly Dictionary<string, string> NomesDoCheck = new() { ["l4"] = "de porta (L4)", ["l7"] = "L7 (GET /health)", ["profundo"] = "profundo (a sessão com a bolsa)" };
    public const string InstanciaQueTrava = "api2";
    public const int TtlDoDns = 30, ClientesDoDns = 5;

    private volatile Tuple<double, string>? _marco;   // (instante, o que foi clicado): o relógio do "saiu da roda"
    private readonly ListaSegura<SaidaDaRoda> _roda = new(12);
    private Troca _troca = new();
    private int _geracao;

    /// <summary>Lê o load balancer 4 vezes por segundo e anota quando alguém sai ou volta da roda (e o endereço fixo, no 3.6).</summary>
    private async Task ObservarLbAsync()
    {
        var antes = new Dictionary<(string, string), string>();
        var antesFixo = new Dictionary<string, string>();
        while (true)
        {
            try
            {
                var lb = await _ctl.LbAsync();
                var be = _celulas ? null : $"be_{_check}";
                if (be is not null && lb.TryGetValue(be, out var servidores))
                    foreach (var (s, st) in servidores)
                    {
                        if (antes.TryGetValue((be, s), out var a) && a != st && _marco is { } marco && a != "MAINT" && st != "MAINT")
                        {
                            var dt = Math.Round(Relogio.Agora() - marco.Item1, 1);
                            var saiu = st.StartsWith("DOWN");
                            if (saiu || st.StartsWith("UP"))
                            {
                                _roda.NoInicio(new SaidaDaRoda(s, _check, saiu, dt, marco.Item2, Relogio.Hora()));
                                Registrar($"load balancer (check {NomesDoCheck[_check]}): {s} {(saiu ? "SAIU da roda" : "voltou à roda")}, {Relogio.Br(dt)} s depois de \"{marco.Item2}\"");
                            }
                        }
                        antes[(be, s)] = st;
                    }
                _lb = lb;
                var f = await _ctl.FixoAsync();
                foreach (var (s, st) in f)
                {
                    if (antesFixo.TryGetValue(s, out var a) && a != st && _troca.CaiuEm is { } caiu && _troca.Modo == "fixo")
                    {
                        var dt = Math.Round(Relogio.Agora() - caiu, 1);
                        if (s == "site_a" && st.StartsWith("DOWN"))
                        {
                            _troca.ListaDeEventos.NoFim(new EventoDaTroca("o endereço fixo detectou (2 checks falharam) e passou a mandar para o site B", dt));
                            Registrar($"endereço fixo: o site A ficou DOWN ({Relogio.Br(dt)} s depois da queda); tudo vai para o site B");
                        }
                    }
                    antesFixo[s] = st;
                }
                _fixo = f;
            }
            catch { /* tenta de novo em 0,25 s */ }
            await Task.Delay(250);
        }
    }

    private async Task TravarAsync(bool travar)
    {
        await _ctl.InstanciaAsync(InstanciaQueTrava, new ControleDaInstancia { Travar = travar });
        _travada = travar ? InstanciaQueTrava : null;
        if (travar) _marco = Tuple.Create(Relogio.Agora(), $"travar a {InstanciaQueTrava}");
        Registrar(travar ? $"{InstanciaQueTrava} TRAVADA: aceita a conexão e não responde (nem o /health)" : $"{InstanciaQueTrava} destravada");
    }

    private async Task BolsaOscilaAsync(bool oscila)
    {
        await _ctl.BolsaAsync(oscila);
        _bolsaOscila = oscila;
        if (oscila) _marco = Tuple.Create(Relogio.Agora(), "a bolsa oscila");
        Registrar(oscila ? "a bolsa OSCILA: cada resposta (a sessão e as ordens) leva de 1 a 2 s" : "a bolsa voltou ao normal");
    }

    // ───────────── o relógio da troca
    private async Task TrocarModoAsync(string? modo)
    {
        await SiteAVoltaAsync(silencioso: true);
        var g = Interlocked.Increment(ref _geracao);
        var troca = new Troca { Modo = modo, Ttl = TtlDoDns };
        _troca = troca;
        await _ctl.DnsApontarAsync("A", TtlDoDns);
        if (modo is null) { Registrar("relógio da troca: desligado"); return; }
        if (modo == "dns")
        {
            troca.ListaDeClientes = Enumerable.Range(1, ClientesDoDns).Select(i => new ClienteDaTroca { Rotulo = $"cliente {i}" }).ToArray();
            for (var i = 0; i < ClientesDoDns; i++)
            {
                var atraso = i * TtlDoDns / (double)ClientesDoDns;   // cada um pergunta ao DNS num momento: as respostas guardadas vencem em momentos diferentes
                var c = troca.ListaDeClientes[i];
                _ = Task.Run(() => ClienteDnsAsync(g, troca, c, atraso));
            }
            Registrar($"relógio da troca: {ClientesDoDns} clientes pelo DNS (home.boleta, TTL {TtlDoDns} s; cada um guarda a resposta pelo TTL)");
        }
        else
        {
            troca.ListaDeClientes = [new ClienteDaTroca { Rotulo = "pelo endereço fixo (a conexão aberta)" }];
            _ = Task.Run(() => ClienteFixoAsync(g, troca, troca.ListaDeClientes[0]));
            Registrar("relógio da troca: um cliente pelo endereço fixo (10.85.1.12, o mesmo endereço sempre)");
        }
    }

    private static HttpClient NovaConexao() => new(new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 1, ConnectTimeout = TimeSpan.FromSeconds(2), PooledConnectionIdleTimeout = TimeSpan.FromSeconds(50),
        PooledConnectionLifetime = Timeout.InfiniteTimeSpan, UseProxy = false,
    }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Um cliente que pergunta ao DNS e guarda a resposta pelo TTL; manda uma ordem a cada 0,5 s para o endereço guardado.</summary>
    private async Task ClienteDnsAsync(int g, Troca troca, ClienteDaTroca c, double atrasoS)
    {
        await Task.Delay(TimeSpan.FromSeconds(atrasoS));
        var guardada = new RespostaGuardada(_ctl.Dns);
        using var conexao = NovaConexao();
        while (Volatile.Read(ref _geracao) == g)
        {
            try
            {
                var end = (await guardada.ResolverAsync()).Endereco;
                var r = await _gerador.UmaOrdemAsync(Gerador.ClienteAleatorio("varejo"), end.Url(), conexao, serie: "troca");
                Anotar(troca, c, r);
                c.Detalhe = $"guarda {end.Host} por mais {guardada.VenceEmS:0} s";
            }
            catch (Exception e) { (c.Falhas, c.Estado) = (c.Falhas + 1, $"falhou: {Motivo.De(e)}"); }
            await Task.Delay(500);
        }
    }

    /// <summary>Um cliente que chama sempre o endereço fixo, pela mesma conexão; o caminho muda por baixo.</summary>
    private async Task ClienteFixoAsync(int g, Troca troca, ClienteDaTroca c)
    {
        using var conexao = NovaConexao();
        while (Volatile.Read(ref _geracao) == g)
        {
            var r = await _gerador.UmaOrdemAsync(Gerador.ClienteAleatorio("varejo"), _ctl.Entrada, conexao, serie: "troca");
            Anotar(troca, c, r);
            c.Detalhe = "o endereço nunca muda; o caminho muda por baixo";
            await Task.Delay(500);
        }
    }

    private void Anotar(Troca troca, ClienteDaTroca c, Gerador.Resultado r)
    {
        if (r.Ok)
        {
            (c.Ok, c.Onde, c.Estado) = (c.Ok + 1, r.Site, $"ordem aceita no site {r.Site} ({Relogio.Br(r.Ms, 0)} ms)");
            if (r.Site == "B" && troca.CaiuEm is { } caiu && c.VoltouS is null)
            {
                c.VoltouS = Math.Round(Relogio.Agora() - caiu, 1);
                Registrar($"relógio da troca: {c.Rotulo}: a primeira ordem aceita no site B, {Relogio.Br(c.VoltouS.Value)} s depois da queda");
            }
        }
        else (c.Falhas, c.Estado) = (c.Falhas + 1, $"falhou: {r.Motivo} em {Relogio.Br(r.Ms / 1000)} s");
    }

    /// <summary>
    /// O site A cai: a entrada dele vira um buraco negro. Pelo DNS, quem troca é o "GSLB por DNS" (o painel sonda o site A a cada
    /// 1 s; 2 falhas seguidas → home.boleta aponta para o site B); os clientes só veem quando a resposta guardada vence.
    /// </summary>
    private async Task CairSiteAAsync()
    {
        var troca = _troca;
        await _ctl.SiteACaiAsync(true);
        (troca.Caiu, troca.CaiuEm) = (true, Relogio.Agora());
        troca.ListaDeEventos.Limpar();
        foreach (var c in troca.ListaDeClientes) c.VoltouS = null;
        Registrar("o SITE A CAIU: a entrada dele virou um buraco negro (aceita a conexão e não responde)");
        if (troca.Modo == "dns") _ = Task.Run(() => DetectorDoDnsAsync(Volatile.Read(ref _geracao), troca));
    }

    private async Task DetectorDoDnsAsync(int g, Troca troca)
    {
        var falhas = 0;
        while (Volatile.Read(ref _geracao) == g && troca.Caiu)
        {
            try { falhas = (await Http.GetAsync(_ctl.SiteA.Url("/site"), 1)).Status == 200 ? 0 : falhas + 1; }
            catch { falhas++; }
            if (falhas >= 2)
            {
                await _ctl.DnsApontarAsync("B", TtlDoDns);
                troca.DnsAponta = "B";
                var dt = Math.Round(Relogio.Agora() - troca.CaiuEm!.Value, 1);
                troca.ListaDeEventos.NoFim(new EventoDaTroca($"o DNS detectou (2 sondas falharam) e passou a responder o site B (TTL {TtlDoDns} s)", dt));
                Registrar($"DNS: home.boleta → site B ({Relogio.Br(dt)} s depois da queda); quem guardou a resposta velha continua no A até o TTL vencer");
                return;
            }
            await Task.Delay(1000);
        }
    }

    /// <summary>O failback: o site A volta; o DNS volta a apontar para ele; o endereço fixo devolve o tráfego quando o check passa.</summary>
    private async Task SiteAVoltaAsync(bool silencioso = false)
    {
        var troca = _troca;
        await _ctl.SiteACaiAsync(false);
        await _ctl.DnsApontarAsync("A", TtlDoDns);
        (troca.Caiu, troca.CaiuEm, troca.DnsAponta) = (false, null, "A");
        if (!silencioso) Registrar("o site A voltou (failback): o DNS aponta para ele de novo; o endereço fixo volta a mandar para ele quando o check passar");
    }
}
