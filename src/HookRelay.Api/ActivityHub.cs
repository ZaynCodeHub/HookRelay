using System.Collections.Concurrent;
using System.Security.Claims;
using HookRelay.Infrastructure;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace HookRelay.Api;

internal sealed class ActivityHub(RelayDbContext db, ActivitySubscriptions subscriptions) : Hub
{
    public override async Task OnConnectedAsync()
    {
        var request = Context.GetHttpContext()?.Request;
        if (!Guid.TryParse(request?.Query["organizationId"], out var organizationId) ||
            !Guid.TryParse(Context.User?.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ||
            !await db.Memberships.AnyAsync(item => item.OrganizationId == organizationId && item.UserId == userId,
                Context.ConnectionAborted))
        {
            Context.Abort();
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, $"organization:{organizationId:N}", Context.ConnectionAborted);
        subscriptions.Connections[Context.ConnectionId] = new ActivitySubscription(organizationId, userId);
        await Clients.Caller.SendAsync("changed", Context.ConnectionAborted);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        subscriptions.Connections.TryRemove(Context.ConnectionId, out _);
        await base.OnDisconnectedAsync(exception);
    }
}

internal sealed record ActivitySubscription(Guid OrganizationId, Guid UserId);

internal sealed class ActivitySubscriptions
{
    public ConcurrentDictionary<string, ActivitySubscription> Connections { get; } = new();
}

internal sealed class ActivityBroadcast(IServiceScopeFactory scopeFactory, IHubContext<ActivityHub> hub,
    ActivitySubscriptions subscriptions, ILogger<ActivityBroadcast> logger) : BackgroundService
{
    private readonly Dictionary<Guid, ActivityRevision> revisions = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await Tick(stoppingToken); }
            catch (Exception exception) when (exception is Npgsql.NpgsqlException or TimeoutException)
            {
                logger.LogWarning("Live activity mailbox could not read PostgreSQL.");
            }
        }
    }

    private async Task Tick(CancellationToken token)
    {
        var connections = subscriptions.Connections.ToArray();
        var tenants = connections.Select(connection => connection.Value.OrganizationId).Distinct().ToArray();
        foreach (var old in revisions.Keys.Where(key => !tenants.Contains(key)).ToArray())
            revisions.Remove(old);
        if (tenants.Length == 0)
            return;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RelayDbContext>();
        var current = await db.Organizations.AsNoTracking().Where(item => tenants.Contains(item.Id))
            .Select(item => new ActivityRevision(item.Id,
                db.Events.Where(relayEvent => relayEvent.OrganizationId == item.Id)
                    .Max(relayEvent => (DateTimeOffset?)relayEvent.CreatedAt),
                db.Deliveries.Where(delivery => delivery.OrganizationId == item.Id)
                    .Max(delivery => (DateTimeOffset?)delivery.UpdatedAt),
                db.AuditLogs.Where(audit => audit.OrganizationId == item.Id).Max(audit => (long?)audit.Id)))
            .ToListAsync(token);
        var changed = current.Where(revision => !revisions.TryGetValue(revision.Id, out var previous) ||
            previous != revision).ToArray();
        if (changed.Length == 0)
            return;

        var changedTenants = changed.Select(item => item.Id).ToArray();
        var users = connections.Select(connection => connection.Value.UserId).Distinct().ToArray();
        var membershipRows = await db.Memberships.AsNoTracking()
            .Where(item => changedTenants.Contains(item.OrganizationId) && users.Contains(item.UserId))
            .Select(item => new ActivitySubscription(item.OrganizationId, item.UserId)).ToListAsync(token);
        var authorized = membershipRows.ToHashSet();
        var clients = connections.Where(connection => authorized.Contains(connection.Value)).Select(connection => connection.Key)
            .ToArray();
        if (clients.Length > 0)
            await hub.Clients.Clients(clients).SendAsync("changed", token);
        foreach (var revision in changed)
            revisions[revision.Id] = revision;
    }

    private sealed record ActivityRevision(Guid Id, DateTimeOffset? LastEvent, DateTimeOffset? LastDelivery, long? LastAudit);
}
