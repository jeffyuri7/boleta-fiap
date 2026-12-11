using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Boleta.Comum;

/// <summary>O relógio de parede, em segundos desde 1970. No Docker, todos os contêineres usam o relógio da mesma VM.</summary>
public static class Relogio
{
    public static double Agora() => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
    public static string Hora() => DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>Segundos com uma casa (como o painel mostra); null continua null.</summary>
    public static double? Seg(double? x) => x is null ? null : Math.Round(x.Value, 1);

    /// <summary>"3,2": o número com uma casa e vírgula, para o log.</summary>
    public static string Br(double x, int casas = 1) => x.ToString("F" + casas, CultureInfo.InvariantCulture).Replace('.', ',');
}

/// <summary>O mesmo JSON em toda a Boleta: nomes em snake_case (enviado_em, banco_ms...).</summary>
public static class Json
{
    public static readonly JsonSerializerOptions Opcoes = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public static string Texto(object? valor) => JsonSerializer.Serialize(valor, Opcoes);

    /// <summary>Com os nomes como estão no código (a API do Docker usa NanoCpus, não nano_cpus).</summary>
    public static string TextoPascal(object? valor) => JsonSerializer.Serialize(valor);
}

/// <summary>Uma frase curta para a falha de rede (vai para o painel).</summary>
public static class Motivo
{
    public static string De(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            switch (x)
            {
                case TimeoutException or OperationCanceledException:
                    return "tempo esgotado";
                case SocketException s when s.SocketErrorCode is SocketError.ConnectionRefused:
                    return "conexão recusada";
                case SocketException s when s.SocketErrorCode is SocketError.NetworkUnreachable or SocketError.HostUnreachable:
                    return "sem rota até lá (outra rede)";
                case SocketException s when s.SocketErrorCode is SocketError.TimedOut:
                    return "tempo esgotado";
                case SocketException s when s.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown:
                    return "conexão derrubada";
            }
        }
        var t = e.Message;
        if (t.Contains("refused", StringComparison.OrdinalIgnoreCase)) return "conexão recusada";
        if (t.Contains("unreachable", StringComparison.OrdinalIgnoreCase)) return "sem rota até lá (outra rede)";
        if (t.Contains("reset", StringComparison.OrdinalIgnoreCase) || t.Contains("closed", StringComparison.OrdinalIgnoreCase)
            || t.Contains("prematurely", StringComparison.OrdinalIgnoreCase))
            return "conexão derrubada";
        return t.Length > 60 ? t[..60] : t;
    }
}

/// <summary>A resposta de uma chamada HTTP: o código, o corpo (se for JSON) e os cabeçalhos em minúsculas.</summary>
public sealed record Resposta(int Status, JsonNode? Corpo, IReadOnlyDictionary<string, string> Cabecalhos)
{
    public string? Cabecalho(string nome) => Cabecalhos.TryGetValue(nome, out var v) ? v : null;
    public JsonObject Objeto => Corpo as JsonObject ?? new JsonObject();
}

/// <summary>
/// As chamadas HTTP de controle (o painel falando com as peças): conexões reaproveitadas (keep-alive), com um prazo para a
/// chamada inteira. Erros de rede sobem como exceção; 4xx e 5xx voltam como status. A carga de ordens usa outro cliente (o Gerador).
/// </summary>
public static class Http
{
    private static readonly HttpClient Cliente = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromSeconds(30),
        ConnectTimeout = TimeSpan.FromSeconds(5),
        AllowAutoRedirect = false,
        UseProxy = false,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public static Task<Resposta> GetAsync(string url, double prazoS) => ChamarAsync(HttpMethod.Get, url, prazoS);
    public static Task<Resposta> PostAsync(string url, double prazoS, object? corpo = null) => ChamarAsync(HttpMethod.Post, url, prazoS, corpo ?? new { });

    public static async Task<Resposta> ChamarAsync(HttpMethod metodo, string url, double prazoS, object? corpo = null, HttpClient? cliente = null,
        bool novaConexao = false)
    {
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(prazoS));
        using var req = new HttpRequestMessage(metodo, url);
        if (novaConexao) req.Headers.ConnectionClose = true;
        if (corpo is not null) req.Content = new StringContent(Json.Texto(corpo), Encoding.UTF8, "application/json");
        try
        {
            using var r = await (cliente ?? Cliente).SendAsync(req, HttpCompletionOption.ResponseContentRead, prazo.Token);
            var bruto = await r.Content.ReadAsStringAsync(prazo.Token);
            JsonNode? no = null;
            if (bruto.Length > 0 && (bruto[0] == '{' || bruto[0] == '['))
            {
                try { no = JsonNode.Parse(bruto); } catch (JsonException) { /* não era JSON (a página de erro do HAProxy, por exemplo) */ }
            }
            var cab = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in r.Headers.Concat(r.Content.Headers)) cab[h.Key.ToLowerInvariant()] = string.Join(",", h.Value);
            return new Resposta((int)r.StatusCode, no, cab);
        }
        catch (OperationCanceledException) when (prazo.IsCancellationRequested)
        {
            throw new TimeoutException($"sem resposta em {prazoS:0.#} s");
        }
    }
}

/// <summary>A tentativa de abrir uma conexão TCP (sem mandar nada): o check de porta (L4).</summary>
public static class Tcp
{
    public sealed record Tentativa(bool Alcancou, double Ms, string? Erro);

    public static async Task<Tentativa> TentarAsync(string host, int porta, double prazoS = 1.0)
    {
        var relogio = Stopwatch.StartNew();
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(prazoS));
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await s.ConnectAsync(host, porta, prazo.Token);
            return new Tentativa(true, Math.Round(relogio.Elapsed.TotalMilliseconds, 1), null);
        }
        catch (Exception e)
        {
            return new Tentativa(false, Math.Round(relogio.Elapsed.TotalMilliseconds, 1), Motivo.De(e));
        }
    }
}
