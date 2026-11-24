using System.Text.Json;
using System.Text.Json.Nodes;

namespace WebhookRelay.Providers;

/// <summary>HubSpot sends a JSON array of up to 100 events, each with a unique <c>eventId</c>.</summary>
public static class HubSpotParser
{
    public const string Provider = "hubspot";

    public static IReadOnlyList<InboundEvent>? Parse(string body)
    {
        JsonArray? arr;
        try { arr = JsonNode.Parse(body) as JsonArray; }
        catch (JsonException) { return null; }
        if (arr is null) return null;

        var events = new List<InboundEvent>();
        foreach (var ev in arr)
        {
            var id = ev?["eventId"]?.ToJsonString().Trim('"');
            if (string.IsNullOrEmpty(id)) continue;
            var type = ev!["subscriptionType"]?.GetValue<string>() ?? "unknown";
            events.Add(new InboundEvent(Provider, id, type, ev.ToJsonString()));
        }
        return events;
    }
}
