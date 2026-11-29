# Architecture decisions

| Decision | Rationale and trade-off |
| --- | --- |
| ASP.NET Core 10 | Identity, middleware, dependency injection, and async I/O come from one LTS framework. The repository includes a guide for developers familiar with Django or FastAPI. |
| PostgreSQL | A single transaction can commit acceptance, deduplication, and delivery jobs. JSONB preserves structured payloads, and row locking coordinates consumers. Queue operations compete with application queries for database resources. |
| Modular monolith with a worker | One API owns authentication and management, with shared domain and persistence assemblies. Independently deployed workers can scale outgoing I/O without network calls between internal modules. |
| PostgreSQL-backed jobs | Acceptance and fan-out have one transactional boundary. Workers poll indexed rows and lease a bounded number of jobs. Polling creates database load even at low traffic. |
| At-least-once delivery | A worker cannot atomically commit a receiver's business action and a local job outcome. Stable delivery IDs let the receiver detect duplicate attempts. |
| Database-backed idempotency | A unique organization/application/key tuple and a stored request fingerprint distinguish identical submissions from conflicts. Retention limits how long an old key can be recognized. |
| Tenant-scoped management | Membership and role are checked on each scoped route. Composite relationships guard against connecting records from different applications or tenants. No management access is granted by knowing a resource ID. |
| Durable backoff and fenced leases | Due times, attempt history, and the current lease are persisted. A replacement worker can recover expired claims without trusting previous process memory. |
| Defer Redis and RabbitMQ | The initial queue remains transactional and uses fewer managed components. Compare workload and contention measurements before introducing another data store or broker. |
| Single-VM deployment | Compose, Caddy, durable volumes, and off-host backups fit a portfolio operating budget. VM failure interrupts the service until recovery, so availability planning must account for recovery time and data loss since the last backup. |
