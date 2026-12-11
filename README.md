# Boleta · a demonstração da aula 5 (escalabilidade e resiliência)

A **Boleta** é uma corretora digital fictícia, em **C# (.NET 10)**, rodando na sua máquina: o **home broker** (a carteira do cliente) e o **roteador de ordens**, que grava cada ordem, confirma ao cliente e a manda para a **bolsa (simulada)**. Os clientes são de três tipos: **varejo** (60% das ordens), **assessorias** (25%) e **robôs** (15%). O site A é o datacenter principal; o site B, o segundo site.

Com ela, você refaz as demonstrações da aula 5 (Escalabilidade e Resiliência): estragar uma peça, ligar a decisão e ver o efeito no painel. Todos os dados são fictícios.

O painel, no navegador, mostra o diagrama da Boleta ao vivo (as peças ativas em cada versão, v1 a v6), a vazão, o p95 e os erros, a utilização de cada instância, e tem um grupo de botões para cada demonstração (1.6, 2.4, 3.6, 4.4, 5.7 e 6.4). Cada grupo mostra **o problema e depois a solução**, com carga contínua, e os números aparecem no cartão "Resultados".

| Peça | O que é |
|---|---|
| **api1 … api8** (site A) | A Boleta.Api (.NET 10), 1 vCPU cada. `POST /ordens` (o cabeçalho `X-Cliente` diz quem é), `GET /carteira`, `GET /health` (o check L7) e `GET /health/deep` (o check profundo: a sessão com a bolsa responde em 0,5 s?). Cada ordem pega uma **vaga**, reserva o limite de risco, grava no PostgreSQL e **só confirma depois do COMMIT**; depois, ainda com a vaga, manda a ordem à bolsa e espera o aceite. |
| **as vagas** | O limite explícito de cada instância: **4 por vCPU** (`ConcurrencyLimiter`), fila curta, e sem vaga em 1 s a ordem volta **503 "sem vaga"**. No .NET assíncrono, uma ordem esperando o banco ou a bolsa **não segura uma thread**: sem esse limite no código, a instância aceitaria tudo e a fila cresceria sem fim. A vaga é o que a utilização mede. |
| **HAProxy do site A** (`haproxy:3.2.9-alpine`) | O load balancer. Três checks: **raso** (só a porta), **L7** (`GET /health`) e **profundo** (`GET /health/deep`). Check a cada 1 s; 2 falhas tiram da roda, 2 sucessos devolvem. Espera a instância por 4 s (depois, **504**); sem ninguém na roda, **503**. Nas células (6.4), um mapa manda cada tipo de cliente para as instâncias da sua célula. O painel mexe nele pela API de runtime (o número de instâncias na roda, o check, o mapa). |
| **PostgreSQL** (`postgres:16-alpine`) | **pg-a** (site A, primário) e **pg-b** (site B, standby por replicação de streaming). O WAL é **arquivado** (segmentos de 1 MB, `archive_timeout` de 10 s). As instâncias chegam ao banco pelo Toxiproxy (1 ms em cada sentido) e escrevem no nó que aceita escrita (Npgsql com os dois nós e `Target Session Attributes=read-write`). |
| **pg-pitr** (o cofre) | Tira o **backup base** (`pg_basebackup`) na subida e, quando o painel pede, sobe uma cópia restaurada **até uma hora** (o PITR: o backup base + o WAL arquivado, `recovery_target_time`). |
| **Toxiproxy** (`2.12.0`) | A rede: a entrada do site A (o 3.6 a derruba: vira um buraco negro), o caminho até o banco (1 ms em cada sentido) e o **link entre os sites** (a replicação, com a latência da distância: km/200 ms em cada sentido). |
| **bolsa** | A bolsa **simulada** (não é a B3, nem um protocolo de verdade): aceita a ordem em ~50 ms (± 10%). "Bolsa oscila": cada resposta passa a levar de 1 a 2 s. |
| **HAProxy do site B, apib1, apib2** | O segundo site, com as suas instâncias (check L7). |
| **endereco-fixo** (`haproxy`) | Um HAProxy na frente dos dois sites: o site B é o backup. **Simula** o endereço que não muda (o anycast, ou um load balancer global com IP anycast), sem BGP. |
| **CoreDNS** (`1.12.4`) | O DNS: `home.boleta` → o site A ou o B, com TTL de 30 s (a zona é relida a cada 1 s). |
| **painel** | Em http://localhost:8085. Gera a carga (as ordens dos três tipos e as consultas à carteira), mede como um cliente mede (de fora, pela entrada) e liga cada decisão por botões, como feature flags. |

