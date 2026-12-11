using System.Collections.Concurrent;
using System.Text.Json;
using Boleta.Comum;

namespace Boleta.Painel;

/// <summary>Uma lista que muitos escrevem e o painel lê: cada escrita troca a cópia inteira.</summary>
public sealed class ListaSegura<T>(int maximo = int.MaxValue)
{
    private readonly object _trava = new();
    private T[] _itens = [];
    public void NoInicio(T item) { lock (_trava) _itens = [item, .. _itens.Take(maximo - 1)]; }
    public void NoFim(T item) { lock (_trava) _itens = [.. _itens, item]; }
    public void Limpar() { lock (_trava) _itens = []; }
    public T[] Itens => Volatile.Read(ref _itens);
}

/// <summary>
/// O painel da demonstração: o diagrama ao vivo, os botões de cada demonstração (1.6, 2.4, 3.6, 4.4, 5.7 e 6.4), o gerador de
/// ordens e as medições. Mede como um cliente mede: de fora, pela entrada da Boleta. As decisões são botões (como feature flags):
/// o painel liga a peça certa (o HAProxy, o Toxiproxy, o DNS, o PostgreSQL, a instância), sem mudar código ao vivo.
/// </summary>
public sealed partial class Painel
{
    public static readonly string[] Series = ["ordens", "varejo", "assessoria", "robo", "enxurrada", "carteira", "commit"];

    private readonly IControle _ctl;
    private readonly Metricas _m = new();
    private readonly Gerador _gerador;
    private readonly ListaSegura<string> _log = new(60);
    private readonly SemaphoreSlim _umaAcao = new(1, 1);

    // as decisões (a versão dos slides)
    private volatile int _naRoda = 3;
    private volatile bool _linhaUnica, _celulas, _sincrono;
    private volatile string _check = "l4";
    private volatile int _km = 400;

    // as falhas e o que está rodando
    private volatile string? _travada;
    private volatile bool _bolsaOscila;
    private volatile string? _experimento;
    private volatile string? _progresso;
    private ConcurrentDictionary<string, object?> _resultados = new();

    // o que as peças dizem, trocado inteiro a cada leitura
    private Dictionary<string, StatusDaInstancia> _inst = new();
    private Dictionary<string, Dictionary<string, string>> _lb = new();
    private Dictionary<string, string> _fixo = new();
    private EstadoDoBanco? _banco;
    private StatusDaBolsa? _bolsa;

    private Painel(IControle ctl)
    {
        _ctl = ctl;
        _gerador = new Gerador(_m, () => _ctl.Entrada);
    }

    /// <summary>Cria o painel, leva o ambiente ao v1 e começa a observar.</summary>
    public static async Task<Painel> CriarAsync(IControle ctl)
    {
        var p = new Painel(ctl);
        try { await p.AplicarVersaoAsync(1); }
        catch (Exception e) { p.Registrar($"o v1 não foi aplicado inteiro ({Motivo.De(e)}): clique em zerar tudo"); }
        _ = Task.Run(p.ObservarAsync);
        _ = Task.Run(p.ObservarLbAsync);
        _ = Task.Run(p.MedirReplicacaoAsync);
        return p;
    }

    private void Registrar(string texto) => _log.NoInicio($"{Relogio.Hora()}  {texto}");

    private IEnumerable<string> Todas => _ctl.InstanciasA.Concat(_ctl.InstanciasB);
    private IReadOnlyList<string> AtivasA(int n) => _ctl.InstanciasA.Take(n).ToList();

    // ───────────── o que as peças dizem
    private async Task ObservarAsync()
    {
        while (true)
        {
            try
            {
                var inst = await Task.WhenAll(Todas.Select(async n =>
                {
                    try { return await _ctl.InstanciaAsync(n); }
                    catch (Exception e) { return new StatusDaInstancia { Instancia = n, Erro = Motivo.De(e) }; }
                }));
                _inst = inst.ToDictionary(i => i.Instancia);
                try { _banco = await _ctl.BancoAsync(); } catch { /* tenta de novo */ }
                try { _bolsa = await _ctl.BolsaAsync(); } catch { _bolsa = null; }
            }
            catch { /* tenta no próximo segundo */ }
            await Task.Delay(1000);
        }
    }

