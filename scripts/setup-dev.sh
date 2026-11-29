#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
if [[ -e .env ]]; then
  printf '%s\n' '.env already exists. Reusing its database and demo credentials.'
  exit 0
fi
umask 077
printf 'POSTGRES_PASSWORD=%s\nDEMO_SIGNING_SECRET=%s\nDEMO_CONTROL_SECRET=%s\nGRAFANA_ADMIN_PASSWORD=%s\n' \
  "$(openssl rand -hex 24)" "$(openssl rand -hex 32)" "$(openssl rand -hex 32)" "$(openssl rand -hex 24)" > .env
printf '%s\n' 'Created .env. Start with docker compose up --build.'
