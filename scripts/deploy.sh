#!/usr/bin/env bash
set -Eeuo pipefail
cd "$(dirname "$0")/.."
release=${1:-}
[[ "$release" =~ ^[a-f0-9]{40}$ ]] || { printf '%s\n' 'Supply the validated 40-character commit SHA.' >&2; exit 2; }
[[ -r .env.production ]] || { printf '%s\n' 'Missing .env.production.' >&2; exit 2; }
umask 077
mkdir -p .deployment
exec 9>.deployment/lock
flock -n 9 || { printf '%s\n' 'Another deployment is active.' >&2; exit 1; }
export RELEASE_SHA="$release"
compose=(docker compose --env-file .env.production -f docker-compose.production.yml)
services=(postgres api worker web)
if [[ -f .deployment/enable-public-demo ]]; then
  compose+=(-f docker-compose.production.demo.yml)
  services+=(receiver)
fi
backup_dir=${HOOKRELAY_BACKUP_DIR:-/var/backups/hookrelay}
previous="$(cat .deployment/current 2>/dev/null || true)"
# Application processes use only one schema during migrations. The backup is
# kept even if migration or verification fails.
"${compose[@]}" config -q
"${compose[@]}" pull "${services[@]}"
"${compose[@]}" up -d --wait postgres
HOOKRELAY_COMPOSE_MODE=production scripts/backup.sh "$backup_dir"
"${compose[@]}" stop web api worker
"${compose[@]}" run --rm --no-deps api --migrate
"${compose[@]}" up -d --remove-orphans --wait --wait-timeout 150
"${compose[@]}" exec -T api /usr/local/bin/hookrelay-health /health/ready
site_host="$("${compose[@]}" config --format json | jq -er '.services.web.environment.SITE_ADDRESS')"
for attempt in {1..12}; do
  if curl -fsS --max-time 8 "https://$site_host/health/ready" >/dev/null; then
    printf '%s\n' "$release" > .deployment/current
    [[ -z "$previous" ]] || printf '%s\n' "$previous" > .deployment/previous
    printf 'Verified release %s\n' "$release"
    exit 0
  fi
  sleep 5
done
printf '%s\n' 'Public HTTPS readiness did not succeed. Keep the database backup and follow the rollback runbook.' >&2
exit 1
