using System.Security.Cryptography;
using System.Text;

namespace WebhookRelay.Providers;

public static class SignatureVerifier
{
    /// <summary>
    /// Meta / WhatsApp Cloud API: header <c>X-Hub-Signature-256: sha256=&lt;hex HMAC-SHA256(appSecret, rawBody)&gt;</c>.
    /// </summary>
    public static bool VerifyMeta(ReadOnlySpan<byte> rawBody, string? header, string appSecret)
    {
        const string prefix = "sha256=";
        if (string.IsNullOrEmpty(header) || string.IsNullOrEmpty(appSecret) ||
            !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        byte[] provided;
        try { provided = Convert.FromHexString(header.AsSpan(prefix.Length)); }
        catch (FormatException) { return false; }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), rawBody);
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    /// <summary>
    /// HubSpot v3: <c>X-HubSpot-Signature-v3 = base64(HMAC-SHA256(clientSecret, method + uri + body + timestamp))</c>,
    /// with <c>X-HubSpot-Request-Timestamp</c> in Unix milliseconds. Requests older than the allowed skew are rejected.
    /// </summary>
    public static bool VerifyHubSpotV3(
        string method, string uri, string body, string? timestampHeader, string? signatureHeader,
        string clientSecret, DateTimeOffset now, TimeSpan maxSkew)
    {
        if (string.IsNullOrEmpty(signatureHeader) || string.IsNullOrEmpty(clientSecret) ||
            !long.TryParse(timestampHeader, out var tsMs))
            return false;

        var ts = DateTimeOffset.FromUnixTimeMilliseconds(tsMs);
        if ((now - ts).Duration() > maxSkew)
            return false;

        byte[] provided;
        try { provided = Convert.FromBase64String(signatureHeader); }
        catch (FormatException) { return false; }

        var source = Encoding.UTF8.GetBytes(method + uri + body + timestampHeader);
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(clientSecret), source);
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    /// <summary>Signature the relay puts on outgoing deliveries: <c>sha256=hex(HMAC(secret, timestamp + "." + body))</c>.</summary>
    public static string SignOutgoing(string secret, long unixSeconds, string body) =>
        "sha256=" + Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{unixSeconds}.{body}"))).ToLowerInvariant();
}
