using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using HookRelay.Application;

namespace HookRelay.Worker;

public sealed class WorkerMetrics
{
    private readonly ConcurrentDictionary<string, long> results = new(StringComparer.Ordinal);
    private int active;
    private long attempts;
    private long milliseconds;
    private long leaseConflicts;

    public void Enter() => Interlocked.Increment(ref active);
    public void Exit() => Interlocked.Decrement(ref active);
    public void RecordLeaseConflict() => Interlocked.Increment(ref leaseConflicts);

    public void Record(DeliveryOutcome outcome)
    {
        Interlocked.Increment(ref attempts);
        Interlocked.Add(ref milliseconds, outcome.DurationMs);
        results.AddOrUpdate(outcome.Status.ToString(), 1, static (_, count) => count + 1);
    }

    public string Snapshot()
    {
        var result = new StringBuilder()
            .AppendLine("# TYPE hookrelay_worker_info gauge")
            .AppendLine("hookrelay_worker_info 1")
            .AppendLine("# TYPE hookrelay_worker_active_jobs gauge")
            .AppendLine($"hookrelay_worker_active_jobs {Volatile.Read(ref active)}")
            .AppendLine("# TYPE hookrelay_worker_lease_conflicts_total counter")
            .AppendLine($"hookrelay_worker_lease_conflicts_total {Interlocked.Read(ref leaseConflicts)}")
            .AppendLine("# TYPE hookrelay_worker_attempt_duration_seconds summary")
            .AppendLine($"hookrelay_worker_attempt_duration_seconds_count {Interlocked.Read(ref attempts)}")
            .AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"hookrelay_worker_attempt_duration_seconds_sum {Interlocked.Read(ref milliseconds) / 1000d}"))
            .AppendLine("# TYPE hookrelay_worker_attempts_total counter");
        foreach (var item in results.OrderBy(item => item.Key, StringComparer.Ordinal))
            result.AppendLine($"hookrelay_worker_attempts_total{{result=\"{item.Key}\"}} {item.Value}");
        return result.ToString();
    }
}
