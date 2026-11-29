using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HookRelay.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace HookRelay.IntegrationTests;

public sealed class PostgreSqlFixture : IAsyncLifetime
{
    private PostgreSqlContainer? container;
    private string? isolatedDatabase;
    private string? adminConnection;

    public WebApplicationFactory<Program> Application { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var connection = Environment.GetEnvironmentVariable("HOOKRELAY_TEST_POSTGRES_DSN");
        if (string.IsNullOrWhiteSpace(connection)
            && Environment.GetEnvironmentVariable("HOOKRELAY_TEST_POSTGRES_ADMIN_DSN") is { Length: > 0 } admin)
        {
            var adminSettings = new NpgsqlConnectionStringBuilder(admin) { Pooling = false };
            adminConnection = adminSettings.ConnectionString;
            var databaseName = $"hookrelay_test_{Guid.NewGuid():N}";
            await ExecuteAdminAsync($"CREATE DATABASE {databaseName}");
            isolatedDatabase = databaseName;
            var databaseSettings = new NpgsqlConnectionStringBuilder(admin) { Database = databaseName };
            connection = databaseSettings.ConnectionString;
        }
        if (string.IsNullOrWhiteSpace(connection))
        {
            container = new PostgreSqlBuilder("postgres:17-alpine")
                .WithDatabase("hookrelay")
                .WithUsername("hookrelay")
                .WithPassword("integration-test-password")
                .Build();

            await container.StartAsync();
            connection = container.GetConnectionString();
        }

        var applicationSettings = new NpgsqlConnectionStringBuilder(connection)
        {
            MaxPoolSize = 40
        };
        Application = new RelayFactory(applicationSettings.ConnectionString);
        using var client = CreateClient();
        var health = await client.GetAsync("/health/ready");
        health.EnsureSuccessStatusCode();
    }

    public HttpClient CreateClient() => Application.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = true
    });

    public async Task<TestWorkspace> CreateWorkspaceAsync()
    {
        var client = CreateClient();
        var email = $"tester-{Guid.NewGuid():N}@example.test";
        const string password = "Test-passphrase_2026!";
        await RefreshCsrfAsync(client);

        using var registration = await client.PostAsJsonAsync("/api/v1/auth/register", new { email, password, displayName = "Integration Owner" });
        Assert.Equal(HttpStatusCode.Accepted, registration.StatusCode);
        using var mail = await ReadJsonAsync(await client.GetAsync($"/api/v1/development/mail?email={Uri.EscapeDataString(email)}"));
        var verificationUrl = new Uri(mail.RootElement.EnumerateArray().Single().GetProperty("url").GetString()!, UriKind.RelativeOrAbsolute);
        var query = verificationUrl.IsAbsoluteUri ? verificationUrl.Query : verificationUrl.OriginalString[(verificationUrl.OriginalString.IndexOf('?') + 1)..];
        var token = QueryHelpers.ParseQuery(query)["token"].ToString();
        Assert.NotEmpty(token);
        using var verification = await client.PostAsJsonAsync("/api/v1/auth/verify-email", new { email, token });
        Assert.Equal(HttpStatusCode.NoContent, verification.StatusCode);

        using var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        login.EnsureSuccessStatusCode();
        await RefreshCsrfAsync(client);

        var org = await PostJsonAsync(client, "/api/v1/organizations", new { name = $"Tenant {Guid.NewGuid():N}" }, HttpStatusCode.Created);
        var orgId = org.GetProperty("id").GetGuid();
        var app = await PostJsonAsync(client, $"/api/v1/organizations/{orgId}/applications", new
        {
            name = "Checkout",
            description = "Integration test",
            environment = "development"
        }, HttpStatusCode.Created);
        return new TestWorkspace(client, orgId, app.GetProperty("id").GetGuid());
    }

    public static async Task RefreshCsrfAsync(HttpClient client)
    {
        using var csrf = await ReadJsonAsync(await client.GetAsync("/api/v1/auth/csrf"));
        client.DefaultRequestHeaders.Remove("X-CSRF-Token");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf.RootElement.GetProperty("token").GetString());
    }

    public async Task<Guid> SeedEndpointAsync(TestWorkspace workspace, string type = "order.created", int concurrency = 4)
    {
        await using var scope = Application.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RelayDbContext>();
        HookRelay.Domain.WebhookEndpoint endpoint = new()
        {
            OrganizationId = workspace.OrganizationId,
            ApplicationId = workspace.ApplicationId,
            Name = "Warehouse",
            Url = "https://example.com/hooks/warehouse",
            ProtectedSecret = "unused-by-queue-only-tests",
            EventTypes = [type],
            ConcurrencyLimit = concurrency,
            RateLimitPerMinute = 120
        };
        database.Endpoints.Add(endpoint);
        await database.SaveChangesAsync();
        return endpoint.Id;
    }

    public static async Task<JsonElement> PostJsonAsync(HttpClient client, string path, object payload, HttpStatusCode expected)
    {
        using var response = await client.PostAsJsonAsync(path, payload);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected}, observed {(int)response.StatusCode} for {path}. {content}");
        using var json = JsonDocument.Parse(content);
        return json.RootElement.Clone();
    }

    public static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var content = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"Expected success, observed {(int)response.StatusCode} for {response.RequestMessage?.RequestUri?.AbsolutePath}. {content}");
            return JsonDocument.Parse(content);
        }
    }

    public async Task DisposeAsync()
    {
        if (Application is not null)
            await Application.DisposeAsync();
        if (container is not null)
            await container.DisposeAsync();
        if (isolatedDatabase is not null)
            await ExecuteAdminAsync($"DROP DATABASE {isolatedDatabase} WITH (FORCE)");
    }

    private async Task ExecuteAdminAsync(string command)
    {
        await using var connection = new NpgsqlConnection(adminConnection);
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand(command, connection);
        await query.ExecuteNonQueryAsync();
    }

    private sealed class RelayFactory(string connection) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:HookRelay"] = connection,
                    ["Database:AutoMigrate"] = "true",
                    ["Mail:CaptureDevelopment"] = "true",
                    ["Mail:PublicBaseUrl"] = "https://localhost",
                    ["Https:Redirect"] = "false",
                    ["Webhooks:DemoModeEnabled"] = "false",
                    ["Demo:Enabled"] = "false",
                    ["RateLimits:EventsPerTenantPerMinute"] = "101",
                    ["Relay:EventsPerMinute"] = "100",
                    ["RateLimits:AuthPerMinute"] = "120"
                }));
        }
    }
}

public sealed record TestWorkspace(HttpClient Client, Guid OrganizationId, Guid ApplicationId) : IDisposable
{
    public string BasePath => $"/api/v1/organizations/{OrganizationId}";

    public Task<JsonElement> NewApiKeyAsync(string name = "Test publisher") => PostgreSqlFixture.PostJsonAsync(
        Client, $"{BasePath}/api-keys", new { applicationId = ApplicationId, name }, HttpStatusCode.Created);

    public static HttpRequestMessage PublishRequest(string secret, string? idempotencyKey, object payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/events")
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", secret);
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        return request;
    }

    public void Dispose() => Client.Dispose();
}

[CollectionDefinition("PostgreSQL integration")]
public sealed class IntegrationCollection : ICollectionFixture<PostgreSqlFixture>;
