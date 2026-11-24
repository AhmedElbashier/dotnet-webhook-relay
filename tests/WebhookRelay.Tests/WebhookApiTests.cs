using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using WebhookRelay.Endpoints;
using WebhookRelay.Storage;

namespace WebhookRelay.Tests;

public class WebhookApiTests : IDisposable
{
    private readonly RelayFactory _factory = new();
    private readonly HttpClient _client;

    public WebhookApiTests() => _client = _factory.CreateClient();
    public void Dispose() => _factory.Dispose();

    private Task<HttpResponseMessage> PostWhatsApp(string body, string? signature = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/webhooks/whatsapp") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        req.Headers.Add("X-Hub-Signature-256", signature ?? Secrets.MetaSignature(body));
        return _client.SendAsync(req);
    }

    private Task<HttpResponseMessage> PostHubSpot(string body, DateTimeOffset? at = null)
    {
        var ts = (at ?? _factory.Time.GetUtcNow()).ToUnixTimeMilliseconds().ToString();
        var req = new HttpRequestMessage(HttpMethod.Post, "/webhooks/hubspot") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        req.Headers.Add("X-HubSpot-Request-Timestamp", ts);
        req.Headers.Add("X-HubSpot-Signature-v3", Secrets.HubSpotSignature("POST", "https://relay.example.test/webhooks/hubspot", body, ts));
        return _client.SendAsync(req);
    }

    [Fact]
    public async Task WhatsApp_verification_handshake_echoes_challenge_only_with_right_token()
    {
        var ok = await _client.GetAsync($"/webhooks/whatsapp?hub.mode=subscribe&hub.verify_token={Secrets.VerifyToken}&hub.challenge=12345");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("12345", await ok.Content.ReadAsStringAsync());

        var bad = await _client.GetAsync("/webhooks/whatsapp?hub.mode=subscribe&hub.verify_token=wrong&hub.challenge=12345");
        Assert.Equal(HttpStatusCode.Forbidden, bad.StatusCode);
    }

    [Fact]
    public async Task WhatsApp_signed_message_is_accepted_and_routed_to_matching_targets()
    {
        var res = await PostWhatsApp(Payloads.WhatsAppMessage);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<WebhookAccepted>();
        Assert.Equal(new WebhookAccepted(1, 0, 2), body); // crm (all) + inbox (whatsapp message.received)

        var statuses = await PostWhatsApp(Payloads.WhatsAppStatuses);
        Assert.Equal(new WebhookAccepted(2, 0, 2), await statuses.Content.ReadFromJsonAsync<WebhookAccepted>()); // crm only
    }

    [Fact]
    public async Task WhatsApp_bad_signature_is_rejected_and_nothing_is_stored()
    {
        var res = await PostWhatsApp(Payloads.WhatsAppMessage, "sha256=" + new string('0', 64));
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        var counts = await _factory.Services.GetRequiredService<IDeliveryStore>().CountsAsync();
        Assert.All(counts.Values, v => Assert.Equal(0, v));
    }

    [Fact]
    public async Task Provider_retry_of_the_same_webhook_is_deduplicated()
    {
        await PostWhatsApp(Payloads.WhatsAppMessage);
        var again = await PostWhatsApp(Payloads.WhatsAppMessage);
        Assert.Equal(new WebhookAccepted(0, 1, 0), await again.Content.ReadFromJsonAsync<WebhookAccepted>());
    }

    [Fact]
    public async Task HubSpot_signed_batch_is_accepted_and_stale_or_unsigned_is_rejected()
    {
        var ok = await PostHubSpot(Payloads.HubSpotEvents);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(new WebhookAccepted(2, 0, 2), await ok.Content.ReadFromJsonAsync<WebhookAccepted>());

        var stale = await PostHubSpot(Payloads.HubSpotEvents, _factory.Time.GetUtcNow().AddMinutes(-10));
        Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);

        var unsigned = await _client.PostAsync("/webhooks/hubspot", new StringContent(Payloads.HubSpotEvents));
        Assert.Equal(HttpStatusCode.Unauthorized, unsigned.StatusCode);
    }

    [Fact]
    public async Task Unconfigured_provider_fails_closed_with_503()
    {
        using var f = new RelayFactory();
        f.Overrides["Providers:WhatsApp:AppSecret"] = "";
        var c = f.CreateClient();
        var res = await c.PostAsync("/webhooks/whatsapp", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
    }

    [Fact]
    public async Task Admin_api_requires_key()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/deliveries")).StatusCode);
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/deliveries");
        req.Headers.Add("X-Api-Key", "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task OpenApi_document_and_health_endpoints_are_served()
    {
        var doc = await _client.GetStringAsync("/swagger/v1/swagger.json");
        Assert.Contains("/webhooks/whatsapp", doc);
        Assert.Contains("/webhooks/hubspot", doc);
        Assert.Contains("/api/deliveries/{id}/replay", doc);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/health/ready")).StatusCode);
    }
}
