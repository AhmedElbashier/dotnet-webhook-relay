using System.ComponentModel.DataAnnotations;

namespace WebhookRelay.Options;

public sealed class RelayOptions
{
    public const string Section = "Relay";

    /// <summary>SQLite connection string. Deliveries survive restarts.</summary>
    [Required]
    public string ConnectionString { get; set; } = "Data Source=relay.db";

    /// <summary>Key required in the X-Api-Key header for /api/deliveries. Empty = admin API disabled.</summary>
    public string AdminApiKey { get; set; } = "";

    [Range(1, 50)] public int MaxAttempts { get; set; } = 6;
    [Range(1, 3600)] public int BaseDelaySeconds { get; set; } = 5;
    [Range(1, 86400)] public int MaxDelaySeconds { get; set; } = 900;
    [Range(1, 300)] public int RequestTimeoutSeconds { get; set; } = 10;
    [Range(1, 500)] public int BatchSize { get; set; } = 20;
    [Range(50, 60000)] public int PollIntervalMs { get; set; } = 1000;
    /// <summary>How long a claimed delivery is locked before another loop may pick it up again.</summary>
    [Range(5, 3600)] public int LeaseSeconds { get; set; } = 60;

    public List<TargetOptions> Targets { get; set; } = [];
}

public sealed class TargetOptions
{
    [Required] public string Name { get; set; } = "";
    [Required, Url] public string Url { get; set; } = "";
    /// <summary>Providers this target receives ("whatsapp", "hubspot"). Empty = all.</summary>
    public List<string> Providers { get; set; } = [];
    /// <summary>Event-type prefixes this target receives (e.g. "message.", "contact."). Empty = all.</summary>
    public List<string> EventTypes { get; set; } = [];
    /// <summary>If set, outgoing requests carry X-Relay-Signature so the target can verify them.</summary>
    public string SigningSecret { get; set; } = "";
}

public sealed class WhatsAppOptions
{
    public const string Section = "Providers:WhatsApp";
    /// <summary>Meta app secret, used for X-Hub-Signature-256.</summary>
    public string AppSecret { get; set; } = "";
    /// <summary>Token you choose in the Meta dashboard for the GET verification handshake.</summary>
    public string VerifyToken { get; set; } = "";
}

public sealed class HubSpotOptions
{
    public const string Section = "Providers:HubSpot";
    /// <summary>HubSpot app client secret, used for X-HubSpot-Signature-v3.</summary>
    public string ClientSecret { get; set; } = "";
    /// <summary>Public base URL HubSpot calls (e.g. https://relay.example.com). Needed behind a proxy,
    /// because the v3 signature covers the full request URI. Empty = derived from the request.</summary>
    public string PublicBaseUrl { get; set; } = "";
    [Range(1, 3600)] public int MaxTimestampSkewSeconds { get; set; } = 300;
}
