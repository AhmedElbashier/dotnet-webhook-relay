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
    /// The URI is normalized with <see cref="NormalizeHubSpotUri"/> before hashing, as HubSpot's docs require.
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

        var source = Encoding.UTF8.GetBytes(method + NormalizeHubSpotUri(uri) + body + timestampHeader);
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(clientSecret), source);
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    // HubSpot signs the URI with these characters decoded; any other %XX stays encoded.
    // https://developers.hubspot.com/docs/apps/legacy-apps/authentication/validating-requests
    private static readonly Dictionary<string, char> HubSpotDecoded = new(StringComparer.OrdinalIgnoreCase)
    {
        ["%3A"] = ':', ["%2F"] = '/', ["%3F"] = '?', ["%40"] = '@', ["%21"] = '!', ["%24"] = '$',
        ["%27"] = '\'', ["%28"] = '(', ["%29"] = ')', ["%2A"] = '*', ["%2C"] = ',', ["%3B"] = ';',
    };

    /// <summary>
    /// Decodes only the percent-escapes HubSpot lists for v3 validation (e.g. <c>%3A</c>, <c>%2F</c>, <c>%40</c>), so a
    /// query string like <c>?redirect=https%3A%2F%2Fx</c> hashes the same way HubSpot hashed it. Everything else is left as-is.
    /// </summary>
    public static string NormalizeHubSpotUri(string uri)
    {
        if (!uri.Contains('%')) return uri;
        var sb = new StringBuilder(uri.Length);
        for (var i = 0; i < uri.Length; i++)
        {
            if (uri[i] == '%' && i + 2 < uri.Length && HubSpotDecoded.TryGetValue(uri.Substring(i, 3), out var c))
            {
                sb.Append(c);
                i += 2;
            }
            else sb.Append(uri[i]);
        }
        return sb.ToString();
    }

    /// <summary>Signature the relay puts on outgoing deliveries: <c>sha256=hex(HMAC(secret, timestamp + "." + body))</c>.</summary>
    public static string SignOutgoing(string secret, long unixSeconds, string body) =>
        "sha256=" + Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{unixSeconds}.{body}"))).ToLowerInvariant();
}
