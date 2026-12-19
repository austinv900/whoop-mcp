using System.ComponentModel;
using ModelContextProtocol.Server;
using WhoopMcp.Server.Api;

namespace WhoopMcp.Server.Tools;

[McpServerToolType]
public sealed class WorkoutTools(IWhoopApiClient whoop, TimeProvider time)
{
    private const string Fields =
        " Each workout has sport_name; score has strain (0-21), average/max_heart_rate (bpm), kilojoule, percent_recorded, optional distance_meter / altitude_gain_meter, and zone_durations (ms in HR zones 0-5).";

    [McpServerTool(Name = "list_workouts", ReadOnly = true)]
    [Description("Lists workouts, newest first. Returns {records, next_token}." + Fields + ToolSupport.ScoreStateNote)]
    public Task<string> ListWorkouts(
        [Description("Inclusive ISO-8601 start (default: 7 days before end).")] string? start = null,
        [Description("Exclusive ISO-8601 end (default: now).")] string? end = null,
        [Description("Page size, 1-25 (default 10).")] int limit = 10,
        [Description("next_token from a previous page.")] string? next_token = null,
        CancellationToken ct = default) =>
        ToolSupport.Run(async () =>
        {
            var (s, e) = ToolSupport.Range(start, end, 7, time);
            return await whoop.ListWorkoutsAsync(new CollectionQuery(s, e, limit, next_token), ct);
        });

    [McpServerTool(Name = "get_workout", ReadOnly = true)]
    [Description("Gets one workout by its UUID." + Fields + ToolSupport.ScoreStateNote)]
    public Task<string> GetWorkout([Description("Workout id (UUID).")] string workout_id, CancellationToken ct = default) =>
        ToolSupport.Run(async () => await whoop.GetWorkoutAsync(ToolSupport.ParseUuid(workout_id, "workout_id"), ct));
}
