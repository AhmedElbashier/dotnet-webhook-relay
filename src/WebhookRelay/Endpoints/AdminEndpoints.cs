using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using WebhookRelay.Delivery;
using WebhookRelay.Options;
using WebhookRelay.Storage;

namespace WebhookRelay.Endpoints;

public static class AdminEndpoints
{
    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/deliveries").WithTags("Deliveries")
            .AddEndpointFilter(async (ctx, next) =>
            {
                var key = ctx.HttpContext.RequestServices.GetRequiredService<IOptionsMonitor<RelayOptions>>().CurrentValue.AdminApiKey;
                var provided = ctx.HttpContext.Request.Headers["X-Api-Key"].ToString();
                if (string.IsNullOrEmpty(key) || !CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(provided)))
                    return TypedResults.Problem("Missing or invalid X-Api-Key", statusCode: 401);
                return await next(ctx);
            });

        g.MapGet("/", async (DeliveryStatus? status, int? limit, IDeliveryStore store, CancellationToken ct) =>
                TypedResults.Ok(await store.ListAsync(status, limit ?? 50, ct)))
            .WithSummary("List deliveries, newest first (filter by status)");

        g.MapGet("/{id}", async Task<Results<Ok<Storage.Delivery>, NotFound>> (string id, IDeliveryStore store, CancellationToken ct) =>
                await store.GetAsync(id, ct) is { } d ? TypedResults.Ok(d) : TypedResults.NotFound())
            .WithSummary("Get one delivery");

        g.MapPost("/{id}/replay", async Task<Results<Accepted, ProblemHttpResult>> (
                string id, IDeliveryStore store, DispatchSignal signal, CancellationToken ct) =>
            {
                if (!await store.ReplayAsync(id, ct))
                    return TypedResults.Problem("Delivery not found or not dead-lettered", statusCode: 409);
                signal.Notify();
                return TypedResults.Accepted($"/api/deliveries/{id}");
            })
            .WithSummary("Re-queue a dead-lettered delivery");

        return app;
    }
}
