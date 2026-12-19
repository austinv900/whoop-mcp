using System.Globalization;
using StackExchange.Redis;

namespace WhoopMcp.Server.Caching;

/// <summary>
/// Keys are whoop:{cacheId}:kind:generation:yyyy-MM-dd. The braces are a Redis Cluster hash tag, which keeps
/// an account's keys in one slot. Clearing a kind replaces its random generation, orphaning the old keys until
/// they expire. A lost generation key (expired or evicted) therefore only causes misses, never stale reads.
/// </summary>
public sealed class RedisDayStore : IDayStore, IAsyncDisposable
{
    private readonly ConfigurationOptions _config;
    private readonly TimeSpan _expiry;
    private readonly ILogger<RedisDayStore> _logger;
    private readonly Lazy<Task<ConnectionMultiplexer>> _connection;

    public RedisDayStore(string connectionString, TimeSpan expiry, ILogger<RedisDayStore> logger)
    {
        _config = ParseConnection(connectionString);
        _expiry = expiry;
        _logger = logger;
        // Lazy, so an unreachable Redis never delays startup. It keeps reconnecting in the background.
        _connection = new(() => ConnectionMultiplexer.ConnectAsync(_config));
    }

    public static ConfigurationOptions ParseConnection(string connectionString)
    {
        try
        {
            if (connectionString.Contains("://", StringComparison.Ordinal)) throw new ArgumentException("URL form");
            var c = ConfigurationOptions.Parse(connectionString);
            if (c.EndPoints.Count == 0) throw new ArgumentException("no endpoint");
            c.AbortOnConnectFail = false;
            c.ConnectTimeout = 1000;
            c.SyncTimeout = 1000;
            c.AsyncTimeout = 1000;
            c.BacklogPolicy = BacklogPolicy.FailFast; // while disconnected, fail at once instead of queueing
            return c;
        }
        catch (Exception)
        {
            // Don't surface the original error: it can quote the password.
            throw new InvalidOperationException(
                "REDIS_CONNECTION is invalid. Use the form host:6379,password=secret,ssl=true (not a redis:// URL).");
        }
    }

    public async Task<bool> IsAvailableAsync() =>
        await Try("connect", async db => { await db.PingAsync(); return true; }, false);

    public Task<DayRead> ReadAsync(string cacheId, RecordKind kind, IReadOnlyList<DateOnly> days) =>
        Try("read", async db =>
        {
            var genKey = GenerationKey(cacheId, kind);
            var generation = await db.StringGetAsync(genKey);
            if (generation.IsNullOrEmpty)
            {
                await db.StringSetAsync(genKey, NewGeneration(), GenerationExpiry, When.NotExists);
                generation = await db.StringGetAsync(genKey);
                if (generation.IsNullOrEmpty) return DayRead.Unavailable;
            }
            else
            {
                await db.KeyExpireAsync(genKey, GenerationExpiry);
            }

            var found = new Dictionary<DateOnly, string>();
            if (days.Count > 0)
            {
                var values = await db.StringGetAsync(days.Select(d => DayKey(cacheId, kind, generation!, d)).ToArray());
                for (var i = 0; i < values.Length; i++)
                    if (!values[i].IsNullOrEmpty) found[days[i]] = values[i]!;
            }
            return new DayRead(generation!, found);
        }, DayRead.Unavailable);

    public Task WriteAsync(string cacheId, RecordKind kind, string generation, IReadOnlyDictionary<DateOnly, string> entries) =>
        Try("write", async db =>
        {
            await Task.WhenAll(entries.Select(e =>
                db.StringSetAsync(DayKey(cacheId, kind, generation, e.Key), e.Value, _expiry)));
            return true;
        }, false);

    public Task<bool> ClearAsync(string cacheId, IReadOnlyList<RecordKind> kinds) =>
        Try("clear", async db =>
        {
            await Task.WhenAll(kinds.Select(k => db.StringSetAsync(GenerationKey(cacheId, k), NewGeneration(), GenerationExpiry)));
            return true;
        }, false);

    public Task<bool> PurgeAsync(string cacheId) =>
        Try("purge", async db =>
        {
            foreach (var server in db.Multiplexer.GetServers().Where(s => !s.IsReplica))
            {
                var keys = new List<RedisKey>();
                await foreach (var key in server.KeysAsync(db.Database, $"{Prefix(cacheId)}:*", pageSize: 500))
                    keys.Add(key);
                foreach (var batch in keys.Chunk(500)) await db.KeyDeleteAsync(batch);
            }
            return true;
        }, false);

    private TimeSpan GenerationExpiry => _expiry + TimeSpan.FromDays(1);
    private static string NewGeneration() => Guid.NewGuid().ToString("N");
    private static string Prefix(string cacheId) => "whoop:{" + cacheId + "}";
    private static RedisKey GenerationKey(string cacheId, RecordKind kind) => $"{Prefix(cacheId)}:{Name(kind)}:generation";
    private static RedisKey DayKey(string cacheId, RecordKind kind, string generation, DateOnly day) =>
        $"{Prefix(cacheId)}:{Name(kind)}:{generation}:{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
    private static string Name(RecordKind kind) => kind.ToString().ToLowerInvariant();

    private async Task<T> Try<T>(string operation, Func<IDatabase, Task<T>> action, T fallback)
    {
        try
        {
            var connection = await _connection.Value;
            if (!connection.IsConnected)
            {
                _logger.LogWarning("Redis is not connected; cache {Operation} skipped.", operation);
                return fallback;
            }
            return await action(connection.GetDatabase());
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException or ObjectDisposedException)
        {
            _logger.LogWarning("Redis cache {Operation} failed ({Error}).", operation, ex.GetType().Name);
            return fallback;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is { IsValueCreated: true, Value.IsCompletedSuccessfully: true })
            await _connection.Value.Result.DisposeAsync();
    }
}
