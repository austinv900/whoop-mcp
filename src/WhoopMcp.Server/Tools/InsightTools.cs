using System.ComponentModel;
using ModelContextProtocol.Server;
using WhoopMcp.Server.Api;
using WhoopMcp.Server.Caching;
using WhoopMcp.Server.Insights;

namespace WhoopMcp.Server.Tools;

[McpServerToolType]
public sealed class InsightTools(IWhoopApiClient whoop, IWhoopCache cache, TimeProvider time)
{
    private const int MaxDays = 90;
    private const int MaxRecordsPerType = 200;

    [McpServerTool(Name = "summarize_trends", ReadOnly = true)]
    [Description("Aggregates the last N days (1-90) into averages/min/max: recovery % (with green/yellow/red day counts and trend delta = 2nd-half avg minus 1st-half avg), HRV (ms), resting HR (bpm), day strain, kilojoules, sleep hours (asleep = light+deep+REM), sleep performance/efficiency/consistency %, REM and deep hours, respiratory rate, and workouts grouped by sport. Only SCORED records count. Costs several WHOOP API calls; prefer this over paging list tools for trend questions.")]
    public Task<string> SummarizeTrends(
        [Description("Number of days to look back (1-90, default 14).")] int days = 14,
        [Description(ToolSupport.RefreshNote)] bool refresh = false,
        CancellationToken ct = default) =>
        ToolSupport.Run(async () =>
        {
            if (days is < 1 or > MaxDays) throw new ArgumentException($"'days' must be between 1 and {MaxDays}.");
            var end = time.GetUtcNow();
            var start = end.AddDays(-days);
            var bypass = (await new CollectionQuery().WithRefresh(refresh, cache, CacheKinds.All, ct)).BypassCache;

            var recoveries = Pagination.CollectAsync((q, c) => whoop.ListRecoveriesAsync(q with { BypassCache = bypass }, c), start, end, MaxRecordsPerType, ct);
            var cycles = Pagination.CollectAsync((q, c) => whoop.ListCyclesAsync(q with { BypassCache = bypass }, c), start, end, MaxRecordsPerType, ct);
            var sleeps = Pagination.CollectAsync((q, c) => whoop.ListSleepsAsync(q with { BypassCache = bypass }, c), start, end, MaxRecordsPerType, ct);
            var workouts = Pagination.CollectAsync((q, c) => whoop.ListWorkoutsAsync(q with { BypassCache = bypass }, c), start, end, MaxRecordsPerType, ct);
            await Task.WhenAll(recoveries, cycles, sleeps, workouts);

            return InsightCalculator.Summarize(start, end, recoveries.Result, cycles.Result, sleeps.Result, workouts.Result);
        });

    [McpServerTool(Name = "get_latest_snapshot", ReadOnly = true)]
    [Description("Gets the most recent cycle (current day strain), its recovery and the latest main sleep in one call — a quick 'how am I doing today' view." + ToolSupport.ScoreStateNote)]
    public Task<string> GetLatestSnapshot(CancellationToken ct = default) =>
        ToolSupport.Run(async () =>
        {
            var cycles = await whoop.ListCyclesAsync(new CollectionQuery(Limit: 1), ct);
            var cycle = cycles.Records.FirstOrDefault();
            var recoveryTask = whoop.ListRecoveriesAsync(new CollectionQuery(Limit: 1), ct);
            var sleepTask = whoop.ListSleepsAsync(new CollectionQuery(Start: time.GetUtcNow().AddDays(-3), Limit: 5) { BypassCache = true }, ct);
            await Task.WhenAll(recoveryTask, sleepTask);
            return new
            {
                cycle,
                recovery = recoveryTask.Result.Records.FirstOrDefault(),
                sleep = sleepTask.Result.Records.FirstOrDefault(s => !s.Nap),
                latest_sleep_hours = InsightCalculator.AsleepHours(sleepTask.Result.Records.FirstOrDefault(s => !s.Nap)?.Score?.StageSummary),
            };
        });
}
