using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HookRelay.DemoReceiver;
using HookRelay.Webhooks;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1_048_576);
var signingSecret = builder.Configuration["Demo:SigningSecret"];
var controlSecret = builder.Configuration["Demo:ControlSecret"];
if (signingSecret is not { Length: >= 32 } || controlSecret is not { Length: >= 32 })
    throw new InvalidOperationException("The demo receiver requires separate signing and control secrets of at least 32 characters.");

var controlSecretDigest = SHA256.HashData(Encoding.UTF8.GetBytes(controlSecret));
var maximumDeliveries = builder.Environment.IsDevelopment()
    ? Math.Clamp(builder.Configuration.GetValue("Demo:MaxDeliveriesPerEndpoint", 10), 10, 20_000)
    : 10;
var sessions = new DemoReceiverSessions(TimeProvider.System, maximumDeliveries);
var app = builder.Build();
app.MapGet("/healthz", () => Results.Ok());
app.MapGet("/readyz", () => Results.Ok());

app.MapPost("/control/{session}/{endpoint}", (
    string session, string endpoint, ModeChange update, HttpContext context) =>
{
    if (!ControlAuthorized(context.Request))
        return Results.Unauthorized();
    if (!Guid.TryParseExact(session, "N", out var id) || !DestinationPolicy.IsDemoEndpoint(endpoint))
        return Results.NotFound();
    if (!DemoModes.All.Contains(update.Mode) || update.FailuresBeforeRecovery is < 1 or > 8)
        return Results.BadRequest(new { error = "Invalid mode or recovery attempt limit." });

    var endpointState = sessions.TryGetOrCreate(id, endpoint);
    if (endpointState is null)
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);

    return Results.Ok(endpointState.ChangeMode(update.Mode, update.FailuresBeforeRecovery ?? 2));
});

app.MapGet("/control/{session}/{endpoint}", (string session, string endpoint, HttpContext context) =>
{
    if (!ControlAuthorized(context.Request))
        return Results.Unauthorized();
    if (!Guid.TryParseExact(session, "N", out var id) || !DestinationPolicy.IsDemoEndpoint(endpoint))
        return Results.NotFound();
    var endpointState = sessions.TryGetOrCreate(id, endpoint);
    return endpointState is null ? Results.StatusCode(StatusCodes.Status429TooManyRequests)
        : Results.Ok(endpointState.Snapshot());
});

app.MapPost("/webhooks/{session}/{endpoint}", async (string session, string endpoint, HttpContext context) =>
{
    if (!Guid.TryParseExact(session, "N", out var id) || !DestinationPolicy.IsDemoEndpoint(endpoint))
        return Results.NotFound();

    var request = context.Request;
    if (!Guid.TryParseExact(request.Headers[WebhookSigning.DeliveryHeader], "D", out var deliveryId)
        || !long.TryParse(request.Headers[WebhookSigning.TimestampHeader], NumberStyles.None,
            CultureInfo.InvariantCulture, out var timestamp))
        return Results.Unauthorized();

    using var input = new MemoryStream();
    await request.Body.CopyToAsync(input, context.RequestAborted);
    var payload = input.GetBuffer().AsMemory(0, checked((int)input.Length));
    if (!WebhookSigning.Verify(signingSecret, deliveryId, timestamp, payload.Span,
            request.Headers[WebhookSigning.SignatureHeader].ToString(), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5))
        || !MatchesSignedDestination(payload, request.Path))
        return Results.Unauthorized();

    var endpointState = sessions.TryGetOrCreate(id, endpoint);
    if (endpointState is null)
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);

    switch (endpointState.Receive(deliveryId))
    {
        case DemoAction.AckDuplicate:
            return Results.Ok(new { deliveryId, duplicate = true });
        case DemoAction.Temporary:
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        case DemoAction.Permanent:
            return Results.StatusCode(StatusCodes.Status422UnprocessableEntity);
        case DemoAction.RateLimited:
            context.Response.Headers.RetryAfter = "2";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        case DemoAction.Timeout:
            await Task.Delay(TimeSpan.FromSeconds(45), context.RequestAborted);
            break;
        case DemoAction.Slow:
            await Task.Delay(TimeSpan.FromMilliseconds(700), context.RequestAborted);
            break;
        case DemoAction.LostResponse:
            context.Abort();
            return Results.Empty;
    }

    var duplicate = !endpointState.Process(deliveryId);
    return Results.Ok(new { deliveryId, duplicate });
});

await app.RunAsync();

bool ControlAuthorized(HttpRequest request)
{
    var submitted = request.Headers["X-HookRelay-Demo-Control"];
    if (submitted.Count != 1 || submitted.ToString().Length > 512)
        return false;
    var suppliedDigest = SHA256.HashData(Encoding.UTF8.GetBytes(submitted.ToString()));
    return CryptographicOperations.FixedTimeEquals(controlSecretDigest, suppliedDigest);
}

static bool MatchesSignedDestination(ReadOnlyMemory<byte> payload, string? path)
{
    try
    {
        using var json = JsonDocument.Parse(payload);
        return json.RootElement.ValueKind == JsonValueKind.Object
            && json.RootElement.TryGetProperty("demoDestination", out var destination)
            && destination.ValueKind == JsonValueKind.String
            && string.Equals(destination.GetString(), path, StringComparison.Ordinal);
    }
    catch (JsonException)
    {
        return false;
    }
}

internal sealed record ModeChange(string Mode, int? FailuresBeforeRecovery);
