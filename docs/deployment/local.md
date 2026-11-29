# Local Docker development

Use Docker Engine/Desktop with Compose v2. Docker needs outbound access to NuGet, npm, Docker Hub and Microsoft Container Registry during the initial build. Allow room for images, package caches and 25 GB of free disk space if Docker uses the copy-based `vfs` driver.

## Linux

```bash
./scripts/setup-dev.sh
docker compose up --build --wait
```

## Windows PowerShell

```powershell
.\scripts\setup-dev.ps1
docker compose up --build --wait
```

Open http://localhost:8080. Register an account and use the local verification inbox in the product flow. The development API captures these messages for inspection on the loopback-only stack. The isolated interactive demo can run without publisher credentials. The public browser never receives the internal receiver control secret.

## Observability

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://jaeger:4317 docker compose --profile observability up --build --wait
```

Grafana listens at http://localhost:3000 with user `admin` and the generated `GRAFANA_ADMIN_PASSWORD` in `.env`. Jaeger runs at http://localhost:16686. Prometheus discovers all worker replicas through Compose DNS. Compare live database gauges with the sample-age metric before drawing conclusions during an incident.

To restart a worker without clearing durable state, run `docker compose restart worker`. To stop the stack and preserve local database and keyring volumes, run `docker compose down`. Docker's `--volumes` option removes those local volumes.

## Backup drill

```bash
scripts/backup.sh backups
scripts/restore-check.sh backups/hookrelay-<timestamp>.dump
```

Choose the actual timestamp emitted by the backup script. The restore uses an isolated container with a fresh data volume and reports its schema. To verify a particular event, inspect the recovered `Events` and `Deliveries` before the container is removed, or perform a full recovery from the [runbook](../runbooks/operations.md#postgresql-failure-and-restoration).

## Native development with a containerized database

This path uses the installed .NET 10 SDK and Node.js 24 for application processes. Use it on Linux when Docker has room for PostgreSQL but limited space for SDK image builds.

From the repository root, prepare the development environment and start PostgreSQL on a loopback-only port:

```sh
./scripts/setup-dev.sh
set -a
. ./.env
set +a
docker run -d --name hookrelay-native-db \
  -e POSTGRES_USER=hookrelay -e POSTGRES_DB=hookrelay -e POSTGRES_PASSWORD \
  -p 127.0.0.1:55432:5432 postgres:17-alpine
cat > .env.native <<'ENV'
ASPNETCORE_ENVIRONMENT=Development
DataProtection__KeysPath=$PWD/artifacts/development-keys
ConnectionStrings__HookRelay="Host=127.0.0.1;Port=55432;Database=hookrelay;Username=hookrelay;Password=$POSTGRES_PASSWORD;Maximum Pool Size=60"
Webhooks__DemoModeEnabled=true
Webhooks__DemoReceiverBase=http://127.0.0.1:5088
Demo__Enabled=true
Demo__SigningSecret=$DEMO_SIGNING_SECRET
Demo__ControlSecret=$DEMO_CONTROL_SECRET
Mail__PublicBaseUrl=http://localhost:5173
HOOKRELAY_API_URL=http://127.0.0.1:5100
ENV
npm --prefix frontend ci
```

In each terminal, work from the repository root and load the generated configuration before running one service:

```sh
set -a
. ./.env
. ./.env.native
set +a
```

```sh
# Terminal 1
dotnet run --project demo/webhook-receiver --no-launch-profile -- --urls http://127.0.0.1:5088
# Terminal 2
dotnet run --project src/HookRelay.Api --no-launch-profile -- --urls http://127.0.0.1:5100
# Terminal 3, after GET http://127.0.0.1:5100/health/ready succeeds
dotnet run --project src/HookRelay.Worker --no-launch-profile -- --urls http://127.0.0.1:5089
# Terminal 4
npm --prefix frontend run dev -- --host 127.0.0.1 --port 5173
```

Open http://localhost:5173. Run the browser suite against this URL by setting `HOOKRELAY_BASE_URL` in `tests/e2e`. Use `docker stop hookrelay-native-db` to stop the local PostgreSQL container after development.
