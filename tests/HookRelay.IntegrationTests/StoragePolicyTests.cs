using System.Text.Json;
using HookRelay.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace HookRelay.IntegrationTests;

[Collection("PostgreSQL integration")]
public sealed class StoragePolicyTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task RetentionRemovesExpiredTerminalHistoryAndPreservesActiveJobs()
    {
        using var workspace = await fixture.CreateWorkspaceAsync();
        var terminalEndpoint = await fixture.SeedEndpointAsync(workspace, "terminal.created");
        await fixture.SeedEndpointAsync(workspace, "active.created");
        await using var scope = fixture.Application.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = services.GetRequiredService<RelayDbContext>();
        var ingestion = services.GetRequiredService<EventIngestion>();
        var queue = services.GetRequiredService<DeliveryQueue>();
        using var payload = JsonDocument.Parse("{}");
        var terminal = await ingestion.AcceptAsync(workspace.OrganizationId, workspace.ApplicationId,
            "terminal.created", payload.RootElement, "terminal", null, CancellationToken.None);
        var active = await ingestion.AcceptAsync(workspace.OrganizationId, workspace.ApplicationId,
            "active.created", payload.RootElement, "active", null, CancellationToken.None);

        Assert.True(await queue.CancelEndpointAsync(workspace.OrganizationId, terminalEndpoint, CancellationToken.None));
        var past = DateTimeOffset.UtcNow.AddDays(-65);
        await database.Events.Where(item => item.OrganizationId == workspace.OrganizationId)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.CreatedAt, past));
        var retention = new RelayRetention(database);
        Assert.True(await retention.DeleteExpiredEventsAsync(DateTimeOffset.UtcNow.AddDays(-30), 500, CancellationToken.None) >= 1);

        Assert.False(await database.Events.AnyAsync(item => item.Id == terminal.EventId));
        Assert.False(await database.Deliveries.AnyAsync(item => item.EventId == terminal.EventId));
        Assert.False(await database.IdempotencyRecords.AnyAsync(item => item.EventId == terminal.EventId));
        Assert.True(await database.Events.AnyAsync(item => item.Id == active.EventId));
        Assert.True(await database.Deliveries.AnyAsync(item => item.EventId == active.EventId));
        Assert.True(await database.IdempotencyRecords.AnyAsync(item => item.EventId == active.EventId));
    }

    [Fact]
    public async Task DatabaseRejectsIllegalTransitionsAndCrossTenantDeliveryLinks()
    {
        using var workspace = await fixture.CreateWorkspaceAsync();
        using var foreignWorkspace = await fixture.CreateWorkspaceAsync();
        var foreignEndpoint = await fixture.SeedEndpointAsync(foreignWorkspace);
        await fixture.SeedEndpointAsync(workspace);
        await using var scope = fixture.Application.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = services.GetRequiredService<RelayDbContext>();
        using var payload = JsonDocument.Parse("{}");
        var accepted = await services.GetRequiredService<EventIngestion>().AcceptAsync(workspace.OrganizationId,
            workspace.ApplicationId, "order.created", payload.RootElement, null, null, CancellationToken.None);
        Assert.Equal(1, accepted.DeliveryCount);

        var illegalTransition = await Assert.ThrowsAsync<PostgresException>(() =>
            database.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "Deliveries" SET "Status" = 'Delivered' WHERE "EventId" = {accepted.EventId}
                """));
        Assert.Equal(PostgresErrorCodes.CheckViolation, illegalTransition.SqlState);
        Assert.Equal("CK_Delivery_Transition", illegalTransition.ConstraintName);

        var wrongTenant = await Assert.ThrowsAsync<PostgresException>(() =>
            database.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "Deliveries" SET "EndpointId" = {foreignEndpoint} WHERE "EventId" = {accepted.EventId}
                """));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, wrongTenant.SqlState);
    }
}
