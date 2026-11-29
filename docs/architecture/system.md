# System architecture

HookRelay accepts structured events from a publisher, durably fans them out to subscribed endpoints, and gives operators a record of delivery attempts.

```mermaid
flowchart LR
    Publisher -->|Bearer key and event| Edge[Caddy]
    Browser -->|Session cookie| Edge
    Edge --> UI[React distribution]
    Edge --> API[ASP.NET Core API]
    API -->|Atomic acceptance and tenant management| DB[(PostgreSQL)]
    Workers[.NET workers] -->|Claim, recover and finalize| DB
    Workers -->|Signed HTTPS POST| Receivers[Customer receivers]
    Workers -->|Controlled development route| Demo[Demo receiver]
    API -->|Organization-scoped SignalR invalidations| Edge
    API --> Metrics[Prometheus and Grafana]
    Workers --> Metrics
```

## Acceptance to delivery

1. The API authenticates an application-scoped key, enforces request limits, and validates the event envelope.
2. An acceptance transaction writes the event, any idempotency record, and one delivery per enabled subscription match.
3. The API responds with HTTP 202 after the transaction commits. An event with no matches can still be accepted.
4. A worker claims due jobs with PostgreSQL row locking and writes a lease and attempt record. It releases database locks before sending HTTP.
5. The worker signs the message and sends it to the endpoint with a bounded timeout. Status codes, transport errors, and deadlines determine whether a job is complete, retryable, or terminal.
6. Finalization requires the current lease token. A delayed worker cannot finalize a job another worker reclaimed.
7. The management API reports event and delivery states separately. SignalR invalidates views and the client refetches authorized records.

```mermaid
stateDiagram-v2
    [*] --> Pending
    Pending --> Processing: Claim
    RetryScheduled --> Processing: Due and claimed
    Processing --> Processing: Expired lease reclaimed
    Processing --> Delivered: 2xx
    Processing --> RetryScheduled: Temporary failure and budget remains
    Processing --> DeadLettered: Permanent failure or budget exhausted
    Processing --> Cancelled: Endpoint unavailable for scheduling
    DeadLettered --> Pending: Authorized replay
    Delivered --> [*]
    Cancelled --> [*]
```

## Delivery semantics

An accepted event and its delivery jobs survive an application restart as committed database rows. Delivery is **at least once** within the configured delivery window. If the receiver commits an action and the HTTP response is lost, the next attempt can arrive with the same delivery ID. Receivers should persist a unique delivery ID in the transaction that applies the corresponding business action. Use `X-HookRelay-Id` as the deduplication key and check the signature timestamp before accepting a request.

A worker crash is an application recovery scenario. PostgreSQL restores control of an abandoned job after its lease expires. Database recovery restores the database from its durable volume or an independent backup. Infrastructure disaster recovery requires a replacement host, configuration and key material, an accessible off-server database backup, and a new operational deployment.

## Scaling constraints

Workers share the PostgreSQL queue and respect endpoint concurrency. The API and workers use connection pooling. For a single VM, PostgreSQL, API, and workers compete for the same CPU, storage, and memory. Tune per-tenant admission, worker concurrency, oldest queue age, connection pool sizes, and database I/O together. Gather comparable measurements under the same workload before increasing concurrency or introducing a broker.
