using Boleta.Comum;

namespace Boleta.Painel;

// 2.4 · perder uma instância na abertura: N justas (3, a ~85–90%) × N+1 (4)
public sealed partial class Painel
{
    /// <summary>
    /// A carga da abertura do 2.4: 150 ordens/s. Três instâncias dão conta (as vagas ~65-75% ocupadas, medido); duas não (cada
    /// uma dá ~60 ordens/s: sobram ~20 ordens/s "sem vaga"). Com 165/s, três já saturam (as vagas a 100%).
    /// </summary>
    public const double CargaDaAbertura = 150;

    private sealed record Queda(string Instancia, double Em, int NaRoda, Janela Antes, double UtilizacaoAntes);
    private volatile Queda? _derrubada;

    private async Task AberturaAsync()
    {
        _gerador.Taxa = CargaDaAbertura;
        _gerador.Ligada = true;
        Registrar($"carga da abertura: {CargaDaAbertura:0} ordens/s (3 instâncias dão conta; 2 não)");
        await Task.CompletedTask;
    }

    /// <summary>"N justas": 3 instâncias na roda, a carga da abertura (~85% delas).</summary>
    private async Task NJustasAsync()
    {
        if (_derrubada is not null) await DerrubarAsync(false);
        await AplicarNaRodaAsync(3);
        await AberturaAsync();
        _resultados.TryRemove("queda", out _);
    }

    /// <summary>"N+1": a que caiu volta e entra mais uma (4 na roda), a mesma carga.</summary>
    private async Task NMais1Async()
    {
        if (_derrubada is not null) await DerrubarAsync(false);
        await AplicarNaRodaAsync(4);
        await AberturaAsync();
        _resultados.TryRemove("queda", out _);
    }

    private async Task DerrubarAsync(bool derrubar)
    {
        if (derrubar)
        {
            if (_derrubada is not null) return;
            var alvo = AtivasA(_naRoda).Last();
            var ativas = AtivasA(_naRoda);
            var util = ativas.Select(a => _inst.GetValueOrDefault(a)?.Utilizacao ?? 0).DefaultIfEmpty(0).Average();
            var q = new Queda(alvo, Relogio.Agora(), _naRoda, _m.JanelaDe("ordens", 5), Math.Round(util, 3));
            await _ctl.DerrubarInstanciaAsync(alvo);
            _derrubada = q;
            _resultados["queda"] = new { instancia = alvo, quando = Relogio.Hora(), na_roda = q.NaRoda, antes = q.Antes, utilizacao_antes = q.UtilizacaoAntes };
            Registrar($"{alvo} CAIU (docker kill): sobraram {q.NaRoda - 1} de {q.NaRoda} para a mesma carga");
        }
        else if (_derrubada is { } q)
        {
            await _ctl.SubirInstanciaAsync(q.Instancia);
            await EsperarInstanciasAsync([q.Instancia], 30);
            try { await _ctl.InstanciaAsync(q.Instancia, new ControleDaInstancia { LinhaUnica = _linhaUnica }); } catch { }
            _derrubada = null;
            Registrar($"{q.Instancia} voltou");
        }
    }
}
