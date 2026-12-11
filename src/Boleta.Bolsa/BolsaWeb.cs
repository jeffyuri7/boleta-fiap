using System.Net;
using System.Text.Json;
using Boleta.Comum;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Boleta.Bolsa;

/// <summary>
/// A bolsa SIMULADA (não é a B3, nem um protocolo de verdade): recebe a ordem do roteador e devolve a execução depois de
/// TempoMs (± 10%), como a ida à bolsa e o aceite. GET /sessao é a "sessão" que o check profundo testa.
/// "A bolsa oscila" (POST /controle {"oscila": true}): cada resposta passa a levar de 1 a 2 s (a sessão e as ordens).
/// </summary>
public sealed class Bolsa
{
    public const double TempoPadraoMs = 50;
    private long _recebidas;
    public volatile bool Oscila;
    public double TempoMs { get; set; } = TempoPadraoMs;

    public StatusDaBolsa Status() => new(Oscila, Interlocked.Read(ref _recebidas), TempoMs);

    private Task EsperarAsync(double ms, CancellationToken ct) =>
        Task.Delay(TimeSpan.FromMilliseconds((Oscila ? 1000 + Random.Shared.NextDouble() * 1000 : 0) + ms), ct);

    public WebApplication Criar(string host, int porta)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1));
        b.WebHost.ConfigureKestrel(k => { k.AddServerHeader = false; k.Listen(IPAddress.Parse(host), porta); });
        var app = b.Build();
        app.MapPost("/ordens", async (HttpRequest req, CancellationToken ct) =>
        {
            var o = await JsonSerializer.DeserializeAsync<JsonElement>(req.Body, Json.Opcoes, ct);
            Interlocked.Increment(ref _recebidas);
            await EsperarAsync(TempoMs * (0.9 + Random.Shared.NextDouble() * 0.2), ct);
            return Results.Json(new { execucao = Guid.NewGuid(), ordem = o.GetProperty("id").GetGuid(), status = "executada", hora = DateTime.UtcNow }, Json.Opcoes);
        });
        app.MapGet("/sessao", async (CancellationToken ct) =>
        {
            await EsperarAsync(1, ct);
            return Results.Json(new { sessao = "ativa" }, Json.Opcoes);
        });
        app.MapGet("/status", () => Results.Json(Status(), Json.Opcoes));
        app.MapPost("/controle", async (HttpRequest req) =>
        {
            var c = await JsonSerializer.DeserializeAsync<JsonElement>(req.Body, Json.Opcoes);
            if (c.TryGetProperty("oscila", out var os)) Oscila = os.GetBoolean();
            if (c.TryGetProperty("tempo_ms", out var t)) TempoMs = t.GetDouble();
            return Results.Json(Status(), Json.Opcoes);
        });
        return app;
    }
}
