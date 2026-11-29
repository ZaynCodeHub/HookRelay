#!/usr/bin/env bash
set -Eeuo pipefail
archive=${1:?Supply a local PostgreSQL backup file}
archive=$(realpath "$archive")
if [[ -r "$archive.sha256" ]]; then
  (cd "$(dirname "$archive")"; sha256sum --check "$(basename "$archive").sha256")
fi
name="hookrelay-restore-$(date -u +%s)-$$"
restore_secret=$(openssl rand -hex 24)
trap 'docker rm -f -v "$name" >/dev/null 2>&1 || true' EXIT
docker run -d --name "$name" --network none --env "POSTGRES_PASSWORD=$restore_secret" postgres:17-alpine >/dev/null
for attempt in {1..45}; do
  if docker exec "$name" pg_isready -U postgres -h 127.0.0.1 >/dev/null 2>&1; then
    break
  fi
  [[ "$attempt" != 45 ]] || { printf '%s\n' 'Restore instance did not become ready.' >&2; exit 1; }
  sleep 1
done
docker exec "$name" createdb -U postgres hookrelay_restore
docker exec -i "$name" pg_restore -U postgres --dbname hookrelay_restore --no-owner --no-privileges --exit-on-error < "$archive"
docker exec "$name" psql -U postgres -d hookrelay_restore -v ON_ERROR_STOP=1 \
  -c 'SELECT count(*) AS public_tables FROM pg_catalog.pg_tables WHERE schemaname = current_schema();' \
  -c 'SELECT schemaname, relname, n_live_tup FROM pg_stat_user_tables ORDER BY relname;'
printf '%s\n' 'Restored archive into an isolated PostgreSQL container.'
