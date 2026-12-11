#!/bin/sh
# Um nó do PostgreSQL da Boleta (pg-a, no site A, e pg-b, no site B). O papel vem do volume de controle, que o painel escreve:
#   /controle/<nome>.papel = "primario"                 → sobe como primário (na primeira vez, o entrypoint oficial cria o banco)
#                          = "standby:<host>:<porta>"   → sobe como standby, recebendo o WAL desse endereço (o Toxiproxy do link)
#   /controle/<nome>.refazer (existe)                    → apaga os dados e refaz o nó a partir da origem (pg_basebackup)
# Depois, entrega ao entrypoint oficial da imagem (que roda o postgres como PID 1: o "docker kill" é uma queda de verdade).
set -e
NOME=${NOME:?}
PAPEL_ARQ="/controle/$NOME.papel"
mkdir -p /controle /arquivo
chown postgres:postgres /arquivo
[ -f "$PAPEL_ARQ" ] || echo "${PAPEL_INICIAL:-primario}" > "$PAPEL_ARQ"
PAPEL=$(cat "$PAPEL_ARQ")
echo "[$NOME] papel: $PAPEL"

case "$PAPEL" in
  standby:*)
    ORIGEM=${PAPEL#standby:}
    HOST=${ORIGEM%:*}
    PORTA=${ORIGEM##*:}
    if [ -f "/controle/$NOME.refazer" ] || [ ! -s "$PGDATA/PG_VERSION" ]; then
      echo "[$NOME] refazendo a partir de $HOST:$PORTA (pg_basebackup)"
      mkdir -p "$PGDATA"
      until rm -rf "$PGDATA"/* && chown postgres:postgres "$PGDATA" && chmod 700 "$PGDATA" &&
            su-exec postgres env PGPASSWORD=replicador pg_basebackup -h "$HOST" -p "$PORTA" -U replicador -D "$PGDATA" -X stream -c fast; do
        echo "[$NOME] a origem ainda não respondeu; de novo em 1 s"; sleep 1
      done
      rm -f "/controle/$NOME.refazer"
    fi
    sed -i '/^primary_conninfo/d;/^primary_slot_name/d;/^restore_command/d;/^recovery_target/d' "$PGDATA/postgresql.auto.conf"
    echo "primary_conninfo = 'host=$HOST port=$PORTA user=replicador password=replicador application_name=$NOME'" >> "$PGDATA/postgresql.auto.conf"
    su-exec postgres touch "$PGDATA/standby.signal"
    ;;
  primario)
    if [ -s "$PGDATA/PG_VERSION" ]; then
      rm -f "$PGDATA/standby.signal" "$PGDATA/recovery.signal"
      sed -i '/^primary_conninfo/d' "$PGDATA/postgresql.auto.conf"
    fi
    ;;
esac
echo "$(date +%s) no ar como $PAPEL" > "/controle/$NOME.subiu"
exec docker-entrypoint.sh postgres "$@"
