using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;
using HookRelay.Domain;
using HookRelay.Infrastructure;
using HookRelay.Webhooks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace HookRelay.Api;

public static class DemoEndpoints
{
    private const string CookieName = "hookrelay_demo";
    private const string CookiePath = "/api/v1/demo";
    private const string ControlClient = "demo-receiver-control";
    private const int EventLimit = 10;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private static readonly string[] EventTypes =
        ["order.created", "order.cancelled", "payment.completed", "payment.failed", "shipment.created", "user.registered"];
    private static readonly IReadOnlyDictionary<string, string> Destinations = new Dictionary<string, string>
    {
        ["warehouse"] = "Warehouse",
        ["accounting"] = "Accounting",
        ["shipping"] = "Shipping"
    };
    private static readonly IReadOnlySet<string> Modes = new HashSet<string>(StringComparer.Ordinal)
    {
        "success", "temporary", "permanent", "rateLimited", "slow", "timeout", "recoverAfter", "lostResponse"
    };

    public static IServiceCollection AddHookRelayDemo(this IServiceCollection services)
    {
        services.AddRateLimiter(options => options.AddPolicy("demo", context =>
            RateLimitPartition.GetTokenBucketLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = 90,
                    TokensPerPeriod = 45,
                    ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                    AutoReplenishment = true,
                    QueueLimit = 0
                })));
        services.AddHttpClient(ControlClient, client => client.Timeout = TimeSpan.FromSeconds(4))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false
            });
        services.AddHostedService<DemoRetention>();
        return services;
    }

    public static void MapHookRelayDemo(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/demo").WithTags("Interactive demonstration");
        group.MapGet("/", (IConfiguration configuration) => Results.Ok(new { enabled = Enabled(configuration) }));
        var sessions = group.MapGroup("/sessions");
        sessions.RequireRateLimiting("demo");
        sessions.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            if (!Enabled(context.RequestServices.GetRequiredService<IConfiguration>()))
                return Results.NotFound();
            if (context.Request.Headers["Sec-Fetch-Site"] == "cross-site")
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            context.Response.Headers.CacheControl = "no-store";
            return await next(invocation);
        });
        sessions.MapPost("/", StartAsync);
        sessions.MapGet("/{id:guid}", ReadAsync);
        sessions.MapPost("/{id:guid}/events", PublishAsync);
        sessions.MapPut("/{id:guid}/endpoints/{endpointId:guid}", SetModeAsync);
    }

    private static bool Enabled(IConfiguration configuration) =>
        configuration.GetValue<bool>("Demo:Enabled") &&
        configuration.GetValue<bool>("Webhooks:DemoModeEnabled") &&
        DemoBase(configuration) is not null &&
        configuration["Demo:SigningSecret"] is { Length: >= 32 } &&
        configuration["Demo:ControlSecret"] is { Length: >= 32 };

    private static Uri? DemoBase(IConfiguration configuration)
    {
        if (Uri.TryCreate(configuration["Webhooks:DemoReceiverBase"], UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https" && uri.AbsolutePath == "/"
            && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
            && string.IsNullOrEmpty(uri.UserInfo))
            return uri;
        return null;
    }

    private static IDataProtector Protector(IDataProtectionProvider provider) =>
        provider.CreateProtector("HookRelay.DemoSession.Cookie.v1");

    private static Guid? ReadCookie(HttpContext context, IDataProtectionProvider provider)
    {
        if (!context.Request.Cookies.TryGetValue(CookieName, out var cookie)) return null;
        try
        {
            var fields = Protector(provider).Unprotect(cookie).Split('|');
            if (fields.Length == 2 && Guid.TryParseExact(fields[0], "N", out var id)
                && long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var expiry)
                && expiry > DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                return id;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
        return null;
    }

    private static async Task<IResult> StartAsync(HttpContext context, RelayDbContext db,
        IDataProtectionProvider provider, SigningSecrets signing, IConfiguration configuration, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var activeSince = now - Lifetime;
        if (ReadCookie(context, provider) is Guid current)
        {
            var existing = await db.Organizations.AsNoTracking()
                .FirstOrDefaultAsync(org => org.Id == current && org.IsDemo && org.CreatedAt > activeSince, ct);
            if (existing is not null) return Results.Ok(await SnapshotAsync(db, existing, ct));
        }

        // All API replicas share this admission lock and count demo sessions in PostgreSQL.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(1184537355, 1)", ct);
        var createdSince = now.AddHours(-24);
        if (await db.Organizations.CountAsync(org => org.IsDemo && org.CreatedAt > activeSince, ct) >= 48
            || await db.Organizations.CountAsync(org => org.IsDemo && org.CreatedAt > createdSince, ct) >= 128)
        {
            context.Response.Headers.RetryAfter = "300";
            return Results.Problem("The shared demonstration is at capacity. Try again later.", statusCode: 429);
        }

        var org = new Organization { Name = "Interactive demo", CreatedAt = now, IsDemo = true };
        org.Slug = $"demo-{org.Id:N}";
        var application = new RelayApplication
        {
            OrganizationId = org.Id,
            Name = "Demo store",
            Environment = "development",
            CreatedAt = now
        };
        var protectedSecret = signing.Protect(configuration["Demo:SigningSecret"]!);
        var receiver = DemoBase(configuration)!;
        db.Organizations.Add(org);
        db.Applications.Add(application);
        db.Endpoints.AddRange(Destinations.Select(destination => new WebhookEndpoint
        {
            OrganizationId = org.Id,
            ApplicationId = application.Id,
            Name = destination.Value,
            Url = new Uri(receiver, $"webhooks/{org.Id:N}/{destination.Key}").AbsoluteUri,
            Description = "success",
            EventTypes = EventTypes,
            IsDemo = true,
            TimeoutSeconds = 3,
            MaxAttempts = 6,
            MaxRetryAgeSeconds = 90,
            RetryBaseSeconds = 2,
            RateLimitPerMinute = 150,
            ConcurrencyLimit = 2,
            ProtectedSecret = protectedSecret,
            CreatedAt = now
        }));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        var expiresAt = now + Lifetime;
        var token = Protector(provider).Protect($"{org.Id:N}|{expiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}");
        context.Response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps,
            Path = CookiePath,
            Expires = expiresAt,
            IsEssential = true
        });
        return Results.Ok(await SnapshotAsync(db, org, ct));
    }

    private static async Task<Organization?> AuthorizedAsync(Guid id, HttpContext context, RelayDbContext db,
        IDataProtectionProvider provider, CancellationToken ct)
    {
        if (ReadCookie(context, provider) != id) return null;
        var activeSince = DateTimeOffset.UtcNow - Lifetime;
        return await db.Organizations.AsNoTracking().FirstOrDefaultAsync(
            org => org.Id == id && org.IsDemo && org.CreatedAt > activeSince, ct);
    }

    private static async Task<IResult> ReadAsync(Guid id, HttpContext context, RelayDbContext db,
        IDataProtectionProvider provider, CancellationToken ct)
    {
        var org = await AuthorizedAsync(id, context, db, provider, ct);
        return org is null ? Results.NotFound() : Results.Ok(await SnapshotAsync(db, org, ct));
    }

    private static async Task<IResult> PublishAsync(Guid id, DemoEvent request, HttpContext context,
        RelayDbContext db, IDataProtectionProvider provider, EventIngestion ingestion, CancellationToken ct)
    {
        if (await AuthorizedAsync(id, context, db, provider, ct) is null) return Results.NotFound();
        if (!EventTypes.Contains(request.Type, StringComparer.Ordinal))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["type"] = ["Choose a supported demonstration event type."] });

        var application = await db.Applications.AsNoTracking().SingleAsync(app => app.OrganizationId == id, ct);
        var payload = JsonSerializer.SerializeToElement(new
        {
            order_id = $"ORD-{Random.Shared.Next(1000, 10000)}",
            customer_id = $"CUS-{Random.Shared.Next(100, 1000)}",
            amount = 5000,
            currency = "PKR",
            source = "interactive demo"
        });
        var result = await ingestion.AcceptAsync(id, application.Id, request.Type, payload,
            null, Activity.Current?.Id, ct, totalEventLimit: EventLimit);
        if (result.QueueFull || result.RateLimited)
            return Results.Problem("The demonstration event quota has been reached. Check the current timeline.", statusCode: 429);
        return Results.Accepted($"{CookiePath}/sessions/{id}", new { result.EventId, result.Status, result.DeliveryCount });
    }

    private static async Task<IResult> SetModeAsync(Guid id, Guid endpointId, DemoMode request, HttpContext context,
        RelayDbContext db, IDataProtectionProvider provider, IConfiguration configuration, IHttpClientFactory clients, CancellationToken ct)
    {
        if (await AuthorizedAsync(id, context, db, provider, ct) is null) return Results.NotFound();
        if (request.Mode is null || !Modes.Contains(request.Mode) || request.FailuresBeforeRecovery is < 1 or > 5)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["mode"] = ["Choose a valid receiver mode and between one and five failures."] });
        var endpoint = await db.Endpoints.SingleOrDefaultAsync(
            candidate => candidate.Id == endpointId && candidate.OrganizationId == id && candidate.IsDemo, ct);
        if (endpoint is null) return Results.NotFound();

        var destination = Destinations.Single(pair => pair.Value == endpoint.Name).Key;
        var controlUrl = new Uri(DemoBase(configuration)!, $"control/{id:N}/{destination}");
        using var message = new HttpRequestMessage(HttpMethod.Post, controlUrl)
        {
            Content = JsonContent.Create(new { request.Mode, failuresBeforeRecovery = request.FailuresBeforeRecovery ?? 2 })
        };
        message.Headers.Add("X-HookRelay-Demo-Control", configuration["Demo:ControlSecret"]!);
        try
        {
            using var response = await clients.CreateClient(ControlClient).SendAsync(message, ct);
            if (!response.IsSuccessStatusCode)
                return Results.Problem("The controlled receiver rejected the change. Try again in a moment.", statusCode: 502);
        }
        catch (Exception exception) when (
            !ct.IsCancellationRequested && exception is HttpRequestException or OperationCanceledException)
        {
            return Results.Problem("The controlled receiver is unavailable. Try again in a moment.", statusCode: 502);
        }

        endpoint.Description = request.Mode;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<object> SnapshotAsync(RelayDbContext db, Organization org, CancellationToken ct)
    {
        var endpoints = await db.Endpoints.AsNoTracking().Where(endpoint => endpoint.OrganizationId == org.Id)
            .OrderBy(endpoint => endpoint.CreatedAt).ThenBy(endpoint => endpoint.Name)
            .Select(endpoint => new { endpoint.Id, endpoint.Name, Mode = endpoint.Description }).ToListAsync(ct);
        var events = await db.Events.AsNoTracking().Where(item => item.OrganizationId == org.Id)
            .OrderByDescending(item => item.CreatedAt).Select(item => new { item.Id, item.Type, item.CreatedAt }).ToListAsync(ct);
        var deliveries = await db.Deliveries.AsNoTracking().Where(item => item.OrganizationId == org.Id)
            .OrderBy(item => item.CreatedAt).ToListAsync(ct);
        var attempts = await db.Attempts.AsNoTracking().Where(item => item.OrganizationId == org.Id)
            .OrderBy(item => item.AttemptNumber)
            .Select(item => new
            {
                item.DeliveryId,
                Number = item.AttemptNumber,
                AttemptedAt = item.StartedAt,
                item.StatusCode,
                LatencyMs = item.DurationMs,
                FailureKind = item.Classification
            }).ToListAsync(ct);
        var endpointNames = endpoints.ToDictionary(endpoint => endpoint.Id, endpoint => endpoint.Name);
        var deliveriesByEvent = deliveries.ToLookup(item => item.EventId);
        var attemptsByDelivery = attempts.ToLookup(item => item.DeliveryId);

        return new
        {
            org.Id,
            ExpiresAt = org.CreatedAt + Lifetime,
            RemainingEvents = Math.Max(0, EventLimit - events.Count),
            Endpoints = endpoints,
            Events = events.Select(item => new
            {
                item.Id,
                item.Type,
                item.CreatedAt,
                Deliveries = deliveriesByEvent[item.Id].Select(delivery => new
                {
                    delivery.Id,
                    delivery.EndpointId,
                    EndpointName = endpointNames[delivery.EndpointId],
                    Status = delivery.Status.ToString(),
                    delivery.NextAttemptAt,
                    Attempts = attemptsByDelivery[delivery.Id]
                })
            })
        };
    }

    public sealed record DemoEvent(string Type);
    public sealed record DemoMode(string? Mode, int? FailuresBeforeRecovery);

    private sealed class DemoRetention(IServiceScopeFactory scopes, ILogger<DemoRetention> logger) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<RelayDbContext>();
                    var cutoff = DateTimeOffset.UtcNow.AddHours(-25);
                    await db.Organizations.Where(org => org.IsDemo && org.CreatedAt < cutoff).ExecuteDeleteAsync(stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Demo retention failed with {ErrorType}", exception.GetType().Name);
                }
            }
        }
    }
}
