#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
if [[ "${1-}" != "--confirmed-disposable-database" ]]; then
  echo "Usage: tests/load/local-stack.sh --confirmed-disposable-database [smoke|compare|burst|sustained|stress]" >&2
  exit 2
fi

mode=${2:-smoke}
case "$mode" in smoke|compare|burst|sustained|stress) ;; *) echo "Unknown load mode" >&2; exit 2 ;; esac
dotnet_bin=${DOTNET_BIN:-dotnet}
run_group=${HOOKRELAY_RUN_GROUP:-"${mode}-$(date -u +%Y%m%d%H%M%S)"}
scratch=$(mktemp -d "${HOOKRELAY_BENCHMARK_TMP:-/tmp}/hookrelay-load.XXXXXXXX")
database_name="hookrelay-load-$(basename "$scratch" | cut -d. -f2 | tr '[:upper:]' '[:lower:]')"
database_id=''
worker_pids=()
control_pids=()
cleanup() {
  for pid in "${worker_pids[@]}" "${control_pids[@]}"; do
    kill "$pid" 2>/dev/null || true
  done
  for pid in "${worker_pids[@]}" "${control_pids[@]}"; do
    wait "$pid" 2>/dev/null || true
  done
  if [[ -z "$database_id" && -s "$scratch/postgres.cid" ]]; then
    database_id=$(cat "$scratch/postgres.cid")
  fi
  [[ -z "$database_id" ]] || docker rm -f -v "$database_id" >/dev/null 2>&1 || true
  rm -rf -- "$scratch"
}
trap cleanup EXIT

api_port=${HOOKRELAY_BENCH_API_PORT:-5282}
receiver_port=${HOOKRELAY_BENCH_RECEIVER_PORT:-5284}
worker_port=${HOOKRELAY_BENCH_FIRST_WORKER_PORT:-5290}
if [[ -n "${HOOKRELAY_EXISTING_BENCHMARK_CONTAINER:-}" ]]; then
  : "${ConnectionStrings__HookRelay:?Supply the existing disposable benchmark database connection}"
  database_target="$HOOKRELAY_EXISTING_BENCHMARK_CONTAINER"
else
  password=$(openssl rand -hex 24)
  database_id=$(docker run --cidfile "$scratch/postgres.cid" -d --name "$database_name" --publish '127.0.0.1::5432'     --env POSTGRES_USER=hookrelay --env POSTGRES_DB=hookrelay_benchmark --env "POSTGRES_PASSWORD=$password"     postgres:17-alpine -c track_io_timing=on)
  database_target="$database_id"
fi

build() {
  if [[ "${HOOKRELAY_SKIP_BUILD:-0}" != 1 ]]; then
    "$dotnet_bin" build "$1" -c Release --nologo
  fi
}
build src/HookRelay.Api/HookRelay.Api.csproj
build src/HookRelay.Worker/HookRelay.Worker.csproj
build demo/webhook-receiver/HookRelay.DemoReceiver.csproj
build tests/load/seed/HookRelay.LoadSetup.csproj

for ((ready=0; ready<100; ready++)); do
  docker exec "$database_target" pg_isready -U hookrelay -d hookrelay_benchmark >/dev/null 2>&1 && break
  sleep 0.25
done
docker exec "$database_target" pg_isready -U hookrelay -d hookrelay_benchmark >/dev/null
if [[ -n "$database_id" ]]; then
  database_port=$(docker port "$database_id" 5432/tcp | cut -d: -f2)
  export ConnectionStrings__HookRelay="Host=127.0.0.1;Port=$database_port;Database=hookrelay_benchmark;Username=hookrelay;Password=$password;Maximum Pool Size=40"
fi

mkdir -m 700 "$scratch/keys"
export ASPNETCORE_ENVIRONMENT=Development
export Database__AutoMigrate=true Https__Redirect=false Https__SecureCookies=false
export Webhooks__DemoModeEnabled=true Webhooks__DemoReceiverBase="http://127.0.0.1:$receiver_port"
export DataProtection__KeysPath="$scratch/keys"
export Demo__Enabled=false Demo__MaxDeliveriesPerEndpoint=20000
export Demo__SigningSecret="$(openssl rand -hex 32)" Demo__ControlSecret="$(openssl rand -hex 32)"
export RateLimits__EventsPerTenantPerMinute=20000 Relay__EventsPerMinute=20000
export Relay__WorkerTenantBatchLimit=24 Worker__Concurrency=12 Worker__IdleDelayMs=100
export HOOKRELAY_POSTGRES_CONTAINER="$database_target"
export HOOKRELAY_BASE_URL="http://127.0.0.1:$api_port"

wait_http() {
  local url=$1 log=$2
  for ((ready=0; ready<150; ready++)); do
    curl --silent --fail "$url" >/dev/null && return 0
    sleep 0.2
  done
  tail -35 "$log" >&2
  return 1
}

configuration=${HOOKRELAY_BENCH_BUILD_CONFIGURATION:-Release}
ASPNETCORE_URLS="$Webhooks__DemoReceiverBase" "$dotnet_bin" "demo/webhook-receiver/bin/$configuration/net10.0/HookRelay.DemoReceiver.dll" > "$scratch/receiver.log" 2>&1 &
control_pids+=("$!")
ASPNETCORE_URLS="$HOOKRELAY_BASE_URL" "$dotnet_bin" "src/HookRelay.Api/bin/$configuration/net10.0/HookRelay.Api.dll" > "$scratch/api.log" 2>&1 &
control_pids+=("$!")
wait_http "$Webhooks__DemoReceiverBase/readyz" "$scratch/receiver.log"
wait_http "$HOOKRELAY_BASE_URL/health/ready" "$scratch/api.log"
"$dotnet_bin" "tests/load/seed/bin/$configuration/net10.0/HookRelay.LoadSetup.dll" \
  --confirmed-disposable-database "$scratch/publisher.env"
source "$scratch/publisher.env"

run() {
  local count=$1
  for ((index=${#worker_pids[@]}; index<count; index++)); do
    local url="http://127.0.0.1:$((worker_port + index))"
    ASPNETCORE_URLS="$url" "$dotnet_bin" "src/HookRelay.Worker/bin/$configuration/net10.0/HookRelay.Worker.dll" > "$scratch/worker-$index.log" 2>&1 &
    worker_pids+=("$!")
    wait_http "$url/readyz" "$scratch/worker-$index.log"
  done
  local pids=("${worker_pids[@]}" "${control_pids[@]}")
  HOOKRELAY_RESOURCE_PIDS="$(IFS=,; echo "${pids[*]}")" HOOKRELAY_RUN_ID="$run_group-w$count" \
    HOOKRELAY_WORKERS="$count" MODE="$mode" bash tests/load/run.sh
}

if [[ "$mode" == compare ]]; then
  for worker_count in 1 2 4; do
    run "$worker_count"
  done
else
  worker_count=${HOOKRELAY_WORKERS:-1}
  [[ "$worker_count" =~ ^[1-4]$ ]] || { echo "Use 1–4 workers" >&2; exit 2; }
  run "$worker_count"
fi
