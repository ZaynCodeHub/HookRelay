# HookRelay

Reliable event delivery infrastructure for modern applications.

HookRelay accepts an event once, commits its delivery jobs in PostgreSQL, and sends signed webhooks to subscribed receivers in a separate worker process. A receiver outage delays the corresponding delivery while other receivers continue. The dashboard shows delivery attempts, backoff, dead-lettered jobs, and replay history.

![HookRelay overview with labeled sample data](docs/screenshots/overview.jpg)

## Run locally

Requirements are Docker Engine or Docker Desktop and Docker Compose v2.
 
```sh
./scripts/setup-dev.sh
docker compose up --build -d
docker compose ps
```

On Windows PowerShell:

```powershell
.\scripts\setup-dev.ps1
docker compose up --build -d
docker compose ps
```

Open [http://localhost:8080](http://localhost:8080). Use the sample dashboard for quick exploration or the interactive demo to observe real persisted events and worker attempts. The demo requires no account. It uses three fixed receivers, ten events per 30-minute session, and accelerated retries. See the [live delivery timeline screenshot](docs/screenshots/live-demo.jpg).

To use your own local workspace, register through the UI, open the development email link from the local mail viewer, and sign in. Create an application, an endpoint with an approved destination, and an application key. Change the allowed host list in local Compose configuration when using a normal external endpoint.

## Architecture

- **Web:** React, TypeScript, Vite, TanStack Query, and an operations dashboard.
- **API:** ASP.NET Core 10, Identity, scoped publisher credentials, OpenAPI, and SignalR.
- **Storage:** PostgreSQL 17, Npgsql, and Entity Framework Core migrations.
- **Workers:** Bounded background services with PostgreSQL claims, fenced leases, backoff, and signed HTTP delivery.
- **Operations:** Docker Compose, Caddy, OpenTelemetry, Prometheus, Grafana, and Azure VM infrastructure in Terraform.

[System and event lifecycle](docs/architecture/system.md) · [Database ER diagram](docs/architecture/schema.md) · [Architecture decisions](docs/adr/decisions.md) · [Developer guide](docs/architecture/developer-guide.md) · [Security model](docs/security/model.md) · [Outbound delivery](docs/architecture/outbound-delivery.md) · [PostgreSQL storage and analytics](docs/architecture/storage.md)

## Publish an event

```sh
curl --fail-with-body http://localhost:8080/api/v1/events \
  -H "Authorization: Bearer $HOOKRELAY_API_KEY" \
  -H 'Content-Type: application/json' \
  -H 'Idempotency-Key: order-1001-created' \
  -d '{"type":"order.created","data":{"order_id":"ORD-1001","amount":5000,"currency":"PKR"}}'
```

HTTP 202 confirms durable acceptance. A receiver may see the same delivery ID again if it processes a request and the response is lost. Keep a persistent deduplication record at the receiver.

See [integration examples](docs/api/integration.md) and the [executable HTTP collection](docs/api/hookrelay.http).

## Verify and operate

```sh
dotnet build HookRelay.sln
dotnet test HookRelay.sln
npm --prefix frontend ci
npm --prefix frontend run build
python3 scripts/scenarios/demo-outage.py
```

The .NET integration tests use Docker for PostgreSQL fixtures. The `tests/e2e` and `tests/load` directories contain the browser and k6 harnesses. Start with [build and verification status](BUILD_STATUS.md) for the exact checks performed and any limitations.

- [Technical showcase and five-minute demo](docs/showcase/presentation.md)
- [Load testing procedure](tests/load/README.md) and [measured results](docs/showcase/benchmarks.md)
- [Local development and monitoring](docs/deployment/local.md)
- [Azure deployment and operating-cost estimate](docs/deployment/azure.md)
- [VPS deployment](docs/deployment/vps.md)
- [Incident and recovery runbooks](docs/runbooks/operations.md)

The initial deployment model uses one VM. Database backups, key-ring preservation, and a practiced restoration procedure are required for recovery from a host loss. Benchmark claims apply to the documented workload and machine.
