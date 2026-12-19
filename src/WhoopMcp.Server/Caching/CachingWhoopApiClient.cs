using System.Globalization;
using System.Text;
using WhoopMcp.Server.Api;
using WhoopMcp.Server.Api.Models;

namespace WhoopMcp.Server.Caching;

/// <summary>Serves collection queries through <see cref="DayCache"/>; everything else goes straight to WHOOP.</summary>
public sealed class CachingWhoopApiClient(IWhoopApiClient inner, DayCache cache) : IWhoopApiClient
{
    internal const string TokenPrefix = "cache1.";
    private const int FirstChunkDays = 14;
    private const int MaxRangeDays = 366; // longer ranges would need too many WHOOP requests to fill in by day
    private const int MaxFetch = 5000;    // safety stop, far above what one chunk can hold

    public Task<UserProfile> GetProfileAsync(CancellationToken ct = default) => inner.GetProfileAsync(ct);
    public Task<BodyMeasurement> GetBodyMeasurementAsync(CancellationToken ct = default) => inner.GetBodyMeasurementAsync(ct);
    public Task RevokeAccessAsync(CancellationToken ct = default) => inner.RevokeAccessAsync(ct);
    public Task<Cycle> GetCycleAsync(long cycleId, CancellationToken ct = default) => inner.GetCycleAsync(cycleId, ct);
    public Task<Sleep> GetCycleSleepAsync(long cycleId, CancellationToken ct = default) => inner.GetCycleSleepAsync(cycleId, ct);
    public Task<Recovery> GetCycleRecoveryAsync(long cycleId, CancellationToken ct = default) => inner.GetCycleRecoveryAsync(cycleId, ct);
    public Task<Sleep> GetSleepAsync(Guid sleepId, CancellationToken ct = default) => inner.GetSleepAsync(sleepId, ct);
    public Task<Workout> GetWorkoutAsync(Guid workoutId, CancellationToken ct = default) => inner.GetWorkoutAsync(workoutId, ct);

    public Task<Paged<Cycle>> ListCyclesAsync(CollectionQuery q, CancellationToken ct = default) =>
        ListAsync(q, inner.ListCyclesAsync, CycleDaysAsync, ct);

    public Task<Paged<Sleep>> ListSleepsAsync(CollectionQuery q, CancellationToken ct = default) =>
        ListAsync(q, inner.ListSleepsAsync, SleepDaysAsync, ct);

    public Task<Paged<Workout>> ListWorkoutsAsync(CollectionQuery q, CancellationToken ct = default) =>
        ListAsync(q, inner.ListWorkoutsAsync, WorkoutDaysAsync, ct);

    public Task<Paged<Recovery>> ListRecoveriesAsync(CollectionQuery q, CancellationToken ct = default) =>
        ListAsync(q, inner.ListRecoveriesAsync, RecoveryDaysAsync, ct);

    // ---------- Days per record kind ----------

    private Task<List<PlacedRecord<Cycle>>> CycleDaysAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
        cache.GetAsync(RecordKind.Cycle, from, to,
            (f, t, c) => FetchAsync(inner.ListCyclesAsync, x => new(x.Start, x.Id.ToString(CultureInfo.InvariantCulture), x), f, t, c),
            x => IsScored(x.ScoreState) && x.End is not null, ct);

    private Task<List<PlacedRecord<Sleep>>> SleepDaysAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
        cache.GetAsync(RecordKind.Sleep, from, to,
            (f, t, c) => FetchAsync(inner.ListSleepsAsync, x => new(x.Start, x.Id, x), f, t, c),
            x => IsScored(x.ScoreState), ct);

    private Task<List<PlacedRecord<Workout>>> WorkoutDaysAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
        cache.GetAsync(RecordKind.Workout, from, to,
            (f, t, c) => FetchAsync(inner.ListWorkoutsAsync, x => new(x.Start, x.Id, x), f, t, c),
            x => IsScored(x.ScoreState), ct);

    private Task<List<PlacedRecord<Recovery>>> RecoveryDaysAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
        cache.GetAsync(RecordKind.Recovery, from, to, FetchRecoveriesAsync, x => IsScored(x.ScoreState), ct);

    private static bool IsScored(string? scoreState) => scoreState != "PENDING_SCORE";

    private async Task<FetchResult<T>> FetchAsync<T>(
        Func<CollectionQuery, CancellationToken, Task<Paged<T>>> list, Func<T, PlacedRecord<T>> place,
        DateOnly from, DateOnly to, CancellationToken ct)
    {
        var (records, complete) = await FetchRawAsync(list, from, to, ct);
        return new FetchResult<T>(records.Select(place), _ => !complete);
    }

    private async Task<(List<T> Records, bool Complete)> FetchRawAsync<T>(
        Func<CollectionQuery, CancellationToken, Task<Paged<T>>> list, DateOnly from, DateOnly to, CancellationToken ct)
    {
        // One extra day: WHOOP doesn't document whether a record that crosses 'end' is included.
        // Left open when it would reach the present, so the newest records are never cut off.
        DateTimeOffset? end = to.AddDays(2) > cache.Today ? null : DayCache.StartOf(to.AddDays(2));
        var records = await Pagination.CollectAsync(list, DayCache.StartOf(from), end, MaxFetch, ct);
        return (records, records.Count < MaxFetch);
    }

