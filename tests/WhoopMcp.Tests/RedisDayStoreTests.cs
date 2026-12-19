using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using WhoopMcp.Server.Caching;

namespace WhoopMcp.Tests;

/// <summary>The tests that need a server run only when TEST_REDIS is set, e.g. "localhost:6379".</summary>
public class RedisDayStoreTests
{
    private static readonly DateOnly Day = new(2026, 12, 1);
    private readonly string _id = Guid.NewGuid().ToString("N");

    private static RedisDayStore Create(string connection) => new(connection, TimeSpan.FromDays(30), NullLogger<RedisDayStore>.Instance);

    private static string Connection()
    {
        var c = Environment.GetEnvironmentVariable("TEST_REDIS");
        Assert.SkipWhen(string.IsNullOrEmpty(c), "TEST_REDIS is not set.");
        return c!;
    }

    [Fact]
    public async Task RoundTrip_Expiry_Clear_And_Purge()
    {
        var connection = Connection();
        await using var store = Create(connection);
        await using var raw = await ConnectionMultiplexer.ConnectAsync(connection);
        async Task<List<RedisKey>> Keys()
        {
            var keys = new List<RedisKey>();
            await foreach (var k in raw.GetServers()[0].KeysAsync(pattern: $"*{_id}*")) keys.Add(k);
            return keys;
        }

        Assert.True(await store.IsAvailableAsync());
        var before = await store.ReadAsync(_id, RecordKind.Sleep, [Day]);
        Assert.Empty(before.Entries);
        await store.WriteAsync(_id, RecordKind.Sleep, before.Generation!, new Dictionary<DateOnly, string> { [Day] = "{}" });
        Assert.Equal("{}", (await store.ReadAsync(_id, RecordKind.Sleep, [Day, Day.AddDays(1)])).Entries[Day]);
        Assert.Empty((await store.ReadAsync(_id, RecordKind.Workout, [Day])).Entries);

        foreach (var key in await Keys())
            Assert.InRange((await raw.GetDatabase().KeyTimeToLiveAsync(key))!.Value.TotalDays, 29.9, 31);

        Assert.True(await store.ClearAsync(_id, [RecordKind.Sleep]));
        // A fetch that started before the clear must stay invisible.
        await store.WriteAsync(_id, RecordKind.Sleep, before.Generation!, new Dictionary<DateOnly, string> { [Day] = "stale" });
        Assert.Empty((await store.ReadAsync(_id, RecordKind.Sleep, [Day])).Entries);

        Assert.True(await store.PurgeAsync(_id));
        Assert.Empty(await Keys());
    }

    [Fact]
    public async Task UnreachableRedis_FailsQuietlyAndQuickly()
    {
        await using var store = Create("127.0.0.1:1");
        var sw = Stopwatch.StartNew();
        Assert.False(await store.IsAvailableAsync());
        Assert.Null((await store.ReadAsync(_id, RecordKind.Sleep, [Day])).Generation);
        Assert.False(await store.ClearAsync(_id, [RecordKind.Sleep]));
        Assert.False(await store.PurgeAsync(_id));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"took {sw.Elapsed}");
    }

    [Theory]
    [InlineData("redis://:hunter2@host:6379")]
    [InlineData("host:6379,password=hunter2,nonsense=1")]
    public void InvalidConnection_FailsWithoutLeakingThePassword(string connection)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RedisDayStore.ParseConnection(connection));
        Assert.DoesNotContain("hunter2", ex.ToString());
    }
}
