using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace HookRelay.Infrastructure;

public sealed record AnalyticsPoint(string Date, long Events, long Delivered, long Failed, long Retries);
public sealed record AnalyticsCount(string Name, long Count);
public sealed record AnalyticsEndpoint(Guid Id, string Name, long Delivered, long Failed, long Pending,
    double SuccessRate, bool Enabled);
public sealed record RelayAnalyticsSnapshot(long TotalEvents, long TotalDeliveries, long Delivered, long Failed,
    long Pending, long RetryCount, double SuccessRate, double AverageLatencyMs, double P95LatencyMs,
    long QueueDepth, double OldestPendingAgeSeconds, IReadOnlyList<AnalyticsPoint> Series,
    IReadOnlyList<AnalyticsEndpoint> EndpointHealth, IReadOnlyList<AnalyticsCount> FailureReasons,
    IReadOnlyList<AnalyticsCount> EventTypes, IReadOnlyList<AnalyticsCount> Applications);

public sealed class RelayAnalytics(RelayDbContext db)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<RelayAnalyticsSnapshot> GetAsync(Guid organizationId, Guid? applicationId, int days, CancellationToken ct)
    {
        days = Math.Clamp(days, 1, 90);
        var appId = applicationId ?? Guid.Empty;
        var firstDate = DateTime.UtcNow.Date.AddDays(1 - days);
        var from = new DateTimeOffset(firstDate);
        var now = DateTimeOffset.UtcNow;

        // Cohort status counts and processing-time series answer different operational questions.
        // The common filters are shared by each aggregate using planner-managed CTEs.
        var snapshot = await db.Database.SqlQuery<string>($"""
            WITH event_cohort AS (
                SELECT e."Type", e."ApplicationId", e."CreatedAt" FROM "Events" e
                WHERE e."OrganizationId" = {organizationId} AND ({appId} = {Guid.Empty} OR e."ApplicationId" = {appId})
                    AND e."CreatedAt" >= {from}
            ), delivery_cohort AS (
                SELECT d."EndpointId", d."Status" FROM "Deliveries" d
                WHERE d."OrganizationId" = {organizationId} AND ({appId} = {Guid.Empty} OR d."ApplicationId" = {appId})
                    AND d."CreatedAt" >= {from}
            ), attempt_window AS (
                SELECT a."Status", a."Classification", a."DurationMs", a."FinishedAt" FROM "DeliveryAttempts" a
                WHERE a."OrganizationId" = {organizationId} AND a."FinishedAt" >= {from}
                    AND ({appId} = {Guid.Empty} OR EXISTS (
                        SELECT 1 FROM "Deliveries" d WHERE d."Id" = a."DeliveryId" AND d."ApplicationId" = {appId}
                    ))
            ), delivery_counts AS (
                SELECT count(*) AS total,
                    count(*) FILTER (WHERE "Status" = 'Delivered') AS success,
                    count(*) FILTER (WHERE "Status" = 'DeadLettered') AS fail,
                    count(*) FILTER (WHERE "Status" IN ('Pending', 'Processing', 'RetryScheduled')) AS pending
                FROM delivery_cohort
            ), attempt_counts AS (
                SELECT count(*) FILTER (WHERE "Status" = 'RetryScheduled') AS retries,
                    avg("DurationMs") FILTER (WHERE "Status" = 'Delivered') AS avg_latency,
                    percentile_cont(0.95) WITHIN GROUP (ORDER BY "DurationMs") FILTER (WHERE "Status" = 'Delivered') AS p95_latency
                FROM attempt_window
            ), queue_stats AS (
                SELECT count(*) AS depth, extract(epoch FROM {now} - min("CreatedAt")) AS oldest_seconds
                FROM "Deliveries" d WHERE d."OrganizationId" = {organizationId}
                    AND ({appId} = {Guid.Empty} OR d."ApplicationId" = {appId})
                    AND d."Status" IN ('Pending', 'Processing', 'RetryScheduled')
            ), event_days AS (
                SELECT ("CreatedAt" AT TIME ZONE 'UTC')::date AS day, count(*) AS events FROM event_cohort GROUP BY 1
            ), attempt_days AS (
                SELECT ("FinishedAt" AT TIME ZONE 'UTC')::date AS day,
                    count(*) FILTER (WHERE "Status" = 'Delivered') AS successes,
                    count(*) FILTER (WHERE "Status" = 'DeadLettered') AS failures,
                    count(*) FILTER (WHERE "Status" = 'RetryScheduled') AS retries
                FROM attempt_window GROUP BY 1
            ), daily_results AS (
                SELECT to_char(day.day, 'YYYY-MM-DD') AS date,
                    coalesce(e.events, 0) AS events, coalesce(a.successes, 0) AS delivered,
                    coalesce(a.failures, 0) AS failed, coalesce(a.retries, 0) AS retries
                FROM generate_series(0, {days} - 1) AS i(n)
                CROSS JOIN LATERAL (SELECT ({from} AT TIME ZONE 'UTC')::date + i.n AS day) day
                LEFT JOIN event_days e ON e.day = day.day LEFT JOIN attempt_days a ON a.day = day.day
            ), per_endpoint AS (
                SELECT "EndpointId", count(*) FILTER (WHERE "Status" = 'Delivered') AS delivered,
                    count(*) FILTER (WHERE "Status" = 'DeadLettered') AS failed,
                    count(*) FILTER (WHERE "Status" IN ('Pending', 'Processing', 'RetryScheduled')) AS pending
                FROM delivery_cohort GROUP BY "EndpointId"
            ), endpoint_results AS (
                SELECT e."Id" AS id, e."Name" AS name, e."Enabled" AS enabled,
                    coalesce(p.delivered, 0) AS delivered, coalesce(p.failed, 0) AS failed, coalesce(p.pending, 0) AS pending,
                    coalesce(100.0 * p.delivered / nullif(p.delivered + p.failed, 0), 0) AS "successRate"
                FROM "Endpoints" e LEFT JOIN per_endpoint p ON p."EndpointId" = e."Id"
                WHERE e."OrganizationId" = {organizationId} AND e."DeletedAt" IS NULL
                    AND ({appId} = {Guid.Empty} OR e."ApplicationId" = {appId})
                ORDER BY e."Name", e."Id" LIMIT 100
            ), failure_results AS (
                SELECT "Classification" AS name, count(*) AS count FROM attempt_window
                WHERE "Status" IN ('RetryScheduled', 'DeadLettered') AND "Classification" IS NOT NULL
                GROUP BY "Classification" ORDER BY count(*) DESC, "Classification" LIMIT 12
            ), event_type_results AS (
                SELECT "Type" AS name, count(*) AS count FROM event_cohort
                GROUP BY "Type" ORDER BY count(*) DESC, "Type" LIMIT 12
            ), application_results AS (
                SELECT a."Name" AS name, count(*) AS count FROM event_cohort e
                JOIN "Applications" a ON a."Id" = e."ApplicationId"
                GROUP BY a."Id", a."Name" ORDER BY count(*) DESC, a."Name" LIMIT 12
            )
            SELECT jsonb_build_object(
                'totalEvents', (SELECT count(*) FROM event_cohort),
                'totalDeliveries', d.total,
                'delivered', d.success,
                'failed', d.fail,
                'pending', d.pending,
                'retryCount', a.retries,
                'successRate', coalesce(100.0 * d.success / nullif(d.success + d.fail, 0), 0),
                'averageLatencyMs', coalesce(a.avg_latency, 0),
                'p95LatencyMs', coalesce(a.p95_latency, 0),
                'queueDepth', q.depth,
                'oldestPendingAgeSeconds', greatest(coalesce(q.oldest_seconds, 0), 0),
                'series', coalesce((SELECT jsonb_agg(to_jsonb(p) ORDER BY p.date) FROM daily_results p), '[]'::jsonb),
                'endpointHealth', coalesce((SELECT jsonb_agg(to_jsonb(e) ORDER BY e.name, e.id) FROM endpoint_results e), '[]'::jsonb),
                'failureReasons', coalesce((SELECT jsonb_agg(to_jsonb(f) ORDER BY f.count DESC, f.name) FROM failure_results f), '[]'::jsonb),
                'eventTypes', coalesce((SELECT jsonb_agg(to_jsonb(t) ORDER BY t.count DESC, t.name) FROM event_type_results t), '[]'::jsonb),
                'applications', coalesce((SELECT jsonb_agg(to_jsonb(p) ORDER BY p.count DESC, p.name) FROM application_results p), '[]'::jsonb)
            )::text AS "Value"
            FROM delivery_counts d CROSS JOIN attempt_counts a CROSS JOIN queue_stats q
            """).ToListAsync(ct);

        return JsonSerializer.Deserialize<RelayAnalyticsSnapshot>(snapshot.Single(), JsonOptions)
            ?? throw new InvalidOperationException("PostgreSQL returned an empty analytics snapshot.");
    }
}
