using System.Diagnostics;
using Boleta.Comum;

namespace Boleta.Painel;

// 5.7 · o apagamento: o DELETE errado chega ao standby em milissegundos; o PITR (o backup base + o WAL arquivado) traz de volta
public sealed partial class Painel
{
    private volatile Apagamento? _apagamento;

    private async Task ApagarAsync()
    {
        int? standbyAntes = null, standbyDepois = null, primarioAntes = null, primarioDepois = null;
        try { primarioAntes = await _ctl.OrdensDoDiaAsync("primario"); } catch { }
        try { standbyAntes = await _ctl.OrdensDoDiaAsync("standby"); } catch { }
        var a = await _ctl.ApagarOrdensDoDiaAsync();
        _apagamento = a;
        double? ms = null;
        try { ms = await _ctl.StandbyRecebeuEmMsAsync(a.Lsn, a.ComecouEm); } catch { }
        try { standbyDepois = await _ctl.OrdensDoDiaAsync("standby", a.AntesUtc); } catch { }
        try { primarioDepois = await _ctl.OrdensDoDiaAsync("primario", a.AntesUtc); } catch { }
        _resultados["apagamento"] = new
        {
            apagadas = a.Apagadas, quando = a.AntesUtc.ToLocalTime().ToString("HH:mm:ss.fff"), standby_antes = standbyAntes,
            primario_antes = primarioAntes, primario_depois = primarioDepois,
            standby_depois = standbyDepois, standby_ms = ms, sincrono = _sincrono, km = _km,
        };
        _resultados.TryRemove("pitr", out _);
        _resultados.TryRemove("devolucao", out _);
        Registrar($"DELETE FROM ordens WHERE dia = current_date: {a.Apagadas} ordens apagadas no primário; o standby aplicou o apagamento {(ms is { } x ? $"{Relogio.Br(x)} ms depois" : "(sem standby?)")}");
    }

    /// <summary>
    /// O PITR até "segundosAntes" antes do apagamento (pela hora: o RPO são as ordens desse intervalo) ou, com null, até logo
    /// antes da transação do DELETE, achada no WAL arquivado (sem perda). O RTO é do clique até a cópia restaurada responder e contar.
    /// </summary>
    private async Task RestaurarAsync(int? segundosAntes)
    {
        var a = _apagamento ?? throw new InvalidOperationException("primeiro: Apagar as ordens do dia");
        var pelaHora = segundosAntes is not null;
        var alvo = a.AntesUtc.AddSeconds(-Math.Max(0, segundosAntes ?? 0));
        var alvoTexto = pelaHora ? alvo.ToLocalTime().ToString("HH:mm:ss.fff") : "logo antes do DELETE";
        var relogio = Stopwatch.StartNew();
        _resultados["pitr"] = new { alvo = alvoTexto, rodando = true };
        _resultados.TryRemove("devolucao", out _);
        string? achado = null;
        if (pelaHora) await _ctl.RestaurarAsync(alvo, Progresso);
        else achado = await _ctl.RestaurarAntesDoApagamentoAsync(a, Progresso);
        // a cópia pode ter umas a mais: as confirmadas durante o DELETE (fora da foto dele, não foram apagadas e seguem no primário)
        var voltaram = Math.Min(a.Apagadas, await _ctl.OrdensDoDiaAsync("restaurado"));
        var rto = Math.Round(relogio.Elapsed.TotalSeconds, 1);
        _resultados["pitr"] = new
        {
            alvo = alvoTexto, segundos_antes = segundosAntes, pelo_wal = !pelaHora, achado, apagadas = a.Apagadas, voltaram,
            perdidas = Math.Max(0, a.Apagadas - voltaram), rto_s = rto, rodando = false,
        };
        Registrar($"PITR: a cópia restaurada até {(pelaHora ? alvoTexto : $"logo antes da {achado} (achada no WAL)")} respondeu em {Relogio.Br(rto)} s (o RTO); voltaram {voltaram} das {a.Apagadas} ordens apagadas");
        _progresso = null;
    }

    /// <summary>
    /// A volta à produção: as ordens que a cópia restaurada tem e o primário não (as apagadas) voltam ao primário; as novas,
    /// que chegaram depois do apagamento, ficam. O standby recebe a volta pelo WAL, como qualquer gravação.
    /// </summary>
    private async Task DevolverAsync()
    {
        if (_apagamento is null) throw new InvalidOperationException("primeiro: Apagar as ordens do dia");
        if (!_resultados.ContainsKey("pitr")) throw new InvalidOperationException("primeiro: Restaurar até antes do apagamento");
        int? antes = null, depois = null, standbyDepois = null;
        try { antes = await _ctl.OrdensDoDiaAsync("primario"); } catch { }
        Progresso("copiando da cópia restaurada as ordens que faltam no primário (as novas ficam)");
        var relogio = Stopwatch.StartNew();
        var d = await _ctl.DevolverAsync();
        var s = Math.Round(relogio.Elapsed.TotalSeconds, 1);
        double? ms = null;
        try { ms = await _ctl.StandbyRecebeuEmMsAsync(d.Lsn, d.ComecouEm); } catch { }
        try { depois = await _ctl.OrdensDoDiaAsync("primario"); } catch { }
        try { standbyDepois = await _ctl.OrdensDoDiaAsync("standby"); } catch { }
        _resultados["devolucao"] = new
        {
            devolvidas = d.Devolvidas, segundos = s, primario_antes = antes, primario_depois = depois,
            standby_depois = standbyDepois, standby_ms = ms,
        };
        Registrar($"de volta à produção: {d.Devolvidas} ordens da cópia restaurada entraram no primário em {Relogio.Br(s)} s; o standby recebeu pelo WAL {(ms is { } x ? $"{Relogio.Br(x)} ms depois" : "(sem standby?)")}");
        _progresso = null;
    }
}
