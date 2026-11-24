using Microsoft.Extensions.Options;
using WebhookRelay.Options;
using WebhookRelay.Providers;

namespace WebhookRelay.Delivery;

public sealed class TargetRouter(IOptionsMonitor<RelayOptions> options)
{
    public IReadOnlyList<string> TargetsFor(InboundEvent ev) =>
        options.CurrentValue.Targets
            .Where(t => t.Providers.Count == 0 || t.Providers.Contains(ev.Provider, StringComparer.OrdinalIgnoreCase))
            .Where(t => t.EventTypes.Count == 0 || t.EventTypes.Any(p => ev.EventType.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .Select(t => t.Name)
            .ToList();

    public TargetOptions? Find(string name) =>
        options.CurrentValue.Targets.FirstOrDefault(t => t.Name == name);
}
