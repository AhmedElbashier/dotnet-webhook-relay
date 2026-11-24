using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Time.Testing;
using WebhookRelay.Delivery;

namespace WebhookRelay.Tests;

public static class Secrets
{
    public const string WhatsApp = "test-app-secret";
    public const string VerifyToken = "test-verify-token";
    public const string HubSpot = "test-hubspot-secret";
    public const string Admin = "test-admin-key";
    public const string Target = "test-target-secret";

    public static string MetaSignature(string body, string secret = WhatsApp) =>
        "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

    public static string HubSpotSignature(string method, string uri, string body, string ts, string secret = HubSpot) =>
        Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(method + uri + body + ts)));
}

/// <summary>Records outgoing target calls and answers with a scripted status per call.</summary>
public sealed class FakeTargetHandler : HttpMessageHandler
{
    public ConcurrentQueue<(HttpRequestMessage Request, string Body)> Calls { get; } = new();
    public Func<HttpRequestMessage, int, HttpResponseMessage> Respond { get; set; } = (_, _) => new HttpResponseMessage(HttpStatusCode.OK);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        Calls.Enqueue((request, body));
        return Respond(request, Calls.Count);
    }
}

public sealed class RelayFactory : WebApplicationFactory<Program>
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"relay-test-{Guid.NewGuid():N}.db");
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 1, 15, 9, 0, 0, TimeSpan.Zero));
    public FakeTargetHandler Target { get; } = new();
    public Dictionary<string, string?> Overrides { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(c =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["Relay:ConnectionString"] = $"Data Source={_dbPath}",
                ["Relay:AdminApiKey"] = Secrets.Admin,
                ["Relay:MaxAttempts"] = "3",
                ["Relay:BaseDelaySeconds"] = "10",
                ["Relay:MaxDelaySeconds"] = "60",
                ["Relay:Targets:0:Name"] = "crm",
                ["Relay:Targets:0:Url"] = "https://crm.example.test/hooks",
                ["Relay:Targets:0:SigningSecret"] = Secrets.Target,
                ["Relay:Targets:1:Name"] = "inbox",
                ["Relay:Targets:1:Url"] = "https://inbox.example.test/hooks",
                ["Relay:Targets:1:Providers:0"] = "whatsapp",
                ["Relay:Targets:1:EventTypes:0"] = "message.received",
                ["Providers:WhatsApp:AppSecret"] = Secrets.WhatsApp,
                ["Providers:WhatsApp:VerifyToken"] = Secrets.VerifyToken,
                ["Providers:HubSpot:ClientSecret"] = Secrets.HubSpot,
                ["Providers:HubSpot:PublicBaseUrl"] = "https://relay.example.test",
            };
            foreach (var kv in Overrides) settings[kv.Key] = kv.Value;
            c.AddInMemoryCollection(settings);
        });
        builder.ConfigureServices(s =>
        {
            s.RemoveAll<TimeProvider>();
            s.AddSingleton<TimeProvider>(Time);
            // Tests drive the dispatcher explicitly with RunOnceAsync.
            var hosted = s.Single(d => d.ImplementationType == typeof(DispatcherService));
            s.Remove(hosted);
            s.Configure<HttpClientFactoryOptions>(DeliveryDispatcher.HttpClientName,
                o => o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = Target));
        });
    }

    public DeliveryDispatcher Dispatcher => Services.GetRequiredService<DeliveryDispatcher>();

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
            try { File.Delete(f); } catch { /* best effort */ }
    }
}

public static class Payloads
{
    public const string WhatsAppMessage = """
        {"object":"whatsapp_business_account","entry":[{"id":"WABA_ID","changes":[{"field":"messages","value":{
          "messaging_product":"whatsapp","metadata":{"display_phone_number":"15550000000","phone_number_id":"PHONE_ID"},
          "contacts":[{"profile":{"name":"Test User"},"wa_id":"15551234567"}],
          "messages":[{"from":"15551234567","id":"wamid.TEST1","timestamp":"1768467600","type":"text","text":{"body":"hello"}}]}}]}]}
        """;

    public const string WhatsAppStatuses = """
        {"object":"whatsapp_business_account","entry":[{"id":"WABA_ID","changes":[{"field":"messages","value":{
          "messaging_product":"whatsapp","metadata":{"phone_number_id":"PHONE_ID"},
          "statuses":[{"id":"wamid.OUT1","status":"sent","timestamp":"1","recipient_id":"1555"},
                      {"id":"wamid.OUT1","status":"delivered","timestamp":"2","recipient_id":"1555"}]}}]}]}
        """;

    public const string HubSpotEvents = """
        [{"eventId":1001,"subscriptionId":5,"portalId":42,"occurredAt":1768467600000,"subscriptionType":"contact.creation","objectId":7},
         {"eventId":1002,"subscriptionId":5,"portalId":42,"occurredAt":1768467600000,"subscriptionType":"contact.propertyChange","objectId":7,"propertyName":"email"}]
        """;
}
