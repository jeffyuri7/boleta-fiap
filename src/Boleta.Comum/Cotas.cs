namespace Boleta.Comum;

/// <summary>
/// As cotas por instância (1.5): em vez de cada ordem fazer o UPDATE na linha do limite total da corretora (a linha que todas
/// disputam), a instância reserva um LOTE do limite de uma vez (um UPDATE só por lote, por exemplo 2% do total) e consome
/// o lote na memória. Só volta à linha quando o lote acaba. O limite total continua respeitado: o banco nunca entrega mais lote
/// do que sobra (UPDATE ... WHERE usado + lote &lt;= total); a soma das ordens aceitas nunca passa da soma dos lotes.
/// O preço: o que sobra no lote de uma instância fica parado ali (a folga), e o limite "acaba" um pouco antes para quem
/// cai numa instância sem lote.
/// </summary>
public sealed class Cotas(IBanco banco, long limiteTotal, double lotePct = 2.0)
{
    private readonly object _trava = new();
    private readonly SemaphoreSlim _buscando = new(1, 1);   // uma busca de lote por vez nesta instância
    private long _restante, _lotes;

    public double LotePct { get; set; } = lotePct;
    public long Restante { get { lock (_trava) return _restante; } }
    public long Lotes => Interlocked.Read(ref _lotes);

    /// <summary>Tira o valor do lote; se não houver, pega outro lote no banco. false: o limite total da corretora acabou.</summary>
    public async Task<bool> ReservarAsync(long valor)
    {
        while (true)
        {
            if (TirarDoLote(valor)) return true;
            await _buscando.WaitAsync();
            try
            {
                if (TirarDoLote(valor)) return true;   // outra ordem já trouxe um lote enquanto esta esperava
                var lote = Math.Max(valor, (long)(limiteTotal * LotePct / 100));
                var veio = await banco.ReservarLoteAsync(lote);   // o único UPDATE na linha do limite total
                if (veio <= 0) return false;
                lock (_trava) _restante += veio;
                Interlocked.Increment(ref _lotes);
                if (veio < lote && !TemNoLote(valor)) return false;   // o total acabou: o que veio não cobre esta ordem
            }
            finally { _buscando.Release(); }
        }
    }

    private bool TemNoLote(long valor) { lock (_trava) return _restante >= valor; }

    private bool TirarDoLote(long valor)
    {
        lock (_trava)
        {
            if (_restante < valor) return false;
            _restante -= valor;
            return true;
        }
    }

    /// <summary>A ordem não foi gravada: o valor volta para o lote desta instância.</summary>
    public void Devolver(long valor) { lock (_trava) _restante += valor; }

    /// <summary>Devolve ao banco o que sobrou do lote (ao trocar para a linha única, ou ao parar).</summary>
    public async Task DevolverTudoAsync()
    {
        long sobra;
        lock (_trava) { sobra = _restante; _restante = 0; }
        if (sobra > 0) await banco.DevolverAsync(sobra);
    }

    /// <summary>Esquece o lote sem devolver (o painel zerou o limite usado no banco).</summary>
    public void Esquecer() { lock (_trava) _restante = 0; }
}
