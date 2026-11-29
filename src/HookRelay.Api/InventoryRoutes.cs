using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using HookRelay.Domain;
using HookRelay.Infrastructure;
using HookRelay.Webhooks;
using Microsoft.EntityFrameworkCore;

namespace HookRelay.Api;

internal static class InventoryRoutes
{
    public static void MapInventory(this RouteGroupBuilder tenant)
    {
        var applications = tenant.MapGroup("/applications").WithTags("Applications");
        applications.MapGet("", Applications);
        applications.MapGet("/{id:guid}", GetApplication);
        applications.MapPost("", CreateApplication).MinimumRole(OrganizationRole.Developer);
        applications.MapPatch("/{id:guid}", UpdateApplication).MinimumRole(OrganizationRole.Developer);
        tenant.MapGet("/environments", Environments).WithTags("Applications");

        var endpoints = tenant.MapGroup("/endpoints").WithTags("Endpoints");
        endpoints.MapGet("", Endpoints);
        endpoints.MapGet("/{id:guid}", GetEndpoint);
        endpoints.MapPost("", CreateEndpoint).MinimumRole(OrganizationRole.Developer);
        endpoints.MapPatch("/{id:guid}", UpdateEndpoint).MinimumRole(OrganizationRole.Developer);
        endpoints.MapDelete("/{id:guid}", DeleteEndpoint).MinimumRole(OrganizationRole.Developer);
        endpoints.MapPost("/{id:guid}/rotate-secret", RotateSigningSecret).MinimumRole(OrganizationRole.Developer);
        endpoints.MapPost("/{id:guid}/test", TestEndpoint).MinimumRole(OrganizationRole.Developer)
            .RequireRateLimiting("connection-test");

        var keys = tenant.MapGroup("/api-keys").WithTags("API keys");
        keys.MapGet("", Keys);
        keys.MapGet("/{id:guid}", GetKey);
        keys.MapPost("", CreateKey).MinimumRole(OrganizationRole.Developer);
        keys.MapPost("/{id:guid}/rotate", RotateKey).MinimumRole(OrganizationRole.Developer);
        keys.MapDelete("/{id:guid}", RevokeKey).MinimumRole(OrganizationRole.Developer);
        keys.MapPost("/{id:guid}/revoke", RevokeKey).MinimumRole(OrganizationRole.Developer);
    }

    private static Task<IResult> Applications(Guid organizationId, RelayDbContext db, string? search,
        string? environment, int? page, int? pageSize, CancellationToken token)
    {
        var query = db.Applications.AsNoTracking().Where(item => item.OrganizationId == organizationId);
        if (Management.SearchPattern(search) is { } pattern)
            query = query.Where(item => EF.Functions.ILike(item.Name, pattern) ||
                EF.Functions.ILike(item.Description, pattern));
        if (!string.IsNullOrEmpty(environment))
            query = query.Where(item => item.Environment == environment);
        return Management.PagedAsync(query.OrderByDescending(item => item.CreatedAt).ThenBy(item => item.Id),
            page, pageSize, token);
    }

    private static async Task<IResult> GetApplication(Guid organizationId, Guid id, RelayDbContext db,
        CancellationToken token)
    {
        var application = await db.Applications.AsNoTracking().SingleOrDefaultAsync(item =>
            item.OrganizationId == organizationId && item.Id == id, token);
        return application is null ? ApiResults.Missing() : Results.Ok(application);
    }

    private static Task<IResult> CreateApplication(Guid organizationId, ApplicationRequest body, HttpContext context,
        RelayDbContext db, CancellationToken token) => SaveApplication(organizationId, null, body, context, db, token);

    private static Task<IResult> UpdateApplication(Guid organizationId, Guid id, ApplicationRequest body,
        HttpContext context, RelayDbContext db, CancellationToken token) => SaveApplication(organizationId, id, body,
        context, db, token);

    private static async Task<IResult> SaveApplication(Guid organizationId, Guid? id, ApplicationRequest body,
        HttpContext context, RelayDbContext db, CancellationToken token)
    {
        var application = id is Guid appId
            ? await db.Applications.SingleOrDefaultAsync(item => item.OrganizationId == organizationId && item.Id == appId, token)
            : new RelayApplication { OrganizationId = organizationId };
        if (application is null)
            return ApiResults.Missing();
        var name = body.Name?.Trim() ?? application.Name;
        var description = body.Description?.Trim() ?? application.Description;
        var environment = body.Environment?.Trim().ToLowerInvariant() ?? application.Environment;
        if (name.Length is 0 or > 100)
            return ApiResults.Invalid("name", "Use an application name of 1–100 characters.");
        if (description.Length > 500)
            return ApiResults.Invalid("description", "Use at most 500 characters.");
        if (environment is not ("development" or "staging" or "production"))
            return ApiResults.Invalid("environment", "Choose development, staging or production.");
        application.Name = name;
        application.Description = description;
        application.Environment = environment;
        if (id is null)
            db.Applications.Add(application);
        db.AddAudit(context, organizationId, id is null ? "application.created" : "application.updated",
            "application", application.Id);
        await db.SaveChangesAsync(token);
        return id is null
            ? Results.Created($"{Management.BasePath}/{organizationId}/applications/{application.Id}", application)
            : Results.Ok(application);
    }

