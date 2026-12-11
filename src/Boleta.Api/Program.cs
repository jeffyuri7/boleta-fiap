using Boleta.Api;
using Boleta.Comum;

// No Docker: uma instância da Boleta.Api (NOME=api1 … api8 no site A, apib1 e apib2 no site B).
// BANCO = a conexão do PostgreSQL (pelo Toxiproxy: "o endereço do banco"); BOLSA = a URL da bolsa simulada.
// As vagas acompanham a CPU do contêiner (Environment.ProcessorCount, que respeita o limite de CPU do Docker): 4 por vCPU.
var nome = Environment.GetEnvironmentVariable("NOME") ?? "api1";
var site = Environment.GetEnvironmentVariable("SITE") ?? "A";
var banco = new BancoNoPostgres(Environment.GetEnvironmentVariable("BANCO")
    ?? "Host=10.85.2.10;Port=5432;Username=boleta;Password=boleta;Database=boleta");
var inst = new Instancia(nome, site, Environment.ProcessorCount, banco, Environment.GetEnvironmentVariable("BOLSA") ?? "http://10.85.5.50:9000");
var apps = ApiWeb.Criar(inst, "0.0.0.0");
foreach (var app in apps) await app.StartAsync();
// abre algumas conexões do pool já na subida (a primeira ordem não paga a conexão nova)
_ = Task.Run(async () => { for (var i = 0; i < 20; i++) { try { await banco.PingAsync(); break; } catch { await Task.Delay(500); } } });
Console.WriteLine($"{nome} (site {site}) no ar: API 8000 · gestão 8009 · {inst.Cpus} vCPU = {inst.Vagas.Total} vagas");
await Task.WhenAll(apps.Select(a => a.WaitForShutdownAsync()));