    // ───────────── o estado para a página (GET /estado, a cada 0,7 s)
    public object Estado() => new
    {
        modo = _ctl.Modo, rotulo = _ctl.Rotulo,
        decisoes = new { na_roda = _naRoda, linha_unica = _linhaUnica, check = _check, celulas = _celulas, sincrono = _sincrono, km = _km },
        carga = new { ligada = _gerador.Ligada, taxa = _gerador.Taxa, robo_extra = _gerador.RoboExtra, carteira = _gerador.CarteiraTaxa, pendentes = _gerador.Pendentes },
        falhas = new { travada = _travada, bolsa_oscila = _bolsaOscila, site_a_caiu = _troca.Caiu, derrubada = _derrubada?.Instancia },
        inst = _inst, lb = _lb, fixo = _fixo, banco = _banco, bolsa = _bolsa,
        series = _m.Series(Series),
        janelas = Series.ToDictionary(s => s, s => _m.JanelaDe(s)),
        por_instancia = _m.PorInstancia(),
        troca = _troca, roda = _roda.Itens,
        resultados = _resultados, experimento = _experimento, progresso = _progresso, log = _log.Itens.Take(30),
    };

    // ───────────── os botões (POST /acao)
    public async Task<object> AcaoAsync(JsonElement a)
    {
        var tipo = a.GetProperty("acao").GetString() ?? "";
        a.TryGetProperty("valor", out var v);
        bool Ligar() => v.ValueKind == JsonValueKind.True;
        string? Texto() => v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int Numero(int padrao) => v.ValueKind == JsonValueKind.Number ? v.GetInt32() : int.TryParse(Texto(), out var n) ? n : padrao;

        if (_experimento is { } ex && tipo != "carga" && tipo != "taxa")
            throw new InvalidOperationException($"espere: \"{ex}\" ainda está rodando");
        await _umaAcao.WaitAsync();
        try
        {
            switch (tipo)
            {
                // a carga e as versões
                case "carga": _gerador.Ligada = Ligar(); Registrar(Ligar() ? $"carga contínua: {_gerador.Taxa:0} ordens/s" : "carga desligada"); break;
                case "taxa": _gerador.Taxa = Numero(120); Registrar($"carga contínua: {_gerador.Taxa:0} ordens/s"); break;
                case "versao": await AplicarVersaoAsync(Numero(1)); break;
                case "zerar": Experimento("zerar tudo", ZerarAsync); break;

                // 1.6 · a abertura do pregão
                case "linha": await AplicarLinhaAsync(Ligar()); break;
                case "curva": await AplicarLinhaAsync(Texto() == "linha"); Experimento($"1.6 · medindo 1, 2, 4, 8 instâncias ({(_linhaUnica ? "linha única" : "cotas")})", MedirCurvaAsync); break;
                case "medir_curva": Experimento($"1.6 · medindo 1, 2, 4, 8 instâncias ({(_linhaUnica ? "linha única" : "cotas")})", MedirCurvaAsync); break;
                case "medir_vertical": Experimento($"1.6 · a instância maior: 1, 2, 4, 8 vCPU ({(_linhaUnica ? "linha única" : "cotas")})", MedirVerticalAsync); break;

                // 2.4 · perder uma instância na abertura
                case "na_roda": await AplicarNaRodaAsync(Numero(3)); break;
                case "abertura": await AberturaAsync(); break;
                case "n_justas": await NJustasAsync(); break;
                case "n_mais_1": await NMais1Async(); break;
                case "derrubar": await DerrubarAsync(Ligar()); break;

                // 3.6 · o roteador travado e a troca de site
                case "check": await AplicarCheckAsync(Texto() ?? "l4"); break;
                case "travar": await TravarAsync(Ligar()); break;
                case "bolsa_oscila": await BolsaOscilaAsync(Ligar()); break;
                case "troca_modo": await TrocarModoAsync(Texto()); break;
                case "cair_site_a": if (Ligar()) await CairSiteAAsync(); else await SiteAVoltaAsync(); break;

                // 4.4 · derrubar o primário
                case "sincrono": await AplicarReplicacaoAsync(Ligar(), _km); break;
                case "km": await AplicarReplicacaoAsync(_sincrono, Numero(400)); break;
                case "replicacao":   // "assincrona-400", "sincrona-30", "sincrona-400"
                {
                    var partes = (Texto() ?? "assincrona-400").Split('-');
                    var (sinc, km) = (partes[0] == "sincrona", int.Parse(partes[1]));
                    if (!_gerador.Ligada) { _gerador.Ligada = true; Registrar($"carga contínua: {_gerador.Taxa:0} ordens/s"); }
                    var b = _banco;
                    if (_queda is not null || b is null || b.Primario != "pg-a" || b.B.Papel != "standby" || !b.Link)
                        // depois de derrubar e promover, não há standby: volta ao início antes (a síncrona sem standby pararia tudo)
                        Experimento("4.4 · voltando ao estado inicial (refazendo o standby)", async () => { await VoltarAoInicioAsync(); await AplicarReplicacaoAsync(sinc, km); });
                    else await AplicarReplicacaoAsync(sinc, km);
                    break;
                }
                case "derrubar_primario": await DerrubarPrimarioAsync(); break;
                case "promover": await PromoverAsync(); break;
                case "voltar_inicio": Experimento("4.4 · voltando ao estado inicial (refazendo o standby)", VoltarAoInicioAsync); break;

                // 5.7 · o apagamento
                case "apagar": await ApagarAsync(); break;
                case "restaurar": Experimento("5.7 · restaurando (PITR)", () => RestaurarAsync(Numero(1))); break;
                case "restaurar_wal": Experimento("5.7 · restaurando até o DELETE, achado no WAL (PITR)", () => RestaurarAsync(null)); break;
                case "devolver": Experimento("5.7 · devolvendo as ordens à produção", DevolverAsync); break;
                case "descartar": await _ctl.DescartarRestauradoAsync(); _resultados.TryRemove("pitr", out _); _resultados.TryRemove("devolucao", out _); Registrar("a cópia restaurada foi descartada"); break;

                // 6.4 · o robô que derruba todos
                case "celulas":
                    if (!Ligar() && _naRoda < 6) await AplicarNaRodaAsync(6);
                    await AplicarCelulasAsync(Ligar());
                    if (!_gerador.Ligada) { _gerador.Taxa = 120; _gerador.Ligada = true; Registrar("carga contínua: 120 ordens/s"); }
                    break;
                case "robo": Robo(Ligar()); break;

                default: throw new ArgumentException($"ação desconhecida: {tipo}");
            }
        }
        finally { _umaAcao.Release(); }
        return Estado();
    }

