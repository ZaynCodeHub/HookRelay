using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HookRelay.Infrastructure;

public static class RetentionRegistration
{
    public static IServiceCollection AddHookRelayRetention(this IServiceCollection services, IConfiguration configuration)
    {
        if (configuration.GetValue("Relay:RetentionDays", 30) > 0)
        {
            services.AddScoped<RelayRetention>();
            services.AddHostedService<RetentionWorker>();
        }
        return services;
    }
}

public sealed class RelayRetention(RelayDbContext db)
{
    public async Task<int> DeleteExpiredEventsAsync(DateTimeOffset cutoff, int batchSize, CancellationToken ct)
    {
        batchSize = Math.Clamp(batchSize, 1, 1000);
        cutoff = cutoff.ToUniversalTime();
        var organizationIds = await db.Database.SqlQuery<Guid>($"""
            SELECT e."OrganizationId" AS "Value" FROM "Events" e
            JOIN "Organizations" o ON o."Id" = e."OrganizationId"
            WHERE NOT o."IsDemo" AND e."CreatedAt" < {cutoff}
                AND NOT EXISTS (SELECT 1 FROM "Deliveries" d WHERE d."EventId" = e."Id"
                    AND d."Status" IN ('Pending', 'Processing', 'RetryScheduled'))
            GROUP BY e."OrganizationId" ORDER BY min(e."CreatedAt") LIMIT 32
            """).ToListAsync(ct);

        var deleted = 0;
        foreach (var organizationId in organizationIds)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            // Replay and ingestion use the same lock. Checks below run after acquiring it, so
            // a replay admitted before retention remains scheduled. A busy tenant can defer cleanup.
            var locked = await db.Database.SqlQuery<bool>($"""
                SELECT pg_try_advisory_xact_lock({EventIngestion.OrganizationLockId(organizationId)}) AS "Value"
                """).SingleAsync(ct);
            if (!locked)
            {
                continue;
            }

            deleted += await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM "Events" e WHERE e."Id" IN (
                    SELECT candidate."Id" FROM "Events" candidate
                    WHERE candidate."OrganizationId" = {organizationId} AND candidate."CreatedAt" < {cutoff}
                        AND NOT EXISTS (SELECT 1 FROM "Deliveries" d WHERE d."EventId" = candidate."Id"
                            AND d."Status" IN ('Pending', 'Processing', 'RetryScheduled'))
                    ORDER BY candidate."CreatedAt", candidate."Id" LIMIT {batchSize - deleted}
                    FOR UPDATE SKIP LOCKED
                )
                """, ct);
            await transaction.CommitAsync(ct);
            if (deleted >= batchSize)
            {
                break;
            }
        }

        return deleted;
    }
}

internal sealed class RetentionWorker(IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<RetentionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retentionDays = Math.Clamp(configuration.GetValue("Relay:RetentionDays", 30), 1, 3650);
        var interval = TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("Relay:RetentionIntervalMinutes", 60), 1, 1440));
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays);
                var deleted = 0;
                for (var batch = 0; batch < 10; batch++)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var retention = scope.ServiceProvider.GetRequiredService<RelayRetention>();
                    var batchCount = await retention.DeleteExpiredEventsAsync(cutoff, 500, stoppingToken);
                    deleted += batchCount;
                    if (batchCount < 500)
                    {
                        break;
                    }
                }

                if (deleted > 0)
                {
                    logger.LogInformation("Removed {EventCount} events past the retention window", deleted);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning("Event retention will retry after {FailureType}", exception.GetType().Name);
            }
        }
    }
}
