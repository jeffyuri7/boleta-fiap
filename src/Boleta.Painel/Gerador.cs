using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Boleta.Comum;

namespace Boleta.Painel;

/// <summary>
/// O gerador de ordens do painel (os clientes da Boleta): o varejo, as assessorias e os robôs, cada um com a sua taxa.
/// Dois jeitos:
///   - a carga contínua (aberta): chegadas aleatórias (Poisson) a uma taxa fixa, como clientes que não esperam uns pelos outros;
///   - a abertura do pregão (fechada, 1.6): C clientes mandando ordens sem parar, uma depois da outra (mede a vazão máxima).
/// Cada ordem confirmada (200) tem o id guardado com a hora: o 4.4 confere depois quais existem no banco.
/// </summary>
public sealed class Gerador
{
    public const double TimeoutClienteS = 5;
    private static readonly string[] Ativos = ["PETR4", "VALE3", "ITUB4", "BBDC4", "ABEV3", "BBAS3", "WEGE3", "B3SA3", "RENT3", "SUZB3"];
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        MaxConnectionsPerServer = 2000, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30), PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Metricas _m;
    private readonly Func<string> _entrada;
    private readonly ConcurrentQueue<(Guid Id, double T)> _confirmadas = new();
    private int _pendentes;

    public Gerador(Metricas m, Func<string> entrada)
    {
        (_m, _entrada) = (m, entrada);
        foreach (var tipo in Celulas.Tipos) _ = Task.Run(() => AbertaAsync(tipo));
        _ = Task.Run(() => AbertaAsync("enxurrada"));
        _ = Task.Run(() => AbertaAsync("carteira"));
    }

    public volatile bool Ligada;
    public double Taxa { get; set; } = 120;                   // ordens por segundo, somando os três tipos
    public double RoboExtra { get; set; }                    // o robô que dispara (6.4): ordens por segundo a mais, de um robô só
    public double CarteiraTaxa { get; set; } = 10;           // consultas à carteira por segundo (o home broker; não usa a bolsa)
    public static readonly Dictionary<string, double> Mix = new() { ["varejo"] = 0.60, ["assessoria"] = 0.25, ["robo"] = 0.15 };
    public const string RoboQueDispara = "robo-07";
    public int Pendentes => Volatile.Read(ref _pendentes);

    private double TaxaDe(string tipo) => tipo switch
    {
        "enxurrada" => RoboExtra, "carteira" => CarteiraTaxa, _ => Taxa * Mix[tipo],
    };

    private async Task AbertaAsync(string tipo)
    {
        while (true)
        {
            if (!Ligada || TaxaDe(tipo) <= 0) { await Task.Delay(100); continue; }
            var relogio = Stopwatch.StartNew();
            var proxima = 0.0;
            while (Ligada && TaxaDe(tipo) > 0)
            {
                proxima += -Math.Log(1 - Random.Shared.NextDouble()) / TaxaDe(tipo);
                var espera = proxima - relogio.Elapsed.TotalSeconds;
                if (espera > 0.001) await Task.Delay(TimeSpan.FromSeconds(espera));
                if (espera < -1) proxima = relogio.Elapsed.TotalSeconds;   // atrasou demais (a máquina engasgou): não manda o atraso de uma vez
                if (Pendentes > 3000) continue;                            // não fica refém de uma entrada travada
                _ = Task.Run(() => tipo == "carteira" ? CarteiraAsync() : UmaOrdemAsync(tipo == "enxurrada" ? RoboQueDispara : ClienteAleatorio(tipo)));
            }
        }
    }

    public static string ClienteAleatorio(string tipo) => tipo switch
    {
        "varejo" => Clientes.Nome("varejo", Random.Shared.Next(1, Clientes.Varejo + 1)),
        "assessoria" => Clientes.Nome("assessoria", Random.Shared.Next(1, Clientes.Assessorias + 1)),
        _ => Clientes.Nome("robo", Random.Shared.Next(1, Clientes.Robos + 1)),
    };

    /// <summary>O resultado de uma ordem, como o cliente vê.</summary>
    public sealed record Resultado(bool Ok, int Status, double Ms, string? Motivo, Guid? Id, string? Instancia, string? Site, double? CommitMs);

    /// <summary>Manda uma ordem para a entrada da Boleta (ou para o endereço dado) e registra nas medidas.</summary>
    public async Task<Resultado> UmaOrdemAsync(string cliente, string? url = null, HttpClient? cliente2 = null, string? serie = null)
    {
        Interlocked.Increment(ref _pendentes);
        var inicio = Stopwatch.GetTimestamp();
        Resultado r;
        try { r = await EnviarAsync(cliente, url ?? _entrada(), cliente2 ?? _http); }
        finally { Interlocked.Decrement(ref _pendentes); }
        var tipo = Celulas.TipoDoCliente(cliente);
        if (serie is null)
        {
            _m.Registrar("ordens", r.Ok, r.Ms, r.Motivo);
            _m.Registrar(tipo, r.Ok, r.Ms, r.Motivo);
            if (cliente == RoboQueDispara && RoboExtra > 0) _m.Registrar("enxurrada", r.Ok, r.Ms, r.Motivo);
            if (r.Ok && r.Instancia is { } i) _m.Instancia(i);
            if (r.Ok && r.CommitMs is { } c) _m.Registrar("commit", true, c);
            if (r is { Ok: true, Id: { } id }) Guardar(id);
        }
        else _m.Registrar(serie, r.Ok, r.Ms, r.Motivo);
        _ = inicio;
        return r;
    }

    private static async Task<Resultado> EnviarAsync(string cliente, string url, HttpClient http)
    {
        var inicio = Stopwatch.GetTimestamp();
        var corpo = Json.Texto(new
        {
            cliente, ativo = Ativos[Random.Shared.Next(Ativos.Length)], lado = Random.Shared.Next(2) == 0 ? "C" : "V",
            qtd = 100 * Random.Shared.Next(1, 11), preco = 1000 + Random.Shared.Next(5000),
        });
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(TimeoutClienteS));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + "/ordens") { Content = new StringContent(corpo, Encoding.UTF8, "application/json") };
            req.Headers.Add("X-Cliente", cliente);
            using var resp = await http.SendAsync(req, prazo.Token);
            var texto = await resp.Content.ReadAsStringAsync(prazo.Token);
            var ms = BancoNoPostgres.Ms(inicio);
            var status = (int)resp.StatusCode;
            JsonElement? j = null;
            if (texto.StartsWith('{')) { try { j = JsonDocument.Parse(texto).RootElement; } catch (JsonException) { } }
            string? S(string k) => j is { } x && x.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (status == 200 && j is { } ok)
                return new Resultado(true, 200, ms, null, ok.GetProperty("id").GetGuid(), S("instancia"), S("site"),
                    ok.TryGetProperty("commit_ms", out var c) ? c.GetDouble() : null);
            var motivo = status switch
            {
                503 when S("erro") == "sem vaga" => "sem vaga",
                503 when j is null => "sem servidor",
                504 => "timeout",
                _ => S("erro") ?? $"HTTP {status}",
            };
            return new Resultado(false, status, ms, motivo, null, S("instancia"), S("site"), null);
        }
        catch (Exception e)
        {
            var ms = BancoNoPostgres.Ms(inicio);
            return new Resultado(false, 0, ms, prazo.IsCancellationRequested ? "timeout" : Motivo.De(e), null, null, null, null);
        }
    }

    private async Task CarteiraAsync()
    {
        var inicio = Stopwatch.GetTimestamp();
        var cliente = ClienteAleatorio("varejo");
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(TimeoutClienteS));
        bool ok;
        string? motivo = null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, _entrada().TrimEnd('/') + "/carteira?cliente=" + cliente);
            req.Headers.Add("X-Cliente", cliente);
            using var resp = await _http.SendAsync(req, prazo.Token);
            var texto = await resp.Content.ReadAsStringAsync(prazo.Token);
            ok = resp.IsSuccessStatusCode;
            if (!ok) motivo = (int)resp.StatusCode switch { 503 when !texto.StartsWith('{') => "sem servidor", 504 => "timeout", var s => $"HTTP {s}" };
        }
        catch (Exception e) { ok = false; motivo = prazo.IsCancellationRequested ? "timeout" : Motivo.De(e); }
        _m.Registrar("carteira", ok, BancoNoPostgres.Ms(inicio), motivo);
    }

    // ───────────── os ids confirmados (4.4)
    private void Guardar(Guid id)
    {
        var agora = Relogio.Agora();
        _confirmadas.Enqueue((id, agora));
        while (_confirmadas.TryPeek(out var velho) && velho.T < agora - 180) _confirmadas.TryDequeue(out _);
    }

    /// <summary>Os ids confirmados entre dois instantes (segundos desde 1970).</summary>
    public List<Guid> ConfirmadasEntre(double de, double ate) => _confirmadas.Where(x => x.T >= de && x.T <= ate).Select(x => x.Id).ToList();

    // ───────────── a abertura do pregão (1.6): a carga fechada
    /// <summary>
    /// C clientes mandando ordens sem parar (cada um manda a próxima quando a anterior responde), por "duracao" segundos.
    /// A vazão é medida depois do aquecimento: ordens confirmadas por segundo.
    /// </summary>
    public async Task<(double Vazao, double? P95, double ErrosS)> FechadaAsync(int clientes, double aquecimentoS, double medidaS, CancellationToken ct = default)
    {
        var fim = Stopwatch.StartNew();
        var total = aquecimentoS + medidaS;
        int ok = 0, erros = 0;
        var ms = new ConcurrentBag<double>();
        async Task Um()
        {
            while (fim.Elapsed.TotalSeconds < total && !ct.IsCancellationRequested)
            {
                var tipo = Random.Shared.NextDouble() switch { < 0.60 => "varejo", < 0.85 => "assessoria", _ => "robo" };
                var r = await UmaOrdemAsync(ClienteAleatorio(tipo));
                var t = fim.Elapsed.TotalSeconds;
                if (t < aquecimentoS || t > total) continue;
                if (r.Ok) { Interlocked.Increment(ref ok); ms.Add(r.Ms); } else { Interlocked.Increment(ref erros); await Task.Delay(20); }
            }
        }
        await Task.WhenAll(Enumerable.Range(0, clientes).Select(_ => Task.Run(Um)));
        var lista = ms.Order().ToList();
        return (Math.Round(ok / medidaS, 1), Metricas.Pct(lista, 0.95), Math.Round(erros / medidaS, 1));
    }
}
