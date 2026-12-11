using Boleta.Bolsa;

// No Docker: a bolsa simulada, na porta 9000 (as instâncias dos dois sites chegam pela rede "bolsa"; o painel, pela gestão).
var app = new Bolsa().Criar("0.0.0.0", 9000);
Console.WriteLine("bolsa simulada no ar: 9000");
await app.RunAsync();
