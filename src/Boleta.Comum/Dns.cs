using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Boleta.Comum;

/// <summary>Um endereço (IP e porta), como o cliente chama.</summary>
public readonly record struct Endereco(string Host, int Porta)
{
    public override string ToString() => $"{Host}:{Porta}";
    public string Url(string caminho = "") => $"http://{Host}:{Porta}{caminho}";
}

/// <summary>A resposta do DNS: para onde o nome aponta e por quanto tempo o cliente pode guardar a resposta (o TTL).</summary>
public readonly record struct RespostaDoDns(Endereco Endereco, int TtlS);

/// <summary>Onde o cliente pergunta o nome do home broker: o CoreDNS (Docker) ou a tabela em memória (plano B).</summary>
public interface IDnsDaBoleta
{
    Task<RespostaDoDns> PerguntarAsync();
}

/// <summary>
/// O DNS de verdade (Docker): pergunta o registro A de home.boleta. ao CoreDNS, por UDP, e lê o TTL da resposta.
/// Sem biblioteca: são ~40 linhas, e assim nenhum cache fica no meio (o TTL que o cliente vê é o do registro).
/// Os dois sites atendem na porta 80: o DNS diz o IP, a porta é a de sempre.
/// </summary>
public sealed class DnsNoCoreDns(string servidor, int porta = 80, string nome = ZonaDoCoreDns.Nome) : IDnsDaBoleta
{
    public async Task<RespostaDoDns> PerguntarAsync()
    {
        var id = (ushort)Random.Shared.Next(65536);
        var pergunta = new List<byte>();
        var cab = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(cab.AsSpan(0), id);
        BinaryPrimitives.WriteUInt16BigEndian(cab.AsSpan(2), 0x0100);  // pergunta recursiva
        BinaryPrimitives.WriteUInt16BigEndian(cab.AsSpan(4), 1);       // uma pergunta
        pergunta.AddRange(cab);
        foreach (var parte in nome.Trim('.').Split('.'))
        {
            pergunta.Add((byte)parte.Length);
            pergunta.AddRange(Encoding.ASCII.GetBytes(parte));
        }
        pergunta.AddRange([0, 0, 1, 0, 1]);  // fim do nome, tipo A, classe IN

        using var udp = new UdpClient(AddressFamily.InterNetwork);
        using var prazo = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await udp.SendAsync(pergunta.ToArray(), new IPEndPoint(IPAddress.Parse(servidor), 53), prazo.Token);
        byte[] r;
        try { r = (await udp.ReceiveAsync(prazo.Token)).Buffer; }
        catch (OperationCanceledException) { throw new TimeoutException("o DNS não respondeu em 1 s"); }

        var rid = BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(0));
        var flags = BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(2));
        int qd = BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(4)), an = BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(6));
        if (rid != id || (flags & 0xF) != 0 || an == 0) throw new InvalidOperationException($"DNS sem resposta para {nome} (rcode {flags & 0xF})");
        var i = 12;
        for (var q = 0; q < qd; q++) i = PularNome(r, i) + 4;
        for (var a = 0; a < an; a++)
        {
            i = PularNome(r, i);
            var tipo = BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(i));
            var ttl = BinaryPrimitives.ReadUInt32BigEndian(r.AsSpan(i + 4));
            var n = BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(i + 8));
            i += 10;
            if (tipo == 1 && n == 4) return new RespostaDoDns(new Endereco(new IPAddress(r.AsSpan(i, 4)).ToString(), porta), (int)ttl);
            i += n;
        }
        throw new InvalidOperationException("DNS sem registro A");
    }

    private static int PularNome(byte[] b, int i)
    {
        while (true)
        {
            var n = b[i];
            if (n == 0) return i + 1;
            if ((n & 0xC0) == 0xC0) return i + 2;
            i += n + 1;
        }
    }
}

/// <summary>
/// A zona boleta. do CoreDNS, no volume que ele lê. O CoreDNS relê a cada 1 s quando o número de série muda.
/// A troca do arquivo é atômica (escreve ao lado e renomeia) e o número de série sempre sobe.
/// </summary>
public sealed class ZonaDoCoreDns
{
    public const string Nome = "home.boleta";
    private readonly string _caminho;
    private readonly object _trava = new();
    private long _serie;

    public ZonaDoCoreDns(string caminho)
    {
        _caminho = caminho;
        _serie = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        try  // se já existe uma zona (a zona inicial), continua da série dela
        {
            foreach (var linha in File.ReadLines(caminho))
                if (linha.Contains(" SOA ") && long.TryParse(linha.Split(' ', StringSplitOptions.RemoveEmptyEntries)[6], out var s))
                    _serie = Math.Max(_serie, s);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or IndexOutOfRangeException) { }
    }

    public void Escrever(string ip, int ttlS)
    {
        lock (_trava)
        {
            _serie++;
            var texto = "$ORIGIN boleta.\n" +
                        $"@ 3600 IN SOA ns.boleta. ti.boleta. {_serie} 3600 600 86400 0\n" +
                        "@ 3600 IN NS ns.boleta.\n" +
                        "ns 3600 IN A 127.0.0.1\n" +
                        $"home {ttlS} IN A {ip}\n";
            var tmp = _caminho + ".tmp";
            File.WriteAllText(tmp, texto);
            File.Move(tmp, _caminho, overwrite: true);
        }
    }
}

/// <summary>
/// Plano B: o DNS é uma tabela em memória. Cada resposta leva o TTL do registro, como no CoreDNS;
/// quem guarda (ou não) a resposta é o cliente (veja <see cref="RespostaGuardada"/>).
/// </summary>
public sealed class TabelaDnsEmMemoria(Endereco endereco, int ttlS) : IDnsDaBoleta
{
    private readonly object _trava = new();
    private RespostaDoDns _registro = new(endereco, ttlS);
    public void Apontar(Endereco novo, int novoTtlS) { lock (_trava) _registro = new RespostaDoDns(novo, novoTtlS); }
    public Task<RespostaDoDns> PerguntarAsync() { lock (_trava) return Task.FromResult(_registro); }
}

/// <summary>
/// O cliente que guarda a resposta do DNS pelo TTL (o comportamento padrão dos resolvedores e de muitos clientes):
/// enquanto a resposta não vence, nem pergunta de novo. Com TTL 0, pergunta toda vez.
/// </summary>
public sealed class RespostaGuardada(IDnsDaBoleta dns, Func<double>? agora = null)
{
    private readonly Func<double> _agora = agora ?? Relogio.Agora;
    private RespostaDoDns? _guardada;
    private double _venceEm;

    public async Task<RespostaDoDns> ResolverAsync()
    {
        if (_guardada is { } g && _agora() < _venceEm) return g;
        var r = await dns.PerguntarAsync();
        _guardada = r;
        _venceEm = _agora() + r.TtlS;
        return r;
    }

    /// <summary>Quantos segundos faltam para a resposta guardada vencer.</summary>
    public double VenceEmS => _guardada is null ? 0 : Math.Max(0, _venceEm - _agora());
}
