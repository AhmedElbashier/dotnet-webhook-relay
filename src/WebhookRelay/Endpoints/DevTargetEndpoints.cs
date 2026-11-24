namespace WebhookRelay.Endpoints;

/// <summary>Development-only fake targets so the relay can be tried without any external service.</summary>
public static class DevTargetEndpoints
{
    private static int _flaky;

    public static IEndpointRouteBuilder MapDevTargets(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/dev/target").WithTags("Dev targets");
        g.MapPost("/ok", (HttpRequest r, ILogger<Program> log) =>
        {
            log.LogInformation("dev target received {Type} ({Delivery}) attempt {Attempt}",
                r.Headers["X-Relay-Event-Type"].ToString(), r.Headers["X-Relay-Delivery-Id"].ToString(), r.Headers["X-Relay-Attempt"].ToString());
            return Results.Ok();
        });
        g.MapPost("/fail", () => Results.StatusCode(503));
        // Fails twice, then succeeds: shows the retry path.
        g.MapPost("/flaky", () => Interlocked.Increment(ref _flaky) % 3 == 0 ? Results.Ok() : Results.StatusCode(503));
        return app;
    }
}
