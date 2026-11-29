# PostgreSQL queue and analytics

## Admission

An admission transaction holds a PostgreSQL advisory lock scoped to the organization. Within that transaction HookRelay resolves an existing idempotency key, checks a sliding one-minute quota and the active delivery cap, finds matching subscriptions, and commits the event and its jobs. Manual replay takes the same admission lock when reserving queue capacity. Rate and queue limits work across API replicas sharing the database. The default caps are 6,000 events per minute, 30,000 active deliveries per organization, and 100 matching endpoints per event. Configure them with `Relay__EventsPerMinute`, `Relay__MaxQueuedDeliveriesPerOrganization`, and `Relay__MaxEndpointsPerEvent`.

A PostgreSQL unique key scopes idempotency to organization and application. A SHA-256 fingerprint covers the event type and JSON data. Object properties are sorted ordinally and array ordering is preserved. Numeric representations such as `1` and `1.0` produce distinct fingerprints. An identical request returns its original event ID and original fan-out count. Concurrent acceptance by different organizations can proceed independently. Within a busy organization, serial admission and the indexed range counts can increase latency as the queue grows. Review the load report before changing the defaults.

## Concurrent delivery

Claim first ranks due endpoints by their position in each organization's queue. This distributes claims among organizations during busy periods. Each batch also has a per-organization budget of eight by default, configurable through `Relay__WorkerTenantBatchLimit`. The worker locks eligible endpoints and jobs with `FOR UPDATE SKIP LOCKED`. A fresh capacity check under the endpoint lock accounts for live leases and attempts started in the preceding minute. Jobs preserve their state and scheduling across worker restarts.

The claim transaction commits the new lease and an open attempt before the worker sends HTTP. Finalization holds a short job lock, verifies lease ownership and expiry against the database clock, and writes the outcome in the same transaction. An expired lease closes its attempt with `lease_expired`. If budget remains, the job is reclaimed with a new token. PostgreSQL checks ensure each processing job has all lease fields and prevent invalid status changes. Stable delivery IDs allow receivers to deduplicate a send that reached the receiver just before a worker crash.

Disabling an endpoint pauses queued jobs. An HTTP request already started may finish. Deletion atomically soft-deletes the endpoint and cancels open or queued deliveries while preserving their history. Replaying a dead-lettered delivery starts a fresh retry budget and continues numbering attempts from the previous run. The queue admits no more than 100 replay IDs per request, subject to the organization's remaining capacity.

## Retention

Workers run bounded cleanup batches hourly by default. They expire events, delivery histories, and idempotency entries 30 days after acceptance if every associated delivery is terminal, or if the event had no deliveries. A paused or retrying job stays durable even after its event exceeds the retention window. Retention serializes against replay and ingestion for the affected organization. Set `Relay__RetentionDays=0` to disable this cleanup or adjust `Relay__RetentionIntervalMinutes` to change its frequency. Temporary public demo workspaces have their own expiration policy. Audit entries follow the organization lifecycle.

A retry of an old publisher request may create a new event after its idempotency record expires. Restore a database backup to point-in-time data before attempting to recover an expired delivery history.

## Analytics definitions

| Metric | Definition |
| --- | --- |
| Total events and deliveries | Events accepted and delivery jobs created within the selected UTC period, including deliveries with a cancelled status. |
| Delivered, failed and pending | Current status of delivery jobs created during the period. Failed means dead-lettered. Pending combines pending, processing and retry-scheduled jobs. |
| Success rate | Delivered jobs divided by delivered plus dead-lettered jobs. Returns zero when the denominator is zero. |
| Retries | Completed attempts that entered retry-scheduled state during the period, including recovered worker leases. |
| Average latency and p95 | Mean and continuous 95th percentile of successful HTTP duration in milliseconds during the period. |
| Queue depth and oldest pending age | Counts and time since creation for all currently active jobs in the selected application scope. These metrics use the current queue independently of the period. |
| Daily series | Accepted events by acceptance date and delivered, failed and retry outcomes by attempt completion date, with zero-filled UTC dates. |
| Endpoint health | Delivery status counts and success rate for each currently configured endpoint within the filtered cohort. |
| Failure reasons, event types and application usage | Top counts from classified attempt outcomes and accepted events in the period. |

Status counts from the delivery cohort and outcome counts from the attempt series answer different questions. A day with a successful replay includes the successful attempt even if the original delivery was created outside the selected dates. A retry that ages out before another HTTP attempt contributes to the dead-lettered job count.
