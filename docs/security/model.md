# Security model

## Trust boundaries

- The publisher API accepts application-scoped bearer credentials. A key belongs to one organization and application, can expire, and only a digest is persisted. Keep the plaintext returned at creation in a secret store.
- Browser sessions use ASP.NET Core Identity cookies. State-changing management requests validate the antiforgery token. Organization membership and roles protect resources by organization on each request.
- Endpoint signing material is recoverable by the worker and must be protected along with the database. Store the ASP.NET Core Data Protection key ring privately and preserve it during restoration. Treat access to both the backup and key material as access to webhook signing secrets.
- The database, receivers, and metrics services belong on internal networks. A reverse proxy terminates HTTPS and only forwards the intended public routes.
- The browser's sample view uses explicitly labeled sample records. The optional server demo has random isolated workspaces, a time-limited HttpOnly cookie, fixed receiver actions, and database-backed per-session and global limits.

## Organization permissions

| Action | Viewer | Developer | Administrator | Owner |
| --- | --- | --- | --- | --- |
| Read the organization's workspace, history, analytics, member list, and sanitized exports | Yes | Yes | Yes | Yes |
| Manage applications, endpoints and application-scoped keys | | Yes | Yes | Yes |
| Replay deliveries and record investigation notes | | Yes | Yes | Yes |
| Edit organization settings and manage members below the actor's role | | | Yes | Yes |
| Invite or remove administrators | | | | Yes |

The creator holds the Owner role. Membership editing preserves the owner record. Account profile operations are scoped to the signed-in user.

## Receiver verification

HookRelay signs the raw request body with HMAC-SHA256 and includes timestamp and delivery ID in the signed data. Verify the signature with a constant-time comparison, reject timestamps outside a short window, and enforce uniqueness on the delivery identifier when applying business side effects. Preserve the original body bytes for verification. Re-serializing JSON before checking a signature can change its bytes.

## Destination controls

Normal destinations are subject to scheme, hostname, address, and connection checks. The transport disables redirects and connects to an allowed resolved address while preserving the hostname for TLS validation. Configure an approved published host list for a public deployment, and enforce network egress boundaries as an additional layer. The isolated demo uses explicitly marked fixed receiver routes and has no destination editor or public receiver control endpoint.

## Incident triage

Use correlation IDs, delivery IDs, tenant IDs, and sanitized classifications to correlate requests and attempts. Minimize access to payloads and backup data. Rotate compromised API keys or signing material and use the deployment runbooks to review containment and recovery.
