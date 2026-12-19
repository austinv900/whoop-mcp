namespace WhoopMcp.Server.Caching;

/// <summary>Cache operations for the connected account, used by tools, webhooks and login/logout.</summary>
public interface IWhoopCache
{
    /// <returns>false if cached data may still be there.</returns>
    Task<bool> ClearAsync(RecordKind[] kinds, CancellationToken ct = default);

    /// <returns>false if cached data may still be there.</returns>
    Task<bool> PurgeAccountAsync(string? cacheId);

    /// <summary>"disabled", "connected" or "unavailable".</summary>
    Task<string> GetStatusAsync();
}

public sealed class DisabledCache : IWhoopCache
{
    public static readonly DisabledCache Instance = new();
    public Task<bool> ClearAsync(RecordKind[] kinds, CancellationToken ct = default) => Task.FromResult(true);
    public Task<bool> PurgeAccountAsync(string? cacheId) => Task.FromResult(true);
    public Task<string> GetStatusAsync() => Task.FromResult("disabled");
}

public static class CacheKinds
{
    /// <summary>Recoveries are placed by their sleep's start, so the two are always cleared together.</summary>
    public static readonly RecordKind[] SleepAndRecovery = [RecordKind.Sleep, RecordKind.Recovery];
    public static readonly RecordKind[] Cycles = [RecordKind.Cycle];
    public static readonly RecordKind[] Workouts = [RecordKind.Workout];
    public static readonly RecordKind[] All = Enum.GetValues<RecordKind>();
}
