# Operations and incident response

Commands using production Compose assume `RELEASE_SHA` is exported from the last verified `.deployment/current` and are run from `/opt/hookrelay`. The production Compose command is `docker compose --env-file .env.production -f docker-compose.production.yml`. Use the default `docker compose` in development.

## Worker failure

1. Check worker health, count, database readiness and logs. Look for recurring lease conflicts, authentication failures and changes in queue age.
2. Restore a worker replica. Previously claimed jobs become eligible after the lease expires. Confirm expired lease counts fall and delivery attempts resume.
3. Investigate potentially duplicated deliveries by delivery ID and attempt number. The receiver's deduplication record determines whether a repeated attempt produced another side effect.
4. For an abrupt process failure drill, use the test project and kill only the test worker. Verify a new worker recovers the original delivery ID.

## Queue backlog and high API latency

1. Observe oldest pending delivery, retry volume, queue growth, API p95 and worker availability. Determine whether accepted events are still being written.
2. Check database connections, transaction rate, CPU credits, disk latency and worker occupancy. Compare current conditions with the last load test.
3. If many jobs target one unhealthy endpoint, investigate that destination and use its rate and concurrency limits. Replay only after the endpoint is healthy.
4. If work is distributed and the database has spare capacity, start another worker with `up -d --scale worker=2 worker`. Observe queue age and database connections before scaling again. Ensure there are sufficient CPU credits and memory.
5. Review rate limits and request payload size. Keep durability controls enabled during remediation.

## Endpoint outage

Use the endpoint's delivery history to distinguish timeouts, temporary HTTP failures and permanent failures. Inspect scheduled retries and check the destination with a recipient operator. Use an authorized replay with a small batch following verified recovery, and watch for duplicate side effects before increasing the batch size. Any endpoint changes should be reflected in audit logs.

## PostgreSQL failure and restoration

1. Identify whether the interruption affects the process, local volume or complete VM. Preserve the volume and logs before attempting invasive repairs.
2. Stop API and worker writes if the disk or schema has become inconsistent. Check PostgreSQL logs and the persistent mount.
3. Select a known-good `.dump` and checksum. For off-host archives, authenticate to the private backup container through an authorized recovery identity and download the matching files.
4. Run `scripts/restore-check.sh /absolute/path/hookrelay-<timestamp>.dump`. The script restores into a disposable network-isolated PostgreSQL container and checks its table catalog.
5. Compare row counts for `Events`, `Deliveries`, `DeliveryAttempts` and identity records against the incident scope. Run a representative ingestion and delivery test against an isolated recovered application.
6. For infrastructure loss, provision a replacement VM and empty volume as outlined in the deployment guide. Restore the PostgreSQL dump into the fresh database with `pg_restore --exit-on-error --no-owner --no-privileges` using a role that can create the schema. Verify and restore the matching `.keys.tgz` directory with ownership 1654, plus the escrowed PKCS#12 certificate and password. This is required for decrypting stored webhook secrets.
7. Start the matching application release, verify HTTPS readiness, resolve pending/delivered states, then switch DNS or reopen traffic. Record the recovery point, duration and any unresolved events.

A worker or API restart recovers committed work in the existing database. Database restoration recovers only up to the selected consistent archive. Infrastructure recovery also requires DNS, images, credentials and key material. A logical restore can lose commits since the last backup. Daily off-host snapshots imply an expected recovery point of up to 24 hours, with a potentially larger gap after failed uploads.

## Deployment rollback

Keep the pre-deploy database/archive and its keyring snapshot. Use the previous successfully deployed commit recorded in `.deployment/previous` to determine the candidate rollback version. If the database migrations are compatible, run `scripts/deploy.sh PREVIOUS_FULL_SHA` under your release operator account. Check the service health and a signed test delivery. Investigate schema compatibility before starting older binaries. If the old version requires the old schema, restore the pre-migration archive to a fresh environment first, and reconcile any events accepted after the backup before moving traffic. Record the rollback reason and run time.

## API key compromise

Revoke the compromised key immediately. Issue a new scoped key, store it in the publisher's secret manager, and deploy the publisher configuration. Use audit and event metadata to determine the time window and affected applications, with tenant-specific queries. Review whether malicious events were accepted, communicate to affected owners using your incident process, and keep delivery history as evidence.

## Security incident

Isolate the affected surface while collecting evidence. Disable exposed keys or sessions, keep relevant database and audit snapshots private, record timestamps and correlation IDs, and investigate access across tenants. Rotate the affected credentials or signing secrets, analyze the vulnerability, patch and validate it using controlled fixtures. Restore access after confirming the fix and documenting the affected records and recovery actions.

## Alerts

Prometheus loads the bundled alert rules. Use `promtool check config /etc/prometheus/prometheus.yml` inside the Prometheus image to validate changes. The rules fire in Prometheus locally. For external delivery, run an approved Alertmanager instance on the monitoring network, configure the Prometheus `alerting.alertmanagers` target, and store any email or webhook credentials outside the repository. Send a controlled test alert and verify routing before relying on it.
