using HookRelay.Domain;

namespace HookRelay.Application;

public sealed record ClaimedDelivery(
    Guid Id, Guid EventId, Guid OrganizationId, Guid ApplicationId, Guid EndpointId,
    Guid LeaseToken, string WorkerId, int AttemptNumber, int RunAttemptNumber, string EndpointUrl,
    string ProtectedSecret, int TimeoutSeconds, int MaxAttempts, int MaxRetryAgeSeconds,
    int RetryBaseSeconds, DateTimeOffset RunStartedAt, DateTimeOffset OccurredAt, string EventType,
    string Payload, string? TraceParent, bool IsDemo);

public sealed record DeliveryOutcome(int? StatusCode, int DurationMs, string Classification,
    string? Detail, DateTimeOffset? NextAttemptAt, DeliveryStatus Status);

public sealed record IngestionResult(Guid EventId, string Status, int DeliveryCount, bool Duplicate,
    bool Conflict, bool QueueFull, bool RateLimited = false);
