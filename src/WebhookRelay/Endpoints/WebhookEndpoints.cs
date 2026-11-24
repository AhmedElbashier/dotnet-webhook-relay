using System.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using WebhookRelay.Delivery;
using WebhookRelay.Options;
using WebhookRelay.Providers;
using WebhookRelay.Storage;

namespace WebhookRelay.Endpoints;

public sealed record WebhookAccepted(int Accepted, int Duplicates, int Deliveries);

public static class WebhookEndpoints
{
    public static IEndpointRouteBuilder MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/webhooks").WithTags("Webhooks");

        // Meta verification handshake when you register the callback URL.
        g.MapGet("/whatsapp", Results<ContentHttpResult, ProblemHttpResult> (
            HttpRequest req, IOptionsMonitor<WhatsAppOptions> opt) =>
        {
            var o = opt.CurrentValue;
            if (string.IsNullOrEmpty(o.VerifyToken))
                return TypedResults.Problem("WhatsApp verify token is not configured", statusCode: 503);
            var q = req.Query;
            return q["hub.mode"] == "subscribe" && q["hub.verify_token"] == o.VerifyToken
                ? TypedResults.Text(q["hub.challenge"].ToString())
                : TypedResults.Problem("Verification failed", statusCode: 403);
        })
        .WithSummary("WhatsApp Cloud API callback verification (hub.challenge)");

        g.MapPost("/whatsapp", async Task<Results<Ok<WebhookAccepted>, ProblemHttpResult>> (
            HttpRequest req, IOptionsMonitor<WhatsAppOptions> opt, IDeliveryStore store,
            TargetRouter router, DispatchSignal signal, CancellationToken ct) =>
        {
            var secret = opt.CurrentValue.AppSecret;
            if (string.IsNullOrEmpty(secret))
                return TypedResults.Problem("WhatsApp app secret is not configured", statusCode: 503);

            var raw = await ReadRawAsync(req, ct);
            if (!SignatureVerifier.VerifyMeta(raw, req.Headers["X-Hub-Signature-256"], secret))
                return TypedResults.Problem("Invalid X-Hub-Signature-256", statusCode: 401);

            var events = WhatsAppParser.Parse(Encoding.UTF8.GetString(raw));
            return TypedResults.Ok(await EnqueueAsync(events, store, router, signal, ct));
        })
        .WithSummary("Receive a WhatsApp Cloud API webhook (X-Hub-Signature-256)");

        g.MapPost("/hubspot", async Task<Results<Ok<WebhookAccepted>, ProblemHttpResult>> (
            HttpRequest req, IOptionsMonitor<HubSpotOptions> opt, IDeliveryStore store,
            TargetRouter router, DispatchSignal signal, TimeProvider time, CancellationToken ct) =>
        {
            var o = opt.CurrentValue;
            if (string.IsNullOrEmpty(o.ClientSecret))
                return TypedResults.Problem("HubSpot client secret is not configured", statusCode: 503);

            var body = Encoding.UTF8.GetString(await ReadRawAsync(req, ct));
            var uri = string.IsNullOrEmpty(o.PublicBaseUrl)
                ? $"{req.Scheme}://{req.Host}{req.PathBase}{req.Path}{req.QueryString}"
                : o.PublicBaseUrl.TrimEnd('/') + req.PathBase + req.Path + req.QueryString;

            if (!SignatureVerifier.VerifyHubSpotV3(req.Method, uri, body,
                    req.Headers["X-HubSpot-Request-Timestamp"], req.Headers["X-HubSpot-Signature-v3"],
                    o.ClientSecret, time.GetUtcNow(), TimeSpan.FromSeconds(o.MaxTimestampSkewSeconds)))
                return TypedResults.Problem("Invalid or expired X-HubSpot-Signature-v3", statusCode: 401);

            var events = HubSpotParser.Parse(body);
            if (events is null)
                return TypedResults.Problem("Expected a JSON array of HubSpot events", statusCode: 400);
            return TypedResults.Ok(await EnqueueAsync(events, store, router, signal, ct));
        })
        .WithSummary("Receive a HubSpot webhook (X-HubSpot-Signature-v3)");

        return app;
    }

    private static async Task<byte[]> ReadRawAsync(HttpRequest req, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await req.Body.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    private static async Task<WebhookAccepted> EnqueueAsync(
        IReadOnlyList<InboundEvent> events, IDeliveryStore store, TargetRouter router, DispatchSignal signal, CancellationToken ct)
    {
        var result = await store.EnqueueAsync(events, router.TargetsFor, ct);
        if (result.DeliveryIds.Count > 0) signal.Notify();
        return new WebhookAccepted(result.Accepted, result.Duplicates, result.DeliveryIds.Count);
    }
}
