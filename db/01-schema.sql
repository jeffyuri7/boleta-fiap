-- A Boleta: o limite de risco total da corretora (uma linha só), o limite de cada cliente (uma linha por cliente) e as ordens.
-- Os valores são em centavos (bigint). Roda uma vez, na criação do primário (pg-a); o standby recebe tudo pela replicação.

-- 1.5 · a linha que toda ordem disputa (sem as cotas): UPDATE limite SET usado = usado + v WHERE id = 1 AND usado + v <= total
CREATE TABLE limite (
  id     int PRIMARY KEY,
  total  bigint NOT NULL,
  usado  bigint NOT NULL DEFAULT 0
);
INSERT INTO limite (id, total) VALUES (1, 5000000000000);   -- R$ 50 bilhões

-- o limite de cada cliente: uma linha por cliente, sem disputa (cada ordem toca a linha do próprio cliente)
CREATE TABLE limite_cliente (
  cliente text PRIMARY KEY,
  tipo    text NOT NULL,
  total   bigint NOT NULL,
  usado   bigint NOT NULL DEFAULT 0
);
INSERT INTO limite_cliente (cliente, tipo, total)
  SELECT 'varejo-' || lpad(i::text, 4, '0'), 'varejo', 50000000000 FROM generate_series(1, 1000) i;      -- R$ 500 milhões
INSERT INTO limite_cliente (cliente, tipo, total)
  SELECT 'assessoria-' || lpad(i::text, 3, '0'), 'assessoria', 500000000000 FROM generate_series(1, 100) i;
INSERT INTO limite_cliente (cliente, tipo, total)
  SELECT 'robo-' || lpad(i::text, 2, '0'), 'robo', 500000000000 FROM generate_series(1, 20) i;

-- as ordens: o id vem da instância (o painel guarda os ids confirmados e confere depois quais existem)
CREATE TABLE ordens (
  id         uuid PRIMARY KEY,
  cliente    text NOT NULL,
  tipo       text NOT NULL,
  ativo      text NOT NULL,
  lado       text NOT NULL,
  qtd        int NOT NULL,
  preco      bigint NOT NULL,
  valor      bigint NOT NULL,
  instancia  text NOT NULL,
  status     text NOT NULL DEFAULT 'aceita',
  criada_em  timestamptz NOT NULL DEFAULT clock_timestamp(),
  dia        date NOT NULL DEFAULT current_date
);
CREATE INDEX ordens_dia ON ordens (dia);

-- a replicação (o standby no site B) e o backup base (o PITR) entram com este usuário
CREATE ROLE replicador WITH REPLICATION LOGIN PASSWORD 'replicador';
