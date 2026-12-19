using System.Text.Json.Serialization;

namespace WhoopMcp.Server.Api.Models;

// Models mirror the WHOOP v2 API. JSON uses snake_case (configured globally in WhoopJson).
// Unknown/new fields are preserved in ExtensionData so tool output never silently drops data.

public sealed record Paged<T>
{
    public List<T> Records { get; init; } = [];
    public string? NextToken { get; init; }
}

public sealed record UserProfile
{
    public long UserId { get; init; }
    public string? Email { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
}

public sealed record BodyMeasurement
{
    public double? HeightMeter { get; init; }
    public double? WeightKilogram { get; init; }
    public int? MaxHeartRate { get; init; }
}

public abstract record WhoopRecord
{
    [JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? Extra { get; init; }
}

public sealed record Cycle : WhoopRecord
{
    public long Id { get; init; }
    public long UserId { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public DateTimeOffset Start { get; init; }
    public DateTimeOffset? End { get; init; }
    public string? TimezoneOffset { get; init; }
    public string? ScoreState { get; init; }
    public CycleScore? Score { get; init; }
    public int? StepCount { get; init; }
}

public sealed record CycleScore
{
    public double? Strain { get; init; }
    public double? Kilojoule { get; init; }
    public int? AverageHeartRate { get; init; }
    public int? MaxHeartRate { get; init; }
}

public sealed record Recovery : WhoopRecord
{
    public long CycleId { get; init; }
    public string? SleepId { get; init; }
    public long UserId { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public string? ScoreState { get; init; }
    public RecoveryScore? Score { get; init; }
}

public sealed record RecoveryScore
{
    public bool? UserCalibrating { get; init; }
    [JsonPropertyName("recovery_score")]
    public double? RecoveryScoreValue { get; init; }
    public double? RestingHeartRate { get; init; }
    public double? HrvRmssdMilli { get; init; }
    public double? Spo2Percentage { get; init; }
    public double? SkinTempCelsius { get; init; }
}

public sealed record Sleep : WhoopRecord
{
    public string Id { get; init; } = "";
    public long? CycleId { get; init; }
    public long? V1Id { get; init; }
    public long UserId { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public DateTimeOffset Start { get; init; }
    public DateTimeOffset End { get; init; }
    public string? TimezoneOffset { get; init; }
    public bool Nap { get; init; }
    public string? ScoreState { get; init; }
    public SleepScore? Score { get; init; }
}

public sealed record SleepScore
{
    public SleepStageSummary? StageSummary { get; init; }
    public SleepNeeded? SleepNeeded { get; init; }
    public double? RespiratoryRate { get; init; }
    public double? SleepPerformancePercentage { get; init; }
    public double? SleepConsistencyPercentage { get; init; }
    public double? SleepEfficiencyPercentage { get; init; }
}

public sealed record SleepStageSummary
{
    public long? TotalInBedTimeMilli { get; init; }
    public long? TotalAwakeTimeMilli { get; init; }
    public long? TotalNoDataTimeMilli { get; init; }
    public long? TotalLightSleepTimeMilli { get; init; }
    public long? TotalSlowWaveSleepTimeMilli { get; init; }
    public long? TotalRemSleepTimeMilli { get; init; }
    public int? SleepCycleCount { get; init; }
    public int? DisturbanceCount { get; init; }
}

public sealed record SleepNeeded
{
    public long? BaselineMilli { get; init; }
    public long? NeedFromSleepDebtMilli { get; init; }
    public long? NeedFromRecentStrainMilli { get; init; }
    public long? NeedFromRecentNapMilli { get; init; }
}

public sealed record Workout : WhoopRecord
{
    public string Id { get; init; } = "";
    public long? V1Id { get; init; }
    public long UserId { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public DateTimeOffset Start { get; init; }
    public DateTimeOffset End { get; init; }
    public string? TimezoneOffset { get; init; }
    public string? SportName { get; init; }
    public int? SportId { get; init; }
    public string? ScoreState { get; init; }
    public WorkoutScore? Score { get; init; }
}

public sealed record WorkoutScore
{
    public double? Strain { get; init; }
    public int? AverageHeartRate { get; init; }
    public int? MaxHeartRate { get; init; }
    public double? Kilojoule { get; init; }
    public double? PercentRecorded { get; init; }
    public double? DistanceMeter { get; init; }
    public double? AltitudeGainMeter { get; init; }
    public double? AltitudeChangeMeter { get; init; }
    public ZoneDurations? ZoneDurations { get; init; }
}

public sealed record ZoneDurations
{
    public long? ZoneZeroMilli { get; init; }
    public long? ZoneOneMilli { get; init; }
    public long? ZoneTwoMilli { get; init; }
    public long? ZoneThreeMilli { get; init; }
    public long? ZoneFourMilli { get; init; }
    public long? ZoneFiveMilli { get; init; }
}
