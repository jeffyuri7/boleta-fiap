#!/usr/bin/env bash
# Plano B, sem Docker: a Boleta inteira num processo só, com o banco em memória (precisa só do .NET 10 SDK).
# O painel abre em http://localhost:8085 (as outras peças usam 127.0.0.1, portas 185xx). Ctrl+C para parar.
# NAO_ABRIR=1 ./local.sh  →  não abre o navegador.
set -euo pipefail
cd "$(dirname "$0")"
if lsof -nP -iTCP:8085 -sTCP:LISTEN >/dev/null 2>&1; then
  echo "A porta 8085 já está em uso (a Boleta no Docker? rode ./parar.sh). Quem está nela:"
  lsof -nP -iTCP:8085 -sTCP:LISTEN
  exit 1
fi
(for _ in $(seq 1 60); do curl -fs http://localhost:8085/estado >/dev/null 2>&1 && break; sleep 1; done
 [ "${NAO_ABRIR:-}" = 1 ] || open http://localhost:8085 2>/dev/null || true) &
exec dotnet run --project src/Boleta.Local -c Release
