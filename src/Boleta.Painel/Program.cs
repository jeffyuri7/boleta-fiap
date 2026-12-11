using Boleta.Painel;

// No Docker: o painel em http://localhost:8085 (a única porta publicada).
// "zona-inicial": só escreve a zona inicial do DNS no volume (o contêiner dns-init) e sai.
if (args is ["zona-inicial", ..])
{
    ControleDocker.EscreverZonaInicial();
    return;
}
var painel = await Painel.CriarAsync(await ControleDocker.CriarAsync());
var app = PainelWeb.Criar(painel, "0.0.0.0", 8085);
Console.WriteLine("painel no ar: http://localhost:8085");
await app.RunAsync();
