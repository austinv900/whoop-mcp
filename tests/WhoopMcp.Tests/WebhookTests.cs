using System.Text;
using System.Text.Json;
using WhoopMcp.Server.Caching;
using WhoopMcp.Server.Webhooks;

namespace WhoopMcp.Tests;

public class WebhookTests
{
    private const string Secret = "client-secret";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(1_750_000_000_000);
    private static readonly byte[] Body = Encoding.UTF8.GetBytes(
        """{"user_id":456,"id":"ecfc6a15-4661-442f-a9a4-f160dd7afae8","type":"workout.updated","trace_id":"e369c784-5100-49e8-8098-75d35c47b31b"}""");
    private static readonly string Ts = Now.ToUnixTimeMilliseconds().ToString();

    [Fact]
    public void Compute_MatchesIndependentHmac()
    {
        // base64(HMACSHA256(timestamp + body, secret)) computed independently.
        using var h = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(Secret));
        var expected = Convert.ToBase64String(h.ComputeHash(Encoding.UTF8.GetBytes(Ts + Encoding.UTF8.GetString(Body))));
        Assert.Equal(expected, WebhookSignature.Compute(Ts, Body, Secret));
    }

    [Fact]
    public void Verify_ValidSignature()
    {
        var sig = WebhookSignature.Compute(Ts, Body, Secret);
        Assert.Equal(SignatureResult.Valid, WebhookSignature.Verify(sig, Ts, Body, Secret, Now.AddSeconds(2), TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void Verify_TamperedBody_IsInvalid()
    {
        var sig = WebhookSignature.Compute(Ts, Body, Secret);
        var tampered = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Body).Replace("456", "457"));
        Assert.Equal(SignatureResult.Invalid, WebhookSignature.Verify(sig, Ts, tampered, Secret, Now, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void Verify_WrongSecret_IsInvalid()
    {
        var sig = WebhookSignature.Compute(Ts, Body, "other-secret");
        Assert.Equal(SignatureResult.Invalid, WebhookSignature.Verify(sig, Ts, Body, Secret, Now, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void Verify_OldTimestamp_IsStale()
    {
        var sig = WebhookSignature.Compute(Ts, Body, Secret);
        Assert.Equal(SignatureResult.Stale, WebhookSignature.Verify(sig, Ts, Body, Secret, Now.AddMinutes(10), TimeSpan.FromMinutes(5)));
    }

    [Theory]
    [InlineData(null, "123")]
    [InlineData("sig", null)]
    [InlineData("", "")]
    public void Verify_MissingHeaders(string? sig, string? ts) =>
        Assert.Equal(SignatureResult.Missing, WebhookSignature.Verify(sig, ts, Body, Secret, Now, TimeSpan.FromMinutes(5)));

    [Fact]
    public void EventStore_DedupesByTraceIdAndIsBounded()
    {
        var store = new WebhookEventStore(capacity: 3);
        WhoopWebhookEvent E(string trace, string type = "sleep.updated") =>
            new() { TraceId = trace, Type = type, Id = JsonDocument.Parse("\"x\"").RootElement };

        Assert.True(store.TryAdd(E("a")));
        Assert.False(store.TryAdd(E("a")));
        store.TryAdd(E("b", "workout.updated"));
        store.TryAdd(E("c"));
        store.TryAdd(E("d"));

        var recent = store.Recent(10);
        Assert.Equal(["d", "c", "b"], recent.Select(e => e.TraceId));
        Assert.Equal(["workout.updated"], store.Recent(10, "workout").Select(e => e.Type));
        Assert.True(store.TryAdd(E("a"))); // evicted earlier, so accepted again
    }

    [Theory]
    [InlineData("workout.deleted", new[] { RecordKind.Workout })]
    [InlineData("sleep.updated", new[] { RecordKind.Sleep, RecordKind.Recovery })]
    [InlineData("recovery.updated", new[] { RecordKind.Sleep, RecordKind.Recovery })]
    [InlineData("something.new", null)]
    public void EventTypes_ClearTheRightKinds(string type, RecordKind[]? expected) =>
        Assert.Equal(expected, WebhookEndpoints.KindsFor(type));
}
