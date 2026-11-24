using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using WebhookRelay.Delivery;
using WebhookRelay.Endpoints;
using WebhookRelay.Options;
using WebhookRelay.Storage;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOptions<RelayOptions>().Bind(builder.Configuration.GetSection(RelayOptions.Section))
    .ValidateDataAnnotations()
    .Validate(o => o.Targets.Select(t => t.Name).Distinct().Count() == o.Targets.Count, "Target names must be unique")
    .ValidateOnStart();
builder.Services.AddOptions<WhatsAppOptions>().Bind(builder.Configuration.GetSection(WhatsAppOptions.Section));
builder.Services.AddOptions<HubSpotOptions>().Bind(builder.Configuration.GetSection(HubSpotOptions.Section)).ValidateDataAnnotations();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IDeliveryStore>(sp => new SqliteDeliveryStore(
    sp.GetRequiredService<IOptions<RelayOptions>>().Value.ConnectionString, sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<TargetRouter>();
builder.Services.AddSingleton<DispatchSignal>();
builder.Services.AddSingleton<DeliveryDispatcher>();
builder.Services.AddHostedService<DispatcherService>();
builder.Services.AddHttpClient(DeliveryDispatcher.HttpClientName, c => c.DefaultRequestHeaders.UserAgent.ParseAdd("dotnet-webhook-relay/1.0"));

builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o => o.SwaggerDoc("v1", new() { Title = "Webhook Relay", Version = "v1" }));
builder.Services.AddHealthChecks().AddCheck<QueueHealthCheck>("queue", tags: ["ready"]);

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseSwagger();
app.UseSwaggerUI();

app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();
app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new() { Predicate = c => c.Tags.Contains("ready") });
app.MapWebhookEndpoints();
app.MapAdminEndpoints();
if (app.Environment.IsDevelopment()) app.MapDevTargets();

app.Run();

/// <summary>Ready = database reachable. Dead-lettered deliveries make it Degraded so someone looks at them.</summary>
public sealed class QueueHealthCheck(IDeliveryStore store) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            var c = await store.CountsAsync(ct);
            var data = c.ToDictionary(kv => kv.Key.ToString(), kv => (object)kv.Value);
            return c[DeliveryStatus.DeadLettered] > 0
                ? HealthCheckResult.Degraded($"{c[DeliveryStatus.DeadLettered]} dead-lettered deliveries", data: data)
                : HealthCheckResult.Healthy("queue ok", data);
        }
        catch (Exception ex) { return HealthCheckResult.Unhealthy("database unavailable", ex); }
    }
}

public partial class Program;
