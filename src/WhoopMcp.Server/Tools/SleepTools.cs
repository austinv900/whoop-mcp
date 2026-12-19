using System.ComponentModel;
using ModelContextProtocol.Server;
using WhoopMcp.Server.Api;
using WhoopMcp.Server.Caching;

namespace WhoopMcp.Server.Tools;

[McpServerToolType]
public sealed class SleepTools(IWhoopApiClient whoop, IWhoopCache cache, TimeProvider time)
{
    private const string Fields =
        " Durations are in milliseconds (stage_summary: in-bed, awake, light, slow-wave/deep, REM; sleep_needed: baseline and adjustments). Percentages: sleep_performance, sleep_consistency, sleep_efficiency. nap=true marks naps.";

    [McpServerTool(Name = "list_sleeps", ReadOnly = true)]
    [Description("Lists sleeps and naps, newest first. Returns {records, next_token}." + Fields + ToolSupport.ScoreStateNote)]
    public Task<string> ListSleeps(
        [Description("Inclusive ISO-8601 start (default: 7 days before end).")] string? start = null,
        [Description("Exclusive ISO-8601 end (default: now).")] string? end = null,
        [Description("Page size, 1-25 (default 10).")] int limit = 10,
        [Description("next_token from a previous page. Keep start and end the same.")] string? next_token = null,
        [Description(ToolSupport.RefreshNote)] bool refresh = false,
        CancellationToken ct = default) =>
        ToolSupport.Run(async () =>
        {
            var (s, e) = ToolSupport.Range(start, end, 7, time);
            var query = await new CollectionQuery(s, e, limit, next_token).WithRefresh(refresh, cache, CacheKinds.SleepAndRecovery, ct);
            return await whoop.ListSleepsAsync(query, ct);
        });

    [McpServerTool(Name = "get_sleep", ReadOnly = true)]
    [Description("Gets one sleep by its UUID." + Fields + ToolSupport.ScoreStateNote)]
    public Task<string> GetSleep([Description("Sleep id (UUID).")] string sleep_id, CancellationToken ct = default) =>
        ToolSupport.Run(async () => await whoop.GetSleepAsync(ToolSupport.ParseUuid(sleep_id, "sleep_id"), ct));
}
