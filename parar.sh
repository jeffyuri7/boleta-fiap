#!/usr/bin/env bash
# Para a Boleta e apaga os contêineres, as redes e os volumes (os bancos, o WAL arquivado, o backup base, o DNS):
# a próxima subida começa do zero.
cd "$(dirname "$0")" && docker compose -p boleta down -v --remove-orphans
