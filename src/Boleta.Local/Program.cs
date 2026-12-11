// Plano B: a Boleta inteira num processo só, sem Docker.
//
//   ./local.sh    (ou: dotnet run --project src/Boleta.Local -c Release)   → painel em http://localhost:8085
//
// O que muda em relação ao Docker (diga isso se perguntarem):
// - tudo roda em 127.0.0.1, em portas da faixa 185xx; as instâncias, a bolsa e o painel são o mesmo código do Docker;
// - o PostgreSQL é o ClusterSimulado (em memória): as mesmas idas e voltas da transação (1 ms em cada sentido), a linha do
//   limite como uma trava do UPDATE ao fim do COMMIT, a replicação com a latência da distância, o arquivo de WAL e o PITR;
// - o HAProxy (o do site A, o do site B e o endereço fixo) é o BalanceadorLocal, com os mesmos checks (1 s, 2 falhas) e
//   prazos (504 em 4 s; 503 sem servidor); o Toxiproxy do site A é o "buraco negro" do mesmo balanceador;
// - o CoreDNS é uma tabela em memória com TTL;
// - a CPU não é limitada por instância (o processo usa o Mac inteiro): o que limita cada instância são as vagas (4 por vCPU).
using System.Net.Sockets;
using Boleta.Comum;
using Boleta.Local;
using Boleta.Painel;
using Microsoft.AspNetCore.Builder;

// Ctrl+C (ou kill): sai na hora. São vários servidores web no mesmo processo, e cada um tentaria parar com calma o seu.
using var sigint = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, _ => Environment.Exit(0));
using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, _ => Environment.Exit(0));
const string h = Portas.Host;
var apps = new List<WebApplication>();
try
{
    var cluster = new ClusterSimulado(Clientes.LimiteTotal, Clientes.Todos());
    var bolsa = new Boleta.Bolsa.Bolsa();
    var appBolsa = bolsa.Criar(h, Portas.Bolsa);
    await appBolsa.StartAsync();
    apps.Add(appBolsa);

    var instancias = new Dictionary<string, InstanciaLocal>();
    foreach (var n in new[] { "api1", "api2", "api3", "api4", "api5", "api6", "api7", "api8" }) instancias[n] = new InstanciaLocal(n, "A", cluster);
    foreach (var n in new[] { "apib1", "apib2" }) instancias[n] = new InstanciaLocal(n, "B", cluster);
    foreach (var i in instancias.Values) await i.SubirAsync();

    var lbA = new BalanceadorLocal(Portas.SiteA, instancias.Values.Where(i => !i.Nome.StartsWith("apib")).ToDictionary(i => i.Nome, i => new Endereco(h, Portas.Api(i.Nome))), "l4");
    var lbB = new BalanceadorLocal(Portas.SiteB, instancias.Values.Where(i => i.Nome.StartsWith("apib")).ToDictionary(i => i.Nome, i => new Endereco(h, Portas.Api(i.Nome))), "l7");
    var fixo = new BalanceadorLocal(Portas.Fixo, new Dictionary<string, Endereco> { ["site_a"] = new(h, Portas.SiteA), ["site_b"] = new(h, Portas.SiteB) },
        "site", backup: "site_b");

    var painel = await Painel.CriarAsync(new ControleLocal(instancias, lbA, lbB, fixo, bolsa, cluster));
    var web = PainelWeb.Criar(painel, h, Portas.Painel);
    await web.StartAsync();
    apps.Add(web);
}
catch (Exception e) when (e is IOException or SocketException || e.InnerException is SocketException)
{
    Console.WriteLine($"Uma porta está ocupada ({e.Message}). A Boleta no Docker está no ar? Rode ./parar.sh, ou confira: lsof -i :{Portas.Painel}");
    return 1;
}
Console.WriteLine($"Boleta (sem Docker) no ar. Painel: http://localhost:{Portas.Painel}  ·  Ctrl+C para parar.");
await Task.WhenAll(apps.Select(a => a.WaitForShutdownAsync()));
return 0;
