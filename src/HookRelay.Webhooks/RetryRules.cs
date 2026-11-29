using System.Net.Http.Headers;

namespace HookRelay.Webhooks;

public static class RetryRules
{
    private static readonly TimeSpan MaximumDelay = TimeSpan.FromHours(6);

    public static bool IsSuccessful(int statusCode) => statusCode is >= 200 and <= 299;

    public static string ClassifyHttp(int statusCode) => statusCode switch
    {
        >= 200 and <= 299 => "delivered",
        >= 300 and <= 399 => "redirect_rejected",
        408 => "receiver_timeout",
        425 => "too_early",
        429 => "rate_limited",
        >= 500 and <= 599 => "server_error",
        _ => "permanent_http_error"
    };

    public static bool IsTemporary(int statusCode) => statusCode is 408 or 425 or 429 or (>= 500 and <= 599);

    public static DateTimeOffset? Schedule(
        DateTimeOffset now, DateTimeOffset runStartedAt, int attemptNumber,
        int maxAttempts, TimeSpan maxAge, TimeSpan baseDelay, RetryConditionHeaderValue? retryAfter,
        double jitter)
    {
        if (attemptNumber >= maxAttempts || now >= runStartedAt + maxAge)
            return null;

        // Positive jitter above the nominal exponential floor preserves a steady minimum retry interval.
        var exponentialSeconds = baseDelay.TotalSeconds * Math.Pow(2, Math.Clamp(attemptNumber - 1, 0, 20));
        var delaySeconds = Math.Min(MaximumDelay.TotalSeconds, exponentialSeconds * (1 + 0.25 * Math.Clamp(jitter, 0, 1)));
        var receiverDelay = retryAfter?.Delta ?? (retryAfter?.Date - now);
        if (receiverDelay is { } requestedDelay)
            delaySeconds = Math.Max(delaySeconds, Math.Min(requestedDelay.TotalSeconds, MaximumDelay.TotalSeconds));

        var next = now + TimeSpan.FromSeconds(delaySeconds);
        return next < runStartedAt + maxAge ? next : null;
    }
}
