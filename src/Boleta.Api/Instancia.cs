using System.Diagnostics;
using Boleta.Comum;
using Microsoft.AspNetCore.Http;

namespace Boleta.Api;

/// <summary>
/// Uma instância da Boleta.Api: o home broker (a carteira) e o roteador de ordens. Cada ordem:
///   1. pega uma vaga (o limite explícito da instância: 4 por vCPU; fila curta; sem vaga em 1 s → 503);
///   2. reserva o limite da corretora: na linha única (o UPDATE dentro da transação) ou na cota desta instância;
///   3. grava (a transação do IBanco) e, depois do COMMIT, CONFIRMA ao cliente (200, com o id);
///   4. manda a ordem à bolsa e espera o aceite, ainda ocupando a vaga, e marca a ordem como executada.
/// A vaga vale do passo 1 ao 4: é o trabalho do roteador. O cliente recebe a confirmação no 3.
/// </summary>
public sealed class Instancia : IDisposable
{
    public const double EsperaDoCommitS = 3.0;     // a instância desiste de esperar o banco (não cancela no banco)
    public const double PrazoProfundoS = 0.5;      // o check profundo desiste da bolsa depois disso

    private readonly HttpClient _bolsa;
    private readonly string _urlBolsa;
    private CancellationTokenSource _destravar = new();
    private long _aceitas, _erros;
    private double? _bolsaMs;
    private volatile bool _travada, _linhaUnica;

    public string Nome { get; }
    public string Site { get; }
    public int Cpus { get; }
    public IBanco Banco { get; }
    public Vagas Vagas { get; }
    public Cotas Cotas { get; }
    public bool Travada => _travada;
    public bool LinhaUnica => _linhaUnica;
    public double NoArDesde { get; } = Relogio.Agora();

