using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using WhoopMcp.Server.Api;
using WhoopMcp.Server.Api.Models;
using WhoopMcp.Server.Auth;
using WhoopMcp.Server.Caching;
using WhoopMcp.Server.Options;

namespace WhoopMcp.Tests;

internal sealed class InMemoryDayStore : IDayStore
{
    private readonly ConcurrentDictionary<(string, RecordKind), string> _generations = new();
    public ConcurrentDictionary<(string Account, RecordKind Kind, string Generation, DateOnly Day), string> Entries { get; } = new();
    public bool Available { get; set; } = true;

    public Task<bool> IsAvailableAsync() => Task.FromResult(Available);

    public Task<DayRead> ReadAsync(string cacheId, RecordKind kind, IReadOnlyList<DateOnly> days)
    {
        if (!Available) return Task.FromResult(DayRead.Unavailable);
        var g = _generations.GetOrAdd((cacheId, kind), _ => Guid.NewGuid().ToString());
        var found = days.Where(d => Entries.ContainsKey((cacheId, kind, g, d))).ToDictionary(d => d, d => Entries[(cacheId, kind, g, d)]);
        return Task.FromResult(new DayRead(g, found));
    }

    public Task WriteAsync(string cacheId, RecordKind kind, string generation, IReadOnlyDictionary<DateOnly, string> entries)
    {
        if (Available) foreach (var (d, v) in entries) Entries[(cacheId, kind, generation, d)] = v;
        return Task.CompletedTask;
    }

    public Task<bool> ClearAsync(string cacheId, IReadOnlyList<RecordKind> kinds)
    {
        if (Available) foreach (var k in kinds) _generations[(cacheId, k)] = Guid.NewGuid().ToString();
        return Task.FromResult(Available);
    }

    public Task<bool> PurgeAsync(string cacheId)
    {
        if (Available) foreach (var k in Entries.Keys.Where(k => k.Account == cacheId)) Entries.TryRemove(k, out _);
        return Task.FromResult(Available);
    }
}

/// <summary>Behaves like WHOOP's list endpoints: filters, newest first, pages of at most 25.</summary>
internal sealed class FakeWhoop : IWhoopApiClient
{
    public List<Cycle> Cycles { get; } = [];
    public List<Recovery> Recoveries { get; } = [];
    public List<Sleep> Sleeps { get; } = [];
    public List<Workout> Workouts { get; } = [];
    public ConcurrentQueue<(RecordKind Kind, string Range)> Calls { get; } = new();
    public Func<Task>? BeforeReply { get; set; }

    public List<string> Ranges(RecordKind kind) => Calls.Where(c => c.Kind == kind).Select(c => c.Range).ToList();

    private async Task<Paged<T>> List<T>(RecordKind kind, List<T> all, Func<T, DateTimeOffset> start, CollectionQuery q)
    {
        var offset = q.NextToken is null ? 0 : int.Parse(q.NextToken);
        if (offset == 0) Calls.Enqueue((kind, $"{q.Start:MM-dd}..{q.End:MM-dd}"));
        var match = all.Where(x => (q.Start is null || start(x) >= q.Start) && (q.End is null || start(x) < q.End))
            .OrderByDescending(start).ToList();
        if (BeforeReply is { } f) await f();
        var limit = q.Limit ?? 10;
        return new Paged<T> { Records = match.Skip(offset).Take(limit).ToList(), NextToken = match.Count > offset + limit ? $"{offset + limit}" : null };
    }

    public Task<Paged<Cycle>> ListCyclesAsync(CollectionQuery q, CancellationToken ct = default) => List(RecordKind.Cycle, Cycles, x => x.Start, q);
    public Task<Paged<Sleep>> ListSleepsAsync(CollectionQuery q, CancellationToken ct = default) => List(RecordKind.Sleep, Sleeps, x => x.Start, q);
    public Task<Paged<Workout>> ListWorkoutsAsync(CollectionQuery q, CancellationToken ct = default) => List(RecordKind.Workout, Workouts, x => x.Start, q);
    public Task<Paged<Recovery>> ListRecoveriesAsync(CollectionQuery q, CancellationToken ct = default) =>
        List(RecordKind.Recovery, Recoveries, x => Sleeps.FirstOrDefault(s => s.Id == x.SleepId)?.Start ?? x.CreatedAt!.Value, q);

