using System.Threading.Channels;
using Microsoft.Extensions.Options;
using WebhookRelay.Options;

namespace WebhookRelay.Delivery;

/// <summary>Lets the webhook endpoints wake the dispatcher instead of waiting for the next poll.</summary>
public sealed class DispatchSignal
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Notify() => _channel.Writer.TryWrite(true);

    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await _channel.Reader.ReadAsync(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }
}

public sealed class DispatcherService(
    IServiceProvider services, DispatchSignal signal, IOptionsMonitor<RelayOptions> options, ILogger<DispatcherService> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var dispatcher = services.GetRequiredService<DeliveryDispatcher>();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Drain everything that is due, then sleep until a new webhook arrives or the poll interval passes.
                while (await dispatcher.RunOnceAsync(stoppingToken) > 0) { }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError(ex, "Dispatcher loop failed; continuing");
            }
            await signal.WaitAsync(TimeSpan.FromMilliseconds(options.CurrentValue.PollIntervalMs), stoppingToken);
        }
    }
}
