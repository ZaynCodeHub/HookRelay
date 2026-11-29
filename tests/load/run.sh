#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."

: "${HOOKRELAY_API_KEY:?Set a test application's publisher API key}"
: "${HOOKRELAY_APP_ID:?Set the test application's UUID}"
: "${HOOKRELAY_RUN_ID:?Set a unique run identifier (letters, digits, underscore or hyphen)}"
[[ "$HOOKRELAY_RUN_ID" =~ ^[A-Za-z0-9_-]{1,48}$ ]] || { echo "Invalid run identifier" >&2; exit 2; }
[[ "$HOOKRELAY_APP_ID" =~ ^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$ ]] || { echo "Invalid app UUID" >&2; exit 2; }

benchmark_dir="artifacts/load/$HOOKRELAY_RUN_ID"
mkdir -p "$benchmark_dir"
chmod 700 "$benchmark_dir"
result="$benchmark_dir/k6.json"
if [[ -e "$result" ]]; then
  echo "Run identifier already exists. Use a fresh identifier." >&2
  exit 2
fi

postgres() {
  if [[ -n "${HOOKRELAY_POSTGRES_CONTAINER:-}" ]]; then
    docker exec -i "$HOOKRELAY_POSTGRES_CONTAINER" sh -c 'exec psql -X -At -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" "$@"' sh "$@"
  elif [[ -n "${HOOKRELAY_POSTGRES_DSN:-}" ]]; then
    psql "$HOOKRELAY_POSTGRES_DSN" -X -At -v ON_ERROR_STOP=1 "$@"
  else
    docker compose exec -T postgres sh -c 'exec psql -X -At -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" "$@"' sh "$@"
  fi
}

{
  date -u +'%FT%TZ'
  uname -srm
  printf 'Logical CPUs: %s\n' "$(getconf _NPROCESSORS_ONLN)"
  awk '/^MemTotal:/ { print }' /proc/meminfo 2>/dev/null || true
  [[ ! -r /sys/fs/cgroup/cpu.max ]] || awk '{ print "CPU quota and period: "$0 }' /sys/fs/cgroup/cpu.max
  [[ ! -r /sys/fs/cgroup/memory.max ]] || awk '{ print "Memory limit: "$0 }' /sys/fs/cgroup/memory.max
  "${K6_BIN:-k6}" version
  docker version --format 'Docker server {{.Server.Version}}' 2>/dev/null || true
  postgres <<< 'SELECT version();'
  printf 'Mode: %s\nWorkers: %s\n' "${MODE:-smoke}" "${HOOKRELAY_WORKERS:-unknown}"
} > "$benchmark_dir/environment.txt"
postgres < tests/load/database-metrics.sql > "$benchmark_dir/database-before.json"
before=$(postgres -v app_id="$HOOKRELAY_APP_ID" -v run_id="$HOOKRELAY_RUN_ID" < tests/load/reconcile.sql)
if [[ "$(jq -r .persistedEvents <<< "$before")" != 0 ]]; then
  echo "Run identifier already exists in PostgreSQL. Use a fresh identifier." >&2
  exit 2
fi

sample_background() {
  while true; do
    timestamp=$(date -u +'%FT%TZ')
    postgres -v app_id="$HOOKRELAY_APP_ID" -v run_id="$HOOKRELAY_RUN_ID" < tests/load/reconcile.sql |
      jq -c --arg timestamp "$timestamp" '. + {sampledAt:$timestamp}' >> "$benchmark_dir/queue.jsonl" || true
    if [[ -n "${HOOKRELAY_RESOURCE_PIDS:-}" ]]; then
      ps -p "$HOOKRELAY_RESOURCE_PIDS" -o pid=,comm=,pcpu=,rss=,cputimes= 2>/dev/null |
        awk -v at="$timestamp" '{printf "{\"sampledAt\":\"%s\",\"pid\":%d,\"name\":\"%s\",\"cpuLifetimePercent\":%s,\"rssKiB\":%d,\"cpuSeconds\":%d}\n", at, $1, $2, $3, $4, $5}' >> "$benchmark_dir/host-resources.jsonl" || true
    fi
    mapfile -t ids < <(docker compose ps -q 2>/dev/null)
    if [[ -n "${HOOKRELAY_POSTGRES_CONTAINER:-}" ]]; then
      ids+=("$HOOKRELAY_POSTGRES_CONTAINER")
    fi
    if (( ${#ids[@]} > 0 )); then
      docker stats --no-stream --format '{{json .}}' "${ids[@]}" 2>/dev/null |
        jq -c --arg timestamp "$timestamp" '. + {sampledAt:$timestamp}' >> "$benchmark_dir/resources.jsonl" || true
    fi
    sleep 3
  done
}

sample_background &
sampler=$!
trap 'kill "$sampler" 2>/dev/null || true; wait "$sampler" 2>/dev/null || true' EXIT

k6_status=0
"${K6_BIN:-k6}" run --summary-export "$result" tests/load/events.js > "$benchmark_dir/k6.log" 2>&1 || k6_status=$?
cat "$benchmark_dir/k6.log"
if [[ ! -f "$result" ]]; then
  echo "k6 did not create a summary (exit $k6_status)" >&2
  exit 1
fi

drain_started=$SECONDS
drain_deadline=$((SECONDS + ${HOOKRELAY_DRAIN_SECONDS:-180}))
while true; do
  records=$(postgres -v app_id="$HOOKRELAY_APP_ID" -v run_id="$HOOKRELAY_RUN_ID" < tests/load/reconcile.sql)
  if [[ "$(jq -r .pending <<< "$records")" == 0 ]] || (( SECONDS >= drain_deadline )); then
    break
  fi
  sleep 1
done
accepted=$(jq -r '.metrics.events_accepted.count // 0' "$result")
jq --argjson accepted "$accepted" --argjson drain "$((SECONDS - drain_started))" --argjson k6Status "$k6_status" \
  '. + {reportedAccepted:$accepted, postIngestionDrainSeconds:$drain, k6ExitStatus:$k6Status, durableReconciliationPassed:(.persistedEvents==$accepted and .persistedDeliveries==.expectedDeliveries), deliveryThroughputPerSecond:(if .deliveryFinishWindowSeconds > 0 then ([0, .delivered - 1] | max) / .deliveryFinishWindowSeconds else null end)}' \
  <<< "$records" | tee "$benchmark_dir/reconciliation.json"
postgres < tests/load/database-metrics.sql > "$benchmark_dir/database-after.json"
jq -e '.durableReconciliationPassed and .pending==0 and .persistedEvents>0' "$benchmark_dir/reconciliation.json" >/dev/null || {
  echo "Durability or drainage check did not pass. Inspect $benchmark_dir." >&2
  exit 1
}
exit "$k6_status"