As redes (todas `10.85.x.0/24`, projeto Compose `boleta`): `internet` (a única que não é interna), `site-a`, `site-b`, `bolsa` e `gestao` (o painel fala com as peças por ela). Só a porta **8085** é publicada na máquina.

## O código

```
Boleta.slnx
src/
  Boleta.Comum    o que as peças usam: os modelos, as vagas, as cotas, as células, o banco (PostgreSQL ou o simulado em
                  memória, com a replicação, o arquivo de WAL e o PITR), o DNS (CoreDNS ou tabela em memória com TTL)
  Boleta.Api      a instância: a API (porta 8000) e a gestão (8009, só o painel)
  Boleta.Bolsa    a bolsa simulada (9000)
  Boleta.Painel   o painel: a carga, as medidas, os botões e a página (painel.html, dentro do executável)
  Boleta.Local    o plano B: tudo num processo só, sem Docker
tests/Boleta.Tests   as cotas e o limite total (com instâncias em paralelo), o roteador de células (e o haproxy-a.cfg),
                     a contagem das ordens perdidas (assíncrona × síncrona), o custo da distância, o PITR e as vagas (19 testes)
config/          haproxy-a.cfg (o site A, as células), rota.map, haproxy-b.cfg, fixo.cfg, toxiproxy.json, Corefile
db/              01-schema.sql (os limites e os 1.120 clientes), 02-replicacao.sh, no.sh (o papel de cada nó), pitr.sh (o cofre)
```

**Uma imagem só** (`Dockerfile`: `mcr.microsoft.com/dotnet/sdk:10.0` → `aspnet:10.0`) com a API, a bolsa e o painel; o `docker-compose.yml` escolhe qual roda em cada contêiner. O HAProxy, o Toxiproxy, o PostgreSQL e o CoreDNS são imagens prontas.

## O que instalar

| Ferramenta | Para quê | Conferir |
|---|---|---|
| **Docker** (Docker Desktop no Mac e no Windows) | subir a Boleta com as peças de verdade | `docker info` |
| **.NET 10 SDK**, opcional | rodar os testes e o plano B, sem Docker (`./local.sh`) | `dotnet --version` (10.x) |
| um terminal **bash** | os scripts (`.sh`) | `bash --version` |

- **Mac e Linux:** o terminal de sempre.
- **Windows:** use o **WSL 2** (Ubuntu), com o Docker Desktop integrado ao WSL (*Settings → Resources → WSL integration*), e clone o repositório **dentro** do WSL.

## Subir e parar

Pré-requisito: o Docker no ar e a porta **8085** livre (os scripts recusam subir se ela estiver ocupada).

```bash
./subir.sh                 # constrói a imagem do .NET (na primeira vez) e sobe tudo; abre o painel
NAO_ABRIR=1 ./subir.sh     # o mesmo, sem abrir o navegador
./parar.sh                 # para tudo e apaga os contêineres, as redes e os volumes: o banco volta ao estado inicial
```

**A primeira subida precisa de uma rede sem bloqueio:** ela baixa as imagens do .NET (~1,7 GB) e as do HAProxy, Toxiproxy, PostgreSQL e CoreDNS, e o `dotnet publish` baixa os pacotes do NuGet (Npgsql e Dapper).

**Para olhar o banco por dentro** (fora das demonstrações): `docker compose -p boleta --profile estudo up -d banco-estudo` abre o PostgreSQL do site A em `127.0.0.1:15432` (usuário, senha e banco: `boleta`), direto, sem o Toxiproxy. O `./parar.sh` o derruba junto.

### Plano B, sem Docker