    private static async Task<IResult> Environments(Guid organizationId, RelayDbContext db, CancellationToken token)
    {
        var groups = await db.Applications.AsNoTracking().Where(item => item.OrganizationId == organizationId)
            .GroupBy(item => item.Environment).Select(group => new { Name = group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Name, item => item.Count, token);
        string[] names = ["development", "staging", "production"];
        var items = names.Select(name => new { id = name, name, applicationCount = groups.GetValueOrDefault(name) });
        return Results.Ok(new { items, total = names.Length, page = 1, pageSize = names.Length });
    }

    private static Task<IResult> Endpoints(Guid organizationId, RelayDbContext db, string? search, Guid? applicationId,
        bool? enabled, int? page, int? pageSize, CancellationToken token)
    {
        var query = ActiveEndpoints(db, organizationId).AsNoTracking();
        if (Management.SearchPattern(search) is { } pattern)
            query = query.Where(item => EF.Functions.ILike(item.Name, pattern) || EF.Functions.ILike(item.Url, pattern));
        if (applicationId is Guid application)
            query = query.Where(item => item.ApplicationId == application);
        if (enabled is bool isEnabled)
            query = query.Where(item => item.Enabled == isEnabled);
        return Management.PagedAsync(query.OrderByDescending(item => item.CreatedAt).ThenBy(item => item.Id)
            .Select(item => new EndpointView(item.Id, item.ApplicationId, item.Name, item.Url, item.Description,
                item.EventTypes, item.Enabled, item.TimeoutSeconds, item.MaxAttempts, item.MaxRetryAgeSeconds / 3600.0,
                item.RetryBaseSeconds, item.RateLimitPerMinute, item.ConcurrencyLimit, item.CreatedAt)),
            page, pageSize, token);
    }

    private static async Task<IResult> GetEndpoint(Guid organizationId, Guid id, RelayDbContext db,
        CancellationToken token)
    {
        var endpoint = await ActiveEndpoints(db, organizationId).AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == id, token);
        return endpoint is null ? ApiResults.Missing() : Results.Ok(EndpointView.From(endpoint));
    }

    private static IQueryable<WebhookEndpoint> ActiveEndpoints(RelayDbContext db, Guid organizationId) =>
        db.Endpoints.Where(item => item.OrganizationId == organizationId && item.DeletedAt == null && !item.IsDemo);

    private static Task<IResult> CreateEndpoint(Guid organizationId, EndpointRequest body, HttpContext context,
        RelayDbContext db, DestinationPolicy policy, SigningSecrets signing, CancellationToken token) =>
        SaveEndpoint(organizationId, null, body, context, db, policy, signing, token);

    private static Task<IResult> UpdateEndpoint(Guid organizationId, Guid id, EndpointRequest body, HttpContext context,
        RelayDbContext db, DestinationPolicy policy, SigningSecrets signing, CancellationToken token) =>
        SaveEndpoint(organizationId, id, body, context, db, policy, signing, token);

