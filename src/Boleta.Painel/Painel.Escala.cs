using System.Diagnostics;
using Boleta.Comum;

namespace Boleta.Painel;

// 1.6 · a abertura do pregão: 1, 2, 4 e 8 instâncias sob carga fechada, com a linha única e com as cotas; e a instância maior
public sealed partial class Painel
{
    public const double AquecimentoS = 2, MedidaS = 5;
    public static readonly int[] Instancias = [1, 2, 4, 8];
    public static readonly int[] TamanhosCpu = [1, 2, 4, 8];

    /// <summary>Clientes da carga fechada: 1,5 por vaga (a fila das vagas nunca esvazia: mede a vazão máxima).</summary>
    private static int ClientesPara(int vagas) => (int)Math.Ceiling(vagas * 1.5);

    private async Task EsperarNaRodaAsync(IReadOnlyCollection<string> ativas, double prazoS = 8)
    {
        var fim = DateTime.UtcNow.AddSeconds(prazoS);
        while (DateTime.UtcNow < fim)
        {
            try
            {
                var lb = await _ctl.LbAsync();
                var be = lb.GetValueOrDefault(_celulas ? "be_varejo" : $"be_{_check}") ?? new();
                if (ativas.All(a => be.GetValueOrDefault(a, "?") is "UP" or "no")) return;
            }
            catch { }
            await Task.Delay(250);
        }
    }

    private async Task MedirCurvaAsync()
    {
        var linha = _linhaUnica;
        var chave = linha ? "linha" : "cotas";
        var pontos = new ListaSegura<object>();
        var curvas = (Dictionary<string, object?>?)_resultados.GetValueOrDefault("curvas") ?? new();
        curvas[chave] = pontos;
        _resultados["curvas"] = curvas;
        var carga = _gerador.Ligada;
        var naRoda = _naRoda;
        _gerador.Ligada = false;
        await Task.Delay(1000);
        try
        {
            foreach (var n in Instancias)
            {
                var ativas = AtivasA(n);
                await _ctl.NaRodaAsync(ativas);
                await EsperarNaRodaAsync(ativas);
                var vagas = ativas.Sum(a => _inst.GetValueOrDefault(a)?.Vagas ?? Vagas.PorCpu);
                Progresso($"{n} instância(s), {vagas} vagas, {ClientesPara(vagas)} clientes mandando ordens sem parar…");
                var (vazao, p95, erros) = await _gerador.FechadaAsync(ClientesPara(vagas), AquecimentoS, MedidaS);
                pontos.NoFim(new { n, vazao, p95, erros });
                Registrar($"1.6 · {chave}: {n} instância(s) → {Relogio.Br(vazao, 0)} ordens/s (p95 {Relogio.Br(p95 ?? 0, 0)} ms)");
            }
        }
        finally
        {
            await _ctl.NaRodaAsync(AtivasA(naRoda));
            _gerador.Ligada = carga;
            _progresso = null;
        }
    }

    /// <summary>
    /// O vertical: uma instância só (api1), de 1, 2, 4 e 8 vCPU. Trocar o tamanho reinicia a instância (no Docker: docker stop,
    /// docker update --cpus, docker start). O "tempo fora" é do clique até a primeira ordem aceita de novo, como o cliente vê.
    /// </summary>
    private async Task MedirVerticalAsync()
    {
        var linha = _linhaUnica;
        var chave = linha ? "vertical_linha" : "vertical_cotas";
        var pontos = new ListaSegura<object>();
        var curvas = (Dictionary<string, object?>?)_resultados.GetValueOrDefault("curvas") ?? new();
        curvas[chave] = pontos;
        _resultados["curvas"] = curvas;
        var carga = _gerador.Ligada;
        var naRoda = _naRoda;
        _gerador.Ligada = false;
        await Task.Delay(1000);
        try
        {
            await _ctl.NaRodaAsync(["api1"]);
            await EsperarNaRodaAsync(["api1"]);
            foreach (var cpus in TamanhosCpu)
            {
                double? fora = null;
                if ((_inst.GetValueOrDefault("api1")?.Cpus ?? 1) != cpus)
                {
                    Progresso($"trocando a api1 para {cpus} vCPU (a instância reinicia)…");
                    fora = await TrocarTamanhoAsync("api1", cpus);
                }
                Progresso($"1 instância de {cpus} vCPU ({cpus * Vagas.PorCpu} vagas), {ClientesPara(cpus * Vagas.PorCpu)} clientes…");
                var (vazao, p95, erros) = await _gerador.FechadaAsync(ClientesPara(cpus * Vagas.PorCpu), AquecimentoS, MedidaS);
                pontos.NoFim(new { cpus, vazao, p95, erros, fora_s = fora });
                Registrar($"1.6 · vertical ({(linha ? "linha única" : "cotas")}): {cpus} vCPU → {Relogio.Br(vazao, 0)} ordens/s" + (fora is { } f ? $"; ficou fora {Relogio.Br(f)} s" : ""));
            }
            Progresso("a api1 volta a 1 vCPU");
            var volta = await TrocarTamanhoAsync("api1", 1);
            _resultados["vertical_volta_s"] = volta;
        }
        finally
        {
            await _ctl.NaRodaAsync(AtivasA(naRoda));
            await AplicarLinhaAsync(linha);
            _gerador.Ligada = carga;
            _progresso = null;
        }
    }

    /// <summary>Troca o tamanho e mede o tempo fora: do clique até a primeira ordem aceita pela entrada da Boleta.</summary>
    private async Task<double> TrocarTamanhoAsync(string nome, int cpus)
    {
        var relogio = Stopwatch.StartNew();
        await _ctl.RedimensionarAsync(nome, cpus);
        await EsperarInstanciasAsync([nome], 60);
        await _ctl.InstanciaAsync(nome, new ControleDaInstancia { LinhaUnica = _linhaUnica });
        while (relogio.Elapsed.TotalSeconds < 60)
        {
            var r = await _gerador.UmaOrdemAsync(Gerador.ClienteAleatorio("varejo"));
            if (r.Ok) break;
            await Task.Delay(100);
        }
        var s = Math.Round(relogio.Elapsed.TotalSeconds, 1);
        Registrar($"{nome}: {cpus} vCPU; fora do ar por {Relogio.Br(s)} s (do clique até a primeira ordem aceita)");
        return s;
    }
}
