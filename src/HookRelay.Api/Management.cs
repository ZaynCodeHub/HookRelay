using HookRelay.Domain;
using HookRelay.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace HookRelay.Api;

internal static class Management
{
    private const string ScopeKey = "HookRelay.OrganizationMembership";
    public const string BasePath = "/api/v1/organizations";

    public static void MapManagement(this RouteGroupBuilder version)
    {
        var root = version.MapGroup("/organizations").RequireAuthorization()
            .RequireRateLimiting("management").AddEndpointFilter<CsrfFilter>();
        root.MapGet("", OrganizationRoutes.List).WithTags("Organizations");
        root.MapPost("", OrganizationRoutes.Create).WithTags("Organizations");
        var tenant = root.MapGroup("/{organizationId:guid}").AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            if (!Guid.TryParse(context.Request.RouteValues["organizationId"]?.ToString(), out var organizationId))
                return ApiResults.Missing();
            var db = context.RequestServices.GetRequiredService<RelayDbContext>();
            var membership = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(candidate =>
                candidate.OrganizationId == organizationId && candidate.UserId == context.UserId(),
                context.RequestAborted);
            if (membership is null)
                return ApiResults.Missing();
            var needed = context.GetEndpoint()?.Metadata.GetMetadata<TenantPermission>()?.Role ??
                OrganizationRole.Viewer;
            if (membership.Role > needed)
                return ApiResults.Forbidden();
            context.Items[ScopeKey] = membership;
            return await next(invocation);
        });
        tenant.MapOrganizationRoutes();
        tenant.MapInventory();
        tenant.MapDeliveryRoutes();
    }

    public static RouteHandlerBuilder MinimumRole(this RouteHandlerBuilder builder, OrganizationRole role) =>
        builder.WithMetadata(new TenantPermission(role));

    public static OrganizationRole Role(HttpContext context) =>
        ((OrganizationMembership)context.Items[ScopeKey]!).Role;

    public static IQueryable<T> Page<T>(this IQueryable<T> query, int? page, int? pageSize)
    {
        var paging = new Pagination(page, pageSize);
        return query.Skip(paging.Skip).Take(paging.PageSize);
    }

    public static async Task<IResult> PagedAsync<T>(IQueryable<T> query, int? page, int? pageSize, CancellationToken token)
    {
        var pagination = new Pagination(page, pageSize);
        var total = await query.CountAsync(token);
        var items = await query.Skip(pagination.Skip).Take(pagination.PageSize).ToListAsync(token);
        return Results.Ok(new { items, total, pagination.Page, pagination.PageSize });
    }

    public static string? SearchPattern(string? search)
    {
        var value = search?.Trim();
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value[..Math.Min(120, value.Length)];
        return "%" + value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
    }

    private sealed record TenantPermission(OrganizationRole Role);
    internal sealed class Pagination(int? page, int? pageSize)
    {
        public int Page { get; } = Math.Clamp(page ?? 1, 1, 100_000);
        public int PageSize { get; } = Math.Clamp(pageSize ?? 25, 1, 100);
        public int Skip => (Page - 1) * PageSize;
    }
}
