using System.Diagnostics;
using Boleta.Comum;

namespace Boleta.Painel;

// 4.4 · derrubar o primário: a assíncrona perde ordens confirmadas; a síncrona não perde e paga a distância em cada ordem
public sealed partial class Painel
{
    /// <summary>
    /// Quantos segundos o link entre os sites cai ANTES do primário (3 s: num desastre, a rede costuma ir antes; o primário segue
    /// confirmando sozinho). Com 0, os dois caem juntos e a assíncrona perde só o que estava no caminho (2 a 4 ordens a 120/s,
    /// medido): o número fica pequeno demais para se ver no painel. Com 3 s, a assíncrona perde ~3 s de ordens e a síncrona, nenhuma
    /// (as ordens desses 3 s esperam a confirmação do standby e voltam 504, NÃO confirmadas).
    /// </summary>
    public static double LinkCaiAntesS = 3;

    private sealed record QuedaDoPrimario(double Em, string Hora, string? Primario, bool Sincrono, int Km, double LinkAntesS);
    private volatile QuedaDoPrimario? _queda;

    private async Task DerrubarPrimarioAsync()
    {
        var b = _banco;
        var antes = LinkCaiAntesS;
        if (antes > 0)
        {
            await _ctl.LinkAsync(false);
            Registrar($"o link entre os sites CAIU; o primário segue no ar por {Relogio.Br(antes)} s");
            await Task.Delay(TimeSpan.FromSeconds(antes));
        }
        else await _ctl.LinkAsync(false);
        await _ctl.DerrubarPrimarioAsync();
        var q = new QuedaDoPrimario(Relogio.Agora(), Relogio.Hora(), b?.Primario, _sincrono, _km, antes);
        _queda = q;
        Registrar($"o PRIMÁRIO ({b?.Primario}) CAIU de uma vez (docker kill){(antes > 0 ? "; o link já tinha caído" : ", com o link entre os sites")}; a replicação estava {(_sincrono ? "SÍNCRONA" : "assíncrona")} a {_km} km");
        await Task.Delay(1500);   // as respostas que já estavam a caminho chegam ao cliente
        var ids = _gerador.ConfirmadasEntre(Math.Max(q.Em - 60, _contarDesde), q.Em + 1.5);
        _resultados["primario"] = new
        {
            quando = q.Hora, primario = q.Primario, sincrono = q.Sincrono, km = q.Km, link_antes_s = q.LinkAntesS,
            confirmadas = ids.Count, perdidas = (int?)null, promovido = (string?)null,
        };
        _idsDaQueda = ids;
    }

    private List<Guid> _idsDaQueda = [];
    /// <summary>Desde quando contar as confirmadas: o último "voltar ao início" (as perdidas de uma queda anterior não contam de novo).</summary>
    private double _contarDesde;

    private async Task PromoverAsync()
    {
        var q = _queda;
        var relogio = Stopwatch.StartNew();
        await _ctl.PromoverAsync();
        await _ctl.LinkAsync(true);
        var promoverS = Math.Round(relogio.Elapsed.TotalSeconds, 1);
        _sincrono = false;
        var ids = _idsDaQueda;
        int? presentes = null;
        try { presentes = await _ctl.ContarAsync("primario", ids); } catch (Exception e) { Registrar($"contar as ordens: {Motivo.De(e)}"); }
        var perdidas = presentes is { } p ? ids.Count - p : (int?)null;
        _resultados["primario"] = new
        {
            quando = q?.Hora, primario = q?.Primario, sincrono = q?.Sincrono, km = q?.Km, link_antes_s = q?.LinkAntesS,
            confirmadas = ids.Count, perdidas, presentes, promovido = Relogio.Hora(), promover_s = promoverS,
            depois_da_queda_s = q is null ? (double?)null : Math.Round(Relogio.Agora() - q.Em, 1),
        };
        Registrar($"pg_promote(): o standby é o primário agora ({Relogio.Br(promoverS)} s); das {ids.Count} ordens confirmadas no último minuto antes da queda, {perdidas} NÃO estão no novo primário");
    }

    private async Task VoltarAoInicioAsync()
    {
        var carga = _gerador.Ligada;
        _gerador.Ligada = false;
        try
        {
            await _ctl.VoltarAoInicioAsync(Progresso);
            await AplicarReplicacaoAsync(false, 400);
            _contarDesde = Relogio.Agora();
            _queda = null;
            _resultados.TryRemove("primario", out _);
        }
        finally { _gerador.Ligada = carga; _progresso = null; }
    }

    /// <summary>A cada segundo, com carga e sem falhas, guarda o p50/p95 da ordem e do COMMIT na configuração atual da replicação.</summary>
    private async Task MedirReplicacaoAsync()
    {
        var chaveAntes = "";
        var desde = Stopwatch.StartNew();
        while (true)
        {
            await Task.Delay(1000);
            try
            {
                var chave = $"{(_sincrono ? "síncrona" : "assíncrona")} · {_km} km";
                if (chave != chaveAntes) { chaveAntes = chave; desde.Restart(); continue; }
                if (!_gerador.Ligada || _experimento is not null || _queda is not null || _banco?.Replicacao is null || desde.Elapsed.TotalSeconds < 5) continue;
                var ordem = _m.JanelaDe("ordens", 5);
                var commit = _m.JanelaDe("commit", 5);
                if (ordem.OkS < 5 || ordem.PctErro > 0.02) continue;
                var tabela = (Dictionary<string, object>?)_resultados.GetValueOrDefault("latencias") ?? new();
                tabela[chave] = new
                {
                    sincrono = _sincrono, km = _km, ordem_p50 = ordem.P50, ordem_p95 = ordem.P95, commit_p50 = commit.P50, commit_p95 = commit.P95,
                    lag_ms = _banco?.Replicacao?.FlushLagMs, ordens_s = ordem.OkS, quando = Relogio.Hora(),
                };
                _resultados["latencias"] = tabela;
            }
            catch { /* tenta no próximo segundo */ }
        }
    }
}
