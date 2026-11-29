using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace HookRelay.Webhooks;

public sealed class SigningSecrets(IDataProtectionProvider provider)
{
    private readonly IDataProtector protector = provider.CreateProtector("HookRelay.Webhooks.SigningSecret.v1");

    public static string Generate() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    public string Protect(string secret) => protector.Protect(secret);
    public string Unprotect(string protectedSecret) => protector.Unprotect(protectedSecret);
}

public static class WebhookSigning
{
    public const string DeliveryHeader = "X-HookRelay-Id";
    public const string TimestampHeader = "X-HookRelay-Timestamp";
    public const string SignatureHeader = "X-HookRelay-Signature";
    public const string AttemptHeader = "X-HookRelay-Attempt";
    private const string Version = "v1=";

    public static string Sign(string secret, Guid deliveryId, long timestamp, ReadOnlySpan<byte> body)
        => Version + Convert.ToHexStringLower(Digest(secret, deliveryId, timestamp, body));

    public static bool Verify(string secret, Guid deliveryId, long timestamp, ReadOnlySpan<byte> body,
        string signature, DateTimeOffset now, TimeSpan tolerance)
    {
        var nowSeconds = now.ToUnixTimeSeconds();
        var toleranceSeconds = (long)tolerance.TotalSeconds;
        if (toleranceSeconds < 0 || timestamp < nowSeconds - toleranceSeconds || timestamp > nowSeconds + toleranceSeconds
            || signature.Length != Version.Length + 64 || !signature.StartsWith(Version, StringComparison.Ordinal))
            return false;

        Span<byte> submitted = stackalloc byte[32];
        if (Convert.FromHexString(signature.AsSpan(Version.Length), submitted, out _, out var written)
            != System.Buffers.OperationStatus.Done || written != submitted.Length)
            return false;

        return CryptographicOperations.FixedTimeEquals(Digest(secret, deliveryId, timestamp, body), submitted);
    }

    private static byte[] Digest(string secret, Guid deliveryId, long timestamp, ReadOnlySpan<byte> body)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        var prefix = string.Create(CultureInfo.InvariantCulture, $"{deliveryId:D}.{timestamp}.");
        hmac.AppendData(Encoding.UTF8.GetBytes(prefix));
        hmac.AppendData(body);
        return hmac.GetHashAndReset();
    }
}
