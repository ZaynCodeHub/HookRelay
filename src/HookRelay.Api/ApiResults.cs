using System.Security.Claims;
using System.Text.RegularExpressions;
using HookRelay.Domain;
using HookRelay.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace HookRelay.Api;

internal static partial class ApiResults
{
    public static IResult Problem(int status, string title, string? detail = null) =>
        Results.Problem(statusCode: status, title: title, detail: detail);

    public static IResult Invalid(string field, string error) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [error] });

    public static IResult Missing() => Problem(404, "Resource not found.");
    public static IResult Forbidden() => Problem(403, "Insufficient organization permissions.");

    public static bool ValidCorrelation(string value) => CorrelationPattern().IsMatch(value);

    public static Guid UserId(this HttpContext context) =>
        Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public static void AddAudit(this RelayDbContext db, HttpContext context, Guid organizationId,
        string action, string resourceType, object resourceId) =>
        db.AuditLogs.Add(new AuditLog
        {
            OrganizationId = organizationId,
            ActorId = context.UserId(),
            Action = action,
            ResourceType = resourceType,
            ResourceId = resourceId.ToString()!,
            Context = context.TraceIdentifier
        });

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex CorrelationPattern();
}

internal sealed class CsrfFilter(IAntiforgery antiforgery) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation,
        EndpointFilterDelegate next)
    {
        var httpContext = invocation.HttpContext;
        if (HttpMethods.IsGet(httpContext.Request.Method) || HttpMethods.IsHead(httpContext.Request.Method))
            return await next(invocation);
        if (!await antiforgery.IsRequestValidAsync(httpContext))
            return ApiResults.Problem(400, "Invalid or missing CSRF token.");
        return await next(invocation);
    }
}

internal sealed class DatabaseReadiness(IServiceScopeFactory scopeFactory) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RelayDbContext>();
        return await db.Database.CanConnectAsync(cancellationToken)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("PostgreSQL is unavailable.");
    }
}
