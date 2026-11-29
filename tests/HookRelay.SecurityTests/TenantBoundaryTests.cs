using System.Net;
using System.Net.Http.Json;
using HookRelay.Application;
using HookRelay.Domain;
using HookRelay.Infrastructure;
using HookRelay.IntegrationTests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HookRelay.SecurityTests;

[CollectionDefinition("PostgreSQL security")]
public sealed class SecurityCollection : ICollectionFixture<PostgreSqlFixture>;

[Collection("PostgreSQL security")]
public sealed class TenantBoundaryTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task CookieManagementRequiresSignInAndCurrentCsrfToken()
    {
        using var anonymous = fixture.CreateClient();
        using var denied = await anonymous.GetAsync("/api/v1/organizations");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        using var workspace = await fixture.CreateWorkspaceAsync();
        workspace.Client.DefaultRequestHeaders.Remove("X-CSRF-Token");
        using var mutation = await workspace.Client.PostAsJsonAsync($"{workspace.BasePath}/applications",
            new { name = "Missing CSRF", environment = "development" });
        Assert.Equal(HttpStatusCode.BadRequest, mutation.StatusCode);
        Assert.Contains("CSRF", await mutation.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TenantCannotReadOrChangeAnotherTenantsRecordsEvenWhenIdentifiersAreKnown()
    {
        using var owner = await fixture.CreateWorkspaceAsync();
        using var outsider = await fixture.CreateWorkspaceAsync();
        var endpoint = await fixture.SeedEndpointAsync(owner, "payment.failed");
        var key = await owner.NewApiKeyAsync();
        var rawSecret = key.GetProperty("secret").GetString()!;
        var keyId = key.GetProperty("id").GetGuid();

        using var publish = TestWorkspace.PublishRequest(rawSecret, null, new { type = "payment.failed", data = new { sample = true } });
        using var publishResult = await PostgreSqlFixture.ReadJsonAsync(await owner.Client.SendAsync(publish));
        var eventId = publishResult.RootElement.GetProperty("eventId").GetGuid();

        await using (var scope = fixture.Application.Services.CreateAsyncScope())
        {
            var queue = scope.ServiceProvider.GetRequiredService<DeliveryQueue>();
            var claimed = Assert.Single(await queue.ClaimAsync(16, "security-test", TimeSpan.FromSeconds(30), CancellationToken.None),
                job => job.EventId == eventId);
            Assert.True(await queue.CompleteAsync(claimed, new DeliveryOutcome(
                400, 12, "permanent_http_error", null, null, DeliveryStatus.DeadLettered), CancellationToken.None));
        }

        await using var checkScope = fixture.Application.Services.CreateAsyncScope();
        var db = checkScope.ServiceProvider.GetRequiredService<RelayDbContext>();
        var delivery = await db.Deliveries.AsNoTracking().SingleAsync(item => item.EventId == eventId);

        foreach (var path in new[] { "events", $"events/{eventId}", $"deliveries/{delivery.Id}", "endpoints", "api-keys" })
        {
            using var response = await outsider.Client.GetAsync($"{owner.BasePath}/{path}");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        foreach (var path in new[] { $"events/{eventId}", $"deliveries/{delivery.Id}" })
        {
            using var response = await outsider.Client.GetAsync($"{outsider.BasePath}/{path}");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using var delete = await outsider.Client.DeleteAsync($"{outsider.BasePath}/endpoints/{endpoint}");
        Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
        using var keyMutation = await outsider.Client.DeleteAsync($"{outsider.BasePath}/api-keys/{keyId}");
        Assert.Equal(HttpStatusCode.NotFound, keyMutation.StatusCode);
        using var replay = await outsider.Client.PostAsJsonAsync($"{owner.BasePath}/deliveries/replay", new { ids = new[] { delivery.Id } });
        Assert.Equal(HttpStatusCode.NotFound, replay.StatusCode);
        using var swappedReplay = await outsider.Client.PostAsJsonAsync($"{outsider.BasePath}/deliveries/replay", new { ids = new[] { delivery.Id } });
        Assert.True(swappedReplay.IsSuccessStatusCode || swappedReplay.StatusCode == HttpStatusCode.NotFound, await swappedReplay.Content.ReadAsStringAsync());
        Assert.Equal(DeliveryStatus.DeadLettered, await db.Deliveries.AsNoTracking().Where(item => item.Id == delivery.Id)
            .Select(item => item.Status).SingleAsync());
        Assert.True(await db.Endpoints.AnyAsync(item => item.Id == endpoint && item.DeletedAt == null));
        Assert.True(await db.ApiKeys.AnyAsync(item => item.Id == keyId && item.RevokedAt == null));

        using var keys = await owner.Client.GetAsync($"{owner.BasePath}/api-keys");
        keys.EnsureSuccessStatusCode();
        var body = await keys.Content.ReadAsStringAsync();
        Assert.DoesNotContain(rawSecret, body, StringComparison.Ordinal);
        Assert.DoesNotContain("secretHash", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ARevokedKeyIsRejectedAndInvalidDataGetsProblemDetails()
    {
        using var workspace = await fixture.CreateWorkspaceAsync();
        var key = await workspace.NewApiKeyAsync();
        var rawSecret = key.GetProperty("secret").GetString()!;
        using var invalid = TestWorkspace.PublishRequest(rawSecret, null, new { type = "order.created", data = new[] { 1, 2 } });
        using var badInput = await workspace.Client.SendAsync(invalid);
        Assert.Equal(HttpStatusCode.BadRequest, badInput.StatusCode);
        Assert.Equal("application/problem+json", badInput.Content.Headers.ContentType?.MediaType);

        using var revoke = await workspace.Client.DeleteAsync($"{workspace.BasePath}/api-keys/{key.GetProperty("id").GetGuid()}");
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        using var valid = TestWorkspace.PublishRequest(rawSecret, null, new { type = "order.created", data = new { } });
        using var unauthorized = await workspace.Client.SendAsync(valid);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.DoesNotContain(rawSecret, await unauthorized.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnonymousPublisherRequestsAreRateLimited()
    {
        using var client = fixture.CreateClient();
        var statuses = new List<HttpStatusCode>();
        for (var request = 0; request < 105; request++)
        {
            using var response = await client.PostAsJsonAsync("/api/v1/events",
                new { type = "order.created", data = new { } });
            statuses.Add(response.StatusCode);
        }

        Assert.Contains(HttpStatusCode.Unauthorized, statuses);
        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
    }
}
