using System.Net;
using System.Text.Json;
using HookRelay.Application;
using HookRelay.Domain;
using HookRelay.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HookRelay.IntegrationTests;

[Collection("PostgreSQL integration")]
public sealed class EventDeliveryTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task OneHundredConcurrentPublishesConvergeOnOneEventAndFanOut()
    {
        using var workspace = await fixture.CreateWorkspaceAsync();
        var firstEndpoint = await fixture.SeedEndpointAsync(workspace);
        var secondEndpoint = await fixture.SeedEndpointAsync(workspace);
        await fixture.SeedEndpointAsync(workspace, "payment.failed");
        var key = (await workspace.NewApiKeyAsync()).GetProperty("secret").GetString()!;
        var payload = new { type = "order.created", data = new { amount = 5000, currency = "USD" } };
        var idempotencyKey = $"concurrent-{Guid.NewGuid():N}";
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var requests = Enumerable.Range(0, 100).Select(async _ =>
        {
            await start.Task;
            using var request = TestWorkspace.PublishRequest(key, idempotencyKey, payload);
            using var response = await workspace.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(2, json.RootElement.GetProperty("deliveryCount").GetInt32());
            return (Id: json.RootElement.GetProperty("eventId").GetGuid(), Duplicate: json.RootElement.GetProperty("duplicate").GetBoolean());
        }).ToArray();

        start.SetResult();
        var responses = await Task.WhenAll(requests);
        var eventId = Assert.Single(responses.Select(response => response.Id).Distinct());
        Assert.Single(responses, response => !response.Duplicate);

        await using var scope = fixture.Application.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RelayDbContext>();
        Assert.Equal(eventId, await db.Events.Where(item => item.ApplicationId == workspace.ApplicationId).Select(item => item.Id).SingleAsync());
        var targets = await db.Deliveries.Where(item => item.EventId == eventId).Select(item => item.EndpointId).ToListAsync();
        Assert.Equal(new[] { firstEndpoint, secondEndpoint }.Order(), targets.Order());
        Assert.Single(await db.IdempotencyRecords.Where(item => item.ApplicationId == workspace.ApplicationId).ToListAsync());

        using var differentPayload = TestWorkspace.PublishRequest(key, idempotencyKey,
            new { type = "order.created", data = new { amount = 5001, currency = "USD" } });
        using var conflict = await workspace.Client.SendAsync(differentPayload);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
    }

    [Fact]
    public async Task DatabaseRateLimitRejectsBeforeAcknowledgingAnUncommittedEvent()
    {
        using var workspace = await fixture.CreateWorkspaceAsync();
        var key = (await workspace.NewApiKeyAsync()).GetProperty("secret").GetString()!;

        for (var index = 0; index < 100; index++)
        {
            using var valid = TestWorkspace.PublishRequest(key, null, new { type = "order.created", data = new { index } });
            using var accepted = await workspace.Client.SendAsync(valid);
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        }

        using var excess = TestWorkspace.PublishRequest(key, null, new { type = "order.created", data = new { index = 100 } });
        using var rejected = await workspace.Client.SendAsync(excess);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.NotNull(rejected.Headers.RetryAfter);

        await using var scope = fixture.Application.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RelayDbContext>();
        Assert.Equal(100, await database.Events.CountAsync(item => item.ApplicationId == workspace.ApplicationId));
    }

    [Fact]
    public async Task ParallelClaimsRespectEndpointConcurrencyAndAnExpiredLeaseCannotFinalize()
    {
        using var workspace = await fixture.CreateWorkspaceAsync();
        var endpointId = await fixture.SeedEndpointAsync(workspace, concurrency: 1);
        var key = (await workspace.NewApiKeyAsync()).GetProperty("secret").GetString()!;
        var eventId = await PublishAsync(key, workspace.Client);
        var secondEventId = await PublishAsync(key, workspace.Client);

        // Database uniqueness and endpoint throttling are exercised by independent DbContexts.
        var results = await Task.WhenAll(Enumerable.Range(1, 8).Select(worker => ClaimAsync($"worker-{worker}", TimeSpan.FromSeconds(30))));
        var first = Assert.Single(results.SelectMany(result => result), claim => claim.EndpointId == endpointId);
        Assert.Contains(first.EventId, new[] { eventId, secondEventId });

        await using (var scope = fixture.Application.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RelayDbContext>();
            var expired = DateTimeOffset.UtcNow.AddHours(-1);
            Assert.Equal(1, await db.Deliveries.Where(item => item.Id == first.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.LeaseExpiresAt, expired)));
        }

        var recovered = Assert.Single(await ClaimAsync("recovery-worker", TimeSpan.FromSeconds(30)), claim => claim.EndpointId == endpointId);
        Assert.Equal(first.Id, recovered.Id);
        Assert.NotEqual(first.LeaseToken, recovered.LeaseToken);
        Assert.Equal(first.AttemptNumber + 1, recovered.AttemptNumber);

        await using var recoveryScope = fixture.Application.Services.CreateAsyncScope();
        var queue = recoveryScope.ServiceProvider.GetRequiredService<DeliveryQueue>();
        var success = new DeliveryOutcome(204, 5, "success", null, null, DeliveryStatus.Delivered);
        Assert.False(await queue.CompleteAsync(first, success, CancellationToken.None));
        var database = recoveryScope.ServiceProvider.GetRequiredService<RelayDbContext>();
        Assert.Equal(DeliveryStatus.Processing, await database.Deliveries.AsNoTracking()
            .Where(item => item.Id == recovered.Id).Select(item => item.Status).SingleAsync());

        Assert.True(await queue.CompleteAsync(recovered, success, CancellationToken.None));
        Assert.Equal(DeliveryStatus.Delivered, await database.Deliveries.AsNoTracking()
            .Where(item => item.Id == recovered.Id).Select(item => item.Status).SingleAsync());
        Assert.Equal(2, await database.Attempts.CountAsync(item => item.DeliveryId == recovered.Id));
    }

    [Fact]
    public async Task RetryScheduleDeadLetterAndReplayKeepAttemptHistory()
    {
        using var workspace = await fixture.CreateWorkspaceAsync();
        var endpointId = await fixture.SeedEndpointAsync(workspace, "shipment.created");
        var key = (await workspace.NewApiKeyAsync()).GetProperty("secret").GetString()!;
        var eventId = await PublishAsync(key, workspace.Client, "shipment.created");

        var first = Assert.Single(await ClaimAsync("first", TimeSpan.FromSeconds(30)), claim => claim.EventId == eventId);
        var scheduledAt = DateTimeOffset.UtcNow.AddMinutes(5);
        await using (var firstScope = fixture.Application.Services.CreateAsyncScope())
        {
            var firstQueue = firstScope.ServiceProvider.GetRequiredService<DeliveryQueue>();
            await firstQueue.CompleteAsync(first,
                new DeliveryOutcome(503, 20, "temporary_http", null, scheduledAt, DeliveryStatus.RetryScheduled), CancellationToken.None);
        }
        Assert.DoesNotContain(await ClaimAsync("early", TimeSpan.FromSeconds(30)), claim => claim.Id == first.Id);

        await using (var updateScope = fixture.Application.Services.CreateAsyncScope())
        {
            var db = updateScope.ServiceProvider.GetRequiredService<RelayDbContext>();
            var job = await db.Deliveries.AsNoTracking().SingleAsync(item => item.Id == first.Id);
            Assert.Equal(DeliveryStatus.RetryScheduled, job.Status);
            Assert.InRange(job.NextAttemptAt, scheduledAt.AddMilliseconds(-1), scheduledAt.AddMilliseconds(1));
            await db.Deliveries.Where(item => item.Id == first.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.NextAttemptAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
        }

        var second = Assert.Single(await ClaimAsync("second", TimeSpan.FromSeconds(30)), claim => claim.Id == first.Id);
        await using var finalScope = fixture.Application.Services.CreateAsyncScope();
        var finalQueue = finalScope.ServiceProvider.GetRequiredService<DeliveryQueue>();
        await finalQueue.CompleteAsync(second,
            new DeliveryOutcome(400, 20, "permanent_http", null, null, DeliveryStatus.DeadLettered), CancellationToken.None);
        using var me = await PostgreSqlFixture.ReadJsonAsync(await workspace.Client.GetAsync("/api/v1/auth/me"));
        var actor = me.RootElement.GetProperty("id").GetGuid();

        Assert.Equal(0, await finalQueue.ReplayAsync(Guid.NewGuid(), [first.Id], actor, CancellationToken.None));
        Assert.Equal(1, await finalQueue.ReplayAsync(workspace.OrganizationId, [first.Id], actor, CancellationToken.None));
        await using var storedScope = fixture.Application.Services.CreateAsyncScope();
        var stored = storedScope.ServiceProvider.GetRequiredService<RelayDbContext>();
        var replayed = await stored.Deliveries.AsNoTracking().SingleAsync(item => item.Id == first.Id);
        Assert.Equal(endpointId, replayed.EndpointId);
        Assert.Equal(1, replayed.ReplayCount);
        Assert.Equal(2, replayed.AttemptCount);
        Assert.Equal(2, await stored.Attempts.CountAsync(item => item.DeliveryId == first.Id));
        Assert.Equal(DeliveryStatus.Pending, replayed.Status);
    }

    private async Task<IReadOnlyList<ClaimedDelivery>> ClaimAsync(string worker, TimeSpan lease)
    {
        await using var scope = fixture.Application.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DeliveryQueue>()
            .ClaimAsync(16, worker, lease, CancellationToken.None);
    }

    private static async Task<Guid> PublishAsync(string secret, HttpClient client, string type = "order.created")
    {
        using var request = TestWorkspace.PublishRequest(secret, null, new { type, data = new { amount = 5000 } });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return result.RootElement.GetProperty("eventId").GetGuid();
    }
}
