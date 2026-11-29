using System.Net;
using HookRelay.Webhooks;
using Microsoft.Extensions.Configuration;

namespace HookRelay.SecurityTests;

public sealed class DestinationPolicyTests
{
    [Theory]
    [InlineData("https://localhost/hook")]
    [InlineData("https://10.0.0.1/hook")]
    [InlineData("https://127.0.0.1/hook")]
    [InlineData("https://169.254.169.254/hook")]
    [InlineData("https://[::1]/hook")]
    [InlineData("https://[fd00::1]/hook")]
    [InlineData("https://[fe80::1]/hook")]
    [InlineData("https://[::ffff:10.0.0.1]/hook")]
    [InlineData("http://example.com/hook")]
    [InlineData("https://example.com:8181/hook")]
    [InlineData("file:///tmp/hook")]
    public Task ExternalPolicyRejectsUnsafeDestinationBeforeTransport(string url)
    {
        var policy = new DestinationPolicy(new ConfigurationBuilder().Build());
        return Assert.ThrowsAsync<DestinationRejectedException>(() => policy.ValidateAsync(url, false, CancellationToken.None));
    }

    [Theory]
    [InlineData("100.64.0.1")]
    [InlineData("168.63.129.16")]
    [InlineData("192.168.1.1")]
    [InlineData("2001:db8::1")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("ff02::1")]
    public void SpecialUseAddressesAreBlocked(string address) => Assert.False(DestinationPolicy.IsPublicAddress(IPAddress.Parse(address)));

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("2606:4700:4700::1111")]
    public void GloballyRoutableAddressesAreAllowed(string address) => Assert.True(DestinationPolicy.IsPublicAddress(IPAddress.Parse(address)));

    [Fact]
    public async Task DemoBypassRequiresExactConfiguredOriginAndServerDefinedPath()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Webhooks:DemoModeEnabled"] = "true",
            ["Webhooks:DemoReceiverBase"] = "http://receiver:8080"
        }).Build();
        var policy = new DestinationPolicy(configuration);
        var path = $"/webhooks/{Guid.NewGuid():N}/warehouse";
        var trusted = "http://receiver:8080" + path;
        Assert.Equal(trusted, (await policy.ValidateAsync(trusted, true, CancellationToken.None)).AbsoluteUri);
        await Assert.ThrowsAsync<DestinationRejectedException>(() => policy.ValidateAsync(trusted, false, CancellationToken.None));
        await Assert.ThrowsAsync<DestinationRejectedException>(() => policy.ValidateAsync(trusted + "?mode=anything", true, CancellationToken.None));
        await Assert.ThrowsAsync<DestinationRejectedException>(() => policy.ValidateAsync("http://other:8080" + path, true, CancellationToken.None));
        await Assert.ThrowsAsync<DestinationRejectedException>(() => policy.ValidateAsync("http://receiver:8080/control", true, CancellationToken.None));
    }
}
