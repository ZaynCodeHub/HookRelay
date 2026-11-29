using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HookRelay.Webhooks;

public static class WebhookTransport
{
    public const string ExternalClient = "hookrelay-webhook-external";
    public const string DemoClient = "hookrelay-webhook-demo";

    public static IServiceCollection AddHookRelayWebhooks(this IServiceCollection services, IConfiguration configuration)
    {
        var dataProtection = services.AddDataProtection().SetApplicationName("HookRelay");
        var keysPath = configuration["DataProtection:KeysPath"];
        if (!string.IsNullOrWhiteSpace(keysPath))
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
        var certificatePath = configuration["DataProtection:CertificatePath"];
        if (!string.IsNullOrWhiteSpace(certificatePath))
            dataProtection.ProtectKeysWithCertificate(X509CertificateLoader.LoadPkcs12FromFile(
                certificatePath, configuration["DataProtection:CertificatePassword"], X509KeyStorageFlags.EphemeralKeySet));

        services.AddSingleton<DestinationPolicy>();
        services.AddSingleton<SigningSecrets>();
        AddClient(services, ExternalClient, internalDemo: false);
        AddClient(services, DemoClient, internalDemo: true);
        return services;
    }

    private static void AddClient(IServiceCollection services, string name, bool internalDemo)
    {
        services.AddHttpClient(name, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler(provider => new DestinationRequestGuard(provider.GetRequiredService<DestinationPolicy>(), internalDemo))
            .ConfigurePrimaryHttpMessageHandler(provider =>
            {
                var policy = provider.GetRequiredService<DestinationPolicy>();
                return new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    UseProxy = false,
                    ConnectTimeout = TimeSpan.FromSeconds(10),
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                    MaxResponseHeadersLength = 16,
                    ConnectCallback = (context, cancellationToken) => policy.ConnectAsync(context, internalDemo, cancellationToken)
                };
            })
            // URL paths and query strings may contain tenant credentials.
            .RemoveAllLoggers();
    }

    private sealed class DestinationRequestGuard(DestinationPolicy policy, bool internalDemo) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            policy.ValidateUri(request.RequestUri?.AbsoluteUri ?? "", internalDemo);
            if (request.Headers.Host is not null)
                throw new DestinationRejectedException("Overriding the destination Host header is prohibited.");
            return base.SendAsync(request, cancellationToken);
        }
    }
}
