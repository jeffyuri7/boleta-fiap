using System.Net;
using System.Net.Sockets;
using System.Text;
using Boleta.Comum;

namespace Boleta.Local;

/// <summary>
/// Plano B: um load balancer HTTP em C# no lugar do HAProxy, com o que a demonstração usa dele (o mesmo do Alerta, com as
/// células e o buraco negro do site A):
/// - o check raso (só a porta), L7 (GET /health), profundo (GET /health/deep) ou o GET /site do endereço fixo, a cada 1 s,
///   com prazo de 1 s: 2 falhas tiram o servidor da roda e 2 sucessos devolvem;
/// - "maint": fora da roda pelo painel (o número de instâncias);
/// - as células: o tipo do cliente (o começo do cabeçalho X-Cliente) escolhe o grupo de servidores (como o mapa do HAProxy);
/// - sem nenhum servidor no ar, 503 na hora; sem resposta do servidor em 4 s, 504; um servidor de reserva (backup) só entra
///   se todos os outros caírem;
/// - GET /site responde sozinho (como o monitor-uri do HAProxy: o endereço fixo testa a entrada do site);
/// - o buraco negro (o site A cai): aceita a conexão e não responde nada (como o toxic "timeout" do Toxiproxy).
/// Um pedido por conexão: lê o pedido, repassa com "Connection: close" e devolve a resposta.
/// </summary>
public sealed class BalanceadorLocal
{
    private readonly Dictionary<string, Endereco> _servidores;
    private readonly string? _backup;
    private readonly TimeSpan _timeout;
    private readonly object _trava = new();
    private readonly Dictionary<string, string> _estado = new();
    private readonly Dictionary<string, (int falhas, int sucessos)> _contagem = new();
    private readonly HashSet<string> _maint = new();
    private Dictionary<string, string[]>? _celulas;
    private string _check;
    private int _geracao, _vez;
    private volatile bool _buraco;
    private CancellationTokenSource _saiDoBuraco = new();

    public BalanceadorLocal(int porta, IReadOnlyDictionary<string, Endereco> servidores, string check, string? backup = null, double timeoutServidorS = 4.0)
    {
        _servidores = new Dictionary<string, Endereco>(servidores);
        (_backup, _check, _timeout) = (backup, check, TimeSpan.FromSeconds(timeoutServidorS));
        var escuta = new TcpListener(IPAddress.Loopback, porta);
        escuta.Start(1024);
        _ = Task.Run(() => AceitarAsync(escuta));
        Modo(check);
    }

    /// <summary>O estado de cada servidor: "UP", "DOWN" ou "MAINT" (fora da roda pelo painel).</summary>
    public Dictionary<string, string> Estado
    {
        get { lock (_trava) return _servidores.Keys.ToDictionary(n => n, n => _maint.Contains(n) ? "MAINT" : _estado[n]); }
    }

    /// <summary>Troca o check: todos começam no ar ("health up"), e o check novo decide (como o painel faz no HAProxy).</summary>
    public void Modo(string check)
    {
        int g;
        lock (_trava)
        {
            _check = check;
            g = ++_geracao;
            foreach (var n in _servidores.Keys) { _estado[n] = "UP"; _contagem[n] = (0, 0); }
        }
        foreach (var n in _servidores.Keys) _ = Task.Run(() => ChecarAsync(n, g));
    }

    public void NaRoda(IReadOnlyCollection<string> ativas)
    {
        lock (_trava)
        {
            _maint.Clear();
            foreach (var n in _servidores.Keys.Where(n => !ativas.Contains(n))) _maint.Add(n);
        }
    }

    /// <summary>As células: tipo do cliente → os servidores dele (null: todos dividem os mesmos).</summary>
    public void Celulas(Dictionary<string, string[]>? celulas) { lock (_trava) _celulas = celulas; }