```bash
./local.sh                 # precisa só do .NET 10 SDK; o painel abre em http://localhost:8085. Ctrl+C para parar.
```

A mesma Boleta num processo só: as instâncias, a bolsa e o painel são o mesmo código; o PostgreSQL é um banco **simulado em memória** com as mesmas idas e voltas (1 ms em cada sentido), a linha do limite como uma trava do UPDATE ao fim do COMMIT, a replicação com a latência da distância, o arquivo de WAL e o PITR; o HAProxy e o endereço fixo são um load balancer em C# com os mesmos checks e prazos; o DNS é uma tabela em memória. As outras peças usam `127.0.0.1`, portas 185xx. Diferenças: a CPU não é limitada por instância (o que limita são as vagas); a "instância maior" reinicia em ~0,3 s; o PITR é instantâneo (não há arquivo para ler).

## O painel

- **No alto:** a versão dos slides (**v1** a **v6**: cada uma liga as decisões até ela, sem mexer nas falhas), a **carga contínua** (ligar e desligar; 60, 120, 150 ou 200 ordens/s: varejo 60%, assessorias 25%, robôs 15%, e 10 consultas à carteira por segundo) e **Zerar tudo** (desliga a carga, desfaz as falhas, devolve as instâncias a 1 vCPU, refaz o banco se preciso, zera os limites e volta ao v1).
- **O diagrama:** os clientes, a entrada (um endereço só, o DNS ou o endereço fixo), o site A (o load balancer, as 8 instâncias com a barra de utilização e as ordens/s de cada uma, o pg-a), a bolsa, o site B (o load balancer, apib1 e apib2, o pg-b) e o link entre os sites (síncrona ou assíncrona, a distância e o atraso do standby). Na faixa de baixo, o cofre do PITR e a cópia restaurada (v5) e o que fica só no desenho. Verde: funciona; amarelo: lento ou cheio; vermelho: falha.
- **Os gráficos:** a vazão (aceitas e recusadas por segundo) e o tempo da ordem (p95 e p50, do clique à confirmação), dos últimos 60 s. Embaixo da vazão, o motivo das recusas (sem vaga, sem servidor, timeout).
- **Os resultados:** um quadro por demonstração, com os números medidos. **O que as peças contam:** o registro de cada ação e de cada mudança (quem saiu da roda e quanto tempo depois, a troca do DNS, a promoção).

| Versão | O que liga |
|---|---|
| v1 | 3 instâncias com **cotas**, um banco, um site; check raso |
| v2 | **N+1** (4 instâncias) e o **standby** no site B (assíncrono, 400 km) |
| v3 | **check L7**, o **segundo site** e o **endereço fixo** |
| v4 | o standby **síncrono perto** (30 km) |
| v5 | o **backup com PITR** (o cofre); o warm standby em outra região, só no desenho |
| v6 | as **células** (6 instâncias: robôs, varejo e assessorias, duas cada) |

## As demonstrações (o que cada botão faz e o que aparece)

### 1.6 · A abertura do pregão

- **Zerar tudo**: o ponto de partida (v1).
- **Limite numa linha**: cada ordem faz o `UPDATE limite SET usado = usado + @v WHERE id = 1 AND usado + @v <= total` na mesma linha (e o limite do cliente). O painel mede a vazão máxima com **1, 2, 4 e 8 instâncias** (carga fechada: 1,5 cliente por vaga, 2 s de aquecimento, 5 s de medida). A curva achata: a trava da linha vale do UPDATE até o fim do COMMIT, e só uma ordem por vez passa por ela (a lei de Amdahl e a USL na prática).
- **Cotas**: cada instância reserva um **lote** de 2% do limite total num UPDATE só e consome o lote na memória; volta à linha só quando o lote acaba. O limite total continua respeitado (o banco nunca entrega mais lote do que sobra). A curva sobe quase reta.
- **Instância maior**: uma instância só (api1), de 1, 2, 4 e 8 vCPU, no modo atual (numa linha ou cotas). Trocar o tamanho **reinicia** a instância: o painel mede o tempo fora (do clique até a primeira ordem aceita). Mais CPU ajuda até o teto da linha.
- **com o limite: numa linha | cotas** (o seletor ao lado de **Instância maior**): o modo do limite agora, em vermelho (numa linha) ou verde (cotas). A **Instância maior** mede nesse modo; a carga contínua também usa.
- **na roda agora (para a carga contínua): 1 2 4 8**: quantas instâncias estão na roda, para mostrar ao vivo com a carga contínua.

