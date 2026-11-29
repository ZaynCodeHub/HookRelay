#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
if [[ "${1-}" != "--confirmed-disposable-compose" ]]; then
  echo "Call with --confirmed-disposable-compose against an isolated development stack." >&2
  exit 2
fi
: "${HOOKRELAY_API_KEY:?Set a disposable benchmark publisher key}"
: "${HOOKRELAY_APP_ID:?Set the disposable benchmark application ID}"

run_group=${HOOKRELAY_RUN_GROUP:-"compare-$(date -u +%Y%m%d%H%M%S)"}
initial=$(docker compose ps --status running -q worker | wc -l)
trap 'docker compose up -d --no-deps --scale "worker=$initial" worker' EXIT

for worker_count in 1 2 4; do
  docker compose up -d --no-deps --wait --scale "worker=$worker_count" worker
  MODE=compare HOOKRELAY_WORKERS="$worker_count" HOOKRELAY_RUN_ID="$run_group-w$worker_count" bash tests/load/run.sh
done
