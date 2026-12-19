using System.ComponentModel;
using ModelContextProtocol.Server;
using WhoopMcp.Server.Api;
using WhoopMcp.Server.Caching;

namespace WhoopMcp.Server.Tools;

[McpServerToolType]
public sealed class WorkoutTools(IWhoopApiClient whoop, IWhoopCache cache, TimeProvider time)
{
    private const string Fields =
        " Each workout has sport_name; score has strain (0-21), average/max_heart_rate (bpm), kilojoule, percent_recorded, optional distance_meter / altitude_gain_meter, and zone_durations (ms in HR zones 0-5).";

    [McpServerTool(Name = "list_workouts", ReadOnly = true)]
    [Description("Lists workouts, newest first. Returns {records, next_token}." + Fields + ToolSupport.ScoreStateNote)]
    public Task<string> ListWorkouts(
        [Description("Inclusive ISO-8601 start (default: 7 days before end).")] string? start = null,
        [Description("Exclusive ISO-8601 end (default: now).")] string? end = null,
        [Description("Page size, 1-25 (default 10).")] int limit = 10,
        [Description("next_token from a previous page. Keep start and end the same.")] string? next_token = null,
        [Description(ToolSupport.RefreshNote)] bool refresh = false,
        CancellationToken ct = default) =>
        ToolSupport.Run(async () =>
        {
            var (s, e) = ToolSupport.Range(start, end, 7, time);
            var query = await new CollectionQuery(s, e, limit, next_token).WithRefresh(refresh, cache, CacheKinds.Workouts, ct);
            return await whoop.ListWorkoutsAsync(query, ct);
        });

    [McpServerTool(Name = "get_workout", ReadOnly = true)]
    [Description("Gets one workout by its UUID." + Fields + ToolSupport.ScoreStateNote)]
    public Task<string> GetWorkout([Description("Workout id (UUID).")] string workout_id, CancellationToken ct = default) =>
        ToolSupport.Run(async () => await whoop.GetWorkoutAsync(ToolSupport.ParseUuid(workout_id, "workout_id"), ct));
}
