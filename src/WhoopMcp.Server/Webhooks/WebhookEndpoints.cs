using System.Text.Json;
using WhoopMcp.Server.Caching;
using WhoopMcp.Server.Options;

namespace WhoopMcp.Server.Webhooks;

public static class WebhookEndpoints
{
    private const int MaxBodyBytes = 64 * 1024;

    public static IEndpointRouteBuilder MapWhoopWebhooks(this IEndpointRouteBuilder app)
    {
        app.MapPost("/webhooks/whoop", async (
            HttpContext ctx, WhoopOptions options, WebhookEventStore store, IWhoopCache cache, TimeProvider time,
            ILoggerFactory lf, CancellationToken ct) =>
        {
            var log = lf.CreateLogger("WhoopMcp.Webhooks");
            if (ctx.Request.ContentLength > MaxBodyBytes) return Results.StatusCode(413);

            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms, ct);
            if (ms.Length > MaxBodyBytes) return Results.StatusCode(413);
            var body = ms.ToArray();

            var result = WebhookSignature.Verify(
                ctx.Request.Headers[WebhookSignature.SignatureHeader],
                ctx.Request.Headers[WebhookSignature.TimestampHeader],
                body, options.ClientSecret, time.GetUtcNow(), options.WebhookTolerance);
            if (result != SignatureResult.Valid)
            {
                log.LogWarning("Rejected WHOOP webhook: signature {Result}", result);
                return Results.Unauthorized();
            }

            WhoopWebhookEvent? evt;
            try { evt = JsonSerializer.Deserialize<WhoopWebhookEvent>(body); }
            catch (JsonException) { return Results.BadRequest(); }
            if (evt is null || string.IsNullOrEmpty(evt.Type)) return Results.BadRequest();

            var added = store.TryAdd(evt with { ReceivedAt = time.GetUtcNow() });
            log.LogInformation("WHOOP webhook {Type} (duplicate: {Duplicate})", evt.Type, !added);

            // Duplicates clear again too: they may be retries of a failed attempt. A 503 makes WHOOP retry,
            // since otherwise an edit to an old day could stay hidden until the entry expires.
            if (KindsFor(evt.Type) is { } kinds && !await cache.ClearAsync(kinds, ct))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            return Results.Ok(); // Respond fast; WHOOP retries non-2xx.
        });
        return app;
    }

    internal static RecordKind[]? KindsFor(string type) => type.Split('.')[0] switch
    {
        "workout" => CacheKinds.Workouts,
        "sleep" or "recovery" => CacheKinds.SleepAndRecovery,
        _ => null,
    };
}
