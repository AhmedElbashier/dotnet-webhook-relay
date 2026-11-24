using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using WebhookRelay.Options;
using WebhookRelay.Providers;
using WebhookRelay.Storage;

namespace WebhookRelay.Delivery;

/// <summary>Sends due deliveries to their targets and records the outcome. One call = one batch.</summary>
public sealed class DeliveryDispatcher(
    IDeliveryStore store,
    TargetRouter router,
    IHttpClientFactory httpFactory,
    IOptionsMonitor<RelayOptions> options,
    TimeProvider time,
    ILogger<DeliveryDispatcher> log)
{
    public const string HttpClientName = "targets";
    private readonly Random _random = Random.Shared;

    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        var o = options.CurrentValue;
        var batch = await store.ClaimDueAsync(o.BatchSize, time.GetUtcNow().AddSeconds(o.LeaseSeconds), ct);
        foreach (var work in batch)
            await SendAsync(work, o, ct);
        return batch.Count;
    }

    private async Task SendAsync(DeliveryWork work, RelayOptions o, CancellationToken ct)
    {
        var d = work.Delivery;
        var target = router.Find(d.Target);
        if (target is null)
        {
            await store.MarkDeadLetteredAsync(d.Id, null, $"Target '{d.Target}' is no longer configured", ct);
            return;
        }

        var attempt = d.Attempts + 1;
        HttpStatusCode? status = null;
        TimeSpan? retryAfter = null;
        string? error = null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, target.Url)
            {
                Content = new StringContent(work.Payload, Encoding.UTF8, "application/json"),
            };
            req.Headers.Add("X-Relay-Delivery-Id", d.Id);
            req.Headers.Add("X-Relay-Event-Id", d.EventId);
            req.Headers.Add("X-Relay-Provider", d.Provider);
            req.Headers.Add("X-Relay-Event-Type", d.EventType);
            req.Headers.Add("X-Relay-Attempt", attempt.ToString());
            if (!string.IsNullOrEmpty(target.SigningSecret))
            {
                var ts = time.GetUtcNow().ToUnixTimeSeconds();
                req.Headers.Add("X-Relay-Timestamp", ts.ToString());
                req.Headers.Add("X-Relay-Signature", SignatureVerifier.SignOutgoing(target.SigningSecret, ts, work.Payload));
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(o.RequestTimeoutSeconds));
            using var res = await httpFactory.CreateClient(HttpClientName).SendAsync(req, cts.Token);
            status = res.StatusCode;
            retryAfter = res.Headers.RetryAfter?.Delta
                ?? (res.Headers.RetryAfter?.Date is { } date ? date - time.GetUtcNow() : null);
            if (!res.IsSuccessStatusCode) error = $"HTTP {(int)res.StatusCode}";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            error = ex is TaskCanceledException ? "Timeout" : ex.Message;
        }

        var outcome = RetryPolicy.Classify(status);
        var code = status is null ? (int?)null : (int)status;

        if (outcome == Outcome.Success)
        {
            await store.MarkSucceededAsync(d.Id, code!.Value, ct);
            log.LogInformation("Delivered {DeliveryId} to {Target} on attempt {Attempt}", d.Id, d.Target, attempt);
        }
        else if (outcome == Outcome.DeadLetter || attempt >= o.MaxAttempts)
        {
            await store.MarkDeadLetteredAsync(d.Id, code, error ?? "failed", ct);
            log.LogWarning("Dead-lettered {DeliveryId} to {Target} after {Attempt} attempt(s): {Error}", d.Id, d.Target, attempt, error);
        }
        else
        {
            var delay = RetryPolicy.NextDelay(attempt, TimeSpan.FromSeconds(o.BaseDelaySeconds),
                TimeSpan.FromSeconds(o.MaxDelaySeconds), _random, retryAfter);
            await store.MarkRetryAsync(d.Id, time.GetUtcNow() + delay, code, error ?? "failed", ct);
            log.LogInformation("Retry {DeliveryId} to {Target} in {Delay} (attempt {Attempt} failed: {Error})", d.Id, d.Target, delay, attempt, error);
        }
    }
}
