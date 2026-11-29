using System.Text.Json;
using HookRelay.Domain;
using HookRelay.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace HookRelay.Api;

internal static class DeliveryRoutes
{
    public static void MapDeliveryRoutes(this RouteGroupBuilder tenant)
    {
        var events = tenant.MapGroup("/events").WithTags("Events");
        events.MapGet("", Events);
        events.MapGet("/{id:guid}", GetEvent);
        events.MapPost("/{id:guid}/replay", ReplayEvent).MinimumRole(OrganizationRole.Developer);
        var deliveries = tenant.MapGroup("/deliveries").WithTags("Deliveries");
        deliveries.MapGet("", Deliveries);
        deliveries.MapGet("/{id:guid}", GetDelivery);
        deliveries.MapGet("/{id:guid}/attempts", Attempts);
        deliveries.MapGet("/{id:guid}/attempts/{attemptId:long}", GetAttempt);
        deliveries.MapPatch("/{id:guid}/note", UpdateNote).MinimumRole(OrganizationRole.Developer);
        deliveries.MapPost("/replay", Replay).MinimumRole(OrganizationRole.Developer);
        deliveries.MapPost("/{id:guid}/replay", ReplayDelivery).MinimumRole(OrganizationRole.Developer);

        var deadLetters = tenant.MapGroup("/failed-deliveries").WithTags("Dead letters");
        deadLetters.MapGet("", DeadLetters);
        deadLetters.MapGet("/export", ExportDeadLetters);
        deadLetters.MapPost("/replay", Replay).MinimumRole(OrganizationRole.Developer);
        deadLetters.MapPatch("/{id:guid}/note", UpdateNote).MinimumRole(OrganizationRole.Developer);
        tenant.MapGet("/analytics", Analytics).WithTags("Analytics");
    }

