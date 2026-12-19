using WhoopMcp.Server.Api.Models;

namespace WhoopMcp.Server.Insights;

public sealed record Stat(double? Average, double? Min, double? Max, int Count)
{
    public static Stat Of(IEnumerable<double?> values)
    {
        var v = values.Where(x => x.HasValue).Select(x => x!.Value).ToList();
        return v.Count == 0
            ? new Stat(null, null, null, 0)
            : new Stat(Math.Round(v.Average(), 2), Math.Round(v.Min(), 2), Math.Round(v.Max(), 2), v.Count);
    }
}

public sealed record SportSummary(string Sport, int Count, double TotalStrain, double TotalHours, double? TotalKilojoule);

public sealed record TrendSummary
{
    public required DateTimeOffset Start { get; init; }
    public required DateTimeOffset End { get; init; }
    public required RecoverySection Recovery { get; init; }
    public required StrainSection Strain { get; init; }
    public required SleepSection Sleep { get; init; }
    public required WorkoutSection Workouts { get; init; }
    public List<string> Notes { get; init; } = [];
}

public sealed record RecoverySection(Stat RecoveryScorePercent, Stat HrvRmssdMs, Stat RestingHeartRateBpm,
    int GreenDays, int YellowDays, int RedDays, double? RecoveryTrendDelta);
public sealed record StrainSection(Stat DayStrain, Stat Kilojoule);
public sealed record SleepSection(Stat SleepHours, Stat PerformancePercent, Stat EfficiencyPercent,
    Stat ConsistencyPercent, Stat RemHours, Stat DeepHours, Stat RespiratoryRate, int Naps);
public sealed record WorkoutSection(int Count, double TotalStrain, List<SportSummary> BySport);

/// <summary>Pure aggregation over WHOOP records. Only SCORED records contribute to statistics.</summary>
public static class InsightCalculator
{
    private const string Scored = "SCORED";
    private static double Hours(long? ms) => ms.HasValue ? ms.Value / 3_600_000d : double.NaN;
    private static double? H(long? ms) => ms.HasValue ? Math.Round(Hours(ms), 2) : null;

    public static TrendSummary Summarize(
        DateTimeOffset start, DateTimeOffset end,
        IReadOnlyList<Recovery> recoveries, IReadOnlyList<Cycle> cycles,
        IReadOnlyList<Sleep> sleeps, IReadOnlyList<Workout> workouts)
    {
        var rec = recoveries.Where(r => r.ScoreState == Scored && r.Score is not null).Select(r => r.Score!).ToList();
        var cyc = cycles.Where(c => c.ScoreState == Scored && c.Score is not null).Select(c => c.Score!).ToList();
        var mainSleeps = sleeps.Where(s => !s.Nap && s.ScoreState == Scored && s.Score is not null).ToList();
        var wk = workouts.Where(w => w.ScoreState == Scored && w.Score is not null).ToList();

        var scores = rec.Select(r => r.RecoveryScoreValue).ToList();

        var notes = new List<string>();
        if (rec.Any(r => r.UserCalibrating == true))
            notes.Add("Some recoveries were recorded while WHOOP was still calibrating; treat them with caution.");
        var unscored = recoveries.Count - rec.Count + cycles.Count - cyc.Count;
        if (unscored > 0) notes.Add($"{unscored} recovery/cycle records were not scored (pending or unscorable) and were excluded.");

        return new TrendSummary
        {
            Start = start,
            End = end,
            Recovery = new RecoverySection(
                Stat.Of(scores),
                Stat.Of(rec.Select(r => r.HrvRmssdMilli)),
                Stat.Of(rec.Select(r => r.RestingHeartRate)),
                GreenDays: scores.Count(s => s >= 67),
                YellowDays: scores.Count(s => s is >= 34 and < 67),
                RedDays: scores.Count(s => s < 34),
                RecoveryTrendDelta: TrendDelta(recoveries.Where(r => r.ScoreState == Scored && r.Score?.RecoveryScoreValue is not null)
                    .OrderBy(r => r.CreatedAt).Select(r => r.Score!.RecoveryScoreValue!.Value).ToList())),
            Strain = new StrainSection(Stat.Of(cyc.Select(c => c.Strain)), Stat.Of(cyc.Select(c => c.Kilojoule))),
            Sleep = new SleepSection(
                Stat.Of(mainSleeps.Select(s => AsleepHours(s.Score!.StageSummary))),
                Stat.Of(mainSleeps.Select(s => s.Score!.SleepPerformancePercentage)),
                Stat.Of(mainSleeps.Select(s => s.Score!.SleepEfficiencyPercentage)),
                Stat.Of(mainSleeps.Select(s => s.Score!.SleepConsistencyPercentage)),
                Stat.Of(mainSleeps.Select(s => H(s.Score!.StageSummary?.TotalRemSleepTimeMilli))),
                Stat.Of(mainSleeps.Select(s => H(s.Score!.StageSummary?.TotalSlowWaveSleepTimeMilli))),
                Stat.Of(mainSleeps.Select(s => s.Score!.RespiratoryRate)),
                Naps: sleeps.Count(s => s.Nap)),
            Workouts = new WorkoutSection(
                wk.Count,
                Math.Round(wk.Sum(w => w.Score!.Strain ?? 0), 2),
                wk.GroupBy(w => w.SportName ?? "unknown")
                  .Select(g => new SportSummary(
                      g.Key, g.Count(),
                      Math.Round(g.Sum(w => w.Score!.Strain ?? 0), 2),
                      Math.Round(g.Sum(w => (w.End - w.Start).TotalHours), 2),
                      g.Any(w => w.Score!.Kilojoule.HasValue) ? Math.Round(g.Sum(w => w.Score!.Kilojoule ?? 0), 1) : null))
                  .OrderByDescending(s => s.Count).ThenBy(s => s.Sport).ToList()),
            Notes = notes,
        };
    }

    /// <summary>Asleep time = light + slow wave + REM.</summary>
    public static double? AsleepHours(SleepStageSummary? s)
    {
        if (s is null) return null;
        var ms = (s.TotalLightSleepTimeMilli ?? 0) + (s.TotalSlowWaveSleepTimeMilli ?? 0) + (s.TotalRemSleepTimeMilli ?? 0);
        return Math.Round(ms / 3_600_000d, 2);
    }

    /// <summary>Average of the second half minus average of the first half (chronological). Null if &lt; 4 points.</summary>
    public static double? TrendDelta(IReadOnlyList<double> chronological)
    {
        if (chronological.Count < 4) return null;
        var half = chronological.Count / 2;
        var first = chronological.Take(half).Average();
        var second = chronological.Skip(chronological.Count - half).Average();
        return Math.Round(second - first, 2);
    }
}