    /// <summary>As ações longas rodam por trás; a página mostra "rodando: …" e os botões esperam.</summary>
    private void Experimento(string nome, Func<Task> trabalho)
    {
        _experimento = nome;
        _progresso = null;
        _ = Task.Run(async () =>
        {
            try { await trabalho(); }
            catch (Exception e) { Registrar($"{nome}: falhou ({Motivo.De(e)})"); _progresso = $"falhou: {Motivo.De(e)}"; }
            finally { _experimento = null; }
        });
    }

    private void Progresso(string texto)
    {
        _progresso = texto;
        Registrar($"{_experimento}: {texto}");
    }

    // ───────────── as decisões
    private async Task AplicarNaRodaAsync(int n)
    {
        n = Math.Clamp(n, 1, _ctl.InstanciasA.Count);
        await _ctl.NaRodaAsync(AtivasA(n));
        _naRoda = n;
        Registrar($"site A: {n} instância(s) na roda ({string.Join(", ", AtivasA(n))})");
    }

    private async Task AplicarLinhaAsync(bool linha)
    {
        await Task.WhenAll(Todas.Select(async i =>
        {
            try { await _ctl.InstanciaAsync(i, new ControleDaInstancia { LinhaUnica = linha }); } catch { /* fora do ar: recebe no zerar */ }
        }));
        _linhaUnica = linha;
        Registrar(linha ? "limite da corretora: LINHA ÚNICA (cada ordem faz o UPDATE na mesma linha)" : "limite da corretora: COTAS por instância (um UPDATE por lote de 2%)");
    }

    private async Task AplicarCheckAsync(string modo)
    {
        await _ctl.CheckAsync(modo, _celulas);
        _check = modo;
        _marco = Tuple.Create(Relogio.Agora(), $"health check {NomesDoCheck[modo]}");
        Registrar($"load balancer do site A: health check {NomesDoCheck[modo]}");
    }