    /// <summary>Recoveries carry no start time, so each is placed on the day its sleep started.</summary>
    private async Task<FetchResult<Recovery>> FetchRecoveriesAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        var (recoveries, complete) = await FetchRawAsync(inner.ListRecoveriesAsync, from, to, ct);
        if (recoveries.Count == 0) return new FetchResult<Recovery>([], _ => !complete);

        // A day either side, to recognise recoveries that belong just outside the range.
        var lastSleepDay = to < cache.Today ? to.AddDays(1) : to;
        var sleepStarts = (await SleepDaysAsync(from.AddDays(-1), lastSleepDay, ct))
            .DistinctBy(s => s.Id).ToDictionary(s => s.Id, s => s.Start, StringComparer.OrdinalIgnoreCase);

        var placed = new List<PlacedRecord<Recovery>>();
        var doubtful = new HashSet<DateOnly>();
        foreach (var r in recoveries)
        {
            var id = r.CycleId.ToString(CultureInfo.InvariantCulture);
            if (r.SleepId is not null && sleepStarts.TryGetValue(r.SleepId, out var start))
            {
                placed.Add(new(start, id, r));
                continue;
            }
            // Sleep not found: still return it, near when it was created, but don't store those days.
            var approximate = r.CreatedAt ?? DayCache.StartOf(to);
            placed.Add(new(approximate, id, r));
            doubtful.Add(DayCache.DayOf(approximate));
            doubtful.Add(DayCache.DayOf(approximate).AddDays(-1));
        }
        return new FetchResult<Recovery>(placed, day => !complete || doubtful.Contains(day));
    }

    // ---------- Paging ----------

    private async Task<Paged<T>> ListAsync<T>(
        CollectionQuery q, Func<CollectionQuery, CancellationToken, Task<Paged<T>>> live,
        Func<DateOnly, DateOnly, CancellationToken, Task<List<PlacedRecord<T>>>> getDays, CancellationToken ct)
    {
        var cursor = Cursor.Parse(q.NextToken);
        if (cursor is null && (q.BypassCache || !string.IsNullOrEmpty(q.NextToken) || q.Start is null
                || DayCache.DayOf(q.Start.Value).AddDays(MaxRangeDays) < cache.Today || !await cache.IsUsableAsync(ct)))
            return await live(q, ct);
        if (q.Start is not { } start)
            throw new ArgumentException("This next_token needs the same 'start' as the first page.");

        var limit = Math.Clamp(q.Limit ?? 10, 1, CollectionQuery.MaxLimit);
        var first = DayCache.DayOf(start);
        var last = cache.Today;
        if (q.End is { } end) last = Min(last, DayCache.DayOf(end.AddTicks(-1)));
        if (cursor is not null) last = Min(last, DayCache.DayOf(cursor.Start));

        // Newest first, in growing chunks, stopping once there is one more record than the page needs.
        var found = new List<PlacedRecord<T>>();
        for (var chunk = FirstChunkDays; last >= first && found.Count <= limit; chunk *= 2)
        {
            var from = last.DayNumber - first.DayNumber < chunk ? first : last.AddDays(1 - chunk);
            found.AddRange((await getDays(from, last, ct))
                .Where(r => r.Start >= start && (q.End is null || r.Start < q.End) && cursor?.IsBefore(r.Start, r.Id) != false)
                .OrderByDescending(r => r.Start).ThenByDescending(r => r.Id, StringComparer.Ordinal));
            last = from.AddDays(-1);
        }

        return new Paged<T>
        {
            Records = found.Take(limit).Select(r => r.Record).ToList(),
            NextToken = found.Count > limit ? new Cursor(found[limit - 1].Start, found[limit - 1].Id).ToString() : null,
        };
    }

    private static DateOnly Min(DateOnly a, DateOnly b) => a < b ? a : b;

    /// <summary>Position of the last returned record. Stays valid if newer records arrive between pages.</summary>
    private sealed record Cursor(DateTimeOffset Start, string Id)
    {
        /// <summary>True if the given record comes after this position, i.e. is older.</summary>
        public bool IsBefore(DateTimeOffset start, string id) =>
            start < Start || (start == Start && string.CompareOrdinal(id, Id) < 0);

        public override string ToString() =>
            TokenPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Start.UtcTicks}|{Id}"));

        public static Cursor? Parse(string? token)
        {
            if (token?.StartsWith(TokenPrefix, StringComparison.Ordinal) != true) return null;
            try
            {
                var parts = Encoding.UTF8.GetString(Convert.FromBase64String(token[TokenPrefix.Length..])).Split('|', 2);
                return new Cursor(new DateTimeOffset(long.Parse(parts[0], CultureInfo.InvariantCulture), TimeSpan.Zero), parts[1]);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or IndexOutOfRangeException)
            {
                throw new ArgumentException("'next_token' is not valid.");
            }
        }
    }
}
