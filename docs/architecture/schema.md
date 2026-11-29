# PostgreSQL schema

The migration and `RelayDbContext` are the authoritative schema. The relationships below summarize tenant ownership and the delivery history.

```mermaid
erDiagram
    ASPNET_USERS ||--o{ ASPNET_USER_CLAIMS : has
    ASPNET_USERS ||--o{ ASPNET_USER_LOGINS : has
    ASPNET_USERS ||--o{ ASPNET_USER_TOKENS : has
    ASPNET_USERS ||--o{ ASPNET_USER_ROLES : has
    ASPNET_ROLES ||--o{ ASPNET_USER_ROLES : includes
    ASPNET_ROLES ||--o{ ASPNET_ROLE_CLAIMS : has
    ASPNET_USERS ||--o{ MEMBERSHIPS : has
    ORGANIZATIONS ||--o{ MEMBERSHIPS : owns
    ORGANIZATIONS ||--o{ INVITATIONS : issues
    ORGANIZATIONS ||--o{ APPLICATIONS : owns
    APPLICATIONS ||--o{ API_KEYS : authorizes
    APPLICATIONS ||--o{ ENDPOINTS : routes
    APPLICATIONS ||--o{ EVENTS : accepts
    EVENTS ||--o| IDEMPOTENCY_RECORDS : deduplicates
    EVENTS ||--o{ DELIVERIES : fans_out
    ENDPOINTS ||--o{ DELIVERIES : receives
    DELIVERIES ||--o{ DELIVERY_ATTEMPTS : records
    ORGANIZATIONS ||--o{ AUDIT_LOGS : records
    MEMBERSHIPS ||--o{ NOTIFICATIONS : receives
    ORGANIZATIONS {
        uuid Id PK
        text Slug UK
        bool IsDemo
        timestamptz CreatedAt
    }
    MEMBERSHIPS {
        uuid OrganizationId PK, FK
        uuid UserId PK, FK
        text Role
    }
    APPLICATIONS {
        uuid Id PK
        uuid OrganizationId FK
        text Environment
    }
    API_KEYS {
        uuid Id PK
        uuid OrganizationId FK
        uuid ApplicationId FK
        text Prefix UK
        text SecretHash
        text Scope
        timestamptz RevokedAt
    }
    ENDPOINTS {
        uuid Id PK
        uuid OrganizationId FK
        uuid ApplicationId FK
        text_array EventTypes
        text ProtectedSecret
        int ConcurrencyLimit
        int RateLimitPerMinute
    }
    EVENTS {
        uuid Id PK
        uuid OrganizationId FK
        uuid ApplicationId FK
        text Type
        jsonb Payload
        timestamptz CreatedAt
    }
    IDEMPOTENCY_RECORDS {
        uuid OrganizationId PK, FK
        uuid ApplicationId PK, FK
        text Key PK
        uuid EventId FK
        text Fingerprint
    }
    DELIVERIES {
        uuid Id PK
        uuid OrganizationId FK
        uuid ApplicationId FK
        uuid EventId FK
        uuid EndpointId FK
        text Status
        uuid LeaseToken
        timestamptz LeaseExpiresAt
        timestamptz NextAttemptAt
    }
    DELIVERY_ATTEMPTS {
        bigint Id PK
        uuid OrganizationId FK
        uuid DeliveryId FK
        int AttemptNumber
        text Classification
        timestamptz StartedAt
    }
```

- Composite foreign keys include the organization and, where applicable, application or endpoint. This guards against mistakenly attaching a record from a different tenant.
- Endpoint subscriptions use bounded PostgreSQL arrays, the currently active signing credential lives on the endpoint in protected form, and applications carry a checked environment value.
- History indexes start with organization and timestamp. Pending/retry and expired-lease indexes cover the subset of rows the worker needs to process. Attempt indexes cover both chronological exploration and per-delivery uniqueness.
- The unique idempotency tuple is independent for each application. The fingerprint canonicalizes JSON object property ordering and preserves array ordering. The event and jobs remain associated through retries.
- Analytics are derived from events, deliveries, and attempts. Aggregate metrics depend on the selected dates and filters.
