# Outbound delivery

The API submits work to PostgreSQL and returns once the event and delivery rows are committed. The worker claims delivery rows with a unique lease token, records the start of each attempt, and commits before opening an HTTP connection. Only the holder of the current unexpired lease can complete an attempt. A later claim records an expired lease in the attempt history before it starts a new attempt, subject to the endpoint retry budget.

## Request contract

Each delivery sends an HTTPS POST with a JSON body. The envelope includes the event UUID as `id`, the delivery UUID as `deliveryId`, the event `type`, the original UTC `createdAt`, and the publisher's JSON object as `data`. The delivery UUID remains stable through retries and manual replay. The headers accompany each request.

| Header | Value |
| --- | --- |
| `Content-Type` | `application/json` |
| `X-HookRelay-Id` | Delivery UUID in hyphenated lowercase format |
| `X-HookRelay-Timestamp` | Base-10 Unix timestamp in seconds |
| `X-HookRelay-Signature` | The prefix `v1=` followed by the lowercase hexadecimal HMAC-SHA256 digest |
| `X-HookRelay-Attempt` | Attempt number, starting at one and increasing across replays |

The HMAC input begins with the UTF-8 bytes of `{deliveryId}.{timestamp}.`, followed by the raw HTTP body bytes. The HMAC key is the UTF-8 encoding of the one-time signing secret. Verify the digest with a constant-time comparison before parsing the body. Reject requests outside a five-minute timestamp window and associate the receiver's committed work with a unique delivery UUID. Deduplication needs a durable receiver-side transaction that includes the business effect or queues the effect durably. This also makes retries safe when the receiver commits successfully and the connection closes before HookRelay sees its response.

## Destination enforcement

External requests use HTTPS on port 443. The URL policy rejects credentials, fragments, local names, private or special-purpose IP ranges, cloud platform addresses and unsupported schemes. When configured, `Webhooks__RequireApprovedHosts=true` also requires an exact hostname from `Webhooks__ApprovedHosts__0`, `Webhooks__ApprovedHosts__1`, and subsequent entries.

A separate connection callback resolves the destination hostname, rejects the entire answer if any address is prohibited, then opens the socket against an address from that same answer. TLS verifies the destination hostname on the resulting connection. Redirects, proxies, cookies and user-supplied Host headers are disabled. The handler rotates pooled connections after two minutes. Per-request guard checks apply again when a connection is reused. Use outbound firewall restrictions on deployment hosts that have access to internal and public-addressed private infrastructure.

The demo uses a separate transport restricted to one operator-configured origin and the three `/webhooks/{sessionGuidN}/{destination}` paths. Demo requests include a signed `demoDestination` field to prevent one workspace's signed request from being replayed to another receiver path. Only the API's internal control client can change receiver modes. The API does not publish receiver ports.

## Retries and recovery

A 2xx response completes the delivery. A timeout, transport failure, 408, 425, 429 or 5xx response can schedule another attempt. Redirects, other 4xx responses, invalid destination policy and TLS validation errors are terminal. HookRelay records a fixed response classification and HTTP status for investigation. Response bodies and outbound destination query strings are excluded from worker logs.

An endpoint starts with a one-minute base delay and a 24-hour maximum retry window. The backoff doubles on each attempt, with up to 25% positive jitter and a six-hour delay ceiling. For a retryable response, a valid `Retry-After` can extend the computed delay up to that ceiling. The worker dead-letters deliveries when the attempt count or age budget cannot accommodate another retry. The queue applies per-endpoint concurrency and rate limits, and ranks due endpoints across organizations before distributing work. Retry scheduling and those queue controls provide endpoint isolation for this release.

The worker bounds its in-flight requests with `Worker__Concurrency` and polls with `Worker__IdleDelayMs`. The default lease is 90 seconds, configured through `Worker__LeaseSeconds`. An HTTP request cannot run into the final three seconds of its configured lease budget. Shutdown cancels active requests and lets PostgreSQL drive lease recovery. Operators can inspect `/readyz`, `/healthz` and `/metrics` on the internal worker listener. Set `OTEL_EXPORTER_OTLP_ENDPOINT` to direct worker attempt traces to the configured collector.

## Key protection and the demonstration receiver

The API and all workers share the `HookRelay` ASP.NET Core Data Protection application name and the persisted key directory configured through `DataProtection__KeysPath`. Protect the directory and the backups that contain it. A shared PKCS#12 certificate file and password configured through `DataProtection__CertificatePath` and `DataProtection__CertificatePassword` additionally encrypt the file-based key ring. This configuration must be consistent across the API and worker. If the active Data Protection keys are lost, workers cannot recover the signing secrets already stored in the database.

The controlled receiver uses separate signing and internal control secrets. It can acknowledge, return temporary or permanent HTTP failures, rate-limit, respond slowly, time out, recover after a selected number of attempts, or process one delivery and drop its first response. Its demonstration-only memory retains receipts per destination and per workspace for up to 30 minutes. A process restart clears those receipts and modes. The normal receiver cap is ten deliveries per endpoint. An isolated receiver running with `ASPNETCORE_ENVIRONMENT=Development` can raise the cap through `Demo__MaxDeliveriesPerEndpoint` for a local benchmark.
