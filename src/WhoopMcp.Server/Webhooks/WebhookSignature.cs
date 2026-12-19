using System.Security.Cryptography;
using System.Text;

namespace WhoopMcp.Server.Webhooks;

public enum SignatureResult { Valid, Missing, Invalid, Stale }

/// <summary>
/// WHOOP signs webhooks as base64(HMAC-SHA256(timestampHeader + rawBody, clientSecret)).
/// Headers: X-WHOOP-Signature and X-WHOOP-Signature-Timestamp (ms since epoch).
/// </summary>
public static class WebhookSignature
{
    public const string SignatureHeader = "X-WHOOP-Signature";
    public const string TimestampHeader = "X-WHOOP-Signature-Timestamp";

    public static string Compute(string timestamp, ReadOnlySpan<byte> rawBody, string clientSecret)
    {
        var tsBytes = Encoding.UTF8.GetBytes(timestamp);
        var payload = new byte[tsBytes.Length + rawBody.Length];
        tsBytes.CopyTo(payload, 0);
        rawBody.CopyTo(payload.AsSpan(tsBytes.Length));
        return Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(clientSecret), payload));
    }

    public static SignatureResult Verify(
        string? signature, string? timestamp, ReadOnlySpan<byte> rawBody, string clientSecret,
        DateTimeOffset now, TimeSpan tolerance)
    {
        if (string.IsNullOrEmpty(signature) || string.IsNullOrEmpty(timestamp) || string.IsNullOrEmpty(clientSecret))
            return SignatureResult.Missing;

        var expected = Compute(timestamp, rawBody, clientSecret);
        var ok = CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(signature.Trim()));
        if (!ok) return SignatureResult.Invalid;

        // Replay protection: only after the signature is authentic, so the timestamp is trusted.
        if (!long.TryParse(timestamp, out var ms)) return SignatureResult.Invalid;
        var sent = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return (now - sent).Duration() > tolerance ? SignatureResult.Stale : SignatureResult.Valid;
    }
}
