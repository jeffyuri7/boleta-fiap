namespace Boleta.Comum;

/// <summary>
/// O roteador de células (6.3): cada tipo de cliente vai para as instâncias da sua célula. O tipo vem do identificador do
/// cliente (o cabeçalho X-Cliente: "robo-03", "varejo-0042", "assessoria-007"). Sem células, todos dividem as mesmas instâncias.
/// No Docker, quem roteia é o HAProxy do site A, pelo mapa rota.map (o painel escreve nele o que esta classe decide);
/// no plano B, o load balancer em C# chama esta classe direto.
/// </summary>
public static class Celulas
{
    public static readonly string[] Tipos = ["varejo", "assessoria", "robo"];

    /// <summary>A célula de cada tipo de cliente e as instâncias dela.</summary>
    public static readonly IReadOnlyDictionary<string, string> CelulaDoTipo = new Dictionary<string, string>
    {
        ["robo"] = "robos", ["varejo"] = "varejo", ["assessoria"] = "assessorias",
    };

    public static readonly IReadOnlyDictionary<string, string[]> InstanciasDaCelula = new Dictionary<string, string[]>
    {
        ["robos"] = ["api1", "api2"], ["varejo"] = ["api3", "api4"], ["assessorias"] = ["api5", "api6"],
    };

    /// <summary>O tipo do cliente: o que vem antes do primeiro hífen. Desconhecido vira varejo (a célula padrão).</summary>
    public static string TipoDoCliente(string? cliente)
    {
        var t = (cliente ?? "").Split('-')[0].ToLowerInvariant();
        return CelulaDoTipo.ContainsKey(t) ? t : "varejo";
    }

    /// <summary>Para onde vai o pedido: com células, o backend da célula do cliente; sem células, o backend comum.</summary>
    public static string Backend(string? cliente, bool comCelulas, string backendComum) =>
        comCelulas ? "be_" + CelulaDoTipo[TipoDoCliente(cliente)] : backendComum;

    /// <summary>As instâncias que podem atender o cliente.</summary>
    public static IReadOnlyList<string> InstanciasPara(string? cliente, bool comCelulas, IReadOnlyList<string> todas) =>
        comCelulas ? InstanciasDaCelula[CelulaDoTipo[TipoDoCliente(cliente)]] : todas;
}
