# Developer guide

## Where to start

- `HookRelay.Api` contains HTTP routes, ASP.NET Core Identity, authorization, Problem Details, and SignalR.
- `HookRelay.Domain` contains the persistent business records and delivery states.
- `HookRelay.Application` contains types and rules shared by the API and workers.
- `HookRelay.Infrastructure` contains Entity Framework, migrations, and PostgreSQL-backed ingestion and queue operations.
- `HookRelay.Webhooks` contains destination enforcement, HTTP transport, and delivery signatures.
- `HookRelay.Worker` runs the delivery loop in a separate process.
- `frontend` contains the React router, TanStack Query data hooks, and dashboard.
- `demo/webhook-receiver` simulates controlled receiver behavior, and `demo/publisher` shows a sample publisher.

## From Django or FastAPI to ASP.NET Core

| Familiar concept | Where it appears here |
| --- | --- |
| Django URLconf or FastAPI router | `MapGroup` and related route extension classes. Route constraints parse UUID path components before handlers execute. |
| Django middleware | `UseAuthentication`, `UseAuthorization`, forwarded headers, and rate limiting in the API entry point. Order matters. |
| Django models and migrations | `RelayDbContext` has `DbSet<T>` collections and model configuration. Migrations apply PostgreSQL schema changes. |
| Django permissions or FastAPI dependencies | ASP.NET Core Identity provides accounts and session cookies. Organization route handlers check membership and the necessary role. |
| Django management command | The API runs schema migration with `--migrate`. The worker is a separately hosted executable. |
| Celery task queue | A PostgreSQL delivery row is the durable task. Leasing coordinates workers, and retry timestamps schedule future work. |
| `async def` and request cancellation | Async C# handlers return `Task<T>` and pass a `CancellationToken` through database and HTTP operations. |

## Trace an event locally

Create an application and a scoped key, then publish with the example in the API guide. Use the resulting event ID to inspect the associated deliveries. Open a delivery attempt to inspect the HTTP code, latency, classification, and scheduled retry. For an isolated example, open the interactive demo, choose a receiver failure mode, publish an event, and follow its persisted attempts before restoring the receiver.

Run `dotnet build HookRelay.sln` after changing shared contracts. Update any test that encodes the changed behavior. Changes to schema, queue SQL, and authorization should be verified against PostgreSQL.
