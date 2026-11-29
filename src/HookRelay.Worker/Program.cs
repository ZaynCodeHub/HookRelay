using HookRelay.Infrastructure;
using HookRelay.Webhooks;
using HookRelay.Worker;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Json;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSerilog((_, logger) => logger
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
    .Enrich.FromLogContext()
    .WriteTo.Console(new JsonFormatter(renderMessage: true)));
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(20));
builder.Services.AddHookRelayStorage(builder.Configuration);
builder.Services.AddHookRelayRetention(builder.Configuration);
builder.Services.AddHookRelayWebhooks(builder.Configuration);
builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddSingleton<WorkerMetrics>();
builder.Services.AddSingleton<WebhookExecutor>();
builder.Services.AddHostedService<DeliveryWorker>();
builder.Services.AddHealthChecks()
    .AddCheck<WorkerDatabaseHealthCheck>("postgres", tags: ["ready"]);

builder.Services.AddOpenTelemetry().ConfigureResource(resource => resource.AddService("hookrelay-worker"))
    .WithTracing(tracing =>
    {
        tracing.AddSource(WebhookExecutor.TraceSource, "Npgsql");
        if (!string.IsNullOrEmpty(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
            tracing.AddOtlpExporter();
    });

var app = builder.Build();
app.MapHealthChecks("/healthz", new() { Predicate = _ => false });
app.MapHealthChecks("/readyz", new() { Predicate = check => check.Tags.Contains("ready") });
app.MapGet("/metrics", (WorkerMetrics metrics) => Results.Text(metrics.Snapshot(), "text/plain; version=0.0.4; charset=utf-8"));
await app.RunAsync();

public sealed class WorkerDatabaseHealthCheck(IServiceScopeFactory services) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RelayDbContext>();
        return await db.Database.CanConnectAsync(cancellationToken)
            ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Database unavailable.");
    }
}
