using System.Diagnostics;

namespace Boleta.Comum;

/// <summary>
/// As esperas do plano B (a rede até o banco, a distância entre os sites). Acima de 1 ms, Task.Delay (a resolução do timer do
/// sistema, ~1 ms); abaixo, uma espera ativa curta (30 km de fibra são ~0,15 ms em cada sentido: o timer não chega lá).
/// </summary>
public static class Atraso
{
    public static Task EsperarAsync(double ms)
    {
        if (ms <= 0) return Task.CompletedTask;
        if (ms >= 1) return Task.Delay(TimeSpan.FromMilliseconds(ms));
        var fim = Stopwatch.GetTimestamp() + (long)(ms * Stopwatch.Frequency / 1000);
        while (Stopwatch.GetTimestamp() < fim) Thread.SpinWait(30);
        return Task.CompletedTask;
    }

    /// <summary>Quilômetros de fibra → milissegundos em cada sentido (a regra do curso: ~1 ms de ida e volta por 100 km).</summary>
    public static double IdaMs(int km) => km / 200.0;
}
