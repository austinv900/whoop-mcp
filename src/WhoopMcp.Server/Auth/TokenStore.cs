using System.Text.Json;
using System.Text.Json.Serialization;

namespace WhoopMcp.Server.Auth;

public sealed record WhoopTokens(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt,
    [property: JsonPropertyName("scope")] string? Scope,
    // Random id for this login; separates accounts that share one Redis.
    [property: JsonPropertyName("cache_id")] string? CacheId = null);

public interface ITokenStore
{
    Task<WhoopTokens?> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(WhoopTokens tokens, CancellationToken ct = default);
    Task ClearAsync(CancellationToken ct = default);

    /// <summary>
    /// Cross-process lock held while refreshing, so an HTTP container and a stdio container
    /// sharing the same volume never spend the same (single-use) refresh token twice.
    /// </summary>
    Task<IAsyncDisposable> AcquireRefreshLockAsync(CancellationToken ct = default);
}

/// <summary>
/// Persists tokens as JSON on disk. Writes are atomic (temp file + rename) because WHOOP
/// rotates refresh tokens: losing the newest one means the user must log in again.
/// </summary>
public sealed class FileTokenStore(string path) : ITokenStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<WhoopTokens?> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!File.Exists(path)) return null;
            await using var fs = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<WhoopTokens>(fs, cancellationToken: ct);
        }
        catch (JsonException)
        {
            return null;
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(WhoopTokens tokens, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
            Directory.CreateDirectory(dir);
            var tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var fs = new FileStream(tmp, opts))
            {
                await JsonSerializer.SerializeAsync(fs, tokens, cancellationToken: ct);
                await fs.FlushAsync(ct);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally { _gate.Release(); }
    }

    public async Task<IAsyncDisposable> AcquireRefreshLockAsync(CancellationToken ct = default)
    {
        var lockPath = path + ".lock";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(lockPath))!);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return fs; // FileStream is IAsyncDisposable; disposing releases the lock.
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100, ct);
            }
        }
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { if (File.Exists(path)) File.Delete(path); }
        finally { _gate.Release(); }
    }
}