### 2.4 · Perder uma instância na abertura

- **N justas**: 3 instâncias e a carga da abertura, **150 ordens/s**: as 3 dão conta (as vagas ~65 a 75% ocupadas), 2 não (cada instância dá ~60 ordens/s com as 4 vagas).
- **Derrubar uma instância**: `docker kill` na última da roda. As 2 que sobram não dão conta: aparecem os **503 "sem vaga"** e o p95 sobe. (Clique de novo para ela voltar.)
- **N+1**: a que caiu volta e entra mais uma (4 na roda, ~60% cada). **Derrubar uma instância** de novo: as 3 que sobram seguram (~75%), sem erros (o p95 sobe só no primeiro segundo).

### 3.6 · O roteador travado e a troca de site

- **Check raso**: o HAProxy só abre a porta.
- **Travar uma instância**: a api2 aceita a conexão e não responde (nem o `/health`). Com o check raso, ela **fica na roda**: um quarto das ordens espera 4 s e volta **504**.
- **Check L7**: `GET /health`. A api2 **sai da roda** em ~4 s (2 checks perdidos); o registro mostra o tempo.
- **Check profundo** e **Bolsa oscila**: o check testa a sessão com a bolsa (0,5 s); a bolsa passa a responder em 1 a 2 s. **Todas as instâncias saem da roda juntas**: o HAProxy responde **503** para tudo, até a **carteira**, que nem usa a bolsa. Voltar ao **Check L7** com a bolsa oscilando: as instâncias ficam, a carteira volta; as ordens sofrem (cada uma segura a vaga esperando a bolsa), mas o site não cai inteiro. O "fail-open" (manter todas quando todas falham) **não vem pronto no HAProxy**: fica no desenho.
- **Derrubar o site A**, com o cliente chegando por **DNS com TTL 30 s** ou por **Endereço fixo**: a entrada do site A vira um buraco negro (aceita a conexão e não responde). O **relógio da troca** mostra, para cada cliente, quando a primeira ordem foi aceita no site B. Pelo DNS: o "GSLB" (o painel) sonda o site A a cada 1 s e troca a resposta em ~3 s, mas cada um dos 5 clientes só pergunta de novo quando a resposta guardada vence (o TTL). Pelo endereço fixo: o HAProxy na frente dos dois sites tira o A em ~4 s, e o cliente não muda nada. Clique de novo para o site A voltar (o failback).

### 4.4 · Derrubar o primário

- **Assíncrona**: a replicação a 400 km (~4 ms de ida e volta), sem esperar o standby.
- **Derrubar o primário**: o **link entre os sites cai 3 s antes** (num desastre, a rede costuma ir primeiro) e o pg-a morre de uma vez (`docker kill`). O painel guarda os ids de todas as ordens **confirmadas** no último minuto.
- **Promover o standby**: `pg_promote()` no pg-b, **por decisão do operador** (não há promoção automática, e o pg-a só volta refeito como standby: nunca dois primários). O painel conta quantas confirmadas **não estão** no novo primário: o **RPO** medido.
- **Síncrona 30 km** e **Síncrona 400 km**: `synchronous_standby_names = '*'` (por `ALTER SYSTEM` e reload). A tabela mostra o p50 e o p95 da ordem e do COMMIT em cada configuração. Derrubar e promover de novo: **nenhuma** confirmada some; as ordens dos 3 s sem link esperam o standby e voltam **sem confirmação** (504).
- **Voltar ao início**: o primário de volta no site A (failback planejado) e um standby novo no B, refeito a partir do primário (`pg_basebackup`).

A regra: **~1 ms de ida e volta a cada 100 km** (a luz na fibra anda ~200 km por ms). Síncrona, cada COMMIT paga essa ida e volta.

