using System.ComponentModel;
using ModelContextProtocol.Server;
using WhoopMcp.Server.Api;
using WhoopMcp.Server.Caching;

namespace WhoopMcp.Server.Tools;

[McpServerToolType]
public sealed class RecoveryTools(IWhoopApiClient whoop, IWhoopCache cache, TimeProvider time)
{
    [McpServerTool(Name = "list_recoveries", ReadOnly = true)]
    [Description("Lists recoveries, newest first (ordered by the related sleep's start). Score fields: recovery_score (0-100 %; green >=67, yellow 34-66, red <34), resting_heart_rate (bpm), hrv_rmssd_milli (ms), spo2_percentage, skin_temp_celsius, user_calibrating. Returns {records, next_token}." + ToolSupport.ScoreStateNote)]
    public Task<string> ListRecoveries(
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
            return await whoop.ListRecoveriesAsync(query, ct);
        });
}