    private async Task AplicarReplicacaoAsync(bool sincrono, int km)
    {
        await _ctl.ReplicacaoAsync(sincrono, km);
        (_sincrono, _km) = (sincrono, km);
        Registrar($"replicação: {(sincrono ? "SÍNCRONA" : "assíncrona")}, o site B a {km} km (~{Relogio.Br(km / 100.0)} ms de ida e volta)");
    }

    private async Task AplicarCelulasAsync(bool celulas)
    {
        if (celulas && _naRoda < 6) await AplicarNaRodaAsync(6);
        await _ctl.CheckAsync(celulas ? "l7" : _check, celulas);
        if (celulas) _check = "l7";
        _celulas = celulas;
        Registrar(celulas ? "células: robôs → api1, api2 · varejo → api3, api4 · assessorias → api5, api6" : "sem células: todos os clientes dividem as mesmas instâncias");
    }

    /// <summary>As versões dos slides: cada uma liga as decisões até ela, sem mexer nas falhas.</summary>
    private async Task AplicarVersaoAsync(int n)
    {
        await AplicarNaRodaAsync(n >= 6 ? 6 : n >= 2 ? 4 : 3);
        await AplicarLinhaAsync(false);
        _celulas = n >= 6;
        await _ctl.CheckAsync(n >= 3 ? "l7" : "l4", _celulas);
        _check = n >= 3 ? "l7" : "l4";
        await AplicarReplicacaoAsync(n >= 4, n >= 4 ? 30 : 400);
        Registrar($"versão v{n}");
    }

    private async Task ZerarAsync()
    {
        _gerador.Ligada = false;
        _gerador.RoboExtra = 0;
        _gerador.Taxa = 120;
        Interlocked.Increment(ref _geracao);
        Progresso("as falhas: destravando, a bolsa normal, o site A de volta, as instâncias no ar com 1 vCPU");
        _travada = null;
        _bolsaOscila = false;
        _troca = new Troca();
        _derrubada = null;
        _marco = null;
        _roda.Limpar();
        await _ctl.SiteACaiAsync(false);
        await _ctl.DnsApontarAsync("A", 30);
        try { await _ctl.BolsaAsync(false); } catch { }
        foreach (var i in Todas)
        {
            try
            {
                var s = _inst.GetValueOrDefault(i);
                if (s is null || s.Erro is not null) await _ctl.SubirInstanciaAsync(i);
                else if (s.Cpus != 1) await _ctl.RedimensionarAsync(i, 1);
            }
            catch (Exception e) { Registrar($"{i}: {Motivo.De(e)}"); }
        }
        await EsperarInstanciasAsync(Todas, 30);
        foreach (var i in Todas)
            try { await _ctl.InstanciaAsync(i, new ControleDaInstancia { Travar = false, LotePct = 2 }); } catch { }
        var b = _banco;
        if (b is null || b.Primario != "pg-a" || b.B.Papel != "standby" || !b.Link)
        {
            Progresso("o banco não está no estado inicial: refazendo");
            await _ctl.VoltarAoInicioAsync(Progresso);
        }
        Progresso("o limite da corretora e dos clientes volta a zero; a versão v1");
        await _ctl.ZerarLimitesAsync();
        foreach (var i in Todas)
            try { await _ctl.InstanciaAsync(i, new ControleDaInstancia { ZerarCota = true }); } catch { }
        try { await _ctl.DescartarRestauradoAsync(); } catch { }
        await AplicarVersaoAsync(1);
        _resultados = new();
        _queda = null;
        _contarDesde = Relogio.Agora();
        _apagamento = null;
        _log.Limpar();
        Registrar("zerar tudo: v1 (3 instâncias, cotas, check L4, assíncrona a 400 km), sem falhas, sem carga");
        _progresso = null;
    }

    /// <summary>Espera as instâncias responderem na porta de gestão (depois de subir ou trocar o tamanho).</summary>
    private async Task EsperarInstanciasAsync(IEnumerable<string> nomes, double prazoS)
    {
        var fim = DateTime.UtcNow.AddSeconds(prazoS);
        foreach (var n in nomes)
            while (DateTime.UtcNow < fim)
            {
                try { if ((await _ctl.InstanciaAsync(n)).Erro is null) break; } catch { }
                await Task.Delay(200);
            }
    }
}