    private static async Task<IResult> SaveEndpoint(Guid organizationId, Guid? id, EndpointRequest body,
        HttpContext context, RelayDbContext db, DestinationPolicy policy, SigningSecrets signing, CancellationToken token)
    {
        var endpoint = id is Guid existingId
            ? await ActiveEndpoints(db, organizationId).SingleOrDefaultAsync(item => item.Id == existingId, token)
            : new WebhookEndpoint { OrganizationId = organizationId, ApplicationId = body.ApplicationId ?? Guid.Empty };
        if (endpoint is null)
            return ApiResults.Missing();
        if (id is not null && body.ApplicationId is Guid selected && selected != endpoint.ApplicationId)
            return ApiResults.Invalid("applicationId", "Create a new endpoint to change applications.");
        if (id is null && !await ApplicationExists(db, organizationId, endpoint.ApplicationId, token))
            return ApiResults.Missing();

        var name = body.Name?.Trim() ?? endpoint.Name;
        var description = body.Description?.Trim() ?? endpoint.Description;
        var url = body.Url?.Trim() ?? endpoint.Url;
        var types = body.EventTypes?.Select(value => value?.Trim() ?? "").Distinct(StringComparer.Ordinal).ToArray()
            ?? endpoint.EventTypes;
        if (name.Length is 0 or > 100)
            return ApiResults.Invalid("name", "Use an endpoint name of 1–100 characters.");
        if (description.Length > 500)
            return ApiResults.Invalid("description", "Use at most 500 characters.");
        if (url.Length is 0 or > 2048)
            return ApiResults.Invalid("url", "Enter an HTTPS destination URL within 2,048 characters.");
        if (types.Length is < 1 or > 100 || types.Any(value => value != "*" && !Publisher.ValidEventType(value)))
            return ApiResults.Invalid("eventTypes", "Supply 1–100 event types or * to receive all event types.");
        if (body.TimeoutSeconds is < 1 or > 60 || body.MaxAttempts is < 1 or > 30 ||
            body.MaxRetryHours is < 0.01 or > 168 || body.RetryBaseSeconds is < 1 or > 86_400 ||
            body.RateLimit is < 1 or > 60_000 || body.RateLimitPerMinute is < 1 or > 60_000 ||
            body.ConcurrencyLimit is < 1 or > 100)
            return ApiResults.Invalid("retryPolicy", "Use limits within the supported endpoint ranges.");
        if (id is null || body.Url is not null || body.Enabled == true && !endpoint.Enabled)
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                await policy.ValidateAsync(url, internalDemo: false, deadline.Token);
            }
            catch (DestinationRejectedException exception) { return ApiResults.Invalid("url", exception.Message); }
            catch (DestinationResolutionException) { return ApiResults.Invalid("url", "The destination hostname could not be resolved."); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return ApiResults.Invalid("url", "Destination validation timed out.");
            }
        }
        endpoint.Name = name;
        endpoint.Description = description;
        endpoint.Url = url;
        endpoint.EventTypes = types;
        endpoint.Enabled = body.Enabled ?? endpoint.Enabled;
        endpoint.TimeoutSeconds = body.TimeoutSeconds ?? endpoint.TimeoutSeconds;
        endpoint.MaxAttempts = body.MaxAttempts ?? endpoint.MaxAttempts;
        endpoint.MaxRetryAgeSeconds = body.MaxRetryHours is double hours
            ? (int)Math.Round(hours * 3600) : endpoint.MaxRetryAgeSeconds;
        endpoint.RetryBaseSeconds = body.RetryBaseSeconds ?? endpoint.RetryBaseSeconds;
        endpoint.RateLimitPerMinute = body.RateLimitPerMinute ?? body.RateLimit ?? endpoint.RateLimitPerMinute;
        endpoint.ConcurrencyLimit = body.ConcurrencyLimit ?? endpoint.ConcurrencyLimit;
        string? secret = null;
        if (id is null)
        {
            secret = SigningSecrets.Generate();
            endpoint.ProtectedSecret = signing.Protect(secret);
            db.Endpoints.Add(endpoint);
        }
        db.AddAudit(context, organizationId, id is null ? "endpoint.created" : "endpoint.updated", "endpoint", endpoint.Id);
        await db.SaveChangesAsync(token);

        var view = EndpointView.From(endpoint) with { SigningSecret = secret };
        return id is null
            ? Results.Created($"{Management.BasePath}/{organizationId}/endpoints/{endpoint.Id}", view)
            : Results.Ok(view);
    }

    private static async Task<IResult> RotateSigningSecret(Guid organizationId, Guid id, HttpContext context, RelayDbContext db,
        SigningSecrets signing, CancellationToken token)
    {
        var endpoint = await ActiveEndpoints(db, organizationId).SingleOrDefaultAsync(item => item.Id == id, token);
        if (endpoint is null)
            return ApiResults.Missing();
        var secret = SigningSecrets.Generate();
        endpoint.ProtectedSecret = signing.Protect(secret);
        db.AddAudit(context, organizationId, "endpoint.secret_rotated", "endpoint", id);
        await db.SaveChangesAsync(token);
        return Results.Ok(new { id, signingSecret = secret, secret });
    }

    private static async Task<IResult> DeleteEndpoint(Guid organizationId, Guid id, HttpContext context,
        DeliveryQueue queue, CancellationToken token) =>
        await queue.CancelEndpointAsync(organizationId, id, token, context.UserId())
            ? Results.NoContent() : ApiResults.Missing();

    private static async Task<IResult> TestEndpoint(Guid organizationId, Guid id, RelayDbContext db, IHttpClientFactory clients,
        SigningSecrets signing, HttpContext context, CancellationToken token)
    {
        var endpoint = await ActiveEndpoints(db, organizationId).AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == id, token);
        if (endpoint is null)
            return ApiResults.Missing();
        if (!endpoint.Enabled)
            return ApiResults.Problem(409, "Enable the endpoint before testing.");
        var deliveryId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = eventId,
            deliveryId,
            type = "hookrelay.test",
            createdAt = DateTimeOffset.UtcNow,
            data = new { connectionTest = true }
        });
        string secret;
        try { secret = signing.Unprotect(endpoint.ProtectedSecret); }
        catch (CryptographicException) { return ApiResults.Problem(409, "The endpoint signing secret must be rotated."); }
        db.AddAudit(context, organizationId, "endpoint.connection_test", "endpoint", id);
        await db.SaveChangesAsync(token);
        var start = Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(10, endpoint.TimeoutSeconds)));
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.Url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add(WebhookSigning.DeliveryHeader, deliveryId.ToString());
        request.Headers.Add(WebhookSigning.TimestampHeader, timestamp.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add(WebhookSigning.SignatureHeader, WebhookSigning.Sign(secret, deliveryId, timestamp, body));
        request.Headers.Add(WebhookSigning.AttemptHeader, "1");
        try
        {
            using var client = clients.CreateClient(WebhookTransport.ExternalClient);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            return Results.Ok(new
            {
                success = response.IsSuccessStatusCode,
                statusCode = (int)response.StatusCode,
                durationMs = (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds
            });
        }
        catch (DestinationRejectedException) { return ApiResults.Invalid("url", "Destination is prohibited."); }
        catch (HttpRequestException) { return ApiResults.Problem(502, "The configured destination could not be contacted."); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return ApiResults.Problem(504, "The configured destination timed out.");
        }
    }

    private static Task<IResult> Keys(Guid organizationId, RelayDbContext db, string? search, Guid? applicationId,
        int? page, int? pageSize, CancellationToken token)
    {
        var query = db.ApiKeys.AsNoTracking().Where(item => item.OrganizationId == organizationId);
        if (Management.SearchPattern(search) is { } pattern)
            query = query.Where(item => EF.Functions.ILike(item.Name, pattern) || EF.Functions.ILike(item.Prefix, pattern));
        if (applicationId is Guid application)
            query = query.Where(item => item.ApplicationId == application);
        return Management.PagedAsync(query.OrderByDescending(item => item.CreatedAt).ThenBy(item => item.Id)
            .Select(item => new KeyView(item.Id, item.ApplicationId, item.Name, item.Prefix, new[] { item.Scope },
                item.CreatedAt, item.ExpiresAt, item.RevokedAt, item.LastUsedAt)), page, pageSize, token);
    }

    private static async Task<IResult> GetKey(Guid organizationId, Guid id, RelayDbContext db, CancellationToken token)
    {
        var key = await db.ApiKeys.AsNoTracking().SingleOrDefaultAsync(item =>
            item.OrganizationId == organizationId && item.Id == id, token);
        return key is null ? ApiResults.Missing() : Results.Ok(KeyView.From(key));
    }

    private static async Task<IResult> CreateKey(Guid organizationId, ApiKeyRequest body, HttpContext context,
        RelayDbContext db, CancellationToken token)
    {
        var name = body.Name?.Trim() ?? "";
        if (name.Length is 0 or > 100)
            return ApiResults.Invalid("name", "Use an API key name of 1–100 characters.");
        if (body.ExpiresAt <= DateTimeOffset.UtcNow)
            return ApiResults.Invalid("expiresAt", "Choose a future expiration.");
        if (body.Scopes is { } scopes && (scopes.Length != 1 || scopes[0] != Publisher.WriteScope))
            return ApiResults.Invalid("scopes", "The supported scope is events:write.");
        if (body.ApplicationId is not Guid application || !await ApplicationExists(db, organizationId, application, token))
            return ApiResults.Missing();

        var (key, secret) = NewKey(organizationId, application, name, body.ExpiresAt);
        db.ApiKeys.Add(key);
        db.AddAudit(context, organizationId, "api_key.created", "api_key", key.Id);
        await db.SaveChangesAsync(token);
        return Results.Created($"{Management.BasePath}/{organizationId}/api-keys/{key.Id}",
            KeyView.From(key) with { Secret = secret });
    }

    private static async Task<IResult> RotateKey(Guid organizationId, Guid id, RelayDbContext db, HttpContext context,
        CancellationToken token)
    {
        var key = await db.ApiKeys.AsNoTracking().SingleOrDefaultAsync(item =>
            item.OrganizationId == organizationId && item.Id == id, token);
        if (key is null)
            return ApiResults.Missing();
        var now = DateTimeOffset.UtcNow;
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        if (await RevokeKeyCore(db, organizationId, id, now, token) == 0)
            return ApiResults.Problem(409, "This key has already been revoked.");
        var (replacement, secret) = NewKey(organizationId, key.ApplicationId, key.Name,
            key.ExpiresAt > now ? key.ExpiresAt : null);
        db.ApiKeys.Add(replacement);
        db.AddAudit(context, organizationId, "api_key.rotated", "api_key", id);
        db.AddAudit(context, organizationId, "api_key.created", "api_key", replacement.Id);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.Created($"{Management.BasePath}/{organizationId}/api-keys/{replacement.Id}",
            KeyView.From(replacement) with { Secret = secret });
    }

    private static async Task<IResult> RevokeKey(Guid organizationId, Guid id, RelayDbContext db, HttpContext context,
        CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        if (await RevokeKeyCore(db, organizationId, id, DateTimeOffset.UtcNow, token) == 0)
            return await db.ApiKeys.AnyAsync(item => item.Id == id && item.OrganizationId == organizationId, token)
                ? Results.NoContent() : ApiResults.Missing();
        db.AddAudit(context, organizationId, "api_key.revoked", "api_key", id);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.NoContent();
    }

    private static Task<int> RevokeKeyCore(RelayDbContext db, Guid organizationId, Guid id, DateTimeOffset now,
        CancellationToken token) => db.ApiKeys
        .Where(item => item.Id == id && item.OrganizationId == organizationId && item.RevokedAt == null)
        .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.RevokedAt, now), token);

    private static (ApiKey Key, string Secret) NewKey(Guid organizationId, Guid applicationId, string name,
        DateTimeOffset? expiresAt)
    {
        var (secret, prefix, hash) = Publisher.GenerateKey();
        return (new ApiKey
        {
            OrganizationId = organizationId,
            ApplicationId = applicationId,
            Name = name,
            Prefix = prefix,
            SecretHash = hash,
            ExpiresAt = expiresAt?.ToUniversalTime()
        }, secret);
    }

    private static Task<bool> ApplicationExists(RelayDbContext db, Guid organizationId, Guid applicationId,
        CancellationToken token) => db.Applications.AnyAsync(
        item => item.OrganizationId == organizationId && item.Id == applicationId, token);

    internal sealed record ApplicationRequest(string? Name, string? Description, string? Environment);

    internal sealed record EndpointRequest(Guid? ApplicationId, string? Name, string? Url, string? Description,
        string[]? EventTypes, bool? Enabled, int? TimeoutSeconds, int? MaxAttempts, double? MaxRetryHours,
        int? RetryBaseSeconds, int? RateLimit, int? RateLimitPerMinute, int? ConcurrencyLimit);

    internal sealed record EndpointView(Guid Id, Guid ApplicationId, string Name, string Url, string Description,
        string[] EventTypes, bool Enabled, int TimeoutSeconds, int MaxAttempts, double MaxRetryHours,
        int RetryBaseSeconds, int RateLimit, int ConcurrencyLimit, DateTimeOffset CreatedAt)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? SigningSecret { get; init; }
        public int RateLimitPerMinute => RateLimit;
        public static EndpointView From(WebhookEndpoint endpoint) => new(endpoint.Id, endpoint.ApplicationId,
            endpoint.Name, endpoint.Url, endpoint.Description, endpoint.EventTypes, endpoint.Enabled,
            endpoint.TimeoutSeconds, endpoint.MaxAttempts, endpoint.MaxRetryAgeSeconds / 3600.0,
            endpoint.RetryBaseSeconds, endpoint.RateLimitPerMinute, endpoint.ConcurrencyLimit, endpoint.CreatedAt);
    }

    internal sealed record ApiKeyRequest(Guid? ApplicationId, string? Name, DateTimeOffset? ExpiresAt, string[]? Scopes);

    internal sealed record KeyView(Guid Id, Guid ApplicationId, string Name, string Prefix, string[] Scopes,
        DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt, DateTimeOffset? LastUsedAt)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? Secret { get; init; }
        public static KeyView From(ApiKey key) => new(key.Id, key.ApplicationId, key.Name, key.Prefix, [key.Scope],
            key.CreatedAt, key.ExpiresAt, key.RevokedAt, key.LastUsedAt);
    }
}
