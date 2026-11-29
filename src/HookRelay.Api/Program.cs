using System.Net;
using System.Threading.RateLimiting;
using HookRelay.Api;
using HookRelay.Infrastructure;
using HookRelay.Webhooks;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.OpenApi;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;

var migrateOnly = args.Contains("--migrate", StringComparer.Ordinal);
var builder = WebApplication.CreateBuilder(args.Where(arg => arg != "--migrate").ToArray());
var configuration = builder.Configuration;
var redirectHttps = configuration.GetValue("Https:Redirect", !builder.Environment.IsDevelopment());
var secureCookies = configuration.GetValue("Https:SecureCookies", !builder.Environment.IsDevelopment());

builder.Host.UseSerilog((_, services, logger) => logger
    .ReadFrom.Services(services)
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
    .Enrich.FromLogContext()
    .WriteTo.Console(outputTemplate:
        "{Timestamp:O} {Level:u3} {Message:lj} {Properties:j}{NewLine}{Exception}"));
builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = context =>
        context.ProblemDetails.Extensions["correlationId"] = context.HttpContext.TraceIdentifier;
});
builder.Services.AddHookRelayStorage(configuration);
builder.Services.AddHookRelayWebhooks(configuration);
builder.Services.AddHookRelayDemo();
builder.Services.AddHttpClient();
builder.Services.AddIdentity<IdentityUser<Guid>, IdentityRole<Guid>>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.SignIn.RequireConfirmedEmail = true;
        options.Password.RequiredLength = 12;
        options.Password.RequireNonAlphanumeric = false;
        options.Lockout.MaxFailedAccessAttempts = 8;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    })
    .AddEntityFrameworkStores<RelayDbContext>()
    .AddDefaultTokenProviders();
builder.Services.Configure<DataProtectionTokenProviderOptions>(options =>
    options.TokenLifespan = TimeSpan.FromHours(4));
builder.Services.Configure<SecurityStampValidatorOptions>(options =>
    options.ValidationInterval = TimeSpan.FromMinutes(5));
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = secureCookies ? "__Host-HookRelay" : "HookRelay";
    options.Cookie.Path = "/";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = secureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = true;
    options.Events.OnRedirectToLogin = context =>
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    };
});
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-Token";
    options.Cookie.Name = secureCookies ? "__Host-HookRelay-CSRF" : "HookRelay-CSRF";
    options.Cookie.Path = "/";
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = secureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    options.Cookie.SameSite = SameSiteMode.Strict;
});
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, token) =>
    {
        var response = context.HttpContext.Response;
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(
                System.Globalization.CultureInfo.InvariantCulture);
        await ApiResults.Problem(429, "Rate limit exceeded.", "Retry after the indicated interval.")
            .ExecuteAsync(context.HttpContext);
    };
    options.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = configuration.GetValue("RateLimits:AuthPerMinute", 30),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
    options.AddPolicy("management", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ??
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = configuration.GetValue("RateLimits:ManagementPerMinute", 600),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
    options.AddPolicy("connection-test", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 6,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
    options.AddPolicy("publisher", context => RateLimitPartition.GetFixedWindowLimiter(
        Publisher.GetTenantPartition(context), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = configuration.GetValue("RateLimits:EventsPerTenantPerMinute", 1200),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
});
builder.Services.AddSignalR(options => options.EnableDetailedErrors = false);
builder.Services.AddSingleton<ActivitySubscriptions>();
builder.Services.AddHostedService<ActivityBroadcast>();
builder.Services.AddHostedService<QueueTelemetry>();
builder.Services.AddSingleton<AccountMail>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "HookRelay API",
        Version = "v1",
        Description = "Asynchronous event publishing and tenant-scoped delivery management. Dashboard mutations require an authenticated session and X-CSRF-Token."
    });
    options.AddSecurityDefinition(PublisherOpenApi.Scheme, new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        Description = "Enter a HookRelay API key with events:write scope."
    });
    options.OperationFilter<PublisherOpenApi>();
});
builder.Services.AddHealthChecks().AddCheck<DatabaseReadiness>("postgresql", tags: ["ready"]);
builder.Services.AddOpenTelemetry().ConfigureResource(resource => resource.AddService("hookrelay-api"))
    .WithMetrics(metrics => metrics
        .AddMeter(ApiMetrics.MeterName, QueueTelemetry.MeterName, "HookRelay.Infrastructure", "System.Runtime")
        .AddAspNetCoreInstrumentation()
        .AddPrometheusExporter())
    .WithTracing(traces =>
    {
        traces.AddSource(ApiMetrics.MeterName, "HookRelay.Infrastructure", "Npgsql")
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation();
        if (!string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
            traces.AddOtlpExporter();
    });

var allowedOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
if (allowedOrigins.Length > 0)
    builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
        .WithOrigins(allowedOrigins).WithHeaders("Content-Type", "X-CSRF-Token", "Authorization",
            "Idempotency-Key", "X-Correlation-ID", "X-Requested-With", "X-SignalR-User-Agent")
        .WithMethods("GET", "POST", "PATCH", "DELETE", "PUT")
        .AllowCredentials()));
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    foreach (var proxy in configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [])
        options.KnownProxies.Add(IPAddress.Parse(proxy));
});

