using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WebhookRelay.Providers;

/// <summary>
/// Splits a WhatsApp Cloud API webhook (entry[].changes[].value.messages[] / statuses[]) into one event per
/// message or status update. Meta can batch several in one POST and retries the whole POST on failure, so
/// de-duplication happens per message/status, not per request.
/// </summary>
public static class WhatsAppParser
{
    public const string Provider = "whatsapp";

    public static IReadOnlyList<InboundEvent> Parse(string body)
    {
        var events = new List<InboundEvent>();
        JsonNode? root;
        try { root = JsonNode.Parse(body); }
        catch (JsonException) { return [Fallback(body)]; }

        foreach (var entry in root?["entry"]?.AsArray() ?? [])
        foreach (var change in entry?["changes"]?.AsArray() ?? [])
        {
            var value = change?["value"];
            if (value is null) continue;
            var phoneNumberId = value["metadata"]?["phone_number_id"]?.GetValue<string>();

            foreach (var msg in value["messages"]?.AsArray() ?? [])
            {
                var id = msg?["id"]?.GetValue<string>();
                if (id is null) continue;
                events.Add(new InboundEvent(Provider, id, "message.received",
                    Wrap(phoneNumberId, msg!, value["contacts"])));
            }

            foreach (var st in value["statuses"]?.AsArray() ?? [])
            {
                var id = st?["id"]?.GetValue<string>();
                var status = st?["status"]?.GetValue<string>() ?? "unknown";
                if (id is null) continue;
                // The same message id moves through sent -> delivered -> read, so the status is part of the key.
                events.Add(new InboundEvent(Provider, $"{id}:{status}", $"message.status.{status}",
                    Wrap(phoneNumberId, st!, null)));
            }
        }

        return events.Count > 0 ? events : [Fallback(body)];
    }

    private static string Wrap(string? phoneNumberId, JsonNode item, JsonNode? contacts)
    {
        var obj = new JsonObject
        {
            ["phone_number_id"] = phoneNumberId,
            ["data"] = item.DeepClone(),
        };
        if (contacts is not null) obj["contacts"] = contacts.DeepClone();
        return obj.ToJsonString();
    }

    /// <summary>Unrecognised payloads are still relayed once, keyed by a hash of the body.</summary>
    private static InboundEvent Fallback(string body) =>
        new(Provider, "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant(),
            "unknown", JsonSerializer.Serialize(new { raw = body }));
}
