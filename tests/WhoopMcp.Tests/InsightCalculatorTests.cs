using WhoopMcp.Server.Api.Models;
using WhoopMcp.Server.Insights;

namespace WhoopMcp.Tests;

public class InsightCalculatorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
    private const long Hour = 3_600_000;

    private static Recovery Rec(int day, double score, double hrv, double rhr, string state = "SCORED") => new()
    {
        CycleId = day, CreatedAt = T0.AddDays(day), ScoreState = state,
        Score = state == "SCORED" ? new RecoveryScore { RecoveryScoreValue = score, HrvRmssdMilli = hrv, RestingHeartRate = rhr, UserCalibrating = false } : null,
    };

    [Fact]
    public void Summarize_ComputesStatsZonesAndTrend()
    {
        var recoveries = new[]
        {
            Rec(0, 20, 30, 60), Rec(1, 40, 40, 58), Rec(2, 70, 50, 55), Rec(3, 90, 60, 52),
            Rec(4, 0, 0, 0, "PENDING_SCORE"),
        };
        var cycles = new[]
        {
            new Cycle { Id = 1, Start = T0, ScoreState = "SCORED", Score = new CycleScore { Strain = 10, Kilojoule = 8000 } },
            new Cycle { Id = 2, Start = T0.AddDays(1), ScoreState = "SCORED", Score = new CycleScore { Strain = 14, Kilojoule = 10000 } },
        };
        var sleeps = new[]
        {
            new Sleep
            {
                Id = "s1", Start = T0, End = T0.AddHours(8), ScoreState = "SCORED",
                Score = new SleepScore
                {
                    SleepPerformancePercentage = 90, SleepEfficiencyPercentage = 92, RespiratoryRate = 15,
                    StageSummary = new SleepStageSummary { TotalLightSleepTimeMilli = 4 * Hour, TotalSlowWaveSleepTimeMilli = Hour + Hour / 2, TotalRemSleepTimeMilli = 2 * Hour },
                },
            },
            new Sleep { Id = "nap", Nap = true, Start = T0.AddHours(14), End = T0.AddHours(15), ScoreState = "SCORED", Score = new SleepScore() },
        };
        var workouts = new[]
        {
            new Workout { Id = "w1", SportName = "running", Start = T0, End = T0.AddMinutes(30), ScoreState = "SCORED", Score = new WorkoutScore { Strain = 8, Kilojoule = 1500 } },
            new Workout { Id = "w2", SportName = "running", Start = T0.AddDays(1), End = T0.AddDays(1).AddMinutes(90), ScoreState = "SCORED", Score = new WorkoutScore { Strain = 12, Kilojoule = 2500 } },
            new Workout { Id = "w3", SportName = "yoga", Start = T0, End = T0.AddHours(1), ScoreState = "SCORED", Score = new WorkoutScore { Strain = 4 } },
        };

        var s = InsightCalculator.Summarize(T0, T0.AddDays(7), recoveries, cycles, sleeps, workouts);

        Assert.Equal(new Stat(55, 20, 90, 4), s.Recovery.RecoveryScorePercent);
        Assert.Equal(45, s.Recovery.HrvRmssdMs.Average);
        Assert.Equal((2, 1, 1), (s.Recovery.GreenDays, s.Recovery.YellowDays, s.Recovery.RedDays));
        Assert.Equal(50, s.Recovery.RecoveryTrendDelta); // (70+90)/2 - (20+40)/2

        Assert.Equal(12, s.Strain.DayStrain.Average);
        Assert.Equal(7.5, s.Sleep.SleepHours.Average);
        Assert.Equal(1.5, s.Sleep.DeepHours.Average);
        Assert.Equal(1, s.Sleep.Naps);
        Assert.Equal(1, s.Sleep.PerformancePercent.Count); // nap excluded

        Assert.Equal(3, s.Workouts.Count);
        Assert.Equal(24, s.Workouts.TotalStrain);
        var running = s.Workouts.BySport[0];
        Assert.Equal(("running", 2, 20d, 2d, (double?)4000), (running.Sport, running.Count, running.TotalStrain, running.TotalHours, running.TotalKilojoule));
        Assert.Null(s.Workouts.BySport[1].TotalKilojoule);

        Assert.Contains(s.Notes, n => n.Contains("1 recovery/cycle records were not scored"));
    }

    [Fact]
    public void Summarize_EmptyInput_ProducesNullStats()
    {
        var s = InsightCalculator.Summarize(T0, T0.AddDays(1), [], [], [], []);
        Assert.Equal(new Stat(null, null, null, 0), s.Recovery.RecoveryScorePercent);
        Assert.Null(s.Recovery.RecoveryTrendDelta);
        Assert.Empty(s.Workouts.BySport);
    }

    [Theory]
    [InlineData(new double[] { 1, 2, 3 }, null)]
    [InlineData(new double[] { 10, 20, 30, 40, 50 }, 30.0)] // (40+50)/2 - (10+20)/2
    public void TrendDelta(double[] values, double? expected) =>
        Assert.Equal(expected, InsightCalculator.TrendDelta(values));
}
