using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HookRelay.Domain;
using HookRelay.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace HookRelay.Api;

internal sealed record PublishEvent(string? Type, JsonElement Data);

internal static partial class Publisher
{
    private const string ApiKeySlot = "HookRelay.PublisherCredential";
    private const int PrefixLength = 19;
    internal const int MaxBodyBytes = 256 * 1024;
    internal const string WriteScope = "events:write";

    internal static void MapPublisher(this RouteGroupBuilder routes) => routes
        .MapPost("/events", AcceptAsync)
        .RequireRateLimiting("publisher")
        .WithTags("Publisher")
        .WithSummary("Durably accept an event as an asynchronous fan-out job.")
        .Produces<AcceptedEvent>(StatusCodes.Status202Accepted)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status429TooManyRequests);

    internal static string GetTenantPartition(HttpContext context) =>
        context.Items.TryGetValue(ApiKeySlot, out var value) && value is ApiKey key
            ? key.OrganizationId.ToString()
            : context.Connection.RemoteIpAddress?.ToString() ?? "anonymous";

    internal static async Task AuthenticateAsync(HttpContext context, RequestDelegate next)
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer hr_", StringComparison.OrdinalIgnoreCase) &&
            authorization.Length == 53)
        {
            var raw = authorization[7..];
            var prefix = raw[..PrefixLength];
            var db = context.RequestServices.GetRequiredService<RelayDbContext>();
            var key = await db.ApiKeys.AsNoTracking().FirstOrDefaultAsync(candidate =>
                candidate.Prefix == prefix && candidate.RevokedAt == null &&
                (candidate.ExpiresAt == null || candidate.ExpiresAt > DateTimeOffset.UtcNow),
                context.RequestAborted);
            if (key is not null && key.Scope.Split(' ').Contains(WriteScope, StringComparer.Ordinal) &&
                Matches(raw, key.SecretHash))
                context.Items[ApiKeySlot] = key;
        }
        await next(context);
    }

    private static async Task<IResult> AcceptAsync(PublishEvent request, HttpContext context, RelayDbContext db,
        EventIngestion ingestion, CancellationToken cancellationToken)
    {
        if (!context.Items.TryGetValue(ApiKeySlot, out var value) || value is not ApiKey key)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return ApiResults.Problem(401, "A valid events:write API key is required.");
        }
        if (request.Type is null || !ValidEventType(request.Type))
            return ApiResults.Invalid("type", "Use 1–100 letters, digits, periods, hyphens or underscores.");
        if (request.Data.ValueKind != JsonValueKind.Object)
            return ApiResults.Invalid("data", "An event data object is required.");
        if (context.Request.ContentLength > MaxBodyBytes)
            return ApiResults.Problem(413, "Event body exceeds 256 KiB.");
        var headers = context.Request.Headers["Idempotency-Key"];
        string? idempotencyKey = headers.Count > 0 ? headers[0] : null;
        if (headers.Count > 1 || idempotencyKey is not null && !ValidKeyHeader().IsMatch(idempotencyKey))
            return ApiResults.Invalid("Idempotency-Key", "Use 1–120 visible ASCII characters with no spaces or commas.");

        var traceParent = Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.Id : null;
        HookRelay.Application.IngestionResult result;
        try
        {
            result = await ingestion.AcceptAsync(key.OrganizationId, key.ApplicationId, request.Type,
                request.Data, idempotencyKey, traceParent, cancellationToken);
        }
        catch (DbUpdateException exception) when
            (exception.InnerException is Npgsql.PostgresException { SqlState: "22P05" or "22003" })
        {
            return ApiResults.Invalid("data", "The event data contains a character or number outside the supported range.");
        }
        if (result.Conflict)
            return ApiResults.Problem(409, "Idempotency key is already associated with a different request.");
        if (result.RateLimited)
        {
            context.Response.Headers.RetryAfter = "60";
            return ApiResults.Problem(429, "Organization event rate limit exceeded.");
        }
        if (result.QueueFull)
        {
            context.Response.Headers.RetryAfter = "10";
            return ApiResults.Problem(429, "The organization delivery queue is full.");
        }
        if (!result.Duplicate)
            ApiMetrics.AcceptedEvents.Add(1);
        try
        {
            await TrackUsageAsync(db, key, cancellationToken);
        }
        catch (Exception exception) when (exception is Npgsql.NpgsqlException or TimeoutException)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(Publisher))
                .LogWarning("Could not record API key usage after acceptance.");
        }
        return Results.Accepted($"/api/v1/organizations/{key.OrganizationId}/events/{result.EventId}",
            new AcceptedEvent(result.EventId, result.Status, result.DeliveryCount, result.Duplicate));
    }

    internal static async Task TrackUsageAsync(RelayDbContext db, ApiKey key, CancellationToken cancellationToken)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-5);
        if (key.LastUsedAt >= cutoff)
            return;
        var now = DateTimeOffset.UtcNow;
        await db.ApiKeys.Where(candidate => candidate.Id == key.Id && candidate.OrganizationId == key.OrganizationId &&
                candidate.RevokedAt == null && (candidate.LastUsedAt == null || candidate.LastUsedAt < cutoff))
            .ExecuteUpdateAsync(setters => setters.SetProperty(candidate => candidate.LastUsedAt, now), cancellationToken);
    }

    internal static bool ValidEventType(string value) => EventTypePattern().IsMatch(value);

    internal static (string Secret, string Prefix, string Hash) GenerateKey()
    {
        var secret = "hr_" + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        return (secret, secret[..PrefixLength], Hash(secret));
    }

    internal static string Hash(string secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    internal static bool Matches(string value, string expectedHash)
    {
        var computed = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return CryptographicOperations.FixedTimeEquals(computed, Convert.FromHexString(expectedHash));
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z", RegexOptions.CultureInvariant)]
    private static partial Regex EventTypePattern();

    [GeneratedRegex(@"\A[!-+--~]{1,120}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidKeyHeader();

    internal sealed record AcceptedEvent(Guid Id, string Status, int DeliveryCount, bool Duplicate)
    {
        public Guid EventId => Id;
    }
}

internal static class ApiMetrics
{
    public const string MeterName = "HookRelay.Api";
    private static readonly Meter Meter = new(MeterName);
    public static readonly Counter<long> AcceptedEvents = Meter.CreateCounter<long>("hookrelay.api.events.accepted");
}
