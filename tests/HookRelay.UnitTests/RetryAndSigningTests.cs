using System.Net.Http.Headers;
using HookRelay.Webhooks;

namespace HookRelay.UnitTests;

public sealed class RetryAndSigningTests
{
    private static readonly DateTimeOffset Started = new(2025, 2, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Delivery = Guid.Parse("8b37a1bb-546f-4dd6-a7ad-6219e5424480");

    [Fact]
    public void RetryUsesExponentialFloorAndBoundedJitter()
    {
        var next = RetryRules.Schedule(Started, Started, 4, 10, TimeSpan.FromDays(1), TimeSpan.FromMinutes(1), null, 0.5);
        Assert.Equal(Started.AddMinutes(9), next);
    }

    [Fact]
    public void RetryAfterOverridesDelayButCannotExceedSixHours()
    {
        var next = RetryRules.Schedule(Started, Started, 1, 10, TimeSpan.FromDays(1), TimeSpan.FromMinutes(1),
            new RetryConditionHeaderValue(Started.AddDays(2)), 0);
        Assert.Equal(Started.AddHours(6), next);
    }

    [Theory]
    [InlineData(10, 60)]
    [InlineData(2, 86_399)]
    public void RetryStopsAtAttemptOrAgeBudget(int attempt, int elapsed)
    {
        var next = RetryRules.Schedule(Started.AddSeconds(elapsed), Started, attempt, 10, TimeSpan.FromDays(1),
            TimeSpan.FromMinutes(1), null, 0);
        Assert.Null(next);
    }

    [Theory]
    [InlineData(204, "delivered", false)]
    [InlineData(307, "redirect_rejected", false)]
    [InlineData(400, "permanent_http_error", false)]
    [InlineData(408, "receiver_timeout", true)]
    [InlineData(425, "too_early", true)]
    [InlineData(429, "rate_limited", true)]
    [InlineData(503, "server_error", true)]
    public void ClassifiesHttpOutcomes(int status, string reason, bool temporary)
    {
        Assert.Equal(reason, RetryRules.ClassifyHttp(status));
        Assert.Equal(temporary, RetryRules.IsTemporary(status));
    }

    [Fact]
    public void SignatureMatchesAnIndependentHmacVectorAndBindsBodyAndDelivery()
    {
        const string secret = "test-secret";
        const long timestamp = 1738411200;
        var body = "{\"event\":\"order.created\"}"u8;
        var signature = WebhookSigning.Sign(secret, Delivery, timestamp, body);
        Assert.Equal("v1=771c1956f44c2d516ad139da0be9fdffd749f8c63741ac0a39636bd250e4ea5e", signature);

        Assert.True(WebhookSigning.Verify(secret, Delivery, timestamp, body, signature, Started, TimeSpan.FromMinutes(5)));
        Assert.False(WebhookSigning.Verify(secret, Guid.NewGuid(), timestamp, body, signature, Started, TimeSpan.FromMinutes(5)));
        Assert.False(WebhookSigning.Verify(secret, Delivery, timestamp, "{}"u8, signature, Started, TimeSpan.FromMinutes(5)));
        Assert.False(WebhookSigning.Verify(secret, Delivery, timestamp, body, signature, Started.AddMinutes(6), TimeSpan.FromMinutes(5)));
        Assert.False(WebhookSigning.Verify(secret, Delivery, timestamp, body, signature, Started.AddMinutes(-6), TimeSpan.FromMinutes(5)));
    }
}
