using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Boleta.Comum;

namespace Boleta.Painel;

/// <summary>
/// O pouco de Docker que o painel usa, pela API do Docker Engine (o socket /var/run/docker.sock, montado no contêiner do painel):
/// derrubar (kill) e subir (start) uma instância, trocar a CPU dela (update + restart), derrubar o primário do banco, refazer um nó
/// e reiniciar o cofre do PITR. SÓ mexe nos contêineres do projeto boleta: o nome tem que estar na lista abaixo e o contêiner tem
/// que ter o rótulo com.docker.compose.project=boleta (conferido antes de cada ação). Os outros projetos da máquina não são tocados.
/// </summary>
public sealed class DockerApi
{
    private const string Projeto = "boleta";
    private static readonly HashSet<string> Permitidos =
        ["api1", "api2", "api3", "api4", "api5", "api6", "api7", "api8", "apib1", "apib2", "pg-a", "pg-b", "pg-pitr"];

    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        ConnectCallback = async (_, ct) =>
        {
            var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await s.ConnectAsync(new UnixDomainSocketEndPoint("/var/run/docker.sock"), ct);
            return new NetworkStream(s, ownsSocket: true);
        },
    })
    { BaseAddress = new Uri("http://docker/"), Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>O nome do contêiner do serviço, depois de conferir que ele é do projeto boleta.</summary>
    private async Task<string> ConferirAsync(string servico)
    {
        if (!Permitidos.Contains(servico)) throw new InvalidOperationException($"o painel não mexe em {servico}");
        var nome = $"{Projeto}-{servico}-1";
        var r = await _http.GetAsync($"containers/{nome}/json");
        var j = JsonNode.Parse(await r.Content.ReadAsStringAsync());
        if (!r.IsSuccessStatusCode || j?["Config"]?["Labels"]?["com.docker.compose.project"]?.GetValue<string>() != Projeto)
            throw new InvalidOperationException($"{nome} não é um contêiner do projeto {Projeto}");
        return nome;
    }

    private async Task PostAsync(string servico, string acao, object? corpo = null)
    {
        var nome = await ConferirAsync(servico);
        using var conteudo = new StringContent(corpo is null ? "" : Json.TextoPascal(corpo), Encoding.UTF8, "application/json");
        var r = await _http.PostAsync($"containers/{nome}/{acao}", conteudo);
        if (!r.IsSuccessStatusCode && (int)r.StatusCode != 304)   // 304: já estava assim (já parado, já no ar)
            throw new InvalidOperationException($"docker {acao} {nome}: HTTP {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
    }

    /// <summary>SIGKILL: o processo morre na hora, sem desligar direito (uma queda).</summary>
    public Task MatarAsync(string servico) => PostAsync(servico, "kill?signal=SIGKILL");
    public Task IniciarAsync(string servico) => PostAsync(servico, "start");
    public Task PararAsync(string servico, int prazoS) => PostAsync(servico, $"stop?t={prazoS}");
    public Task ReiniciarAsync(string servico) => PostAsync(servico, "restart?t=2");
    public Task CpusAsync(string servico, int cpus) => PostAsync(servico, "update", new { NanoCpus = cpus * 1_000_000_000L });

    public async Task<bool> NoArAsync(string servico)
    {
        var nome = await ConferirAsync(servico);
        var j = JsonNode.Parse(await _http.GetStringAsync($"containers/{nome}/json"));
        return j?["State"]?["Running"]?.GetValue<bool>() == true;
    }
}
