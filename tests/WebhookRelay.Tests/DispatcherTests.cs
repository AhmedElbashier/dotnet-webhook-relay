using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using WebhookRelay.Storage;

namespace WebhookRelay.Tests;

public class DispatcherTests : IDisposable
{
    private readonly RelayFactory _factory = new();
    private readonly HttpClient _client;
    private IDeliveryStore Store => _factory.Services.GetRequiredService<IDeliveryStore>();

    public DispatcherTests() => _client = _factory.CreateClient();
    public void Dispose() => _factory.Dispose();

    /// <summary>One HubSpot event => exactly one delivery (to "crm"), which keeps the assertions simple.</summary>
    private async Task<string> EnqueueOneAsync()
    {
        const string body = """[{"eventId":42,"subscriptionType":"deal.creation","objectId":1}]""";
        var ts = _factory.Time.GetUtcNow().ToUnixTimeMilliseconds().ToString();
        var req = new HttpRequestMessage(HttpMethod.Post, "/webhooks/hubspot") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        req.Headers.Add("X-HubSpot-Request-Timestamp", ts);
        req.Headers.Add("X-HubSpot-Signature-v3", Secrets.HubSpotSignature("POST", "https://relay.example.test/webhooks/hubspot", body, ts));
        (await _client.SendAsync(req)).EnsureSuccessStatusCode();
        return Assert.Single(await Store.ListAsync(null, 10)).Id;
    }

    [Fact]
    public async Task Successful_delivery_is_signed_and_marked_succeeded()
    {
        var id = await EnqueueOneAsync();
        Assert.Equal(1, await _factory.Dispatcher.RunOnceAsync());

        var (req, body) = Assert.Single(_factory.Target.Calls);
        Assert.Equal("https://crm.example.test/hooks", req.RequestUri!.ToString());
        Assert.Equal("hubspot", req.Headers.GetValues("X-Relay-Provider").Single());
        Assert.Equal("deal.creation", req.Headers.GetValues("X-Relay-Event-Type").Single());
        Assert.Equal("1", req.Headers.GetValues("X-Relay-Attempt").Single());
        var ts = req.Headers.GetValues("X-Relay-Timestamp").Single();
        Assert.Equal(Secrets.MetaSignature($"{ts}.{body}", Secrets.Target), req.Headers.GetValues("X-Relay-Signature").Single());

        var d = await Store.GetAsync(id);
        Assert.Equal(DeliveryStatus.Succeeded, d!.Status);
        Assert.Equal(200, d.LastStatusCode);
        Assert.Equal(0, await _factory.Dispatcher.RunOnceAsync()); // nothing left
    }

    [Fact]
    public async Task Transient_failure_is_retried_after_backoff_then_succeeds()
    {
        _factory.Target.Respond = (_, n) => new HttpResponseMessage(n == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        var id = await EnqueueOneAsync();

        await _factory.Dispatcher.RunOnceAsync();
        var d = await Store.GetAsync(id);
        Assert.Equal(DeliveryStatus.Pending, d!.Status);
        Assert.Equal(1, d.Attempts);
        Assert.Equal(503, d.LastStatusCode);
        Assert.InRange((d.NextAttemptAt - _factory.Time.GetUtcNow()).TotalSeconds, 5, 10); // base 10s, equal jitter

        Assert.Equal(0, await _factory.Dispatcher.RunOnceAsync()); // not due yet
        _factory.Time.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(1, await _factory.Dispatcher.RunOnceAsync());

        d = await Store.GetAsync(id);
        Assert.Equal(DeliveryStatus.Succeeded, d!.Status);
        Assert.Equal(2, d.Attempts);
        Assert.Equal("2", _factory.Target.Calls.Last().Request.Headers.GetValues("X-Relay-Attempt").Single());
    }

    [Fact]
    public async Task Retry_After_header_from_target_is_respected()
    {
        _factory.Target.Respond = (_, _) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(50));
            return r;
        };
        var id = await EnqueueOneAsync();
        await _factory.Dispatcher.RunOnceAsync();
        var d = await Store.GetAsync(id);
        Assert.Equal(_factory.Time.GetUtcNow().AddSeconds(50).ToUnixTimeMilliseconds(), d!.NextAttemptAt.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task Delivery_is_dead_lettered_after_max_attempts_and_can_be_replayed()
    {
        _factory.Target.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var id = await EnqueueOneAsync();

        for (var i = 0; i < 3; i++) // MaxAttempts = 3 in tests
        {
            await _factory.Dispatcher.RunOnceAsync();
            _factory.Time.Advance(TimeSpan.FromMinutes(2));
        }
        var d = await Store.GetAsync(id);
        Assert.Equal(DeliveryStatus.DeadLettered, d!.Status);
        Assert.Equal(3, d.Attempts);
        Assert.Equal(0, await _factory.Dispatcher.RunOnceAsync());

        var health = await _client.GetAsync("/health/ready");
        Assert.Contains("Degraded", await health.Content.ReadAsStringAsync());

        _factory.Target.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.OK);
        var replay = new HttpRequestMessage(HttpMethod.Post, $"/api/deliveries/{id}/replay");
        replay.Headers.Add("X-Api-Key", Secrets.Admin);
        Assert.Equal(HttpStatusCode.Accepted, (await _client.SendAsync(replay)).StatusCode);

        await _factory.Dispatcher.RunOnceAsync();
        Assert.Equal(DeliveryStatus.Succeeded, (await Store.GetAsync(id))!.Status);

        var list = new HttpRequestMessage(HttpMethod.Get, "/api/deliveries?status=Succeeded");
        list.Headers.Add("X-Api-Key", Secrets.Admin);
        var items = await (await _client.SendAsync(list)).Content.ReadFromJsonAsync<List<System.Text.Json.Nodes.JsonObject>>();
        Assert.Single(items!);
    }

    [Fact]
    public async Task Permanent_4xx_is_dead_lettered_immediately()
    {
        _factory.Target.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest);
        var id = await EnqueueOneAsync();
        await _factory.Dispatcher.RunOnceAsync();
        var d = await Store.GetAsync(id);
        Assert.Equal(DeliveryStatus.DeadLettered, d!.Status);
        Assert.Equal(1, d.Attempts);
        Assert.Equal(400, d.LastStatusCode);
    }

    [Fact]
    public async Task Network_error_is_retried()
    {
        _factory.Target.Respond = (_, _) => throw new HttpRequestException("connection refused");
        var id = await EnqueueOneAsync();
        await _factory.Dispatcher.RunOnceAsync();
        var d = await Store.GetAsync(id);
        Assert.Equal(DeliveryStatus.Pending, d!.Status);
        Assert.Equal("connection refused", d.LastError);
        Assert.Null(d.LastStatusCode);
    }

    [Fact]
    public async Task Claimed_delivery_is_leased_so_it_is_not_picked_twice()
    {
        await EnqueueOneAsync();
        var leaseUntil = _factory.Time.GetUtcNow().AddSeconds(60);
        Assert.Single(await Store.ClaimDueAsync(10, leaseUntil));
        Assert.Empty(await Store.ClaimDueAsync(10, leaseUntil));     // still leased
        _factory.Time.Advance(TimeSpan.FromSeconds(61));
        Assert.Single(await Store.ClaimDueAsync(10, _factory.Time.GetUtcNow().AddSeconds(60))); // crash recovery
    }
}
