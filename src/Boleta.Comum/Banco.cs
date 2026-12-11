using System.Diagnostics;
using Dapper;
using Npgsql;

namespace Boleta.Comum;

/// <summary>
/// O banco, como a instância o usa. A transação da ordem é uma só, nesta ordem:
///   BEGIN;
///   [linha única] UPDATE limite SET usado = usado + v WHERE id = 1 AND usado + v &lt;= total;   ← a linha que toda ordem disputa
///   UPDATE limite_cliente SET usado = usado + v WHERE cliente = c AND usado + v &lt;= total;   ← uma linha por cliente, sem disputa
///   INSERT INTO ordens (...);
///   COMMIT;
/// A trava da linha do limite total vale do UPDATE até o fim do COMMIT: cada ida e volta até o banco dentro da transação é tempo
/// em que as outras ordens esperam na fila dessa linha. Com as cotas, a ordem não toca a linha do limite total (a instância
/// reserva um lote de vez em quando, ReservarLoteAsync).
/// </summary>
public interface IBanco
{
    Task<Gravacao> GravarAsync(OrdemGravada o, bool linhaUnica);
    /// <summary>Reserva até "valor" do limite total, num UPDATE só. Devolve quanto veio (0: o limite total acabou).</summary>
    Task<long> ReservarLoteAsync(long valor);
    Task DevolverAsync(long valor);
    /// <summary>A bolsa respondeu: marca a ordem (executada, rejeitada). Fora da transação da ordem.</summary>
    Task MarcarAsync(Guid id, string status);
    Task<object?> CarteiraAsync(string cliente);
    Task<double> PingAsync();
    /// <summary>Joga fora as conexões; primario ("a" ou "b"): o nó a tentar primeiro daqui em diante.</summary>
    void RefazerConexoes(string? primario = null);
}

/// <summary>
/// O PostgreSQL de verdade (Docker), pelo Npgsql com Dapper. A instância chega aos dois nós pelo Toxiproxy (banco_a e banco_b:
/// 1 ms em cada sentido, como de um andar a outro do datacenter) e escreve no que aceita escrita (o primário).
/// Sem Command Timeout: quem desiste é a instância (3 s, sem cancelar no banco), para não transformar "não sei se gravou" em erro.
/// </summary>
public sealed class BancoNoPostgres(string conexao) : IBanco
{
    private NpgsqlDataSource _fonte = NpgsqlDataSource.Create(conexao);

    public async Task<Gravacao> GravarAsync(OrdemGravada o, bool linhaUnica)
    {
        var inicio = Stopwatch.GetTimestamp();
        await using var c = await _fonte.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        var v = new { v = o.Valor, o.Cliente };
        if (linhaUnica && await c.ExecuteAsync("UPDATE limite SET usado = usado + @v WHERE id = 1 AND usado + @v <= total", v, tx) == 0)
        {
            await tx.RollbackAsync();
            return new Gravacao(ResultadoDaGravacao.SemLimiteDaCorretora, 0, Ms(inicio));
        }
        if (await c.ExecuteAsync("UPDATE limite_cliente SET usado = usado + @v WHERE cliente = @Cliente AND usado + @v <= total", v, tx) == 0)
        {
            await tx.RollbackAsync();
            return new Gravacao(ResultadoDaGravacao.SemLimiteDoCliente, 0, Ms(inicio));
        }
        await c.ExecuteAsync("INSERT INTO ordens (id, cliente, tipo, ativo, lado, qtd, preco, valor, instancia) " +
                             "VALUES (@Id, @Cliente, @Tipo, @Ativo, @Lado, @Qtd, @Preco, @Valor, @Instancia)", o, tx);
        var antes = Stopwatch.GetTimestamp();
        await tx.CommitAsync();
        return new Gravacao(ResultadoDaGravacao.Ok, Ms(antes), Ms(inicio));
    }

    public async Task<long> ReservarLoteAsync(long valor)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        return await c.ExecuteScalarAsync<long?>(
            "WITH antes AS (SELECT total - usado AS livre FROM limite WHERE id = 1 FOR UPDATE) " +
            "UPDATE limite SET usado = usado + LEAST(@valor, antes.livre) FROM antes WHERE id = 1 AND antes.livre > 0 " +
            "RETURNING LEAST(@valor, antes.livre)", new { valor }) ?? 0;
    }

    public async Task DevolverAsync(long valor)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        await c.ExecuteAsync("UPDATE limite SET usado = GREATEST(0, usado - @valor) WHERE id = 1", new { valor });
    }

    public async Task MarcarAsync(Guid id, string status)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        await c.ExecuteAsync("UPDATE ordens SET status = @status WHERE id = @id", new { id, status });
    }

    public async Task<object?> CarteiraAsync(string cliente)
    {
        await using var c = await _fonte.OpenConnectionAsync();
        return await c.QueryFirstOrDefaultAsync("SELECT cliente, total, usado FROM limite_cliente WHERE cliente = @cliente", new { cliente });
    }

    public async Task<double> PingAsync()
    {
        var inicio = Stopwatch.GetTimestamp();
        await using var c = await _fonte.OpenConnectionAsync();
        await c.ExecuteScalarAsync<int>("SELECT 1");
        return Ms(inicio);
    }

    /// <summary>
    /// O primário mudou de nó (a promoção): joga fora as conexões abertas e passa a tentar primeiro o nó novo. A conexão tem os
    /// dois nós (Host=a,b; Target Session Attributes=read-write): sem o aviso, a instância também acharia o primário sozinha,
    /// mas antes tentaria o nó morto (cujo endereço não responde mais) e esperaria o prazo de conexão.
    /// </summary>
    public void RefazerConexoes(string? primario = null)
    {
        var velha = _fonte;
        var b = new NpgsqlConnectionStringBuilder(conexao);
        var hosts = (b.Host ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (hosts.Length == 2 && primario is "a" or "b") b.Host = primario == "a" ? $"{hosts[0]},{hosts[1]}" : $"{hosts[1]},{hosts[0]}";
        _fonte = NpgsqlDataSource.Create(b.ConnectionString);
        _ = Task.Run(async () => { await Task.Delay(10_000); await velha.DisposeAsync(); });
    }

    public static double Ms(long inicio) => Math.Round(Stopwatch.GetElapsedTime(inicio).TotalMilliseconds, 2);
}
