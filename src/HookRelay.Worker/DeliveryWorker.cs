using System.Diagnostics;
using HookRelay.Application;
using HookRelay.Infrastructure;

namespace HookRelay.Worker;

public sealed class DeliveryWorker(
    IServiceScopeFactory scopeFactory, WebhookExecutor executor, WorkerMetrics metrics,
    IConfiguration configuration, ILogger<DeliveryWorker> logger) : BackgroundService
{
    private readonly int concurrency = Math.Clamp(configuration.GetValue("Worker:Concurrency", 12), 1, 128);
    private readonly TimeSpan lease = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:LeaseSeconds", 90), 5, 600));
    private readonly TimeSpan idleDelay = TimeSpan.FromMilliseconds(Math.Clamp(configuration.GetValue("Worker:IdleDelayMs", 500), 100, 10_000));
    private readonly string workerId = Guid.NewGuid().ToString("N");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var active = new HashSet<Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                active.RemoveWhere(task => task.IsCompleted);
                if (active.Count >= concurrency)
                {
                    await Task.WhenAny(active).WaitAsync(stoppingToken);
                    continue;
                }

                IReadOnlyList<ClaimedDelivery> batch;
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var queue = scope.ServiceProvider.GetRequiredService<DeliveryQueue>();
                    batch = await queue.ClaimAsync(concurrency - active.Count, workerId, lease, stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Worker {WorkerId} could not claim deliveries. Error class {ErrorClass}",
                        workerId, exception.GetType().Name);
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                    continue;
                }

                foreach (var job in batch)
                    active.Add(ProcessAsync(job, stoppingToken));

                if (batch.Count == 0)
                    await Task.Delay(idleDelay, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // In-flight requests receive cancellation and their leases remain available for recovery.
        }
        finally
        {
            await Task.WhenAll(active);
        }
    }

    private async Task ProcessAsync(ClaimedDelivery job, CancellationToken stoppingToken)
    {
        metrics.Enter();
        var logProperties = new Dictionary<string, object>
        {
            ["WorkerId"] = workerId,
            ["OrganizationId"] = job.OrganizationId,
            ["EventId"] = job.EventId,
            ["DeliveryId"] = job.Id,
            ["Attempt"] = job.AttemptNumber
        };
        if (ActivityContext.TryParse(job.TraceParent, null, out var traceContext))
            logProperties["TraceId"] = traceContext.TraceId.ToHexString();
        using var logScope = logger.BeginScope(logProperties);

        try
        {
            var outcome = await executor.ExecuteAsync(job, lease, stoppingToken);
            await using var scope = scopeFactory.CreateAsyncScope();
            var queue = scope.ServiceProvider.GetRequiredService<DeliveryQueue>();
            if (await queue.CompleteAsync(job, outcome, stoppingToken))
            {
                metrics.Record(outcome);
                logger.LogInformation("Webhook attempt finished {Classification} in {DurationMs}ms.",
                    outcome.Classification, outcome.DurationMs);
            }
            else
            {
                metrics.RecordLeaseConflict();
                logger.LogInformation("Delivery lease no longer permits completion.");
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("Worker shutdown interrupted delivery. Lease recovery will reschedule it.");
        }
        catch (Exception exception)
        {
            logger.LogWarning("Delivery attempt could not be finalized. Lease recovery will reschedule it. Error class {ErrorClass}",
                exception.GetType().Name);
        }
        finally
        {
            metrics.Exit();
        }
    }
}