    public Task<UserProfile> GetProfileAsync(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<BodyMeasurement> GetBodyMeasurementAsync(CancellationToken ct = default) => throw new NotSupportedException();
    public Task RevokeAccessAsync(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<Cycle> GetCycleAsync(long cycleId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<Sleep> GetCycleSleepAsync(long cycleId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<Recovery> GetCycleRecoveryAsync(long cycleId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<Sleep> GetSleepAsync(Guid sleepId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<Workout> GetWorkoutAsync(Guid workoutId, CancellationToken ct = default) => throw new NotSupportedException();
}

public class DayCacheTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 15, 0, 0, TimeSpan.Zero);
    private readonly FakeTime _time = new(Now);
    private readonly InMemoryDayStore _store = new();
    private readonly InMemoryTokenStore _tokens = new(new WhoopTokens("a", "r", Now.AddYears(1), null, "acct"));
    private readonly FakeWhoop _whoop = new();
    private readonly DayCache _cache;
    private readonly CachingWhoopApiClient _client;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public DayCacheTests()
    {
        _cache = new DayCache(_store, _tokens, new WhoopOptions(), _time, NullLogger<DayCache>.Instance);
        _client = new CachingWhoopApiClient(_whoop, _cache);
    }

    private static DateTimeOffset Dec(int day, int hour = 0) => new(2026, 12, day, hour, 0, 0, TimeSpan.Zero);

    private static Workout W(DateTimeOffset start, string? id = null, string state = "SCORED") =>
        new() { Id = id ?? $"w-{start:MMddHH}", Start = start, End = start.AddHours(1), ScoreState = state, Score = new WorkoutScore { Strain = 5 } };

    private async Task<List<string>> Workouts(DateTimeOffset start, DateTimeOffset? end = null) =>
        (await Pagination.CollectAsync(_client.ListWorkoutsAsync, start, end, 1000, Ct)).Select(w => w.Id).ToList();

    private List<string> TakeRanges(RecordKind kind = RecordKind.Workout)
    {
        var r = _whoop.Ranges(kind);
        _whoop.Calls.Clear();
        return r;
    }

    [Fact]
    public async Task QueryDates_AreNarrowedToWhatIsMissing()
    {
        for (var d = 1; d <= 19; d++) _whoop.Workouts.Add(W(Dec(d, 10)));

        // Dec 1-10 only: nothing cached yet. Fetches run one day past the range.
        Assert.Equal(10, (await Workouts(Dec(1), Dec(11))).Count);
        Assert.Equal(["12-01..12-12"], TakeRanges());

        // The example from the plan. The range loads newest first in 14-day chunks: Dec 6-19, then Dec 1-5.
        Assert.Equal(19, (await Workouts(Dec(1))).Count);
        Assert.Equal(["12-11.."], TakeRanges());

        // All old days cached: only the live days are requested.
        Assert.Equal(19, (await Workouts(Dec(1))).Count);
        Assert.Equal(["12-17.."], TakeRanges());

        // Only old, cached days: no request at all.
        Assert.Equal(["w-120410", "w-120310"], await Workouts(Dec(3), Dec(5)));
        Assert.Empty(TakeRanges());
    }

    [Fact]
    public async Task GapInTheMiddle_IsItsOwnQuery()
    {
        await Workouts(Dec(8), Dec(10));
        await Workouts(Dec(12), Dec(17));
        TakeRanges();
        await Workouts(Dec(8));
        Assert.Equal(["12-10..12-13", "12-17.."], TakeRanges());
    }

    [Fact]
    public async Task LiveDays_AreAlwaysRequestedAgain()
    {
        await Workouts(Dec(17));
        _whoop.Workouts.Add(W(Dec(18, 9)));
        Assert.Equal(["w-121809"], await Workouts(Dec(17)));
        Assert.Equal(["12-17..", "12-17.."], TakeRanges());
    }

    [Fact]
    public async Task SavedLiveDay_IsReusedOnlyIfItHadSettled()
    {
        _time.Now = Dec(18, 15);
        await Workouts(Dec(17)); // Dec 17 ended only 15 hours ago, so this copy may be incomplete
        _whoop.Workouts.Add(W(Dec(17, 20)));
        _time.Now = Dec(20, 1);
        TakeRanges();
        Assert.Equal(["w-121720"], await Workouts(Dec(17), Dec(18)));
        Assert.Equal(["12-17..12-19"], TakeRanges()); // old now, but refetched

        // Dec 18 fetched live on Dec 20, 24+ hours after it ended: reusable once old.
        _time.Now = Dec(20, 6);
        await Workouts(Dec(18), Dec(19));
        _time.Now = Dec(21, 6);
        TakeRanges();
        await Workouts(Dec(18), Dec(19));
        Assert.Empty(TakeRanges());
    }

    [Fact]
    public async Task UnfinishedRecords_AreRefetchedEvenWhenOld()
    {
        _whoop.Workouts.Add(W(Dec(5, 10), "p", "PENDING_SCORE"));
        _whoop.Cycles.Add(new Cycle { Id = 1, Start = Dec(5), ScoreState = "SCORED" }); // no end
        for (var i = 0; i < 2; i++)
        {
            await Workouts(Dec(4), Dec(7));
            await _client.ListCyclesAsync(new(Dec(4), Dec(7)), Ct);
        }
        Assert.Equal(["12-04..12-08", "12-05..12-07"], _whoop.Ranges(RecordKind.Workout));
        Assert.Equal(["12-04..12-08", "12-05..12-07"], _whoop.Ranges(RecordKind.Cycle));
    }

    [Fact]
    public async Task Recoveries_ArePlacedByTheirSleep()
    {
        // Slept Dec 5 23:00, recovery created Dec 6.
        _whoop.Sleeps.Add(new Sleep { Id = "s1", Start = Dec(5, 23), End = Dec(6, 7), ScoreState = "SCORED" });
        _whoop.Recoveries.Add(new Recovery { CycleId = 1, SleepId = "s1", CreatedAt = Dec(6, 7), ScoreState = "SCORED" });

        for (var i = 0; i < 2; i++)
        {
            Assert.Single((await _client.ListRecoveriesAsync(new(Dec(5), Dec(6)), Ct)).Records);
            Assert.Empty((await _client.ListRecoveriesAsync(new(Dec(6), Dec(7)), Ct)).Records);
            Assert.Single((await _client.ListSleepsAsync(new(Dec(5), Dec(6)), Ct)).Records);
        }
        Assert.Equal(2, _whoop.Ranges(RecordKind.Recovery).Count); // second round fully cached
    }

    [Fact]
    public async Task RecoveryWithoutItsSleep_IsReturnedButNotCached()
    {
        _whoop.Recoveries.Add(new Recovery { CycleId = 1, SleepId = "gone", CreatedAt = Dec(6, 7), ScoreState = "SCORED" });
        for (var i = 0; i < 2; i++)
            Assert.Single((await _client.ListRecoveriesAsync(new(Dec(5), Dec(8)), Ct)).Records);
        Assert.Equal(2, _whoop.Ranges(RecordKind.Recovery).Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(25)]
    public async Task Paging_MatchesWhoopExactly(int limit)
    {
        var rng = new Random(1);
        for (var i = 0; i < 120; i++) _whoop.Workouts.Add(W(Now.AddMinutes(-rng.Next(60 * 24 * 100)), $"w{i}"));
        _whoop.Workouts.Add(W(Dec(3, 5), "same-a"));
        _whoop.Workouts.Add(W(Dec(3, 5), "same-b"));
        var start = Now.AddDays(-80);
        var end = Now.AddDays(-1);
        var expected = _whoop.Workouts.Where(w => w.Start >= start && w.Start < end)
            .OrderByDescending(w => w.Start).ThenByDescending(w => w.Id, StringComparer.Ordinal).Select(w => w.Id).ToList();

        for (var round = 0; round < 2; round++) // cold, then warm
        {
            var got = new List<string>();
            string? token = null;
            do
            {
                var page = await _client.ListWorkoutsAsync(new(start, end, limit, token), Ct);
                Assert.InRange(page.Records.Count, 1, limit);
                got.AddRange(page.Records.Select(w => w.Id));
                token = page.NextToken;
            } while (token is not null);
            Assert.Equal(expected, got);
        }
    }

    [Fact]
    public async Task ConcurrentCallers_FetchOldDaysOnce()
    {
        _whoop.BeforeReply = () => Task.Delay(30);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Workouts(Dec(1), Dec(10))));
        Assert.Single(TakeRanges());
    }

    [Fact]
    public async Task ClearDuringFetch_LeavesNothingStale()
    {
        _whoop.Workouts.Add(W(Dec(5, 10), "before"));
        _whoop.BeforeReply = async () =>
        {
            _whoop.BeforeReply = null;
            _whoop.Workouts[0] = W(Dec(5, 10), "after");
            Assert.True(await _cache.ClearAsync(CacheKinds.Workouts, Ct));
        };
        Assert.Equal(["before"], await Workouts(Dec(5), Dec(6)));
        Assert.Equal(["after"], await Workouts(Dec(5), Dec(6)));
    }

    [Fact]
    public async Task Accounts_AreSeparate_AndPurged()
    {
        _whoop.Workouts.Add(W(Dec(5, 10), "mine"));
        await Workouts(Dec(5), Dec(6));
        await _tokens.SaveAsync(_tokens.Tokens! with { CacheId = "other" }, Ct);
        _whoop.Workouts[0] = W(Dec(5, 10), "theirs");
        Assert.Equal(["theirs"], await Workouts(Dec(5), Dec(6)));

        Assert.True(await _cache.PurgeAccountAsync("acct"));
        Assert.DoesNotContain(_store.Entries.Keys, k => k.Account == "acct");
        Assert.Contains(_store.Entries.Keys, k => k.Account == "other");
    }

    [Fact]
    public async Task GoesStraightToWhoop_WhenCachingDoesNotApply()
    {
        var q = new CollectionQuery(Dec(1), Dec(5));
        await _client.ListWorkoutsAsync(new(Limit: 1), Ct);                       // no start
        await _client.ListWorkoutsAsync(q with { BypassCache = true }, Ct);
        await _client.ListWorkoutsAsync(q with { NextToken = "10" }, Ct);         // WHOOP's own token
        await _client.ListWorkoutsAsync(q with { Start = Now.AddYears(-5) }, Ct); // too long
        _store.Available = false;
        await _client.ListWorkoutsAsync(q, Ct);
        _store.Available = true;
        await _tokens.SaveAsync(_tokens.Tokens! with { CacheId = null }, Ct);
        await _client.ListWorkoutsAsync(q, Ct);
        Assert.Empty(_store.Entries);
    }

    [Fact]
    public async Task StoreFailingBetweenPages_StillReturnsEverything()
    {
        for (var d = 1; d <= 15; d++) _whoop.Workouts.Add(W(Dec(d, 10)));
        var first = await _client.ListWorkoutsAsync(new(Dec(1), Dec(17), 10), Ct);
        _store.Available = false;
        var second = await _client.ListWorkoutsAsync(new(Dec(1), Dec(17), 10, first.NextToken), Ct);
        Assert.Equal(15, first.Records.Concat(second.Records).Select(w => w.Id).Distinct().Count());
        Assert.Null(second.NextToken);
    }

    [Fact]
    public async Task InvalidCursor_IsRejected() =>
        await Assert.ThrowsAsync<ArgumentException>(() => _client.ListWorkoutsAsync(new(Dec(1), NextToken: "cache1.???"), Ct));
}