    public bool Buraco
    {
        get => _buraco;
        set
        {
            _buraco = value;
            if (!value) lock (_trava) { _saiDoBuraco.Cancel(); _saiDoBuraco = new CancellationTokenSource(); }
        }
    }

    private async Task ChecarAsync(string nome, int g)
    {
        await Task.Delay(Random.Shared.Next(0, 1000));
        while (Volatile.Read(ref _geracao) == g)
        {
            var ok = await UmCheckAsync(_servidores[nome]);
            lock (_trava)
            {
                if (_geracao != g) return;
                var (falhas, sucessos) = _contagem[nome];
                if (ok)
                {
                    (falhas, sucessos) = (0, sucessos + 1);
                    if (_estado[nome] == "DOWN" && sucessos >= 2) _estado[nome] = "UP";
                }
                else
                {
                    (falhas, sucessos) = (falhas + 1, 0);
                    if (_estado[nome] == "UP" && falhas >= 2) _estado[nome] = "DOWN";
                }
                _contagem[nome] = (falhas, sucessos);
            }
            await Task.Delay(1000);
        }
    }

    private async Task<bool> UmCheckAsync(Endereco e)
    {
        string check;
        lock (_trava) check = _check;
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(1));   // o timeout do check
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await s.ConnectAsync(e.Host, e.Porta, prazo.Token);
            if (check == "l4") return true;
            var caminho = check switch { "profundo" => "/health/deep", "site" => "/site", _ => "/health" };
            await s.SendAsync(Encoding.ASCII.GetBytes($"GET {caminho} HTTP/1.0\r\nHost: check\r\n\r\n"), SocketFlags.None, prazo.Token);
            var buffer = new byte[64];
            var lidos = 0;
            while (lidos < 12)
            {
                var n = await s.ReceiveAsync(buffer.AsMemory(lidos), SocketFlags.None, prazo.Token);
                if (n == 0) break;
                lidos += n;
            }
            var linha = Encoding.ASCII.GetString(buffer, 0, lidos);
            return linha.StartsWith("HTTP/1.0 200") || linha.StartsWith("HTTP/1.1 200");
        }
        catch { return false; }
    }

    private string? Escolher(string? cliente, ICollection<string> tentados)
    {
        lock (_trava)
        {
            IEnumerable<string> grupo = _servidores.Keys;
            if (_celulas is { } c && cliente is not null && c.TryGetValue(Boleta.Comum.Celulas.TipoDoCliente(cliente), out var daCelula)) grupo = daCelula;
            var vivos = grupo.Where(n => n != _backup && !_maint.Contains(n) && _estado[n] == "UP" && !tentados.Contains(n)).ToList();
            if (vivos.Count == 0 && _backup is not null && _estado[_backup] == "UP" && !tentados.Contains(_backup)) vivos = [_backup];
            if (vivos.Count == 0) return null;
            return vivos[(int)((uint)++_vez % vivos.Count)];
        }
    }

    private async Task AceitarAsync(TcpListener escuta)
    {
        while (true)
        {
            try
            {
                var c = await escuta.AcceptSocketAsync();
                _ = Task.Run(() => AtenderAsync(c));
            }
            catch (ObjectDisposedException) { return; }
            catch { /* tenta de novo */ }
        }
    }

    private async Task AtenderAsync(Socket c)
    {
        try
        {
            if (_buraco)
            {
                CancellationToken sai;
                lock (_trava) sai = _saiDoBuraco.Token;
                try { await Task.Delay(Timeout.Infinite, sai); } catch (OperationCanceledException) { }
                return;   // ao sair do buraco, a conexão cai (como o toxic do Toxiproxy ao ser removido)
            }
            using var espera = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var pedido = new List<byte>();
            var buffer = new byte[65536];
            int fimDoCabecalho;
            while ((fimDoCabecalho = IndiceDe(pedido, "\r\n\r\n"u8)) < 0)
            {
                var n = await c.ReceiveAsync(buffer, SocketFlags.None, espera.Token);
                if (n == 0) return;
                pedido.AddRange(buffer.AsSpan(0, n));
            }
            var cabecalho = Encoding.ASCII.GetString(pedido.ToArray(), 0, fimDoCabecalho);
            var corpo = pedido.Skip(fimDoCabecalho + 4).ToList();
            var linhas = cabecalho.Split("\r\n");
            var tamanho = 0;
            string? cliente = null;
            foreach (var l in linhas)
            {
                if (l.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase)) tamanho = int.Parse(l[15..].Trim());
                if (l.StartsWith("x-cliente:", StringComparison.OrdinalIgnoreCase)) cliente = l[10..].Trim();
            }
            while (corpo.Count < tamanho)
            {
                var n = await c.ReceiveAsync(buffer, SocketFlags.None, espera.Token);
                if (n == 0) return;
                corpo.AddRange(buffer.AsSpan(0, n));
            }
            if (cabecalho.StartsWith("GET /site "))   // como o monitor-uri do HAProxy: a entrada do site responde sozinha
            {
                await c.SendAsync("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), SocketFlags.None);
                return;
            }
            var repassar = string.Join("\r\n", linhas.Where(l => !l.StartsWith("connection:", StringComparison.OrdinalIgnoreCase)
                                                                && !l.StartsWith("keep-alive:", StringComparison.OrdinalIgnoreCase)))
                           + "\r\nConnection: close\r\n\r\n";
            // como o "retries 2" + "option redispatch" do HAProxy: a conexão recusada tenta outro servidor
            var tentados = new List<string>();
            Socket? u = null;
            for (var tentativa = 0; tentativa < 3 && u is null; tentativa++)
            {
                var nome = Escolher(cliente, tentados);
                if (nome is null) break;
                tentados.Add(nome);
                var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await s.ConnectAsync(_servidores[nome].Host, _servidores[nome].Porta, prazo.Token);
                    u = s;
                }
                catch { s.Dispose(); }
            }
            if (u is null) { await c.SendAsync(Erro(503, "Service Unavailable", "No server is available to handle this request."), SocketFlags.None); return; }
            using var _u = u;
            await u.SendAsync(Encoding.ASCII.GetBytes(repassar).Concat(corpo).ToArray(), SocketFlags.None);
            var resposta = new List<byte>();
            try
            {
                using var timeout = new CancellationTokenSource(_timeout);   // sem resposta inteira nesse prazo: 504
                while (true)
                {
                    var n = await u.ReceiveAsync(buffer, SocketFlags.None, timeout.Token);
                    if (n == 0) break;
                    resposta.AddRange(buffer.AsSpan(0, n));
                }
            }
            catch (OperationCanceledException)
            {
                if (resposta.Count == 0) { await c.SendAsync(Erro(504, "Gateway Time-out", "The server didn't respond in time."), SocketFlags.None); return; }
            }
            await c.SendAsync(resposta.ToArray(), SocketFlags.None);
        }
        catch { /* o cliente desistiu */ }
        finally
        {
            try { c.Shutdown(SocketShutdown.Both); } catch { }
            c.Dispose();
        }
    }

    private static int IndiceDe(List<byte> dados, ReadOnlySpan<byte> marca)
    {
        for (var i = 0; i + marca.Length <= dados.Count; i++)
        {
            var igual = true;
            for (var j = 0; j < marca.Length && igual; j++) igual = dados[i + j] == marca[j];
            if (igual) return i;
        }
        return -1;
    }

    private static byte[] Erro(int codigo, string frase, string texto)
    {
        var corpo = $"<html><body><h1>{codigo} {frase}</h1>\n{texto}\n</body></html>\n";
        return Encoding.ASCII.GetBytes($"HTTP/1.1 {codigo} {frase}\r\nContent-Type: text/html\r\nContent-Length: {corpo.Length}\r\nConnection: close\r\n\r\n{corpo}");
    }
}
