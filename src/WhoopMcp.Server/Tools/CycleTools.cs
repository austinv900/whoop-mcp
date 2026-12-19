using System.ComponentModel;
using ModelContextProtocol.Server;
using WhoopMcp.Server.Api;
using WhoopMcp.Server.Caching;

namespace WhoopMcp.Server.Tools;

[McpServerToolType]
public sealed class CycleTools(IWhoopApiClient whoop, IWhoopCache cache, TimeProvider time)
{
    [McpServerTool(Name = "list_cycles", ReadOnly = true)]
    [Description("Lists physiological cycles (WHOOP 'days'), newest first. Each score has strain (0-21), kilojoule, average_heart_rate and max_heart_rate (bpm). A cycle without 'end' is the current one. Returns {records, next_token}; pass next_token to get the next page." + ToolSupport.ScoreStateNote)]
    public Task<string> ListCycles(
        [Description("Inclusive ISO-8601 start (default: 7 days before end).")] string? start = null,
        [Description("Exclusive ISO-8601 end (default: now).")] string? end = null,
        [Description("Page size, 1-25 (default 10).")] int limit = 10,
        [Description("next_token from a previous page. Keep start and end the same.")] string? next_token = null,
        [Description(ToolSupport.RefreshNote)] bool refresh = false,
        CancellationToken ct = default) =>
        ToolSupport.Run(async () =>
        {
            var (s, e) = ToolSupport.Range(start, end, 7, time);
            var query = await new CollectionQuery(s, e, limit, next_token).WithRefresh(refresh, cache, CacheKinds.Cycles, ct);
            return await whoop.ListCyclesAsync(query, ct);
        });

    [McpServerTool(Name = "get_cycle", ReadOnly = true)]
    [Description("Gets one cycle by its integer id." + ToolSupport.ScoreStateNote)]
    public Task<string> GetCycle([Description("Cycle id (integer).")] long cycle_id, CancellationToken ct = default) =>
        ToolSupport.Run(async () => await whoop.GetCycleAsync(cycle_id, ct));

    [McpServerTool(Name = "get_cycle_sleep", ReadOnly = true)]
    [Description("Gets the main sleep belonging to a cycle." + ToolSupport.ScoreStateNote)]
    public Task<string> GetCycleSleep([Description("Cycle id (integer).")] long cycle_id, CancellationToken ct = default) =>
        ToolSupport.Run(async () => await whoop.GetCycleSleepAsync(cycle_id, ct));

    [McpServerTool(Name = "get_cycle_recovery", ReadOnly = true)]
    [Description("Gets the recovery for a cycle: recovery_score (%), resting_heart_rate (bpm), hrv_rmssd_milli (ms), spo2_percentage, skin_temp_celsius." + ToolSupport.ScoreStateNote)]
    public Task<string> GetCycleRecovery([Description("Cycle id (integer).")] long cycle_id, CancellationToken ct = default) =>
        ToolSupport.Run(async () => await whoop.GetCycleRecoveryAsync(cycle_id, ct));
}
