namespace Boleta.Painel;

/// <summary>Um segundo de uma série: as que deram certo, as que falharam (por motivo), o p50 e o p95 de todas.</summary>
public sealed record PontoDaSerie(int Ok, int Erro, double? P50, double? P95, int SemVaga, int SemServidor, int Timeout, int Outros);

/// <summary>
/// As medidas do painel, como um cliente mede: cada chamada com o seu tempo e o resultado, agrupadas por segundo.
/// O p95 é de todas as chamadas, inclusive as que falharam: quem esperou 4 s pelo 504 esperou.
/// Motivos do erro: "sem vaga" (503 da instância: a fila das vagas), "sem servidor" (503 do load balancer: ninguém na roda),
/// "timeout" (504 do load balancer, ou o cliente desistiu em 5 s) e outros (422 sem limite, 503 do banco, conexão recusada).
/// </summary>
public sealed class Metricas
{
    private sealed class Segundo { public int Ok, Erro, SemVaga, SemServidor, Timeout, Outros; public readonly List<double> Ms = []; }
    private readonly Dictionary<long, Dictionary<string, Segundo>> _s = new();
    private readonly Dictionary<long, Dictionary<string, int>> _porInstancia = new();

    public static long Agora() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public void Registrar(string serie, bool ok, double ms, string? motivo = null)
    {
        var seg = Agora();
        lock (_s)
        {
            if (!_s.TryGetValue(seg, out var porSerie)) _s[seg] = porSerie = new();
            if (!porSerie.TryGetValue(serie, out var d)) porSerie[serie] = d = new();
            d.Ms.Add(ms);
            if (ok) { d.Ok++; return; }
            d.Erro++;
            switch (motivo)
            {
                case "sem vaga": d.SemVaga++; break;
                case "sem servidor": d.SemServidor++; break;
                case "timeout": d.Timeout++; break;
                default: d.Outros++; break;
            }
        }
    }

    public void Instancia(string nome)
    {
        var seg = Agora();
        lock (_s)
        {
            if (!_porInstancia.TryGetValue(seg, out var d)) _porInstancia[seg] = d = new();
            d[nome] = d.GetValueOrDefault(nome) + 1;
        }
    }

    public Dictionary<string, List<PontoDaSerie>> Series(IEnumerable<string> nomes, int n = 60)
    {
        var agora = Agora() - 1;
        var saida = nomes.ToDictionary(t => t, _ => new List<PontoDaSerie>());
        lock (_s)
        {
            foreach (var velho in _s.Keys.Where(k => k < agora - 180).ToList()) _s.Remove(velho);
            foreach (var velho in _porInstancia.Keys.Where(k => k < agora - 180).ToList()) _porInstancia.Remove(velho);
            for (var seg = agora - n + 1; seg <= agora; seg++)
                foreach (var t in saida.Keys)
                    saida[t].Add(_s.TryGetValue(seg, out var porSerie) && porSerie.TryGetValue(t, out var d) ? Ponto(d) : new PontoDaSerie(0, 0, null, null, 0, 0, 0, 0));
        }
        return saida;
    }

    private static PontoDaSerie Ponto(Segundo d)
    {
        var ms = d.Ms.Order().ToList();
        return new PontoDaSerie(d.Ok, d.Erro, Pct(ms, 0.50), Pct(ms, 0.95), d.SemVaga, d.SemServidor, d.Timeout, d.Outros);
    }

    public static double? Pct(List<double> ordenados, double p) =>
        ordenados.Count == 0 ? null : Math.Round(ordenados[Math.Min(ordenados.Count - 1, (int)(ordenados.Count * p))], 1);

    /// <summary>A janela dos últimos n segundos completos de uma série: ok/s, erros/s, p50 e p95 de todas as chamadas.</summary>
    public Janela JanelaDe(string serie, int n = 3)
    {
        var agora = Agora() - 1;
        var ms = new List<double>();
        int ok = 0, er = 0, sv = 0, ss = 0, to = 0, ou = 0;
        lock (_s)
            for (var seg = agora - n + 1; seg <= agora; seg++)
                if (_s.TryGetValue(seg, out var porSerie) && porSerie.TryGetValue(serie, out var d))
                {
                    ok += d.Ok; er += d.Erro; sv += d.SemVaga; ss += d.SemServidor; to += d.Timeout; ou += d.Outros;
                    ms.AddRange(d.Ms);
                }
        ms.Sort();
        return new Janela(Math.Round(ok / (double)n, 1), Math.Round(er / (double)n, 1), Pct(ms, 0.5), Pct(ms, 0.95), ok + er == 0 ? 0 : Math.Round(er / (double)(ok + er), 3),
            Math.Round(sv / (double)n, 1), Math.Round(ss / (double)n, 1), Math.Round(to / (double)n, 1), Math.Round(ou / (double)n, 1));
    }

    /// <summary>Ordens aceitas por segundo, por instância, nos últimos n segundos.</summary>
    public Dictionary<string, double> PorInstancia(int n = 3)
    {
        var agora = Agora() - 1;
        var soma = new Dictionary<string, double>();
        lock (_s)
            for (var seg = agora - n + 1; seg <= agora; seg++)
                if (_porInstancia.TryGetValue(seg, out var d))
                    foreach (var (k, v) in d) soma[k] = soma.GetValueOrDefault(k) + v;
        return soma.ToDictionary(x => x.Key, x => Math.Round(x.Value / n, 1));
    }
}

public sealed record Janela(double OkS, double ErroS, double? P50, double? P95, double PctErro, double SemVagaS, double SemServidorS, double TimeoutS, double OutrosS);
