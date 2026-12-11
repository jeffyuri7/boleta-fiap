using System.Text.Json.Serialization;

namespace Boleta.Comum;

/// <summary>A ordem como o cliente manda: quem é (varejo-0042, assessoria-007, robo-03), o ativo, o lado, a quantidade e o preço (em centavos).</summary>
public sealed record PedidoDeOrdem(string Cliente, string Ativo, string Lado, int Qtd, long Preco);

/// <summary>A ordem que a instância grava: o id é gerado na instância (assim o painel confere depois quais existem no banco).</summary>
public sealed record OrdemGravada(Guid Id, string Cliente, string Tipo, string Ativo, string Lado, int Qtd, long Preco, string Instancia)
{
    public long Valor => Qtd * Preco;
}

public enum ResultadoDaGravacao { Ok, SemLimiteDaCorretora, SemLimiteDoCliente }

/// <summary>O que a transação da ordem devolve: o resultado, o tempo do COMMIT e o tempo da transação inteira (ms).</summary>
public sealed record Gravacao(ResultadoDaGravacao Resultado, double CommitMs, double BancoMs);

/// <summary>O que uma instância conta ao painel (pela porta de gestão).</summary>
public sealed class StatusDaInstancia
{
    public string Instancia { get; set; } = "";
    public string Site { get; set; } = "";
    public int Cpus { get; set; }
    public int Vagas { get; set; }
    public int EmUso { get; set; }
    public int NaFila { get; set; }
    public double Utilizacao { get; set; }          // 0..1, a média do último segundo (vagas em uso / vagas)
    public long Aceitas { get; set; }
    public long SemVaga { get; set; }
    public long Erros { get; set; }
    public bool Travada { get; set; }
    public bool LinhaUnica { get; set; }
    public double LotePct { get; set; }
    public long CotaRestante { get; set; }          // o que sobra do lote desta instância (centavos)
    public long Lotes { get; set; }                 // quantos lotes ela já pegou na linha do limite
    public double? BolsaMs { get; set; }            // o último tempo da bolsa
    public string? Erro { get; set; }               // o painel não conseguiu perguntar
    public double NoArDesde { get; set; }
}

/// <summary>O que o painel liga numa instância (POST /controle na porta de gestão).</summary>
public sealed class ControleDaInstancia
{
    public bool? Travar { get; set; }               // aceita a conexão e não responde
    public bool? LinhaUnica { get; set; }           // true: cada ordem faz o UPDATE na linha do limite total; false: cotas por instância
    public double? LotePct { get; set; }            // o tamanho do lote das cotas (% do limite total)
    public bool? RefazerConexoes { get; set; }      // joga fora o pool do banco (o primário mudou de nó)
    public string? Primario { get; set; }           // "a" ou "b": o nó que a instância tenta primeiro (o painel avisa na promoção)
    public bool? ZerarCota { get; set; }            // esquece o lote (depois de zerar o limite no banco)
}

/// <summary>A sessão com a bolsa, como o check profundo a vê.</summary>
public sealed record StatusDaBolsa(bool Oscila, long Recebidas, double TempoMs);

/// <summary>A configuração da carga de cada tipo de cliente (ordens por segundo).</summary>
public sealed class Mix
{
    public double Varejo { get; set; }
    public double Assessorias { get; set; }
    public double Robos { get; set; }
    [JsonIgnore] public double Total => Varejo + Assessorias + Robos;
}
