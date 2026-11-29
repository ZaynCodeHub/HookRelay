# HookRelay technical showcase

## Case study

A commerce application's order workflow needs to notify accounting, warehouse, and shipping receivers. A receiver outage should not block a customer order. HookRelay commits the event and the delivery work together, then lets independent workers own external I/O. Operators can investigate incomplete or terminal work and explicitly replay it while preserving history. PostgreSQL enforces the intake deduplication and worker coordination contracts.

## Five-minute demonstration

| Time | Action | Explain |
| --- | --- | --- |
| 0:00–0:45 | Open the dashboard and the interactive demo. | Distinguish the labeled sample workspace from the real server-backed demo. |
| 0:45–1:40 | Put Accounting in temporary failure and generate an order. | HTTP 202 follows the database commit. Each destination has an independent queue job. |
| 1:40–2:25 | Select the order and expand Accounting attempts. Set Accounting back to Success. | The retry timestamp remains in PostgreSQL while the worker handles other work. |
| 2:25–3:10 | Run the duplicate request scenario. | A composite key and the request fingerprint protect concurrent submissions. |
| 3:10–4:10 | Show the worker crash and organization isolation test output. | Explain leases, fencing, and route-level authorization. |
| 4:10–5:00 | Show the [benchmark report](benchmarks.md) and deployment diagram. | Report observed throughput and latency with test conditions. Explain the single VM's failure domain. |

## Interview prompts

**Why persist delivery jobs in PostgreSQL?** The publication transaction creates the event and every initial job atomically. Independent workers consume due rows after commit. This makes one database responsible for intake and delivery state, at the cost of sharing resources between product queries and queue operations.

**Can two workers send the same delivery?** An active lease protects the normal claim path. After expiry or loss of the receiver response, another attempt can arrive. A fenced update protects the queue state, and a stable delivery ID lets the receiver protect its own business transaction.

**What happens when Accounting is down?** The worker records a temporary failure and schedules a future attempt. Delivery to Warehouse and Shipping progresses independently. Concurrency and quotas contain the failing endpoint's resource use.

**How do you isolate tenants?** User reads and writes start with an organization membership and role check. Scoped lookups retain the organization and resource IDs. Composite relationships reject links across applications or organizations. Public demo routes authorize a separate limited session.

**What would prompt a broker or database change?** Sustained queue lag, recovery issues, or measured contention under controlled load. Separating queue traffic would also require an explicit outbox or equivalent transaction-to-broker handoff.

## Resume bullets

- Built a .NET 10 and PostgreSQL webhook relay with transactional fan-out, database-enforced idempotency, leased workers, persisted retries, and replay history.
- Implemented application-scoped credentials, tenant-scoped authorization, signed webhooks, and connection-time destination controls.
- Built a React operations console and a controlled demonstration that surfaces persisted deliveries and attempts.