### 5.7 · O apagamento

- **Apagar as ordens do dia**: `DELETE FROM ordens WHERE dia = current_date` no primário. O painel mede em quanto tempo o standby **aplicou o apagamento**: a réplica não é backup, ela copia o erro. Os cilindros do pg-a e do pg-b mostram, ao vivo, quantas ordens de hoje cada um guarda: os dois caem juntos (e voltam a subir só com as ordens novas); em Resultados, "antes → depois" do primário e do standby.
- **Restaurar até antes do apagamento**: o cofre sobe uma cópia a partir do **backup base** (tirado na subida) e do **WAL arquivado**, até 1 s antes do DELETE (`recovery_target_time`). Aparecem as ordens de volta, o **RTO** (do clique à cópia respondendo) e o **RPO** (as ordens do último segundo, que ficaram de fora). **Restaurar até o DELETE, pelo WAL** é o PITR sem perda: o cofre procura a transação do DELETE no WAL arquivado (`pg_waldump`, só na janela do incidente) e restaura até logo antes dela (`recovery_target_xid`, `recovery_target_inclusive = false`); o RPO dá 0. **Devolver as ordens à produção** copia da cópia restaurada para o primário só as ordens que faltam (as novas, que chegaram depois do apagamento, ficam); o standby recebe essa volta pelo WAL, como qualquer gravação. **Descartar a cópia** apaga a cópia restaurada.

### 6.4 · O robô que derruba todos

- **Sem células**: 6 instâncias, todos os clientes dividem as mesmas.
- **Robô inunda**: o robo-07 manda **+400 ordens/s**. As ordens dele disputam a linha do limite do próprio cliente (o mesmo cliente, a mesma linha) e cada uma segura a vaga esperando a vez: as vagas de **todas** as instâncias acabam, e o varejo e as assessorias sofrem junto.
- **Com células**: o roteador (o mapa do HAProxy) manda robôs para api1-api2, varejo para api3-api4 e assessorias para api5-api6. Só a célula dos robôs sofre. O banco continua um só: os picos que sobram no varejo vêm dele. (O shuffle sharding fica no desenho.)

## Os números medidos

Num MacBook (Apple Silicon) com Docker Desktop; o plano B no mesmo Mac. Carga contínua de 120 ordens/s, salvo onde diz outra coisa. Os números variam de uma rodada para outra (10 a 20%); a forma não muda.

