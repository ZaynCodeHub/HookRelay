namespace HookRelay.DemoReceiver;

internal static class DemoModes
{
    public const string Success = "success";
    public const string Temporary = "temporary";
    public const string Permanent = "permanent";
    public const string RateLimited = "rateLimited";
    public const string Slow = "slow";
    public const string Timeout = "timeout";
    public const string RecoverAfter = "recoverAfter";
    public const string LostResponse = "lostResponse";

    public static readonly HashSet<string> All = new(StringComparer.Ordinal)
    {
        Success, Temporary, Permanent, RateLimited, Slow, Timeout, RecoverAfter, LostResponse
    };
}

internal enum DemoAction
{
    Process, AckDuplicate, Temporary, Permanent, RateLimited, Slow, Timeout, LostResponse
}

internal sealed record ReceiverStats(
    string Mode, int FailuresBeforeRecovery, int Attempts, int Processed, int Duplicates, int LostResponses);

internal sealed class DemoReceiverSessions(TimeProvider clock, int maximumDeliveries)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private const int MaximumSessions = 512;
    private readonly Dictionary<Guid, Session> sessions = [];
    private readonly object gate = new();

    public EndpointState? TryGetOrCreate(Guid id, string endpoint)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (sessions.TryGetValue(id, out var session) && session.ExpiresAt > now)
                return session.Endpoints[endpoint];

            foreach (var expired in sessions.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
                sessions.Remove(expired);
            if (sessions.Count >= MaximumSessions)
                return null;

            session = new Session(now + Lifetime, maximumDeliveries);
            sessions.Add(id, session);
            return session.Endpoints[endpoint];
        }
    }

    private sealed class Session(DateTimeOffset expiresAt, int maximumDeliveries)
    {
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public Dictionary<string, EndpointState> Endpoints { get; } = new(StringComparer.Ordinal)
        {
            ["warehouse"] = new(maximumDeliveries),
            ["accounting"] = new(maximumDeliveries),
            ["shipping"] = new(maximumDeliveries)
        };
    }
}

internal sealed class EndpointState(int maximumDeliveries)
{
    private readonly object gate = new();
    private readonly HashSet<Guid> receipts = [];
    private readonly Dictionary<Guid, int> attemptsByDelivery = [];
    private string mode = DemoModes.Success;
    private int failuresBeforeRecovery = 2;
    private int attempts;
    private int duplicates;
    private int lostResponses;

    public ReceiverStats ChangeMode(string nextMode, int failures)
    {
        lock (gate)
        {
            mode = nextMode;
            failuresBeforeRecovery = failures;
            foreach (var knownId in attemptsByDelivery.Keys.ToArray())
                attemptsByDelivery[knownId] = 0;
            return GetStats();
        }
    }

    public ReceiverStats Snapshot()
    {
        lock (gate)
            return GetStats();
    }

    public DemoAction Receive(Guid deliveryId)
    {
        lock (gate)
        {
            if (receipts.Contains(deliveryId))
            {
                attempts++;
                duplicates++;
                return DemoAction.AckDuplicate;
            }

            if (!attemptsByDelivery.TryGetValue(deliveryId, out var previous) && attemptsByDelivery.Count >= maximumDeliveries)
                return DemoAction.RateLimited;

            attempts++;
            attemptsByDelivery[deliveryId] = previous + 1;
            if (mode == DemoModes.LostResponse)
            {
                receipts.Add(deliveryId);
                lostResponses++;
                return DemoAction.LostResponse;
            }

            return mode switch
            {
                DemoModes.Temporary => DemoAction.Temporary,
                DemoModes.Permanent => DemoAction.Permanent,
                DemoModes.RateLimited => DemoAction.RateLimited,
                DemoModes.Slow => DemoAction.Slow,
                DemoModes.Timeout => DemoAction.Timeout,
                DemoModes.RecoverAfter when previous < failuresBeforeRecovery => DemoAction.Temporary,
                _ => DemoAction.Process
            };
        }
    }

    public bool Process(Guid deliveryId)
    {
        lock (gate)
        {
            if (receipts.Add(deliveryId))
                return true;
            duplicates++;
            return false;
        }
    }

    private ReceiverStats GetStats()
        => new(mode, failuresBeforeRecovery, attempts, receipts.Count, duplicates, lostResponses);
}
