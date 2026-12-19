namespace WhoopMcp.Server.Caching;

public enum RecordKind { Cycle, Recovery, Sleep, Workout }

/// <summary>
/// Entries found for a set of days. <see cref="Generation"/> is null when the store is unavailable;
/// otherwise pass it back when writing, so data fetched before a clear can never be read after it.
/// </summary>
public sealed record DayRead(string? Generation, IReadOnlyDictionary<DateOnly, string> Entries)
{
    public static readonly DayRead Unavailable = new(null, new Dictionary<DateOnly, string>());
}

/// <summary>Key/value storage for one JSON entry per account, record kind and day. Never throws on storage failures.</summary>
public interface IDayStore
{
    Task<bool> IsAvailableAsync();
    Task<DayRead> ReadAsync(string cacheId, RecordKind kind, IReadOnlyList<DateOnly> days);
    Task WriteAsync(string cacheId, RecordKind kind, string generation, IReadOnlyDictionary<DateOnly, string> entries);

    /// <returns>false if the data could not be cleared.</returns>
    Task<bool> ClearAsync(string cacheId, IReadOnlyList<RecordKind> kinds);

    /// <summary>Deletes everything stored for an account.</summary>
    /// <returns>false if the data could not be deleted.</returns>
    Task<bool> PurgeAsync(string cacheId);
}
