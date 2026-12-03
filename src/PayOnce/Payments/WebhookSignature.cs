using System.Security.Cryptography;
using System.Text;

namespace PayOnce.Payments;

/// <summary>
/// HMAC-SHA256 over "{unix timestamp}.{raw body}". The timestamp is signed too, so an old
/// notification cannot be replayed with a fresh timestamp.
/// </summary>
public static class WebhookSignature
{
    public const string SignatureHeader = "X-Signature";
    public const string TimestampHeader = "X-Signature-Timestamp";

    public static string Compute(string secret, long unixTimestamp, string body)
    {
        var key = Encoding.UTF8.GetBytes(secret);
        var data = Encoding.UTF8.GetBytes($"{unixTimestamp}.{body}");
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, data));
    }

    public static bool IsValid(
        string secret, string? timestampHeader, string? signatureHeader, string body,
        DateTimeOffset now, TimeSpan tolerance)
    {
        if (string.IsNullOrEmpty(signatureHeader) || !long.TryParse(timestampHeader, out var timestamp))
            return false;

        var age = now - DateTimeOffset.FromUnixTimeSeconds(timestamp);
        if (age.Duration() > tolerance)
            return false;

        var expected = Encoding.ASCII.GetBytes(Compute(secret, timestamp, body));
        var actual = Encoding.ASCII.GetBytes(signatureHeader.Trim().ToLowerInvariant());

        // Constant-time comparison: response time must not reveal how many characters matched.
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }
}
