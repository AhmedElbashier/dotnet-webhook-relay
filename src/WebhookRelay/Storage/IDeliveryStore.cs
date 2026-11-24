using WebhookRelay.Providers;

namespace WebhookRelay.Storage;

public interface IDeliveryStore
{
    /// <summary>Stores new events (ignoring ones already seen) and creates one delivery per matching target, atomically.</summary>
    Task<EnqueueResult> EnqueueAsync(IReadOnlyList<InboundEvent> events, Func<InboundEvent, IReadOnlyList<string>> targetsFor, CancellationToken ct = default);

    /// <summary>Claims up to <paramref name="max"/> due, unleased pending deliveries and leases them until <paramref name="leaseUntil"/>.</summary>
    Task<IReadOnlyList<DeliveryWork>> ClaimDueAsync(int max, DateTimeOffset leaseUntil, CancellationToken ct = default);

    Task MarkSucceededAsync(string id, int statusCode, CancellationToken ct = default);
    Task MarkRetryAsync(string id, DateTimeOffset nextAttemptAt, int? statusCode, string error, CancellationToken ct = default);
    Task MarkDeadLetteredAsync(string id, int? statusCode, string error, CancellationToken ct = default);

    Task<Delivery?> GetAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<Delivery>> ListAsync(DeliveryStatus? status, int limit, CancellationToken ct = default);
    Task<IReadOnlyDictionary<DeliveryStatus, int>> CountsAsync(CancellationToken ct = default);

    /// <summary>Puts a dead-lettered delivery back in the queue with a fresh attempt budget.</summary>
    Task<bool> ReplayAsync(string id, CancellationToken ct = default);
}
