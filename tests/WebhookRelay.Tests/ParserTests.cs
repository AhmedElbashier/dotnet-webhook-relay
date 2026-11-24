using System.Text.Json;
using WebhookRelay.Providers;

namespace WebhookRelay.Tests;

public class ParserTests
{
    [Fact]
    public void WhatsApp_message_becomes_one_event_keyed_by_wamid()
    {
        var ev = Assert.Single(WhatsAppParser.Parse(Payloads.WhatsAppMessage));
        Assert.Equal("wamid.TEST1", ev.EventKey);
        Assert.Equal("message.received", ev.EventType);
        using var doc = JsonDocument.Parse(ev.Payload);
        Assert.Equal("PHONE_ID", doc.RootElement.GetProperty("phone_number_id").GetString());
        Assert.Equal("hello", doc.RootElement.GetProperty("data").GetProperty("text").GetProperty("body").GetString());
        Assert.Equal("Test User", doc.RootElement.GetProperty("contacts")[0].GetProperty("profile").GetProperty("name").GetString());
    }

    [Fact]
    public void WhatsApp_status_updates_for_same_message_get_distinct_keys()
    {
        var events = WhatsAppParser.Parse(Payloads.WhatsAppStatuses);
        Assert.Equal(["wamid.OUT1:sent", "wamid.OUT1:delivered"], events.Select(e => e.EventKey));
        Assert.Equal(["message.status.sent", "message.status.delivered"], events.Select(e => e.EventType));
    }

    [Theory]
    [InlineData("""{"object":"whatsapp_business_account","entry":[]}""")]
    [InlineData("not json")]
    public void WhatsApp_unrecognised_payload_falls_back_to_body_hash(string body)
    {
        var ev = Assert.Single(WhatsAppParser.Parse(body));
        Assert.Equal("unknown", ev.EventType);
        Assert.StartsWith("sha256:", ev.EventKey);
        Assert.Equal(ev.EventKey, WhatsAppParser.Parse(body)[0].EventKey); // deterministic => dedupes
    }

    [Fact]
    public void HubSpot_array_becomes_one_event_per_eventId()
    {
        var events = HubSpotParser.Parse(Payloads.HubSpotEvents)!;
        Assert.Equal(["1001", "1002"], events.Select(e => e.EventKey));
        Assert.Equal(["contact.creation", "contact.propertyChange"], events.Select(e => e.EventType));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("nope")]
    public void HubSpot_non_array_is_rejected(string body) => Assert.Null(HubSpotParser.Parse(body));
}