var app = builder.Build();
if (migrateOnly || configuration.GetValue("Database:AutoMigrate", app.Environment.IsDevelopment()))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<RelayDbContext>().Database.MigrateAsync();
    if (migrateOnly)
        return;
}

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use(async (context, next) =>
{
    if (context.Request.Headers.TryGetValue("X-Correlation-ID", out var correlation) &&
        correlation.Count == 1 && ApiResults.ValidCorrelation(correlation.ToString()))
        context.TraceIdentifier = correlation.ToString();
    context.Response.Headers["X-Correlation-ID"] = context.TraceIdentifier;
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/hubs"))
        context.Response.Headers.CacheControl = "no-store";
    await next(context);
});
if (redirectHttps)
{
    app.UseHsts();
    app.UseWhen(context => !context.Request.Path.StartsWithSegments("/health") &&
        !context.Request.Path.StartsWithSegments("/metrics"), branch => branch.UseHttpsRedirection());
}
app.UseSerilogRequestLogging(options =>
{
    options.EnrichDiagnosticContext = (diagnostics, context) =>
    {
        diagnostics.Set("CorrelationId", context.TraceIdentifier);
        diagnostics.Set("TraceId", System.Diagnostics.Activity.Current?.TraceId.ToString() ?? "");
        if (Guid.TryParse(context.Request.RouteValues["organizationId"]?.ToString(), out var tenantId))
            diagnostics.Set("OrganizationId", tenantId);
    };
});
if (allowedOrigins.Length > 0)
    app.UseCors();
app.UseAuthentication();
app.Use(async (context, next) =>
{
    if (context.Request.Path == "/api/v1/events" && HttpMethods.IsPost(context.Request.Method))
    {
        var bodyLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodyLimit is { IsReadOnly: false })
            bodyLimit.MaxRequestBodySize = Publisher.MaxBodyBytes;
        await Publisher.AuthenticateAsync(context, next);
        return;
    }
    var managementLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (managementLimit is { IsReadOnly: false })
        managementLimit.MaxRequestBodySize = 64 * 1024;
    await next(context);
});
app.UseAuthorization();
app.UseRateLimiter();

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
app.MapGet("/api/v1/status", async (HealthCheckService health, CancellationToken token) =>
{
    var report = await health.CheckHealthAsync(check => check.Tags.Contains("ready"), token);
    return Results.Ok(new
    {
        status = report.Status == HealthStatus.Healthy ? "operational" : "degraded",
        checkedAt = DateTimeOffset.UtcNow
    });
}).WithTags("Health");
app.MapPrometheusScrapingEndpoint("/metrics");
if (configuration.GetValue("OpenApi:Enabled", true))
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
var api = app.MapGroup("/api/v1");
api.MapAccount();
api.MapManagement();
api.MapPublisher();
if (app.Environment.IsDevelopment() && configuration.GetValue("Mail:CaptureDevelopment", true))
    api.MapDevelopmentMail();
app.MapHub<ActivityHub>("/hubs/activity").RequireAuthorization().RequireRateLimiting("management");
app.MapHookRelayDemo();
app.Run();

public partial class Program;
