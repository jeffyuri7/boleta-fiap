using Boleta.Comum;

namespace Boleta.Painel;

/// <summary>Um nó do banco, como o painel o mostra. OrdensDoDia: quantas ordens de hoje ele guarda (5.7: o DELETE some dos dois).</summary>
public sealed record NoDoBanco(string Nome, string Site, bool NoAr, string Papel, string? Erro = null, int? OrdensDoDia = null);

/// <summary>A replicação, vista do primário (pg_stat_replication): o estado, se é síncrona e o atraso.</summary>
public sealed record Replicacao(string Estado, string Sincronia, double? FlushLagMs, double? ReplayLagMs, long? AtrasoBytes);

/// <summary>O banco inteiro: os dois nós, quem é o primário, a replicação, o arquivo de WAL e o PITR.</summary>
public sealed record EstadoDoBanco(
    NoDoBanco A, NoDoBanco B, string? Primario, bool Sincrono, int Km, bool Link, Replicacao? Replicacao,
    string? UltimoWalArquivado, long FalhasDoArquivo, string? BaseEm, string Restauracao);

/// <summary>
/// O que o painel controla e de onde ele mede. Duas versões: as peças de verdade no Docker (ControleDocker) e as em memória,
/// num processo só (o ControleLocal, no Boleta.Local).
/// </summary>
public interface IControle
{
    string Modo { get; }                       // "docker" ou "local"
    string Rotulo { get; }
    string Entrada { get; }                    // o endereço da Boleta (o endereço fixo, na frente dos dois sites)
    Endereco SiteA { get; }                    // a entrada do site A (o que o DNS responde)
    Endereco SiteB { get; }
    IDnsDaBoleta Dns { get; }
    IReadOnlyList<string> InstanciasA { get; } // api1 … api8
    IReadOnlyList<string> InstanciasB { get; } // apib1, apib2

    // ───────────── as instâncias
    Task<StatusDaInstancia> InstanciaAsync(string nome, ControleDaInstancia? controle = null);
    /// <summary>A instância cai (no Docker, docker kill: o processo morre na hora).</summary>
    Task DerrubarInstanciaAsync(string nome);
    Task SubirInstanciaAsync(string nome);
    /// <summary>Troca o tamanho (vCPU): para a instância, muda a CPU e sobe de novo (o painel mede o tempo fora).</summary>
    Task RedimensionarAsync(string nome, int cpus);

    // ───────────── o load balancer do site A, o do site B e o endereço fixo
    Task NaRodaAsync(IReadOnlyCollection<string> ativas);
    Task CheckAsync(string modo, bool celulas);
    Task<Dictionary<string, Dictionary<string, string>>> LbAsync();      // backend → servidor → UP/DOWN/MAINT
    Task<Dictionary<string, string>> FixoAsync();                        // site_a, site_b → UP/DOWN
    Task SiteACaiAsync(bool caiu);
    Task DnsApontarAsync(string site, int ttlS);
    Task<StatusDaBolsa> BolsaAsync(bool? oscila = null);

    // ───────────── o banco
    Task<EstadoDoBanco> BancoAsync();
    Task ReplicacaoAsync(bool sincrono, int km);
    Task LinkAsync(bool ativo);
    Task DerrubarPrimarioAsync();
    Task PromoverAsync();
    Task VoltarAoInicioAsync(Action<string> progresso);
    Task<int> ContarAsync(string no, IReadOnlyCollection<Guid> ids);
    Task<int> OrdensDoDiaAsync(string no, DateTime? ate = null);
    Task<Apagamento> ApagarOrdensDoDiaAsync();
    Task<double?> StandbyRecebeuEmMsAsync(string lsn, double comecouEm);
    Task RestaurarAsync(DateTime alvoUtc, Action<string> progresso);
    /// <summary>O PITR até logo antes do DELETE, achado no WAL arquivado. Devolve o que achou (a transação e quantas linhas ela apagou).</summary>
    Task<string> RestaurarAntesDoApagamentoAsync(Apagamento a, Action<string> progresso);
    Task DescartarRestauradoAsync();
    Task<Devolucao> DevolverAsync();
    Task ZerarLimitesAsync();
}

/// <summary>O DELETE errado: quantas ordens apagou, a hora (no relógio do banco) logo antes, o LSN do COMMIT e o LSN logo antes
/// (a janela do incidente, onde o cofre procura o DELETE no WAL).</summary>
public sealed record Apagamento(int Apagadas, DateTime AntesUtc, DateTime DepoisUtc, string Lsn, double ComecouEm, string? LsnAntes = null);

/// <summary>A volta à produção: quantas ordens da cópia restaurada entraram no primário e o LSN do COMMIT (o standby recebe pelo WAL).</summary>
public sealed record Devolucao(int Devolvidas, string Lsn, double ComecouEm);