| Demonstração | Docker | Plano B (sem Docker) |
|---|---|---|
| Subir | **15 s** construindo a imagem (com as imagens base já baixadas); **6 s** depois | **3 s** (já compilado) |
| Ordem, carga normal | p50 **9–10 ms**, p95 **11–20 ms**; COMMIT p50 **3 ms** | p50 **10–11 ms**, p95 **12–13 ms** |
| **1.6** limite numa linha, 1/2/4/8 instâncias | **62 / 80 / 90 / 99** ordens/s (p95 116 ms → **1,0 s**) | **63 / 123 / 123 / 136** ordens/s (p95 112 → 458 ms) |
| **1.6** cotas, 1/2/4/8 instâncias | **56 / 109 / 234 / 479** ordens/s (p95 ~140–190 ms) | **64 / 128 / 257 / 514** ordens/s (p95 ~120 ms) |
| **1.6** instância maior (numa linha), 1/2/4/8 vCPU | **60 / 116 / 116 / 115** ordens/s; fora do ar **0,6–0,7 s** a cada troca | **63 / 123 / 139 / 139**; fora **0,4 s** |
| **1.6** instância maior (cotas), 1/2/4/8 vCPU | **65 / 126 / 258 / 510** ordens/s | **64 / 127 / 256 / 513** |
| **2.4** N justas (3), 150 ordens/s | **145** ok/s, 0 erros, p95 35 ms, vagas **66%** | 155 ok/s, 0 erros, vagas 71% |
| **2.4** derrubar uma (2 de 3) | **129** ok/s, **21/s sem vaga** (~14%), p95 **1,2 s** no primeiro segundo e ~250 ms depois, vagas **100%** | 129 ok/s, 27/s sem vaga, p95 ~260 ms |
| **2.4** N+1 (4) → derrubar uma (3 de 4) | 152 → **150** ok/s, **0 erros**; p95 1 s só no primeiro segundo, depois 34 ms; vagas 63% → **74%** | 147 → 150 ok/s, 0 erros; vagas 64% → 78% |
| **3.6** check raso + instância travada | **29/s timeout** (504 em 4 s): um quarto das ordens | 31/s timeout |
| **3.6** check L7 | a travada **sai da roda em 3,9 s** | 3,5 s |
| **3.6** check profundo + bolsa oscila | **todas saem em 2,2–3,2 s**; 503 para tudo, **até a carteira** (0 ok/s) | todas em 2,2–2,5 s; carteira 0 ok/s |
| **3.6** check L7 + bolsa oscila | ficam todas; carteira **11 ok/s, 0 erros**; ordens ~11 ok/s (as vagas presas na bolsa) | carteira 11 ok/s; ordens 10 ok/s |
| **3.6** site A cai, DNS com TTL 30 s | o DNS troca em **3 s**; os 5 clientes chegam ao site B em **4,2 / 10,1 / 16 / 22,2 / 33,1 s** | 3 s; 4 / 10,1 / 16,1 / 22,3 / 33,1 s |
| **3.6** site A cai, endereço fixo | detecta em **3,3–3,6 s**; primeira ordem no B em **4,6–4,7 s** (1 falha) | 3,5 s; 4,6 s |
| **4.4** assíncrona 400 km, link cai 3 s antes | **360** confirmadas sumiram (de ~2.000 a 6.700 no último minuto); promover **0,1 s** | 339 |
| **4.4** síncrona 400 km, mesma queda | **0** sumiram | 0 |
| **4.4** COMMIT p50 / ordem p50 | assíncrona 400 km: **3,0 / 9,2 ms**; síncrona 30 km: **3,3 / 9,8 ms**; síncrona 400 km: **8,4–8,7 / 14,6–15,2 ms** | assíncrona: 0 / 10,7 ms; síncrona 30 km: 0,3 / 10,9; síncrona 400 km: 3,8 / 14,4 ms |
| **4.4** voltar ao início (failback + standby novo) | **4 s** | instantâneo |
| **5.7** apagar as ordens do dia | ~45 mil apagadas; o standby aplicou em **13 ms** | 2 ms |
| **5.7** restaurar até 1 s antes | **RTO 1,3–1,9 s**; voltaram todas menos as do último segundo (**RPO ~110–145 ordens**) | RTO ~0 s; 118 ordens |
| **5.7** restaurar até o DELETE, pelo WAL | **RTO 3,4–4,3 s**; voltaram todas (**RPO 0**) | — |
| **6.4** sem células, robô inunda (+400/s) | varejo **31 ok/s, 51/s recusadas**, assessorias 12 ok/s e 23/s recusadas (p95 ~500 ms) | varejo 47 ok/s, 21/s recusadas |
| **6.4** com células, robô inunda | varejo **70–72 ok/s, 0 erros** (p95 12–28 ms); assessorias 30–34 ok/s, 0 erros; só os robôs recusados | varejo 75 ok/s, 0 erros |

Sobre os números:

- **1.6:** a trava da linha vale do UPDATE até o fim do COMMIT (~7 ms com o caminho até o banco): ~115 ordens/s é o teto, com quantas instâncias for. Com 8 instâncias, a disputa pela linha ainda piora a vazão e o p95 (mais gente na fila da mesma trava). As cotas crescem quase em linha reta: o limite total só é tocado uma vez a cada lote. No plano B, a mesma forma, com o teto um pouco mais alto (~125–140).
- **2.4:** a utilização é a das vagas (4 por vCPU). Cada instância dá ~60 ordens/s; 150 ordens/s precisam de 3, e com 2 sobram ~20 ordens/s sem vaga. Com 4, perder uma não muda nada para o cliente.
- **4.4:** com o link e o primário caindo juntos, a assíncrona perde só o que estava no caminho (2 a 4 ordens a 120/s, medido): pouco para se ver no painel. Por isso o link cai 3 s antes: a assíncrona perde ~3 s de ordens, a síncrona nenhuma (e as ordens desses 3 s voltam sem confirmação). A 30 km, a distância some na rede do Docker (~0,3 ms).
- **No plano B**, o COMMIT simulado não tem disco: o que conta é a diferença (a síncrona a 400 km paga ~4 ms a mais).

