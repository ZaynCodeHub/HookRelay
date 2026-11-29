using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;

namespace HookRelay.Webhooks;

public sealed class DestinationRejectedException(string message) : Exception(message);

public sealed class DestinationPolicy(IConfiguration configuration)
{
    private readonly bool requireApproval = configuration.GetValue<bool>("Webhooks:RequireApprovedHosts");
    private readonly HashSet<string> approvedHosts = new(
        configuration.GetSection("Webhooks:ApprovedHosts").Get<string[]>() ?? [],
        StringComparer.OrdinalIgnoreCase);
    private readonly Uri? demoReceiver = GetDemoReceiver(configuration);

    public async Task<Uri> ValidateAsync(string url, bool internalDemo, CancellationToken cancellationToken)
    {
        var destination = ValidateUri(url, internalDemo);
        if (internalDemo)
            return destination;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await ResolveAsync(destination.IdnHost, deadline.Token);
            return destination;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DestinationResolutionException();
        }
    }

    // Every new external socket runs policy checks. DNS is resolved once here and
    // the socket connects to one of those exact addresses while TLS still uses the original host.
    internal async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context, bool internalDemo, CancellationToken cancellationToken)
    {
        var requested = context.InitialRequestMessage.RequestUri
            ?? throw new DestinationRejectedException("A destination is required.");
        var destination = ValidateUri(requested.AbsoluteUri, internalDemo);
        var target = context.DnsEndPoint;
        if (!StringComparer.OrdinalIgnoreCase.Equals(NormalizeHost(destination.IdnHost), NormalizeHost(target.Host))
            || destination.Port != target.Port)
            throw new DestinationRejectedException("The connection target did not match the approved destination.");

        var addresses = internalDemo
            ? await Dns.GetHostAddressesAsync(destination.IdnHost, cancellationToken)
            : await ResolveAsync(destination.IdnHost, cancellationToken);
        SocketException? lastFailure = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, target.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException exception)
            {
                socket.Dispose();
                lastFailure = exception;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw lastFailure ?? new SocketException((int)SocketError.HostNotFound);
    }

    public static bool IsDemoEndpoint(string endpoint) => endpoint is "warehouse" or "accounting" or "shipping";

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily is AddressFamily.InterNetworkV6)
        {
            // Use globally routable unicast and reject current special allocation and transition ranges.
            return (bytes[0] & 0xe0) == 0x20
                && !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] <= 0x01)
                && !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8)
                && !(bytes[0] == 0x20 && bytes[1] == 0x02)
                && !(bytes[0] == 0x3f && bytes[1] == 0xff && bytes[2] < 0x10);
        }

        if (address.AddressFamily is not AddressFamily.InterNetwork)
            return false;

        var first = bytes[0];
        var second = bytes[1];
        var third = bytes[2];
        return first is not (0 or 10 or 127) && first < 224
            && !(first == 100 && second is >= 64 and <= 127)
            && !(first == 168 && second == 63 && third == 129 && bytes[3] == 16)
            && !(first == 169 && second == 254)
            && !(first == 172 && second is >= 16 and <= 31)
            && !(first == 192 && second == 168)
            && !(first == 192 && second == 0 && third is 0 or 2)
            && !(first == 192 && second == 88 && third == 99)
            && !(first == 198 && second is 18 or 19)
            && !(first == 198 && second == 51 && third == 100)
            && !(first == 203 && second == 0 && third == 113);
    }

    internal Uri ValidateUri(string url, bool internalDemo)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2048 || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment)
            || uri.HostNameType is UriHostNameType.Unknown or UriHostNameType.Basic)
            throw new DestinationRejectedException("A valid absolute destination URL is required.");

        var host = NormalizeHost(uri.IdnHost);
        if (internalDemo)
        {
            var path = uri.AbsolutePath.Split('/');
            if (demoReceiver is null || uri.Scheme != demoReceiver.Scheme || uri.Port != demoReceiver.Port
                || !StringComparer.OrdinalIgnoreCase.Equals(host, NormalizeHost(demoReceiver.IdnHost))
                || !string.IsNullOrEmpty(uri.Query) || path.Length != 4 || path[1] != "webhooks"
                || !Guid.TryParseExact(path[2], "N", out _) || !IsDemoEndpoint(path[3]))
                throw new DestinationRejectedException("The demo destination is outside the controlled receiver routes.");
            return uri;
        }

        if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443)
            throw new DestinationRejectedException("External destinations must use HTTPS on port 443.");

        if (host is "localhost"
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".arpa", StringComparison.OrdinalIgnoreCase)
            || (uri.HostNameType is UriHostNameType.Dns && !host.Contains('.')))
            throw new DestinationRejectedException("Internal destination names are prohibited.");

        if (IPAddress.TryParse(host, out var address) && !IsPublicAddress(address))
            throw new DestinationRejectedException("The destination address is prohibited.");

        if (requireApproval && !approvedHosts.Contains(host))
            throw new DestinationRejectedException("The destination host has not been approved.");

        return uri;
    }

    private static string NormalizeHost(string host) => host.TrimEnd('.').Trim('[', ']');

    private static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(NormalizeHost(host), out var address)
                ? [address]
                : await Dns.GetHostAddressesAsync(host, cancellationToken);
        }
        catch (SocketException)
        {
            throw new DestinationResolutionException();
        }

        if (addresses.Length == 0)
            throw new DestinationResolutionException();
        if (addresses.Any(address => !IsPublicAddress(address)))
            throw new DestinationRejectedException("The destination resolves to a prohibited address.");
        return addresses;
    }

    private static Uri? GetDemoReceiver(IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("Webhooks:DemoModeEnabled"))
            return null;
        var value = configuration["Webhooks:DemoReceiverBase"];
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.AbsolutePath != "/"
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Webhooks:DemoReceiverBase must be an HTTP or HTTPS origin.");
        return uri;
    }
}

public sealed class DestinationResolutionException() : Exception("The destination hostname could not be resolved.");
