using System.Text;
using WebhookRelay.Providers;

namespace WebhookRelay.Tests;

public class SignatureVerifierTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 15, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Meta_valid_signature_passes()
    {
        var body = """{"a":1}""";
        Assert.True(SignatureVerifier.VerifyMeta(Encoding.UTF8.GetBytes(body), Secrets.MetaSignature(body), Secrets.WhatsApp));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sha256=nothex")]
    [InlineData("md5=abcd")]
    [InlineData("sha256=00")]
    public void Meta_malformed_or_missing_signature_fails(string? header) =>
        Assert.False(SignatureVerifier.VerifyMeta("{}"u8, header, Secrets.WhatsApp));

    [Fact]
    public void Meta_tampered_body_or_wrong_secret_fails()
    {
        var sig = Secrets.MetaSignature("""{"a":1}""");
        Assert.False(SignatureVerifier.VerifyMeta(Encoding.UTF8.GetBytes("""{"a":2}"""), sig, Secrets.WhatsApp));
        Assert.False(SignatureVerifier.VerifyMeta(Encoding.UTF8.GetBytes("""{"a":1}"""), sig, "other-secret"));
    }

    [Fact]
    public void HubSpot_v3_valid_signature_passes()
    {
        var ts = Now.ToUnixTimeMilliseconds().ToString();
        const string uri = "https://relay.example.test/webhooks/hubspot", body = "[]";
        var sig = Secrets.HubSpotSignature("POST", uri, body, ts);
        Assert.True(SignatureVerifier.VerifyHubSpotV3("POST", uri, body, ts, sig, Secrets.HubSpot, Now, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void HubSpot_v3_rejects_stale_timestamp_even_with_valid_signature()
    {
        var ts = Now.AddMinutes(-6).ToUnixTimeMilliseconds().ToString();
        const string uri = "https://relay.example.test/webhooks/hubspot", body = "[]";
        var sig = Secrets.HubSpotSignature("POST", uri, body, ts);
        Assert.False(SignatureVerifier.VerifyHubSpotV3("POST", uri, body, ts, sig, Secrets.HubSpot, Now, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void HubSpot_v3_signature_covers_uri_and_body()
    {
        var ts = Now.ToUnixTimeMilliseconds().ToString();
        var sig = Secrets.HubSpotSignature("POST", "https://relay.example.test/webhooks/hubspot", "[]", ts);
        Assert.False(SignatureVerifier.VerifyHubSpotV3("POST", "https://evil.example/webhooks/hubspot", "[]", ts, sig, Secrets.HubSpot, Now, TimeSpan.FromMinutes(5)));
        Assert.False(SignatureVerifier.VerifyHubSpotV3("POST", "https://relay.example.test/webhooks/hubspot", "[{}]", ts, sig, Secrets.HubSpot, Now, TimeSpan.FromMinutes(5)));
        Assert.False(SignatureVerifier.VerifyHubSpotV3("POST", "https://relay.example.test/webhooks/hubspot", "[]", "not-a-number", sig, Secrets.HubSpot, Now, TimeSpan.FromMinutes(5)));
    }

    [Theory]
    [InlineData("https://relay.example.test/webhooks/hubspot", "https://relay.example.test/webhooks/hubspot")]
    [InlineData("https://relay.example.test/webhooks/hubspot?next=https%3A%2F%2Fapp.example%2Fx", "https://relay.example.test/webhooks/hubspot?next=https://app.example/x")]
    [InlineData("https://h.test/p?e=a%40b.c&t=%28x%29%2A%2c%3b%21%24%27%3f", "https://h.test/p?e=a@b.c&t=(x)*,;!$'?")]
    [InlineData("https://h.test/p?q=a%20b%26c%25", "https://h.test/p?q=a%20b%26c%25")] // not in HubSpot's list: untouched
    [InlineData("https://h.test/p?q=100%", "https://h.test/p?q=100%")]
    public void HubSpot_uri_normalization_decodes_only_the_documented_characters(string input, string expected) =>
        Assert.Equal(expected, SignatureVerifier.NormalizeHubSpotUri(input));

    [Fact]
    public void HubSpot_v3_accepts_signature_computed_over_decoded_query_string()
    {
        // HubSpot hashes the decoded form; the request we receive still carries %3A%2F%2F.
        var ts = Now.ToUnixTimeMilliseconds().ToString();
        const string body = "[]";
        var sig = Secrets.HubSpotSignature("POST", "https://relay.example.test/webhooks/hubspot?src=https://crm.example/app", body, ts);
        Assert.True(SignatureVerifier.VerifyHubSpotV3("POST", "https://relay.example.test/webhooks/hubspot?src=https%3A%2F%2Fcrm.example%2Fapp",
            body, ts, sig, Secrets.HubSpot, Now, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void Outgoing_signature_is_hmac_of_timestamp_dot_body()
    {
        var sig = SignatureVerifier.SignOutgoing("k", 1700000000, "{}");
        Assert.Equal(Secrets.MetaSignature("1700000000.{}", "k"), sig);
    }
}