## O que é simulado

- **A bolsa** é uma API que aceita a ordem em ~50 ms (não é a B3, nem o protocolo FIX).
- **A distância** é latência do Toxiproxy (km/200 ms em cada sentido; abaixo de 1 ms, como os 30 km, o Toxiproxy não atrasa nada e fica a rede do Docker, ~0,3 ms de ida e volta, medida).
- **A queda do site A** é a entrada dele virando um buraco negro (o Toxiproxy aceita a conexão e não responde); as instâncias e o banco do site A continuam no ar.
- **O GSLB por DNS** é o próprio painel: sonda o site A a cada 1 s e, com 2 falhas, reescreve a zona do CoreDNS para o site B.
- **O endereço fixo** é um HAProxy na frente dos dois sites (simula o anycast, sem BGP).
- **A promoção** é um botão (`pg_promote()`): na Boleta, promover é decisão do operador.
- **"A instância maior"** é `docker update --cpus` com a instância parada (a vaga acompanha a CPU: 4 por vCPU). Um contêiner reinicia em menos de 1 s; trocar o tamanho de uma VM na nuvem leva minutos.
- **O PITR** restaura um banco pequeno (dezenas de milhares de ordens): o RTO medido é de segundos. Num banco de verdade, copiar o backup base e ler o WAL leva de minutos a horas: o RTO real se mede no ensaio de restauração.

## O que o desenho mostra e a demonstração não roda

- **O fail-open** do load balancer (quando todas as instâncias falham no check, manter todas na roda em vez de tirar todas): o HAProxy não faz isso pronto. O 3.6 mostra o problema (todas saem juntas); a solução fica no desenho.
- **O backup imutável e fora da rede** (o cofre que nem o administrador apaga, e que o atacante não alcança): o cofre da demonstração é um volume comum.
- **O warm standby em outra região** (v5): só no desenho.
- **O anycast** (o mesmo endereço anunciado de vários lugares por BGP): o endereço fixo da demonstração é um HAProxy só.
- **Para quem quiser ir além:** o **split-brain** (dois primários ao mesmo tempo; a demonstração não deixa acontecer: o primário velho só volta refeito como standby) e o **sharding** do banco (as células da demonstração dividem as instâncias, mas o banco continua um só). O **shuffle sharding** também fica no desenho.

## Se algo der errado

- **"A porta 8085 já está em uso":** a Boleta já está no ar (no Docker ou no plano B). `./parar.sh` para o Docker; o plano B para com Ctrl+C.
- **Um botão diz "espere: … ainda está rodando":** uma medida longa está em andamento (a curva do 1.6, a instância maior, voltar ao início, a restauração). O selo laranja no alto mostra o progresso.
- **Os números ficaram estranhos depois de várias demonstrações:** **Zerar tudo** (no alto). Se ainda assim não voltar, `./parar.sh` e `./subir.sh` (o banco volta ao estado inicial).
- **O painel não abre depois do `./subir.sh`:** `docker compose -p boleta logs painel pg-a api1`.

## Os testes

```bash
dotnet test Boleta.slnx
```

19 testes (xUnit), sem Docker: as cotas nunca passam do limite total, nem com 8 instâncias em paralelo; o último lote é parcial e a ordem que não cabe é recusada; a linha única também respeita o total; o roteador de células manda cada cliente para a célula certa, as células não se sobrepõem e o `config/haproxy-a.cfg` tem as mesmas células; a assíncrona perde as confirmadas que não chegaram ao standby e a síncrona não perde nenhuma (a contagem do 4.4); a síncrona paga a distância em cada COMMIT; o PITR traz de volta o que o DELETE apagou e o standby copiou; sem vaga no prazo, a ordem é recusada.
