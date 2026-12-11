using System.Net;
using System.Reflection;
using System.Text.Json;
using Boleta.Comum;

namespace Boleta.Painel;

/// <summary>A página do painel e a API que ela usa: GET /estado (a cada 0,7 s) e POST /acao (cada botão).</summary>
public static class PainelWeb
{
    public static WebApplication Criar(Painel painel, string host, int porta)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1));
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Parse(host), porta));
        var app = builder.Build();
        string html;
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("painel.html")!)
        using (var leitor = new StreamReader(s)) html = leitor.ReadToEnd();

        app.MapGet("/", () => Results.Content(html, "text/html; charset=utf-8"));
        app.MapGet("/estado", () => Results.Json(painel.Estado(), Json.Opcoes));
        app.MapPost("/acao", async (HttpRequest req) =>
        {
            try
            {
                var acao = await JsonSerializer.DeserializeAsync<JsonElement>(req.Body);
                return Results.Json(await painel.AcaoAsync(acao), Json.Opcoes);
            }
            catch (Exception e) { return Results.Json(new { erro = e.Message }, Json.Opcoes, statusCode: 500); }
        });
        return app;
    }
}
