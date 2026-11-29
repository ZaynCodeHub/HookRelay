# Build and verification status

Verified November 29, 2026 in the local development workspace.

| Area | Evidence |
| --- | --- |
| Application build | .NET 10 Release solution built with zero warnings and errors. TypeScript and Vite built the dashboard. The .NET whitespace check passed. |
| Automated tests | 12 unit, 6 PostgreSQL integration, and 24 security tests passed. The integration fixtures used fresh databases in an existing PostgreSQL 17 container. Testcontainers remains the default for clean CI hosts. |
| Browser journeys | Three Playwright tests passed. They exercised registration, email verification, app creation, API-key publication, a SignalR update, stored event details, controlled outage recovery, and sample-workspace replay. |
| Account and tenant boundary | Direct API checks covered login, verification, password recovery, team invitation, role changes, CSRF, key rotation and revocation, tenant scoping, and prohibited destinations. |
| Durable acceptance | One event and its expected delivery jobs survived 100 concurrent identical submissions under the same key. Changed content under the same key returned a conflict. |
| Delivery and retry | The live demo committed events and fanned out to three receivers. Accounting retried HTTP 503 and recovered after the receiver was restored. A lost response generated a second attempt and the receiver deduplicated it. |
| Crash recovery and replay | The supplied failure-injection script passed its worker-crash, endpoint-outage and lost-response scenarios. A running worker was killed during an attempt. A replacement claimed the expired lease and delivered the same job. The attempt history retained lease expiry and success. Integration tests exercised stale-worker fencing and dead-letter replay. |
| Dependency and metrics checks | The .NET transitive vulnerability scan and frontend runtime audit reported zero known vulnerabilities. API and worker metrics responded and included database and queue observations. |
| Backup | The checksum and independent container restoration script succeeded. An additional restore into a fresh database reconciled four events, six deliveries, and eight attempts from the original archive. |
| Load tests | Smoke, sustained, stress, a 10,000-event run, and a one/two/four-worker comparison were measured. The report includes successful acceptance paths, dropped generator iterations, resource data, and PostgreSQL reconciliation. |
| Deployment | Docker Compose models, Caddy configuration, and Azure Terraform were validated. The standard multi-stage Docker build remains unverified here because Docker’s vfs filesystem exhausted disk during SDK extraction and again while creating a runtime container. GitHub Actions and paid Azure provisioning remain unexecuted. |

[Measured runs and raw results](docs/showcase/benchmarks.md) · [Local setup and native alternative](docs/deployment/local.md) · [Operations runbooks](docs/runbooks/operations.md)

## Architectural decisions

- PostgreSQL owns acceptance, digest-backed idempotency, event state, and delivery history. Workers finalize a claim with its current lease token.
- A tenant's authoritative dashboard uses database records. The anonymous sample workspace labels its synthetic data. The live demo has quotas, ephemeral sessions, and a fixed internal receiver.
- Retry isolation uses persisted schedules and per-endpoint rate and concurrency limits. Redis, RabbitMQ, and a distributed circuit breaker are deferred.

## Remaining verification and limitations

- Run the full Compose image build on a machine with sufficient Docker disk space, then run the GitHub CI workflow and scan the assembled container images.
- Verify the production environment after infrastructure and SMTP are configured. The Azure VM, reverse proxy, firewall, backup upload, and rollback procedure have not been exercised together on Azure.
- Repeat the one/two/four-worker comparisons with controlled warm-up and remote receivers before using the results to size infrastructure. The reported 10,000-event run used 100 concurrent virtual users and a single matched receiver per event.
- The single-VM architecture has one failure domain. Database and key material backups determine recovery time and recoverable data.
- Demo receiver behavior and deduplication state are bounded and volatile. Integrators should store delivery IDs in durable business transactions.
- Rehearse monitoring alerts and external notification delivery in the target environment. Real-time browser invalidation currently operates per API instance.
