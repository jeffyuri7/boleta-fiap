using System.Net;
using System.Text.Json;
using Boleta.Comum;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Boleta.Api;

/// <summary>
/// As duas portas de cada instância:
///   8000  a API, atrás do load balancer
///         POST /ordens                 a ordem (o cabeçalho X-Cliente diz quem é); 200 = confirmada (depois do COMMIT)
///         GET  /carteira?cliente=      o home broker: a carteira do cliente (usa o banco, NÃO usa a bolsa)
///         GET  /health                 o check L7 raso: o processo responde?
///         GET  /health/deep            o check profundo: a sessão com a bolsa responde em 0,5 s?
///   8009  a gestão (só o painel): GET /status, POST /controle
/// </summary>
public static class ApiWeb
{
    public static WebApplication[] Criar(Instancia inst, string host, int portaApi = 8000, int portaGestao = 8009) =>
        [CriarApi(inst, host, portaApi), CriarGestao(inst, host, portaGestao)];

    private static WebApplicationBuilder Construtor(string host, int porta)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1));
        b.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(120);
            k.Listen(IPAddress.Parse(host), porta);
        });
        return b;
    }

    public static WebApplication CriarApi(Instancia inst, string host, int porta)
    {
        var app = Construtor(host, porta).Build();
        app.Use(async (ctx, proximo) =>
        {
            if (inst.Travada) { await inst.PrenderAsync(ctx); return; }   // aceita e não responde
            ctx.Response.Headers["X-Instancia"] = inst.Nome;
            await proximo(ctx);
        });
        app.MapPost("/ordens", async (HttpRequest req) =>
        {
            PedidoDeOrdem? p;
            try { p = await JsonSerializer.DeserializeAsync<PedidoDeOrdem>(req.Body, Json.Opcoes); }
            catch (JsonException) { p = null; }
            if (p is null || p.Qtd <= 0 || p.Preco <= 0) return Results.Json(new { erro = "ordem inválida" }, Json.Opcoes, statusCode: 400);
            if (req.Headers["X-Cliente"].FirstOrDefault() is { Length: > 0 } c) p = p with { Cliente = c };
            return await inst.OrdemAsync(p);
        });
        app.MapGet("/carteira", (string? cliente, HttpRequest req) => inst.CarteiraAsync(cliente ?? req.Headers["X-Cliente"].FirstOrDefault() ?? "varejo-0001"));
        app.MapGet("/health", () => Results.Json(new { instancia = inst.Nome, ok = true }, Json.Opcoes));
        app.MapGet("/health/deep", () => inst.SaudeProfundaAsync());
        return app;
    }

    public static WebApplication CriarGestao(Instancia inst, string host, int porta)
    {
        var app = Construtor(host, porta).Build();
        app.MapGet("/status", () => Results.Json(inst.Status(), Json.Opcoes));
        app.MapPost("/controle", async (HttpRequest req) =>
        {
            var c = await JsonSerializer.DeserializeAsync<ControleDaInstancia>(req.Body, Json.Opcoes) ?? new();
            await inst.ControlarAsync(c);
            return Results.Json(inst.Status(), Json.Opcoes);
        });
        return app;
    }
}
