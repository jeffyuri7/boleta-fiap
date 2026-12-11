#!/usr/bin/env bash
# Sobe a Boleta (.NET 10) com Docker: os dois sites (HAProxy e as instâncias), a bolsa simulada, o PostgreSQL primário e o
# standby (replicação de streaming pelo Toxiproxy), o cofre do PITR, o endereço fixo, o CoreDNS, e abre o painel.
# A primeira vez constrói a imagem (precisa baixar as imagens do .NET e os pacotes do NuGet: use uma rede sem bloqueio).
# NAO_ABRIR=1 ./subir.sh  →  não abre o navegador.
set -euo pipefail
cd "$(dirname "$0")"
docker info >/dev/null 2>&1 || { echo "O Docker não está rodando. Abra o Docker Desktop e tente de novo (ou use o plano B: ./local.sh)."; exit 1; }
if ! docker compose -p boleta ps -q painel 2>/dev/null | grep -q . && lsof -nP -iTCP:8085 -sTCP:LISTEN >/dev/null 2>&1; then
  echo "A porta 8085 já está em uso (o plano B da Boleta, ./local.sh, ou outro programa). Pare o outro antes:"
  lsof -nP -iTCP:8085 -sTCP:LISTEN
  exit 1
fi
inicio=$(date +%s)
docker compose -p boleta up -d --build
echo -n "Esperando o painel"
for _ in $(seq 1 120); do
  if curl -fs http://localhost:8085/estado 2>/dev/null | grep -q '"inst"'; then echo " pronto."; break; fi
  echo -n "."; sleep 1
done
curl -fs http://localhost:8085/estado >/dev/null || { echo; echo "O painel não respondeu. Veja: docker compose -p boleta logs painel pg-a api1"; exit 1; }
echo "Painel: http://localhost:8085   (subiu em $(( $(date +%s) - inicio )) s)"
[ "${NAO_ABRIR:-}" = 1 ] || open http://localhost:8085 2>/dev/null || true