    public Instancia(string nome, string site, int cpus, IBanco banco, string urlBolsa, HttpMessageHandler? handler = null)
    {
        (Nome, Site, Cpus, Banco, _urlBolsa) = (nome, site, Math.Max(1, cpus), banco, urlBolsa.TrimEnd('/'));
        Vagas = new Vagas(Vagas.PorCpu * Cpus);
        Cotas = new Cotas(banco, Clientes.LimiteTotal);
        _bolsa = new HttpClient(handler ?? new SocketsHttpHandler { MaxConnectionsPerServer = 256, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2) })
        { Timeout = Timeout.InfiniteTimeSpan };
    }

    // ───────────── a ordem
    public async Task<IResult> OrdemAsync(PedidoDeOrdem p)
    {
        var inicio = Stopwatch.GetTimestamp();
        var vaga = await Vagas.PegarAsync();
        if (vaga is null) return Responder(503, new { erro = "sem vaga", instancia = Nome });
        var esperaMs = BancoNoPostgres.Ms(inicio);
        var o = new OrdemGravada(Guid.CreateVersion7(), p.Cliente, Celulas.TipoDoCliente(p.Cliente), p.Ativo, p.Lado, p.Qtd, p.Preco, Nome);
        var linha = _linhaUnica;
        var entregue = false;
        try
        {
            if (!linha && !await Cotas.ReservarAsync(o.Valor))
                return Responder(422, new { erro = "o limite de risco da corretora acabou", instancia = Nome });
            Gravacao g;
            var gravacao = Banco.GravarAsync(o, linha);
            try { g = await gravacao.WaitAsync(TimeSpan.FromSeconds(EsperaDoCommitS)); }
            catch (TimeoutException)
            {
                Interlocked.Increment(ref _erros);   // não sabe se gravou: a cota fica gasta (o lado seguro)
                return Responder(504, new { erro = $"o banco não confirmou em {EsperaDoCommitS:0} s (a ordem NÃO foi confirmada)", instancia = Nome });
            }
            catch (Exception e)
            {
                if (!linha) Cotas.Devolver(o.Valor);
                Interlocked.Increment(ref _erros);
                return Responder(503, new { erro = $"banco: {Curto(e)}", instancia = Nome });
            }
            if (g.Resultado != ResultadoDaGravacao.Ok)
            {
                if (!linha) Cotas.Devolver(o.Valor);
                return Responder(422, new { erro = g.Resultado == ResultadoDaGravacao.SemLimiteDaCorretora ? "o limite de risco da corretora acabou" : "o limite do cliente acabou", instancia = Nome });
            }
            Interlocked.Increment(ref _aceitas);
            entregue = true;
            _ = Task.Run(() => RotearAsync(o, vaga));   // a vaga segue com a ordem até a bolsa
            return Responder(200, new
            {
                id = o.Id, instancia = Nome, site = Site, status = "aceita", modo = linha ? "linha" : "cotas",
                espera_ms = esperaMs, banco_ms = g.BancoMs, commit_ms = g.CommitMs,
            });
        }
        finally { if (!entregue) vaga.Dispose(); }
    }

    /// <summary>O roteador: manda a ordem à bolsa, espera o aceite e marca a ordem. Só então a vaga é devolvida.</summary>
    private async Task RotearAsync(OrdemGravada o, Vagas.Vaga vaga)
    {
        try
        {
            var inicio = Stopwatch.GetTimestamp();
            var status = "executada";
            try
            {
                using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var r = await _bolsa.PostAsync($"{_urlBolsa}/ordens",
                    new StringContent(Json.Texto(new { o.Id, o.Ativo, o.Lado, o.Qtd, o.Preco }), System.Text.Encoding.UTF8, "application/json"), prazo.Token);
                if (!r.IsSuccessStatusCode) status = "rejeitada";
            }
            catch { status = "sem resposta da bolsa"; }
            _bolsaMs = BancoNoPostgres.Ms(inicio);
            try { await Banco.MarcarAsync(o.Id, status).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { /* a marcação é o melhor esforço: a ordem já estava confirmada */ }
        }
        finally { vaga.Dispose(); }
    }

    public async Task<IResult> CarteiraAsync(string cliente)
    {
        try { return Responder(200, new { instancia = Nome, carteira = await Banco.CarteiraAsync(cliente).WaitAsync(TimeSpan.FromSeconds(3)) }); }
        catch (Exception e) { return Responder(503, new { erro = $"banco: {Curto(e)}", instancia = Nome }); }
    }

    /// <summary>O check profundo: a sessão com a bolsa responde em até 0,5 s?</summary>
    public async Task<IResult> SaudeProfundaAsync()
    {
        try
        {
            using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(PrazoProfundoS));
            using var r = await _bolsa.GetAsync($"{_urlBolsa}/sessao", prazo.Token);
            return r.IsSuccessStatusCode ? Responder(200, new { instancia = Nome, bolsa = "sessão ativa" }) : Responder(503, new { instancia = Nome, bolsa = $"HTTP {(int)r.StatusCode}" });
        }
        catch (Exception e) { return Responder(503, new { instancia = Nome, bolsa = Motivo.De(e) }); }
    }

    // ───────────── travar: aceita a conexão e não responde (a porta continua aberta)
    public async Task PrenderAsync(HttpContext ctx)
    {
        CancellationToken destravar;
        lock (this) destravar = _destravar.Token;
        using var qualquer = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, destravar);
        try { await Task.Delay(Timeout.Infinite, qualquer.Token); } catch (OperationCanceledException) { }
        ctx.Abort();
    }

    public async Task ControlarAsync(ControleDaInstancia c)
    {
        if (c.Travar is { } travar)
        {
            _travada = travar;
            if (!travar)
                lock (this)
                {
                    _destravar.Cancel();
                    _destravar = new CancellationTokenSource();
                }
        }
        if (c.LotePct is { } pct) Cotas.LotePct = pct;
        if (c.ZerarCota == true) Cotas.Esquecer();
        if (c.LinhaUnica is { } linha && linha != _linhaUnica)
        {
            _linhaUnica = linha;
            if (linha) { try { await Cotas.DevolverTudoAsync(); } catch { /* o banco fora: a cota fica perdida até zerar */ } }
        }
        if (c.RefazerConexoes == true) Banco.RefazerConexoes(c.Primario);
    }

    public StatusDaInstancia Status() => new()
    {
        Instancia = Nome, Site = Site, Cpus = Cpus, Vagas = Vagas.Total, EmUso = Vagas.EmUso, NaFila = Vagas.NaFila,
        Utilizacao = Math.Round(Vagas.Utilizacao, 3), Aceitas = Interlocked.Read(ref _aceitas), SemVaga = Vagas.SemVaga,
        Erros = Interlocked.Read(ref _erros), Travada = _travada, LinhaUnica = _linhaUnica, LotePct = Cotas.LotePct,
        CotaRestante = Cotas.Restante, Lotes = Cotas.Lotes, BolsaMs = _bolsaMs, NoArDesde = NoArDesde,
    };

    private static IResult Responder(int status, object corpo) => Results.Json(corpo, Json.Opcoes, statusCode: status);

    private static string Curto(Exception e)
    {
        var m = (e.InnerException ?? e).Message;
        return m.Length > 80 ? m[..80] : m;
    }

    public void Dispose()
    {
        Vagas.Dispose();
        _bolsa.Dispose();
    }
}
