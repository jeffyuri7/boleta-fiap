using Boleta.Comum;

namespace Boleta.Tests;

/// <summary>As cotas por instância (1.6): o limite total da corretora nunca é ultrapassado, nem com várias instâncias em paralelo.</summary>
public class CotasTestes
{
    private static ClusterSimulado Cluster(long total) =>
        new(total, Enumerable.Range(1, 50).Select(i => ($"varejo-{i:0000}", long.MaxValue / 4)));

    private static OrdemGravada Ordem(string cliente, long valorCentavos) =>
        new(Guid.CreateVersion7(), cliente, "varejo", "PETR4", "C", 1, valorCentavos, "teste");

    [Fact]
    public async Task Varias_instancias_em_paralelo_nunca_passam_do_limite_total()
    {
        const long total = 1_000_000_00;   // R$ 1 milhão
        var c = Cluster(total);
        var banco = new BancoSimulado(c);
        var instancias = Enumerable.Range(1, 8).Select(_ => new Cotas(banco, total, lotePct: 2)).ToArray();
        long aceito = 0;
        var tarefas = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            for (var k = 0; k < 400; k++)
            {
                var valor = 1_000_00 + Random.Shared.Next(0, 2_000_00);    // R$ 1.000 a R$ 3.000
                if (await instancias[i].ReservarAsync(valor)) Interlocked.Add(ref aceito, valor);
            }
        }));
        await Task.WhenAll(tarefas);
        Assert.True(aceito <= total, $"aceitou {aceito}, o total é {total}");
        Assert.True(aceito > total * 0.9, $"sobrou demais: aceitou {aceito} de {total}");   // o limite foi usado quase todo
        lock (c.A.Trava) Assert.True(c.A.Dados.Usado <= total, "o banco entregou mais lote que o total");
        // o que as instâncias aceitaram + o que sobrou nos lotes = o que o banco entregou
        Assert.Equal(c.A.Dados.Usado, aceito + instancias.Sum(x => x.Restante));
    }

    [Fact]
    public async Task O_ultimo_lote_e_parcial_e_a_ordem_que_nao_cabe_e_recusada()
    {
        const long total = 10_000_00;
        var c = Cluster(total);
        var cotas = new Cotas(new BancoSimulado(c), total, lotePct: 30);   // lotes de R$ 3.000
        Assert.True(await cotas.ReservarAsync(9_000_00));                  // pede vários lotes até cobrir
        Assert.False(await cotas.ReservarAsync(2_000_00));                 // sobrou R$ 1.000: não cabe
        Assert.True(await cotas.ReservarAsync(1_000_00));
        Assert.False(await cotas.ReservarAsync(1));
        lock (c.A.Trava) Assert.Equal(total, c.A.Dados.Usado);
    }

    [Fact]
    public async Task A_linha_unica_tambem_respeita_o_total()
    {
        const long total = 50_000_00;
        var c = Cluster(total);
        var banco = new BancoSimulado(c);
        var res = await Task.WhenAll(Enumerable.Range(0, 80).Select(i => banco.GravarAsync(Ordem($"varejo-{i % 50 + 1:0000}", 1_000_00), linhaUnica: true)));
        Assert.Equal(50, res.Count(r => r.Resultado == ResultadoDaGravacao.Ok));
        Assert.Equal(30, res.Count(r => r.Resultado == ResultadoDaGravacao.SemLimiteDaCorretora));
        lock (c.A.Trava) Assert.Equal(total, c.A.Dados.Usado);
    }
}
