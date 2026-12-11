using Boleta.Comum;

namespace Boleta.Tests;

/// <summary>
/// 4.4 e 5.7, no banco simulado (o do plano B): a contagem das ordens confirmadas que sumiram depois de derrubar o primário
/// e promover o standby; a assíncrona perde o que não chegou; a síncrona não perde nenhuma; o PITR traz de volta o apagado.
/// </summary>
public class ReplicacaoTestes
{
    private static OrdemGravada Ordem(int i) =>
        new(Guid.CreateVersion7(), $"varejo-{i % 20 + 1:0000}", "varejo", "PETR4", "C", 1, 100_00, "teste");

    private static (ClusterSimulado C, BancoSimulado B) Novo(bool sincrono, int km)
    {
        var c = new ClusterSimulado(long.MaxValue / 4, Enumerable.Range(1, 20).Select(i => ($"varejo-{i:0000}", long.MaxValue / 64)))
        { Sincrono = sincrono, DistanciaKm = km };
        return (c, new BancoSimulado(c));
    }

    /// <summary>Grava, guarda os ids confirmados (como o painel), corta o link, segue gravando, derruba e promove.</summary>
    private static async Task<(int Confirmadas, int Perdidas)> DerrubarEPromoverAsync(bool sincrono)
    {
        var (c, banco) = Novo(sincrono, 400);
        var confirmadas = new List<Guid>();
        async Task GravarAsync(int n)
        {
            var tarefas = Enumerable.Range(0, n).Select(async i =>
            {
                var o = Ordem(i);
                var t = banco.GravarAsync(o, linhaUnica: false);
                try
                {
                    var g = await t.WaitAsync(TimeSpan.FromMilliseconds(300));   // a instância desiste (no Docker, 3 s)
                    if (g.Resultado == ResultadoDaGravacao.Ok) lock (confirmadas) confirmadas.Add(o.Id);
                }
                catch (TimeoutException) { /* não confirmada */ }
            });
            await Task.WhenAll(tarefas);
        }
        await GravarAsync(100);
        await Task.Delay(50);                         // o standby recebe o que estava a caminho
        c.Link(false);                                // o link entre os sites cai antes do primário
        await GravarAsync(50);
        c.Derrubar(c.Primario!);
        c.Endereco = c.Promover();
        var presentes = ClusterSimulado.Contar(c.Endereco, confirmadas);
        return (confirmadas.Count, confirmadas.Count - presentes);
    }

    [Fact]
    public async Task A_assincrona_perde_as_confirmadas_que_nao_chegaram_ao_standby()
    {
        var (confirmadas, perdidas) = await DerrubarEPromoverAsync(sincrono: false);
        Assert.Equal(150, confirmadas);   // com o link caído, a assíncrona segue confirmando
        Assert.Equal(50, perdidas);       // as 50 do link caído sumiram com o primário
    }

    [Fact]
    public async Task A_sincrona_nao_perde_nenhuma_confirmada()
    {
        var (confirmadas, perdidas) = await DerrubarEPromoverAsync(sincrono: true);
        Assert.Equal(100, confirmadas);   // com o link caído, as 50 esperaram o standby e NÃO foram confirmadas
        Assert.Equal(0, perdidas);
    }

    [Fact]
    public async Task A_sincrona_paga_a_distancia_em_cada_commit()
    {
        async Task<double> CommitMsAsync(bool sincrono, int km)
        {
            var (_, banco) = Novo(sincrono, km);
            var ms = new List<double>();
            for (var i = 0; i < 30; i++) ms.Add((await banco.GravarAsync(Ordem(i), false)).CommitMs);
            return ms.Order().ElementAt(15);
        }
        var assincrona = await CommitMsAsync(false, 400);
        var perto = await CommitMsAsync(true, 30);
        var longe = await CommitMsAsync(true, 400);
        Assert.True(assincrona < 1.5, $"assíncrona: {assincrona} ms");
        Assert.True(longe >= 3, $"síncrona a 400 km deveria pagar ~4 ms de ida e volta: {longe} ms");   // 1 ms a cada 100 km
        Assert.True(perto < longe - 2, $"30 km ({perto} ms) deveria custar bem menos que 400 km ({longe} ms)");
    }

    [Fact]
    public async Task O_pitr_traz_de_volta_o_que_o_delete_apagou_e_o_standby_copiou()
    {
        var (c, banco) = Novo(false, 400);
        for (var i = 0; i < 40; i++) await banco.GravarAsync(Ordem(i), false);
        await Task.Delay(20);
        var antes = DateTime.UtcNow;
        await Task.Delay(5);
        var hoje = DateOnly.FromDateTime(DateTime.Now);
        await c.CommitAsync<int>(c.Primario!, d => (0, x => { foreach (var k in x.Ordens.Keys.ToList()) x.Ordens.Remove(k); }));
        await Task.Delay(50);
        Assert.Equal(0, ClusterSimulado.OrdensDoDia(c.Standby!));            // a réplica copiou o erro
        var restaurado = c.Restaurar(antes);
        Assert.Equal(40, ClusterSimulado.OrdensDoDia(restaurado));            // o PITR, até antes do apagamento
        Assert.Equal(0, ClusterSimulado.OrdensDoDia(c.Restaurar(DateTime.UtcNow)));   // até depois: o apagamento também volta
    }

    [Fact]
    public async Task Sem_vaga_em_1_s_a_ordem_e_recusada()
    {
        using var vagas = new Vagas(2, fila: 1, esperaMaxS: 0.2);
        var a = await vagas.PegarAsync();
        var b = await vagas.PegarAsync();
        Assert.NotNull(a); Assert.NotNull(b);
        Assert.Null(await vagas.PegarAsync());   // nenhuma vaga voltou no prazo
        a!.Dispose();
        Assert.NotNull(await vagas.PegarAsync());
    }
}
