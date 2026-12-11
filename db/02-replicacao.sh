#!/bin/sh
# O standby e o backup base usam o protocolo de replicação: o pg_hba.conf precisa deixar (o padrão da imagem só libera "all").
echo "host replication replicador all scram-sha-256" >> "$PGDATA/pg_hba.conf"
