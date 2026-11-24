namespace WebhookRelay.Storage;

public enum DeliveryStatus { Pending, Succeeded, DeadLettered }

public sealed record Delivery(
    string Id,
    string EventId,
    string Provider,
    string EventType,
    string Target,
    DeliveryStatus Status,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    int? LastStatusCode,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>A delivery claimed by the dispatcher, with the payload to send.</summary>
public sealed record DeliveryWork(Delivery Delivery, string Payload);

public sealed record EnqueueResult(int Accepted, int Duplicates, IReadOnlyList<string> DeliveryIds);