    private static async Task<IResult> Events(Guid organizationId, RelayDbContext db, Guid? applicationId,
        string? search, string? type, string? status, DateTimeOffset? from, DateTimeOffset? to,
        int? page, int? pageSize, string? sort, CancellationToken token)
    {
        var query = db.Events.AsNoTracking().Where(item => item.OrganizationId == organizationId);
        if (applicationId is Guid selectedApplication)
            query = query.Where(item => item.ApplicationId == selectedApplication);
        if (Management.SearchPattern(search) is { } pattern)
            query = Guid.TryParse(search, out var searchId) ? query.Where(item => item.Id == searchId) :
                query.Where(item => EF.Functions.ILike(item.Type, pattern));
        if (!string.IsNullOrWhiteSpace(type))
            query = query.Where(item => item.Type == type);
        if (from is DateTimeOffset beginning)
            query = query.Where(item => item.CreatedAt >= beginning.ToUniversalTime());
        if (to is DateTimeOffset end)
            query = query.Where(item => item.CreatedAt <= end.ToUniversalTime());

        var coalesced = from item in query
                        join application in db.Applications on item.ApplicationId equals application.Id
                        select new
                        {
                            item.Id,
                            item.Type,
                            item.CreatedAt,
                            item.ApplicationId,
                            ApplicationName = application.Name,
                            item.DeliveryCount,
                            DeliveredCount = db.Deliveries.Count(delivery => delivery.EventId == item.Id &&
                                delivery.Status == DeliveryStatus.Delivered),
                            Status = item.DeliveryCount == 0 ? "Accepted" :
                                db.Deliveries.Any(delivery => delivery.EventId == item.Id &&
                                    (delivery.Status == DeliveryStatus.RetryScheduled)) ? "RetryScheduled" :
                                db.Deliveries.Any(delivery => delivery.EventId == item.Id &&
                                    (delivery.Status == DeliveryStatus.Pending || delivery.Status == DeliveryStatus.Processing))
                                    ? "Pending" :
                                db.Deliveries.Any(delivery => delivery.EventId == item.Id &&
                                    (delivery.Status == DeliveryStatus.DeadLettered)) ? "Failed" :
                                db.Deliveries.Any(delivery => delivery.EventId == item.Id &&
                                    (delivery.Status == DeliveryStatus.Delivered)) ? "Delivered" : "Cancelled"
                        };
        if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "all", StringComparison.OrdinalIgnoreCase))
        {
            var requested = status.Equals("retrying", StringComparison.OrdinalIgnoreCase) ? "retryscheduled" :
                status.ToLowerInvariant();
            coalesced = coalesced.Where(item => item.Status.ToLower() == requested);
        }
        var ordered = sort?.ToLowerInvariant() is "oldest" or "createdat"
            ? coalesced.OrderBy(item => item.CreatedAt).ThenBy(item => item.Id)
            : coalesced.OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id);
        return await Management.PagedAsync(ordered, page, pageSize, token);
    }

    private static async Task<IResult> GetEvent(Guid organizationId, Guid id, RelayDbContext db, CancellationToken token)
    {
        var relayEvent = await (from item in db.Events.AsNoTracking()
                                join application in db.Applications on item.ApplicationId equals application.Id
                                where item.OrganizationId == organizationId && item.Id == id
                                select new { Item = item, ApplicationName = application.Name }).SingleOrDefaultAsync(token);
        if (relayEvent is null)
            return ApiResults.Missing();

        var totalAttempts = await (from attempt in db.Attempts
                                   join delivery in db.Deliveries on attempt.DeliveryId equals delivery.Id
                                   where attempt.OrganizationId == organizationId && delivery.EventId == id
                                   select attempt.Id).CountAsync(token);
        var stateCounts = await db.Deliveries.AsNoTracking()
            .Where(delivery => delivery.OrganizationId == organizationId && delivery.EventId == id)
            .GroupBy(delivery => delivery.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Status, item => item.Count, token);
        var related = await DeliveryQuery(db, organizationId).Where(item => item.EventId == id)
            .OrderBy(item => item.CreatedAt).ThenBy(item => item.Id).Take(1_000).ToListAsync(token);
        var attempts = await (from attempt in db.Attempts.AsNoTracking()
                              join delivery in db.Deliveries on attempt.DeliveryId equals delivery.Id
                              where attempt.OrganizationId == organizationId && delivery.EventId == id
                              orderby attempt.StartedAt descending, attempt.Id descending
                              select new AttemptView
                              {
                                  Id = attempt.Id,
                                  DeliveryId = attempt.DeliveryId,
                                  EndpointId = attempt.EndpointId,
                                  AttemptNumber = attempt.AttemptNumber,
                                  StartedAt = attempt.StartedAt,
                                  FinishedAt = attempt.FinishedAt,
                                  StatusCode = attempt.StatusCode,
                                  DurationMs = attempt.DurationMs,
                                  Classification = attempt.Classification,
                                  Detail = attempt.Detail,
                                  NextAttemptAt = attempt.NextAttemptAt,
                                  Status = attempt.Status.ToString()
                              }).Take(500).ToListAsync(token);
        var status = EventStatus(stateCounts);
        var groupedAttempts = attempts.ToLookup(item => item.DeliveryId);
        var payload = JsonSerializer.Deserialize<JsonElement>(relayEvent.Item.Payload);
        return Results.Ok(new
        {
            relayEvent.Item.Id,
            relayEvent.Item.ApplicationId,
            relayEvent.ApplicationName,
            relayEvent.Item.Type,
            relayEvent.Item.CreatedAt,
            relayEvent.Item.DeliveryCount,
            Status = status,
            Payload = payload,
            Data = payload,
            DeliveredCount = stateCounts.GetValueOrDefault(DeliveryStatus.Delivered),
            Deliveries = related.Select(delivery => delivery with
            {
                Attempts = groupedAttempts[delivery.Id].OrderBy(item => item.AttemptNumber).ToArray()
            }),
            Attempts = attempts.OrderBy(item => item.StartedAt).ThenBy(item => item.Id),
            TotalAttempts = totalAttempts
        });
    }

    private static string EventStatus(Dictionary<DeliveryStatus, int> counts)
    {
        if (counts.Count == 0) return "Accepted";
        if (counts.ContainsKey(DeliveryStatus.RetryScheduled)) return "RetryScheduled";
        if (counts.ContainsKey(DeliveryStatus.Pending) || counts.ContainsKey(DeliveryStatus.Processing)) return "Pending";
        if (counts.ContainsKey(DeliveryStatus.DeadLettered)) return "Failed";
        if (counts.ContainsKey(DeliveryStatus.Delivered)) return "Delivered";
        return "Cancelled";
    }

    private static Task<IResult> Deliveries(Guid organizationId, RelayDbContext db, Guid? applicationId, Guid? endpointId,
        Guid? eventId, string? status, string? search, int? page, int? pageSize, string? sort, CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "all", StringComparison.OrdinalIgnoreCase) &&
            !Enum.TryParse<DeliveryStatus>(status, ignoreCase: true, out _))
            return Task.FromResult(ApiResults.Invalid("status", "Choose a valid delivery status."));
        return Management.PagedAsync(FilterDeliveries(db, organizationId, applicationId, endpointId, eventId, status,
            search, sort), page, pageSize, token);
    }

    private static Task<IResult> DeadLetters(Guid organizationId, RelayDbContext db, Guid? applicationId, Guid? endpointId,
        string? search, int? page, int? pageSize, CancellationToken token) =>
        Management.PagedAsync(FilterDeliveries(db, organizationId, applicationId, endpointId, null,
            nameof(DeliveryStatus.DeadLettered), search, null), page, pageSize, token);

    private static IQueryable<DeliveryView> FilterDeliveries(RelayDbContext db, Guid organizationId, Guid? applicationId,
        Guid? endpointId, Guid? eventId, string? status, string? search, string? sort)
    {
        var deliveries = db.Deliveries.AsNoTracking().Where(item => item.OrganizationId == organizationId);
        if (applicationId is Guid application)
            deliveries = deliveries.Where(item => item.ApplicationId == application);
        if (endpointId is Guid endpoint)
            deliveries = deliveries.Where(item => item.EndpointId == endpoint);
        if (eventId is Guid related)
            deliveries = deliveries.Where(item => item.EventId == related);
        if (Enum.TryParse<DeliveryStatus>(status, ignoreCase: true, out var mode))
            deliveries = deliveries.Where(item => item.Status == mode);
        var query = DeliveryQuery(db, organizationId, deliveries);
        if (Management.SearchPattern(search) is { } pattern)
        {
            query = Guid.TryParse(search, out var id)
                ? query.Where(item => item.Id == id || item.EventId == id)
                : query.Where(item => EF.Functions.ILike(item.EndpointName, pattern) ||
                    EF.Functions.ILike(item.EventType, pattern) ||
                    item.LastFailure != null && EF.Functions.ILike(item.LastFailure, pattern));
        }
        return sort?.ToLowerInvariant() is "oldest" or "createdat"
            ? query.OrderBy(item => item.CreatedAt).ThenBy(item => item.Id)
            : query.OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id);
    }

    private static IQueryable<DeliveryView> DeliveryQuery(RelayDbContext db, Guid organizationId,
        IQueryable<Delivery>? input = null)
    {
        var deliveries = input ?? db.Deliveries.AsNoTracking().Where(item => item.OrganizationId == organizationId);
        return from delivery in deliveries
               join endpoint in db.Endpoints on delivery.EndpointId equals endpoint.Id
               join relayEvent in db.Events on delivery.EventId equals relayEvent.Id
               select new DeliveryView
               {
                   Id = delivery.Id,
                   ApplicationId = delivery.ApplicationId,
                   EventId = delivery.EventId,
                   EndpointId = delivery.EndpointId,
                   EndpointName = endpoint.Name,
                   EventType = relayEvent.Type,
                   Status = delivery.Status.ToString(),
                   AttemptCount = delivery.AttemptCount,
                   ReplayCount = delivery.ReplayCount,
                   CreatedAt = delivery.CreatedAt,
                   UpdatedAt = delivery.UpdatedAt,
                   NextAttemptAt = delivery.Status == DeliveryStatus.RetryScheduled ? delivery.NextAttemptAt : null,
                   LastFailure = delivery.LastFailure,
                   InvestigationNote = delivery.InvestigationNote
               };
    }

    private static async Task<IResult> GetDelivery(Guid organizationId, Guid id, RelayDbContext db, CancellationToken token)
    {
        var delivery = await DeliveryQuery(db, organizationId, db.Deliveries.AsNoTracking()
                .Where(item => item.OrganizationId == organizationId && item.Id == id)).SingleOrDefaultAsync(token);
        if (delivery is null)
            return ApiResults.Missing();
        var attempts = await AttemptQuery(db, organizationId, id).OrderByDescending(item => item.AttemptNumber)
            .Take(100).ToListAsync(token);
        return Results.Ok(delivery with { Attempts = attempts.OrderBy(attempt => attempt.AttemptNumber).ToArray() });
    }

    private static async Task<IResult> Attempts(Guid organizationId, Guid id, RelayDbContext db, int? page,
        int? pageSize, CancellationToken token)
    {
        if (!await db.Deliveries.AnyAsync(item => item.OrganizationId == organizationId && item.Id == id, token))
            return ApiResults.Missing();
        return await Management.PagedAsync(AttemptQuery(db, organizationId, id)
            .OrderByDescending(item => item.AttemptNumber), page, pageSize, token);
    }

    private static async Task<IResult> GetAttempt(Guid organizationId, Guid id, long attemptId, RelayDbContext db,
        CancellationToken token)
    {
        var attempt = await AttemptQuery(db, organizationId, id).SingleOrDefaultAsync(item => item.Id == attemptId, token);
        return attempt is null ? ApiResults.Missing() : Results.Ok(attempt);
    }

    private static IQueryable<AttemptView> AttemptQuery(RelayDbContext db, Guid organizationId, Guid deliveryId) =>
        db.Attempts.AsNoTracking().Where(item => item.OrganizationId == organizationId && item.DeliveryId == deliveryId)
            .Select(item => new AttemptView
            {
                Id = item.Id,
                DeliveryId = item.DeliveryId,
                EndpointId = item.EndpointId,
                AttemptNumber = item.AttemptNumber,
                StartedAt = item.StartedAt,
                FinishedAt = item.FinishedAt,
                StatusCode = item.StatusCode,
                DurationMs = item.DurationMs,
                Classification = item.Classification,
                Detail = item.Detail,
                NextAttemptAt = item.NextAttemptAt,
                Status = item.Status.ToString()
            });

    private static async Task<IResult> ReplayEvent(Guid organizationId, Guid id, HttpContext context, RelayDbContext db,
        DeliveryQueue queue, CancellationToken token)
    {
        if (!await db.Events.AnyAsync(item => item.OrganizationId == organizationId && item.Id == id, token))
            return ApiResults.Missing();
        var ids = await db.Deliveries.Where(item => item.OrganizationId == organizationId && item.EventId == id &&
                item.Status == DeliveryStatus.DeadLettered).OrderBy(item => item.Id).Select(item => item.Id)
            .Take(101).ToArrayAsync(token);
        if (ids.Length > 100)
            return ApiResults.Problem(409, "Select up to 100 failed deliveries for replay.");
        return await ReplayItems(organizationId, ids, context, db, queue, token);
    }

    private static Task<IResult> ReplayDelivery(Guid organizationId, Guid id, HttpContext context, RelayDbContext db,
        DeliveryQueue queue, CancellationToken token) =>
        ReplayItems(organizationId, [id], context, db, queue, token);

    private static Task<IResult> Replay(Guid organizationId, ReplayRequest body, HttpContext context, RelayDbContext db,
        DeliveryQueue queue, CancellationToken token) => body.Ids is not { Length: > 0 and <= 100 }
        ? Task.FromResult(ApiResults.Invalid("ids", "Provide a list of 1–100 delivery IDs."))
        : ReplayItems(organizationId, body.Ids.Distinct().ToArray(), context, db, queue, token);

    private static async Task<IResult> ReplayItems(Guid organizationId, Guid[] ids, HttpContext context, RelayDbContext db,
        DeliveryQueue queue, CancellationToken token)
    {
        if (ids.Length == 0)
            return ApiResults.Problem(409, "No failed deliveries are available to replay.");
        if (await db.Deliveries.CountAsync(item => item.OrganizationId == organizationId && ids.Contains(item.Id), token)
            != ids.Length)
            return ApiResults.Missing();
        var count = await queue.ReplayAsync(organizationId, ids, context.UserId(), token);
        return count == 0 ? ApiResults.Problem(409, "No deliveries could be queued for replay.") :
            Results.Ok(new { count, replayed = count, requested = ids.Length });
    }

    private static async Task<IResult> UpdateNote(Guid organizationId, Guid id, NoteRequest body, HttpContext context,
        RelayDbContext db, CancellationToken token)
    {
        if (body.Note is { Length: > 2000 })
            return ApiResults.Invalid("note", "Use at most 2,000 characters.");
        var delivery = await db.Deliveries.SingleOrDefaultAsync(item => item.OrganizationId == organizationId && item.Id == id,
            token);
        if (delivery is null)
            return ApiResults.Missing();
        delivery.InvestigationNote = string.IsNullOrWhiteSpace(body.Note) ? null : body.Note.Trim();
        db.AddAudit(context, organizationId, "delivery.note_updated", "delivery", id);
        await db.SaveChangesAsync(token);
        return Results.Ok(new { id, note = delivery.InvestigationNote });
    }

    private static async Task<IResult> ExportDeadLetters(Guid organizationId, RelayDbContext db, Guid? applicationId,
        Guid? endpointId, string? search, CancellationToken token)
    {
        var failures = await FilterDeliveries(db, organizationId, applicationId, endpointId, null,
            nameof(DeliveryStatus.DeadLettered), search, null).Take(1_000)
            .Select(item => new
            {
                item.Id,
                item.EventId,
                item.EndpointId,
                item.Status,
                item.AttemptCount,
                item.CreatedAt,
                item.UpdatedAt,
                Classification = item.LastFailure
            }).ToListAsync(token);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(failures, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return Results.File(bytes, "application/json", "hookrelay-failed-deliveries.json");
    }

    private static async Task<IResult> Analytics(Guid organizationId, Guid? applicationId, int? days, RelayDbContext db,
        RelayAnalytics analytics, CancellationToken token)
    {
        if (applicationId is Guid appId && !await db.Applications.AnyAsync(
                item => item.OrganizationId == organizationId && item.Id == appId, token))
            return ApiResults.Missing();
        if (days is < 1 or > 90)
            return ApiResults.Invalid("days", "Choose a timeframe of 1–90 UTC days.");
        return Results.Ok(await analytics.GetAsync(organizationId, applicationId, days ?? 7, token));
    }

    internal sealed record ReplayRequest(Guid[]? Ids);
    internal sealed record NoteRequest(string? Note);
    internal sealed record DeliveryView
    {
        public Guid Id { get; init; }
        public Guid ApplicationId { get; init; }
        public Guid EventId { get; init; }
        public Guid EndpointId { get; init; }
        public string EndpointName { get; init; } = "";
        public string EventType { get; init; } = "";
        public string Status { get; init; } = "";
        public int AttemptCount { get; init; }
        public int ReplayCount { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset UpdatedAt { get; init; }
        public DateTimeOffset? NextAttemptAt { get; init; }
        public string? LastFailure { get; init; }
        public string? InvestigationNote { get; init; }

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public AttemptView[]? Attempts { get; init; }
        public string? FailureReason => LastFailure;
        public string? Note => InvestigationNote;
    }

    internal sealed record AttemptView
    {
        public long Id { get; init; }
        public Guid DeliveryId { get; init; }
        public Guid EndpointId { get; init; }
        public int AttemptNumber { get; init; }
        public DateTimeOffset StartedAt { get; init; }
        public DateTimeOffset? FinishedAt { get; init; }
        public int? StatusCode { get; init; }
        public int? DurationMs { get; init; }
        public string? Classification { get; init; }
        public string? Detail { get; init; }
        public DateTimeOffset? NextAttemptAt { get; init; }
        public string Status { get; init; } = "";
        public int? HttpStatusCode => StatusCode;
        public int? LatencyMs => DurationMs;
        public int Number => AttemptNumber;
        public DateTimeOffset AttemptedAt => StartedAt;
        public string? FailureKind => Status == nameof(DeliveryStatus.Delivered) ? null : Classification;
        public string? Response => Detail;
    }
}
