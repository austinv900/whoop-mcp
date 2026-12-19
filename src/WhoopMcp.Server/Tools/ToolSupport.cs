using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using WhoopMcp.Server.Api;
using WhoopMcp.Server.Auth;
using WhoopMcp.Server.Caching;

namespace WhoopMcp.Server.Tools;

internal static class ToolSupport
{
    public const string ScoreStateNote =
        " Records have score_state SCORED, PENDING_SCORE or UNSCORABLE; score is only present when SCORED.";

    public const string RefreshNote =
        "Set true to drop cached data of this type first. Only needed if an entry older than a few days was edited or synced late; recent days are always live.";

    /// <summary>Applies the refresh option. If the cache can't be cleared, the query skips it instead.</summary>
    public static async Task<CollectionQuery> WithRefresh(
        this CollectionQuery query, bool refresh, IWhoopCache cache, RecordKind[] kinds, CancellationToken ct) =>
        refresh && string.IsNullOrEmpty(query.NextToken) && !await cache.ClearAsync(kinds, ct)
            ? query with { BypassCache = true }
            : query;

    public static string Json(object? value) => JsonSerializer.Serialize(value, WhoopJson.Options);

    /// <summary>Runs a tool body, turning expected failures into MCP errors with readable messages.</summary>
    public static async Task<string> Run(Func<Task<object?>> body)
    {
        try
        {
            return Json(await body());
        }
        catch (WhoopNotAuthenticatedException ex) { throw new McpException(ex.Message); }
        catch (WhoopApiException ex) { throw new McpException(ex.Message); }
        catch (TokenEndpointException ex) { throw new McpException(ex.Message + " Try reconnecting via /auth/login."); }
        catch (ArgumentException ex) { throw new McpException(ex.Message); }
        catch (HttpRequestException ex) { throw new McpException($"Could not reach WHOOP: {ex.Message}"); }
    }

    public static DateTimeOffset? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d))
            return d;
        throw new ArgumentException($"'{name}' must be an ISO-8601 date or date-time (e.g. 2026-01-31 or 2026-01-31T06:00:00Z), got '{value}'.");
    }

    /// <summary>Resolves start/end; when start is omitted it defaults to <paramref name="defaultDays"/> before end.</summary>
    public static (DateTimeOffset Start, DateTimeOffset? End) Range(string? start, string? end, int defaultDays, TimeProvider time)
    {
        var e = ParseDate(end, "end");
        var s = ParseDate(start, "start") ?? (e ?? time.GetUtcNow()).AddDays(-defaultDays);
        if (e is not null && s >= e) throw new ArgumentException("'start' must be before 'end'.");
        return (s, e);
    }

    public static Guid ParseUuid(string value, string name) =>
        Guid.TryParse(value, out var g) ? g : throw new ArgumentException($"'{name}' must be a UUID, got '{value}'.");
}
