using System.Text.RegularExpressions;
using Boleta.Comum;

namespace Boleta.Tests;

/// <summary>O roteador de células (6.4): cada cliente vai para a célula do seu tipo; o HAProxy do Docker tem as mesmas células.</summary>
public class CelulasTestes
{
    [Theory]
    [InlineData("robo-07", "be_robos", new[] { "api1", "api2" })]
    [InlineData("robo-01", "be_robos", new[] { "api1", "api2" })]
    [InlineData("varejo-0042", "be_varejo", new[] { "api3", "api4" })]
    [InlineData("assessoria-007", "be_assessorias", new[] { "api5", "api6" })]
    [InlineData("desconhecido", "be_varejo", new[] { "api3", "api4" })]
    [InlineData(null, "be_varejo", new[] { "api3", "api4" })]
    public void Com_celulas_cada_cliente_vai_para_a_celula_do_seu_tipo(string? cliente, string backend, string[] instancias)
    {
        Assert.Equal(backend, Celulas.Backend(cliente, comCelulas: true, "be_l7"));
        Assert.Equal(instancias, Celulas.InstanciasPara(cliente, comCelulas: true, ["api1", "api2", "api3", "api4", "api5", "api6"]));
    }

    [Theory]
    [InlineData("robo-07")]
    [InlineData("varejo-0001")]
    [InlineData("assessoria-100")]
    public void Sem_celulas_todos_dividem_as_mesmas_instancias(string cliente)
    {
        string[] todas = ["api1", "api2", "api3", "api4", "api5", "api6"];
        Assert.Equal("be_l7", Celulas.Backend(cliente, comCelulas: false, "be_l7"));
        Assert.Equal(todas, Celulas.InstanciasPara(cliente, comCelulas: false, todas));
    }

    [Fact]
    public void As_celulas_nao_se_sobrepoem_e_cobrem_os_tres_tipos()
    {
        var todas = Celulas.InstanciasDaCelula.Values.SelectMany(x => x).ToList();
        Assert.Equal(todas.Count, todas.Distinct().Count());
        Assert.All(Celulas.Tipos, t => Assert.True(Celulas.InstanciasDaCelula.ContainsKey(Celulas.CelulaDoTipo[t])));
    }

    /// <summary>O config/haproxy-a.cfg (o roteador do Docker) tem os mesmos backends de células, com as mesmas instâncias.</summary>
    [Fact]
    public void O_haproxy_do_docker_tem_as_mesmas_celulas()
    {
        var cfg = File.ReadAllText(Path.Combine(Raiz(), "config", "haproxy-a.cfg"));
        foreach (var (celula, instancias) in Celulas.InstanciasDaCelula)
        {
            var bloco = Regex.Match(cfg, $@"backend be_{celula}\n(.*?)(\n\n|\z)", RegexOptions.Singleline);
            Assert.True(bloco.Success, $"falta o backend be_{celula}");
            var servidores = Regex.Matches(bloco.Groups[1].Value, @"server (\S+)").Select(m => m.Groups[1].Value).ToArray();
            Assert.Equal(instancias, servidores);
        }
        var mapa = File.ReadAllText(Path.Combine(Raiz(), "config", "rota.map"));
        Assert.All(Celulas.Tipos, t => Assert.Matches($@"(?m)^{t}\s+be_l4", mapa));   // sem células, o mapa começa no backend comum
    }

    private static string Raiz()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Boleta.slnx"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("Boleta.slnx");
    }
}
