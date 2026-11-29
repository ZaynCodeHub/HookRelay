using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using HookRelay.Application;
using HookRelay.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace HookRelay.Infrastructure;

public sealed class EventIngestion(RelayDbContext db, IConfiguration configuration)
{
    private readonly int eventsPerMinute = Math.Clamp(configuration.GetValue("Relay:EventsPerMinute", 6000), 1, 250_000);
    private readonly int maxQueueDepth = Math.Clamp(configuration.GetValue("Relay:MaxQueuedDeliveriesPerOrganization", 30_000), 1, 1_000_000);
    private readonly int maxFanout = Math.Clamp(configuration.GetValue("Relay:MaxEndpointsPerEvent", 100), 1, 1000);

    public async Task<IngestionResult> AcceptAsync(Guid organizationId, Guid applicationId, string eventType,
        JsonElement payload, string? idempotencyKey, string? traceParent, CancellationToken ct,
        int? totalEventLimit = null)
    {
        var fingerprint = idempotencyKey is null ? null : Fingerprint(eventType, payload);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        await LockOrganizationAsync(db, organizationId, ct);

        if (idempotencyKey is not null)
        {
            var existing = await (
                from record in db.IdempotencyRecords.AsNoTracking()
                join accepted in db.Events.AsNoTracking() on record.EventId equals accepted.Id
                where record.OrganizationId == organizationId && record.ApplicationId == applicationId && record.Key == idempotencyKey
                select new { accepted.Id, accepted.DeliveryCount, record.Fingerprint }).SingleOrDefaultAsync(ct);
            if (existing is not null)
            {
                return existing.Fingerprint == fingerprint
                    ? new IngestionResult(existing.Id, "accepted", existing.DeliveryCount, true, false, false)
                    : new IngestionResult(Guid.Empty, "conflict", 0, false, true, false);
            }
        }

        var now = DateTimeOffset.UtcNow;
        var oneMinuteAgo = now.AddMinutes(-1);
        var recentCount = await db.Events.Where(x => x.OrganizationId == organizationId && x.CreatedAt >= oneMinuteAgo)
            .Take(eventsPerMinute).CountAsync(ct);
        if (recentCount >= eventsPerMinute)
        {
            return new IngestionResult(Guid.Empty, "rate_limited", 0, false, false, false, true);
        }

        if (totalEventLimit is int limit)
        {
            var totalCount = await db.Events.Where(x => x.OrganizationId == organizationId).Take(limit).CountAsync(ct);
            if (totalCount >= limit)
            {
                return new IngestionResult(Guid.Empty, "rate_limited", 0, false, false, false, true);
            }
        }

        var destinationIds = await db.Endpoints
            .Where(x => x.OrganizationId == organizationId && x.ApplicationId == applicationId && x.Enabled
                && x.DeletedAt == null && (x.EventTypes.Contains(eventType) || x.EventTypes.Contains("*")))
            .OrderBy(x => x.Id).Select(x => x.Id).Take(maxFanout + 1).ToListAsync(ct);
        if (destinationIds.Count > maxFanout || destinationIds.Count > maxQueueDepth)
        {
            return new IngestionResult(Guid.Empty, "queue_full", 0, false, false, true);
        }

        if (destinationIds.Count > 0)
        {
            var available = maxQueueDepth - destinationIds.Count + 1;
            var queued = await db.Deliveries.Where(x => x.OrganizationId == organizationId &&
                    (x.Status == DeliveryStatus.Pending || x.Status == DeliveryStatus.Processing || x.Status == DeliveryStatus.RetryScheduled))
                .Take(available).CountAsync(ct);
            if (queued >= available)
            {
                return new IngestionResult(Guid.Empty, "queue_full", 0, false, false, true);
            }
        }

        var relayEvent = new RelayEvent
        {
            OrganizationId = organizationId,
            ApplicationId = applicationId,
            Type = eventType,
            Payload = payload.GetRawText(),
            CreatedAt = now,
            TraceParent = traceParent,
            DeliveryCount = destinationIds.Count
        };
        db.Events.Add(relayEvent);
        db.Deliveries.AddRange(destinationIds.Select(id => new Delivery
        {
            OrganizationId = organizationId,
            ApplicationId = applicationId,
            EventId = relayEvent.Id,
            EndpointId = id,
            CreatedAt = now,
            UpdatedAt = now,
            RunStartedAt = now,
            NextAttemptAt = now
        }));
        if (idempotencyKey is not null)
        {
            db.IdempotencyRecords.Add(new IdempotencyRecord
            {
                OrganizationId = organizationId,
                ApplicationId = applicationId,
                Key = idempotencyKey,
                EventId = relayEvent.Id,
                Fingerprint = fingerprint!,
                CreatedAt = now
            });
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new IngestionResult(relayEvent.Id, "accepted", relayEvent.DeliveryCount, false, false, false);
    }

    // The admission lock serializes quota decisions across API replicas. A database
    // unique key also protects idempotency if a writer bypasses admission.
    internal static Task LockOrganizationAsync(RelayDbContext db, Guid organizationId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({OrganizationLockId(organizationId)})", ct);

    internal static long OrganizationLockId(Guid organizationId)
    {
        var bytes = organizationId.ToByteArray();
        return BinaryPrimitives.ReadInt64LittleEndian(bytes)
            ^ BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(sizeof(long)));
    }

    internal static string Fingerprint(string type, JsonElement data)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();
        writer.WriteStringValue(type);
        WriteCanonical(writer, data);
        writer.WriteEndArray();
        writer.Flush();
        return Convert.ToHexString(SHA256.HashData(buffer.WrittenSpan));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(writer, item);
                }
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
