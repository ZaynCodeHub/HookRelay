using System.Diagnostics;
using System.Diagnostics.Metrics;
using HookRelay.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace HookRelay.Api;

internal sealed class QueueTelemetry : BackgroundService
{
    public const string MeterName = "HookRelay.Queue";

    private static readonly Meter Meter = new(MeterName);
    private static readonly Histogram<double> SampleDuration =
        Meter.CreateHistogram<double>("hookrelay.queue.sample.duration", "s");
    private static Snapshot? current;
    private readonly IServiceScopeFactory scopes;
    private readonly ILogger<QueueTelemetry> logger;

    static QueueTelemetry()
    {
        Meter.CreateObservableGauge("hookrelay.queue.depth", () => Observe(snapshot => snapshot.Depth));
        Meter.CreateObservableGauge("hookrelay.queue.oldest_pending_age", () => Observe(snapshot => snapshot.OldestPendingAge), "s");
        Meter.CreateObservableGauge("hookrelay.queue.dead_lettered", () => Observe(snapshot => snapshot.DeadLettered));
        Meter.CreateObservableGauge("hookrelay.queue.expired_leases", () => Observe(snapshot => snapshot.ExpiredLeases));
        Meter.CreateObservableGauge("hookrelay.queue.sample_unixtime", () => Observe(snapshot => snapshot.SampleTime), "s");
        Meter.CreateObservableGauge("hookrelay.database.connections", () => Observe(snapshot => snapshot.DatabaseConnections));
        Meter.CreateObservableCounter("hookrelay.database.transactions.committed", () => Observe(snapshot => snapshot.Committed));
        Meter.CreateObservableCounter("hookrelay.database.transactions.rolled_back", () => Observe(snapshot => snapshot.RolledBack));
        Meter.CreateObservableCounter("hookrelay.database.blocks.read", () => Observe(snapshot => snapshot.BlocksRead));
        Meter.CreateObservableCounter("hookrelay.database.blocks.hit", () => Observe(snapshot => snapshot.BlocksHit));
    }

    public QueueTelemetry(IServiceScopeFactory scopes, ILogger<QueueTelemetry> logger)
    {
        this.scopes = scopes;
        this.logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            var started = Stopwatch.GetTimestamp();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<RelayDbContext>();
                var snapshot = await db.Database.SqlQueryRaw<Snapshot>("""
                    WITH queue AS (
                        SELECT count(*) FILTER (WHERE "Status" IN ('Pending', 'RetryScheduled', 'Processing')) AS depth,
                            coalesce(extract(epoch FROM now() - min("CreatedAt") FILTER
                                (WHERE "Status" IN ('Pending', 'RetryScheduled', 'Processing'))), 0) AS oldest,
                            count(*) FILTER (WHERE "Status" = 'DeadLettered') AS dead_lettered,
                            count(*) FILTER (WHERE "Status" = 'Processing' AND "LeaseExpiresAt" <= now()) AS expired_leases
                        FROM "Deliveries"
                        WHERE "Status" IN ('Pending', 'RetryScheduled', 'Processing', 'DeadLettered')
                    )
                    SELECT queue.depth AS "Depth", greatest(queue.oldest, 0)::double precision AS "OldestPendingAge",
                        queue.dead_lettered AS "DeadLettered", queue.expired_leases AS "ExpiredLeases",
                        extract(epoch FROM now())::double precision AS "SampleTime",
                        db.numbackends::bigint AS "DatabaseConnections", db.xact_commit AS "Committed",
                        db.xact_rollback AS "RolledBack", db.blks_read AS "BlocksRead", db.blks_hit AS "BlocksHit"
                    FROM queue CROSS JOIN pg_stat_database db WHERE db.datname = current_database()
                    """).SingleAsync(timeout.Token);
                Volatile.Write(ref current, snapshot);
                SampleDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning("Queue metrics sampling failed ({ExceptionType}).", exception.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private static IEnumerable<Measurement<T>> Observe<T>(Func<Snapshot, T> read) where T : struct
    {
        var snapshot = Volatile.Read(ref current);
        if (snapshot is not null)
            yield return new Measurement<T>(read(snapshot));
    }

    internal sealed class Snapshot
    {
        public long Depth { get; set; }
        public double OldestPendingAge { get; set; }
        public long DeadLettered { get; set; }
        public long ExpiredLeases { get; set; }
        public double SampleTime { get; set; }
        public long DatabaseConnections { get; set; }
        public long Committed { get; set; }
        public long RolledBack { get; set; }
        public long BlocksRead { get; set; }
        public long BlocksHit { get; set; }
    }
}
