using HookRelay.Application;
using HookRelay.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace HookRelay.Infrastructure;

public sealed class DeliveryQueue(RelayDbContext db, IConfiguration configuration)
{
    private readonly int maxQueueDepth = Math.Clamp(configuration.GetValue("Relay:MaxQueuedDeliveriesPerOrganization", 30_000), 1, 1_000_000);
    private readonly int perOrganizationBatch = Math.Clamp(configuration.GetValue("Relay:WorkerTenantBatchLimit", 8), 1, 64);

    public async Task<IReadOnlyList<ClaimedDelivery>> ClaimAsync(int batchSize, string workerId, TimeSpan lease, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        if (workerId.Length > 128)
        {
            throw new ArgumentException("Worker identifiers must be at most 128 characters.", nameof(workerId));
        }

        batchSize = Math.Min(batchSize, 64);
        var claimed = new List<ClaimedDelivery>(batchSize);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = await DatabaseNowAsync(ct);
        var rateWindow = now.AddMinutes(-1);
        var candidateLimit = Math.Min(batchSize * 2, 32);

        // One early endpoint from each organization gets priority. Lock endpoint rows to
        // serialize capacity and rate decisions across workers, then recheck on a fresh snapshot.
        var endpoints = await db.Endpoints.FromSqlInterpolated($"""
            WITH due_endpoints AS (
                SELECT e."Id", e."OrganizationId", LEAST(waiting.next_at, expired.next_at) AS next_at
                FROM "Endpoints" e
                LEFT JOIN LATERAL (
                    SELECT d."NextAttemptAt" AS next_at FROM "Deliveries" d
                    WHERE d."EndpointId" = e."Id" AND d."Status" IN ('Pending', 'RetryScheduled') AND d."NextAttemptAt" <= {now}
                    ORDER BY d."NextAttemptAt" LIMIT 1
                ) waiting ON true
                LEFT JOIN LATERAL (
                    SELECT d."LeaseExpiresAt" AS next_at FROM "Deliveries" d
                    WHERE d."EndpointId" = e."Id" AND d."Status" = 'Processing' AND d."LeaseExpiresAt" <= {now}
                    ORDER BY d."LeaseExpiresAt" LIMIT 1
                ) expired ON true
                WHERE e."Enabled" AND e."DeletedAt" IS NULL
                    AND (waiting.next_at IS NOT NULL OR expired.next_at IS NOT NULL)
                    AND (
                        SELECT count(*) FROM "Deliveries" active
                        WHERE active."EndpointId" = e."Id" AND active."Status" = 'Processing' AND active."LeaseExpiresAt" > {now}
                    ) < e."ConcurrencyLimit"
                    AND (
                        SELECT count(*) FROM "DeliveryAttempts" attempt
                        WHERE attempt."EndpointId" = e."Id" AND attempt."StartedAt" >= {rateWindow}
                    ) < e."RateLimitPerMinute"
            ), ranked AS (
                SELECT "Id", next_at, row_number() OVER (PARTITION BY "OrganizationId" ORDER BY next_at, "Id") AS org_rank
                FROM due_endpoints
            )
            SELECT e.* FROM "Endpoints" e JOIN ranked r ON r."Id" = e."Id"
            WHERE e."Enabled" AND e."DeletedAt" IS NULL
            ORDER BY r.org_rank, r.next_at, e."Id"
            LIMIT {candidateLimit} FOR UPDATE OF e SKIP LOCKED
            """).AsNoTracking().ToListAsync(ct);

        var claimsByOrganization = new Dictionary<Guid, int>();
        foreach (var endpoint in endpoints)
        {
            var alreadyClaimed = claimsByOrganization.GetValueOrDefault(endpoint.OrganizationId);
            var budget = Math.Min(batchSize - claimed.Count, perOrganizationBatch - alreadyClaimed);
            if (budget <= 0)
            {
                if (claimed.Count == batchSize)
                {
                    break;
                }
                continue;
            }

            var activeCount = await db.Deliveries.CountAsync(d => d.EndpointId == endpoint.Id
                && d.Status == DeliveryStatus.Processing && d.LeaseExpiresAt > now, ct);
            var rateUsed = await db.Attempts.CountAsync(a => a.EndpointId == endpoint.Id && a.StartedAt >= rateWindow, ct);
            var slots = Math.Min(budget, Math.Min(endpoint.ConcurrencyLimit - activeCount, endpoint.RateLimitPerMinute - rateUsed));
            if (slots <= 0)
            {
                continue;
            }

            var deliveries = await db.Deliveries.FromSqlInterpolated($"""
                SELECT d.* FROM "Deliveries" d
                WHERE d."EndpointId" = {endpoint.Id}
                    AND ((d."Status" IN ('Pending', 'RetryScheduled') AND d."NextAttemptAt" <= {now})
                      OR (d."Status" = 'Processing' AND d."LeaseExpiresAt" <= {now}))
                ORDER BY CASE WHEN d."Status" = 'Processing' THEN d."LeaseExpiresAt" ELSE d."NextAttemptAt" END, d."Id"
                LIMIT {slots} FOR UPDATE SKIP LOCKED
                """).ToListAsync(ct);
            var eventIds = deliveries.Select(d => d.EventId).Distinct().ToArray();
            var events = await db.Events.AsNoTracking()
                .Where(e => e.OrganizationId == endpoint.OrganizationId && eventIds.Contains(e.Id))
                .ToDictionaryAsync(e => e.Id, ct);

            foreach (var delivery in deliveries)
            {
                var previousLeaseExpired = delivery.Status == DeliveryStatus.Processing;
                var canContinue = delivery.RunAttemptCount == 0 || (delivery.RunAttemptCount < endpoint.MaxAttempts
                    && delivery.RunStartedAt.AddSeconds(endpoint.MaxRetryAgeSeconds) > now);
                if (previousLeaseExpired)
                {
                    await CloseExpiredAttemptAsync(delivery, now, canContinue, ct);
                }
                if (!canContinue)
                {
                    delivery.LastFailure = previousLeaseExpired ? "lease_expired" : "retry_window_expired";
                    Finish(delivery, DeliveryStatus.DeadLettered, now);
                    continue;
                }

                BeginAttempt(delivery, workerId, now, lease);
                var sourceEvent = events[delivery.EventId];
                claimed.Add(new ClaimedDelivery(delivery.Id, sourceEvent.Id, sourceEvent.OrganizationId,
                    sourceEvent.ApplicationId, endpoint.Id, delivery.LeaseToken!.Value, workerId,
                    delivery.AttemptCount, delivery.RunAttemptCount, endpoint.Url, endpoint.ProtectedSecret,
                    endpoint.TimeoutSeconds, endpoint.MaxAttempts, endpoint.MaxRetryAgeSeconds, endpoint.RetryBaseSeconds,
                    delivery.RunStartedAt, sourceEvent.CreatedAt, sourceEvent.Type, sourceEvent.Payload,
                    sourceEvent.TraceParent, endpoint.IsDemo));
                claimsByOrganization[endpoint.OrganizationId] = ++alreadyClaimed;
            }
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return claimed;
    }

    public async Task<bool> CompleteAsync(ClaimedDelivery job, DeliveryOutcome outcome, CancellationToken ct)
    {
        if (outcome.Status is not (DeliveryStatus.Delivered or DeliveryStatus.RetryScheduled or DeliveryStatus.DeadLettered or DeliveryStatus.Cancelled)
            || (outcome.Status == DeliveryStatus.RetryScheduled) != outcome.NextAttemptAt.HasValue)
        {
            throw new ArgumentException("A completion must contain a final status or a scheduled retry time.", nameof(outcome));
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var delivery = await db.Deliveries.FromSqlInterpolated($"""
            SELECT d.* FROM "Deliveries" d
            WHERE d."Id" = {job.Id} AND d."OrganizationId" = {job.OrganizationId}
                AND d."Status" = 'Processing' AND d."LeaseToken" = {job.LeaseToken}
            FOR UPDATE
            """).SingleOrDefaultAsync(ct);
        var now = await DatabaseNowAsync(ct);
        if (delivery is null || delivery.LeaseExpiresAt <= now)
        {
            return false;
        }

        var attempt = await db.Attempts.SingleAsync(a => a.DeliveryId == delivery.Id && a.AttemptNumber == delivery.AttemptCount, ct);
        attempt.FinishedAt = now;
        attempt.StatusCode = outcome.StatusCode;
        attempt.DurationMs = Math.Max(outcome.DurationMs, 0);
        attempt.Classification = outcome.Classification;
        attempt.Detail = outcome.Detail;
        attempt.NextAttemptAt = outcome.NextAttemptAt?.ToUniversalTime();
        attempt.Status = outcome.Status;
        delivery.NextAttemptAt = attempt.NextAttemptAt ?? now;
        delivery.LastFailure = outcome.Status == DeliveryStatus.Delivered ? null : outcome.Classification;
        Finish(delivery, outcome.Status, now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<int> ReplayAsync(Guid orgId, IReadOnlyList<Guid> ids, Guid actorId, CancellationToken ct)
    {
        var uniqueIds = ids.Distinct().ToArray();
        if (uniqueIds.Length == 0)
        {
            return 0;
        }
        if (uniqueIds.Length > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(ids), "Replay accepts up to 100 distinct deliveries per request.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await EventIngestion.LockOrganizationAsync(db, orgId, ct);
        var depth = await db.Deliveries.CountAsync(d => d.OrganizationId == orgId
            && (d.Status == DeliveryStatus.Pending || d.Status == DeliveryStatus.Processing || d.Status == DeliveryStatus.RetryScheduled), ct);
        if (depth >= maxQueueDepth)
        {
            return 0;
        }

        var maximum = maxQueueDepth - depth;
        var deliveries = await db.Deliveries.FromSqlInterpolated($"""
            SELECT d.* FROM "Deliveries" d INNER JOIN "Endpoints" e ON e."Id" = d."EndpointId"
            WHERE d."OrganizationId" = {orgId} AND d."Id" = ANY({uniqueIds})
                AND d."Status" = 'DeadLettered' AND e."Enabled" AND e."DeletedAt" IS NULL
            ORDER BY d."Id" LIMIT {maximum} FOR UPDATE OF d
            """).ToListAsync(ct);
        var now = await DatabaseNowAsync(ct);
        foreach (var delivery in deliveries)
        {
            delivery.ReplayCount++;
            delivery.RunAttemptCount = 0;
            delivery.RunStartedAt = now;
            delivery.NextAttemptAt = now;
            Finish(delivery, DeliveryStatus.Pending, now);
            db.AuditLogs.Add(new AuditLog
            {
                OrganizationId = orgId,
                ActorId = actorId,
                Action = "delivery.replayed",
                ResourceType = "delivery",
                ResourceId = delivery.Id.ToString(),
                CreatedAt = now
            });
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return deliveries.Count;
    }

    public async Task<bool> CancelEndpointAsync(Guid organizationId, Guid endpointId, CancellationToken ct, Guid? actorId = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await EventIngestion.LockOrganizationAsync(db, organizationId, ct);
        var endpoint = await db.Endpoints.FromSqlInterpolated($"""
            SELECT * FROM "Endpoints" WHERE "Id" = {endpointId} AND "OrganizationId" = {organizationId} AND "DeletedAt" IS NULL
            FOR UPDATE
            """).SingleOrDefaultAsync(ct);
        if (endpoint is null)
        {
            return false;
        }

        var now = await DatabaseNowAsync(ct);
        endpoint.DeletedAt = now;
        endpoint.Enabled = false;
        await db.Deliveries.Where(d => d.OrganizationId == organizationId && d.EndpointId == endpointId
                && (d.Status == DeliveryStatus.Pending || d.Status == DeliveryStatus.RetryScheduled || d.Status == DeliveryStatus.Processing))
            .ExecuteUpdateAsync(update => update.SetProperty(d => d.Status, DeliveryStatus.Cancelled)
                .SetProperty(d => d.LeaseToken, (Guid?)null).SetProperty(d => d.LeaseExpiresAt, (DateTimeOffset?)null)
                .SetProperty(d => d.WorkerId, (string?)null).SetProperty(d => d.UpdatedAt, now)
                .SetProperty(d => d.LastFailure, "endpoint_deleted"), ct);
        await db.Attempts.Where(a => a.OrganizationId == organizationId && a.EndpointId == endpointId
                && a.Status == DeliveryStatus.Processing)
            .ExecuteUpdateAsync(update => update.SetProperty(a => a.FinishedAt, now)
                .SetProperty(a => a.Status, DeliveryStatus.Cancelled).SetProperty(a => a.Classification, "endpoint_deleted"), ct);
        if (actorId.HasValue)
        {
            db.AuditLogs.Add(new AuditLog
            {
                OrganizationId = organizationId,
                ActorId = actorId,
                Action = "endpoint.deleted",
                ResourceType = "endpoint",
                ResourceId = endpointId.ToString(),
                CreatedAt = now
            });
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private Task<DateTimeOffset> DatabaseNowAsync(CancellationToken ct) => db.Database
        .SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);

    private void BeginAttempt(Delivery delivery, string workerId, DateTimeOffset now, TimeSpan lease)
    {
        if (delivery.RunAttemptCount == 0)
        {
            delivery.RunStartedAt = now;
        }
        delivery.AttemptCount++;
        delivery.RunAttemptCount++;
        delivery.Status = DeliveryStatus.Processing;
        delivery.UpdatedAt = now;
        delivery.LeaseExpiresAt = now + lease;
        delivery.LeaseToken = Guid.NewGuid();
        delivery.WorkerId = workerId;

        db.Attempts.Add(new DeliveryAttempt
        {
            OrganizationId = delivery.OrganizationId,
            DeliveryId = delivery.Id,
            EndpointId = delivery.EndpointId,
            AttemptNumber = delivery.AttemptCount,
            StartedAt = now,
            WorkerId = workerId
        });
    }

    private async Task CloseExpiredAttemptAsync(Delivery delivery, DateTimeOffset now, bool canContinue, CancellationToken ct)
    {
        var abandoned = await db.Attempts.SingleAsync(a => a.DeliveryId == delivery.Id && a.AttemptNumber == delivery.AttemptCount, ct);
        abandoned.FinishedAt = now;
        abandoned.Classification = "lease_expired";
        abandoned.Status = canContinue ? DeliveryStatus.RetryScheduled : DeliveryStatus.DeadLettered;
        abandoned.NextAttemptAt = canContinue ? now : null;
    }

    private static void Finish(Delivery delivery, DeliveryStatus status, DateTimeOffset now)
    {
        delivery.Status = status;
        delivery.UpdatedAt = now;
        delivery.LeaseExpiresAt = null;
        delivery.LeaseToken = null;
        delivery.WorkerId = null;
    }
}
