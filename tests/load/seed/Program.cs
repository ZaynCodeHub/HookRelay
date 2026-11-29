using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HookRelay.Domain;
using HookRelay.Infrastructure;
using HookRelay.Webhooks;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

if (!string.Equals(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"), "Development", StringComparison.Ordinal)
    || args.Length != 2 || args[0] != "--confirmed-disposable-database")
    throw new InvalidOperationException("Use ASPNETCORE_ENVIRONMENT=Development and --confirmed-disposable-database OUTPUT_ENV_FILE against an isolated disposable database.");

var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
var connection = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("HookRelay"));
if (connection.Host is not ("127.0.0.1" or "localhost" or "::1" or "postgres"))
    throw new InvalidOperationException("The load fixture accepts a local or Compose PostgreSQL host only.");

if (configuration["Demo:SigningSecret"] is not { Length: >= 32 } secret ||
    configuration["DataProtection:KeysPath"] is not { Length: > 0 } ||
    configuration["Webhooks:DemoReceiverBase"] is not { Length: > 0 } receiver)
    throw new InvalidOperationException("Use the development receiver's signing secret, receiver origin and shared data protection key ring.");

var outputPath = Path.GetFullPath(args[1]);
if (File.Exists(outputPath))
    throw new InvalidOperationException("Choose a new filename for the credentials output.");

var services = new ServiceCollection().AddLogging().AddHookRelayStorage(configuration).AddHookRelayWebhooks(configuration);
await using var provider = services.BuildServiceProvider();
await using var scope = provider.CreateAsyncScope();
var db = scope.ServiceProvider.GetRequiredService<RelayDbContext>();
var signing = scope.ServiceProvider.GetRequiredService<SigningSecrets>();
var targetPolicy = scope.ServiceProvider.GetRequiredService<DestinationPolicy>();

var organization = new Organization { Name = "Isolated load test" };
organization.Slug = $"load-{organization.Id:N}";
var app = new RelayApplication { Name = "Benchmark publisher", OrganizationId = organization.Id };
var rawKey = "hr_" + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
var session = Guid.NewGuid().ToString("N");
var endpointUrl = new Uri(new Uri(receiver), $"/webhooks/{session}/warehouse").AbsoluteUri;
await targetPolicy.ValidateAsync(endpointUrl, internalDemo: true, CancellationToken.None);

db.Organizations.Add(organization);
db.Applications.Add(app);
db.Endpoints.Add(new WebhookEndpoint
{
    OrganizationId = organization.Id,
    ApplicationId = app.Id,
    Name = "Benchmark warehouse",
    Url = endpointUrl,
    IsDemo = true,
    EventTypes = ["order.created"],
    ProtectedSecret = signing.Protect(secret),
    TimeoutSeconds = 6,
    MaxAttempts = 5,
    MaxRetryAgeSeconds = 300,
    RetryBaseSeconds = 2,
    ConcurrencyLimit = 100,
    RateLimitPerMinute = 60_000
});
db.ApiKeys.Add(new ApiKey
{
    OrganizationId = organization.Id,
    ApplicationId = app.Id,
    Name = "Temporary benchmark publisher",
    Prefix = rawKey[..19],
    SecretHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawKey))),
    ExpiresAt = DateTimeOffset.UtcNow.AddHours(4)
});
await db.SaveChangesAsync();

var fileOptions = new FileStreamOptions
{
    Access = FileAccess.Write,
    Mode = FileMode.CreateNew
};
if (!OperatingSystem.IsWindows())
    fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
await using var stream = new FileStream(outputPath, fileOptions);
await using var output = new StreamWriter(stream);
await output.WriteLineAsync($"export HOOKRELAY_API_KEY={rawKey}");
await output.WriteLineAsync($"export HOOKRELAY_APP_ID={app.Id:D}");
await output.WriteLineAsync($"export HOOKRELAY_RECEIVER_SESSION={session}");
Console.WriteLine(JsonSerializer.Serialize(new { applicationId = app.Id, receiverSession = session, credentialFile = outputPath }));
