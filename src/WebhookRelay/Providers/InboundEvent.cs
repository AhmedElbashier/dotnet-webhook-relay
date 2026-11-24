namespace WebhookRelay.Providers;

/// <summary>One normalized event extracted from a provider webhook.</summary>
/// <param name="Provider">"whatsapp" or "hubspot".</param>
/// <param name="EventKey">Provider-unique id used for de-duplication.</param>
/// <param name="EventType">Normalized type, e.g. "message.received", "message.status.delivered", "contact.creation".</param>
/// <param name="Payload">JSON forwarded to targets.</param>
public sealed record InboundEvent(string Provider, string EventKey, string EventType, string Payload);
