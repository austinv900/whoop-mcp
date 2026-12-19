using System.Text.Json;
using WhoopMcp.Server.Api;
using WhoopMcp.Server.Auth;
using WhoopMcp.Server.Options;

namespace WhoopMcp.Server.Caching;

/// <summary>A record with the start time that decides its day. Recoveries have no start of their own.</summary>
public sealed record PlacedRecord<T>(DateTimeOffset Start, string Id, T Record)
{
    public DateOnly Day => DayCache.DayOf(Start);
}

public sealed record DayEntry<T>(DateTimeOffset FetchedAt, List<PlacedRecord<T>> Records);

/// <summary>Records fetched from WHOOP. Days in <see cref="Uncacheable"/> may be incomplete and are not stored.</summary>
public sealed record FetchResult<T>(IEnumerable<PlacedRecord<T>> Records, Func<DateOnly, bool>? Uncacheable = null);

/// <summary>
/// Read-through cache of WHOOP records by UTC day. Live days (today and the few before it) always come from
/// WHOOP and are then stored. Older days come from the store when possible; WHOOP is asked only for the rest.
/// </summary>
public sealed class DayCache(
    IDayStore store, ITokenStore tokens, WhoopOptions options, TimeProvider time, ILogger<DayCache> logger) : IWhoopCache
{
    /// <summary>How long after a day ends before a fetch of it counts as complete (late syncs, sleeps past midnight).</summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromDays(1);

    /// <summary>With more gaps than this, one wider request is cheaper than one request per gap.</summary>
    private const int MaxSpans = 4;

    private readonly Dictionary<RecordKind, SemaphoreSlim> _locks = CacheKinds.All.ToDictionary(k => k, _ => new SemaphoreSlim(1, 1));

    public static DateOnly DayOf(DateTimeOffset t) => DateOnly.FromDateTime(t.UtcDateTime);
    public static DateTimeOffset StartOf(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    public DateOnly Today => DayOf(time.GetUtcNow());

    /// <summary>False when nothing could be cached: no account, a login from before caching existed, or no Redis.</summary>
    public async Task<bool> IsUsableAsync(CancellationToken ct) =>
        await CacheIdAsync(ct) is not null && await store.IsAvailableAsync();

    /// <summary>Gets all records that start on the given days (inclusive), in no particular order.</summary>
    /// <param name="fetch">Fetches whole days from WHOOP. May return extra records outside them.</param>
    /// <param name="isFinished">False for records WHOOP will still change; old days holding one are refetched.</param>
    public async Task<List<PlacedRecord<T>>> GetAsync<T>(
        RecordKind kind, DateOnly from, DateOnly to,
        Func<DateOnly, DateOnly, CancellationToken, Task<FetchResult<T>>> fetch,
        Func<T, bool> isFinished, CancellationToken ct)
    {
        // Read before fetching: if the user switches accounts meanwhile, the data lands under the abandoned id.
        var cacheId = await CacheIdAsync(ct);
        var days = Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(from.AddDays).ToList();
        var old = days.Where(d => d < Today.AddDays(-options.CacheLiveDays)).ToList();

        var (generation, cached) = await ReadAsync(cacheId, kind, old, isFinished);
        if (cached.Count == old.Count)
            return await FetchMissingAsync(cacheId, generation, kind, days, cached, fetch, ct);

        // Old days are missing: let one caller fetch them, and the others find them in the store.
        await _locks[kind].WaitAsync(ct);
        try
        {
            (generation, cached) = await ReadAsync(cacheId, kind, old, isFinished);
            return await FetchMissingAsync(cacheId, generation, kind, days, cached, fetch, ct);
        }
        finally { _locks[kind].Release(); }
    }

    private async Task<(string? Generation, Dictionary<DateOnly, DayEntry<T>> Days)> ReadAsync<T>(
        string? cacheId, RecordKind kind, List<DateOnly> days, Func<T, bool> isFinished)
    {
        if (cacheId is null) return (null, []);
        var read = await store.ReadAsync(cacheId, kind, days);
        var usable = new Dictionary<DateOnly, DayEntry<T>>();
        foreach (var (day, json) in read.Entries)
        {
            DayEntry<T>? entry;
            try { entry = JsonSerializer.Deserialize<DayEntry<T>>(json, WhoopJson.Options); }
            catch (JsonException) { continue; } // written by another version; refetch
            if (entry?.Records is not null
                && entry.FetchedAt >= StartOf(day.AddDays(1)) + SettleTime
                && entry.Records.All(r => isFinished(r.Record)))
                usable[day] = entry;
        }
        return (read.Generation, usable);
    }

    private async Task<List<PlacedRecord<T>>> FetchMissingAsync<T>(
        string? cacheId, string? generation, RecordKind kind, List<DateOnly> days, Dictionary<DateOnly, DayEntry<T>> cached,
        Func<DateOnly, DateOnly, CancellationToken, Task<FetchResult<T>>> fetch, CancellationToken ct)
    {
        var result = new Dictionary<DateOnly, List<PlacedRecord<T>>>();
        foreach (var (day, entry) in cached) result[day] = entry.Records;

        var spans = Spans(days.Where(d => !cached.ContainsKey(d)));
        if (spans.Count > MaxSpans) spans = [(spans[0].From, spans[^1].To)];
        logger.LogDebug("{Kind}: {Cached} of {Days} days cached, {Spans} WHOOP queries", kind, cached.Count, days.Count, spans.Count);

        foreach (var (from, to) in spans)
        {
            var fetchedAt = time.GetUtcNow();
            var fetched = await fetch(from, to, ct);
            var byDay = fetched.Records.DistinctBy(r => r.Id).ToLookup(r => r.Day);

            var entries = new Dictionary<DateOnly, string>();
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                var records = byDay[day].ToList();
                result[day] = records;
                // Empty days are stored too, or they would be requested again every time.
                if (fetched.Uncacheable?.Invoke(day) != true)
                    entries[day] = JsonSerializer.Serialize(new DayEntry<T>(fetchedAt, records), WhoopJson.Options);
            }
            if (cacheId is not null && generation is not null && entries.Count > 0)
                await store.WriteAsync(cacheId, kind, generation, entries);
        }
        return result.Values.SelectMany(r => r).ToList();
    }

    /// <summary>Groups ascending days into runs of consecutive days.</summary>
    internal static List<(DateOnly From, DateOnly To)> Spans(IEnumerable<DateOnly> days)
    {
        var spans = new List<(DateOnly From, DateOnly To)>();
        foreach (var day in days)
        {
            if (spans.Count > 0 && spans[^1].To.AddDays(1) == day) spans[^1] = (spans[^1].From, day);
            else spans.Add((day, day));
        }
        return spans;
    }

    private async Task<string?> CacheIdAsync(CancellationToken ct) => (await tokens.LoadAsync(ct))?.CacheId;

    public async Task<bool> ClearAsync(RecordKind[] kinds, CancellationToken ct = default) =>
        await CacheIdAsync(ct) is not { } id || await store.ClearAsync(id, kinds);

    public async Task<bool> PurgeAccountAsync(string? cacheId) => cacheId is null || await store.PurgeAsync(cacheId);

    public async Task<string> GetStatusAsync() => await store.IsAvailableAsync() ? "connected" : "unavailable";
}
