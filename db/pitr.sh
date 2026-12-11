#!/bin/sh
# O cofre do PITR (5.3, 5.7): o backup base (pg_basebackup) e, quando o painel pede, a restauração até uma hora (o PITR).
#   Ao subir, sem /controle/pitr.alvo: garante o backup base em /backup/base (se não existe, ou se /controle/pitr.novo-base
#     existe, tira um do primário cujo endereço está em /controle/pitr.origem) e fica parado, esperando.
#   Ao subir, com /controle/pitr.alvo (a hora, em UTC): copia o backup base, lê o WAL arquivado (/arquivo) até essa hora
#     (recovery_target_time) e sobe um PostgreSQL com o resultado. O painel mede quanto tempo isso levou (o RTO).
#   Com /controle/pitr.alvo = "delete <timeline> <lsn antes> <lsn depois> <tablespace/banco/arquivo da tabela>": antes, procura
#     o DELETE no WAL arquivado (pg_waldump, só na janela do incidente: a última transação que apagou linhas da tabela) e
#     restaura até logo antes dela (recovery_target_xid, inclusive = false): nenhuma ordem confirmada fica de fora.
set -e
mkdir -p /controle /backup /arquivo
chown postgres:postgres /backup /arquivo
ORIGEM=$(cat /controle/pitr.origem 2>/dev/null || echo 10.85.9.40)

if [ ! -f /controle/pitr.alvo ]; then
  if [ -f /controle/pitr.novo-base ] || [ ! -s /backup/base/PG_VERSION ]; then
    echo "pitr: tirando o backup base de $ORIGEM"
    until rm -rf /backup/base && mkdir -p /backup/base && chown postgres:postgres /backup/base && chmod 700 /backup/base &&
          su-exec postgres env PGPASSWORD=replicador pg_basebackup -h "$ORIGEM" -p 5432 -U replicador -D /backup/base -X fetch -c fast; do
      echo "pitr: o primário ainda não respondeu; de novo em 2 s"; sleep 2
    done
    rm -f /controle/pitr.novo-base
    date -u +"%Y-%m-%d %H:%M:%S" > /controle/pitr.base-em
  fi
  echo "pitr: backup base pronto ($(cat /controle/pitr.base-em 2>/dev/null)); esperando o pedido de restauração"
  echo "parado" > /controle/pitr.estado
  trap 'exit 0' TERM INT
  while true; do sleep 1; done
fi

ALVO=$(cat /controle/pitr.alvo)
rm -f /controle/pitr.achado
case "$ALVO" in
  delete\ *)
    set -- $ALVO
    echo "procurando o DELETE no WAL arquivado (pg_waldump)" > /controle/pitr.estado
    ACHADO=$(pg_waldump -p /arquivo -t "$2" -s "$3" -e "$4" --relation="$5" --rmgr=Heap 2>/dev/null |
      awk '/desc: DELETE/ { for (i = 1; i <= NF; i++) if ($i == "tx:") { t = $(i+1); sub(",", "", t) } n[t]++; u = t }
           END { if (u != "") print u, n[u] }' || true)
    if [ -z "$ACHADO" ]; then echo "não achei o DELETE no WAL arquivado" > /controle/pitr.estado; echo "pitr: não achei o DELETE"; exit 1; fi
    TX=${ACHADO%% *}
    echo "$ACHADO" > /controle/pitr.achado
    echo "pitr: o DELETE é a transação $TX (${ACHADO#* } linhas); restaurando até logo antes dela"
    ALVO_CONF="recovery_target_xid = '$TX'
recovery_target_inclusive = false"
    ;;
  *)
    echo "pitr: restaurando até $ALVO (UTC)"
    ALVO_CONF="recovery_target_time = '$ALVO+00'"
    ;;
esac
echo "copiando o backup base" > /controle/pitr.estado
mkdir -p "$PGDATA"
rm -rf "$PGDATA"/*
cp -a /backup/base/. "$PGDATA/"
chown -R postgres:postgres "$PGDATA"
chmod 700 "$PGDATA"
sed -i '/^primary_conninfo/d;/^restore_command/d;/^recovery_target/d;/^synchronous_standby_names/d' "$PGDATA/postgresql.auto.conf"
cat >> "$PGDATA/postgresql.auto.conf" <<EOT
restore_command = 'cp /arquivo/%f %p'
$ALVO_CONF
recovery_target_action = 'promote'
recovery_target_timeline = 'latest'
EOT
rm -f "$PGDATA/standby.signal"
su-exec postgres touch "$PGDATA/recovery.signal"
echo "lendo o WAL arquivado" > /controle/pitr.estado
exec docker-entrypoint.sh postgres -c listen_addresses='*' -c archive_mode=off -c synchronous_standby_names='' -c max_connections=500 -c max_wal_senders=10
