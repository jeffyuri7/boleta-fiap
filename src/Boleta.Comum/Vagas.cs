using System.Threading.RateLimiting;

namespace Boleta.Comum;

/// <summary>
/// As vagas da instância: quantas ordens ela trabalha ao mesmo tempo (do recebimento ao aceite da bolsa).
/// Em .NET, uma chamada assíncrona não prende uma thread: sem um limite explícito, a instância aceitaria tudo e só ficaria mais
/// lenta. O limite é um ConcurrencyLimiter (System.Threading.RateLimiting), como no Rango: N vagas, uma fila curta, e quem
/// espera demais na fila recebe "sem vaga" (503). As vagas acompanham a CPU: 4 por vCPU.
/// </summary>
public sealed class Vagas : IDisposable
{
    public const int PorCpu = 4;
    private readonly ConcurrencyLimiter _limite;
    private readonly TimeSpan _esperaMax;
    private readonly Timer _amostra;
    private readonly double[] _amostras = new double[20];   // 20 amostras de 50 ms: a utilização do último segundo
    private int _i, _emUso, _naFila;
    private long _semVaga;

    public int Total { get; }
    public int EmUso => Volatile.Read(ref _emUso);
    public int NaFila => Volatile.Read(ref _naFila);
    public long SemVaga => Interlocked.Read(ref _semVaga);

    public Vagas(int total, int fila = -1, double esperaMaxS = 1.0)
    {
        Total = total;
        _esperaMax = TimeSpan.FromSeconds(esperaMaxS);
        _limite = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = total, QueueLimit = fila < 0 ? total * 4 : fila, QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        });
        _amostra = new Timer(_ => { lock (_amostras) { _amostras[_i++ % _amostras.Length] = EmUso; } }, null, 50, 50);
    }

    /// <summary>A utilização do último segundo: vagas em uso / vagas (0..1).</summary>
    public double Utilizacao { get { lock (_amostras) return _amostras.Average() / Total; } }

    /// <summary>Pega uma vaga (espera na fila até o prazo). null: sem vaga (a fila estava cheia ou a espera passou do prazo).</summary>
    public async Task<Vaga?> PegarAsync()
    {
        Interlocked.Increment(ref _naFila);
        RateLimitLease lease;
        try
        {
            using var prazo = new CancellationTokenSource(_esperaMax);
            lease = await _limite.AcquireAsync(1, prazo.Token);
        }
        catch (OperationCanceledException) { Interlocked.Increment(ref _semVaga); return null; }
        finally { Interlocked.Decrement(ref _naFila); }
        if (!lease.IsAcquired) { lease.Dispose(); Interlocked.Increment(ref _semVaga); return null; }
        Interlocked.Increment(ref _emUso);
        return new Vaga(this, lease);
    }

    private void Devolver(RateLimitLease lease)
    {
        Interlocked.Decrement(ref _emUso);
        lease.Dispose();
    }

    public void Dispose()
    {
        _amostra.Dispose();
        _limite.Dispose();
    }

    /// <summary>Uma vaga ocupada: devolvida uma vez só, no Dispose.</summary>
    public sealed class Vaga(Vagas dono, RateLimitLease lease) : IDisposable
    {
        private int _devolvida;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _devolvida, 1) == 0) dono.Devolver(lease);
        }
    }
}
