using FluentAssertions;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class ThreatTrendSparkTests
{
    private static readonly DateTime Now = new(2026, 1, 10, 12, 20, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    private static ThreatTrendPoint At(int hoursAgo, int count, int high = 0, int critical = 0) =>
        new() { Hour = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc).AddHours(-hoursAgo), Count = count, High = high, Critical = critical };

    private static List<ThreatTrendPoint> Steady(int count) => Enumerable.Range(0, 24).Select(h => At(h, count)).ToList();

    [Fact]
    public void Build_NoEvents_ReturnsNull()
    {
        ThreatTrendSpark.Build([], Now, Day).Should().BeNull();
    }

    [Fact]
    public void Build_FillsSkippedHoursWithZero_AndEndsOnTheCurrentHour()
    {
        var result = ThreatTrendSpark.Build([At(23, 7), At(0, 3)], Now, Day)!;

        result.Hours.Should().HaveCount(24);
        result.Hours[0].Time.Should().Be(new DateTime(2026, 1, 9, 13, 0, 0, DateTimeKind.Utc));
        result.Hours[0].Count.Should().Be(7);
        result.Hours[1].Count.Should().Be(0);
        result.Hours[^1].Time.Should().Be(new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc));
        result.Hours[^1].Count.Should().Be(3);
    }

    [Fact]
    public void Build_NormalIsTheMedianCompleteHour_NotTheFillingOne()
    {
        var buckets = Enumerable.Range(1, 23).Select(h => At(h, 40)).Append(At(0, 1)).ToList();

        ThreatTrendSpark.Build(buckets, Now, Day)!.Normal.Should().Be(40);
    }

    [Fact]
    public void Build_QuietSite_NormalHasAFloor()
    {
        ThreatTrendSpark.Build(Steady(1), Now, Day)!.Normal.Should().Be(ThreatTrendSpark.MinNormal);
    }

    [Fact]
    public void Build_CalmDay_ScaleReachesTheWarningBand()
    {
        var buckets = Enumerable.Range(0, 24).Select(h => At(h, h % 2 == 0 ? 10 : 20)).ToList();
        var result = ThreatTrendSpark.Build(buckets, Now, Day)!;

        result.DomainHigh.Should().BeGreaterThanOrEqualTo(result.Normal * ThreatTrendSpark.ElevatedAt);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public void Build_ChartSpansTheFirstHourToTheLast_WhateverTheMinute(int minute)
    {
        var now = new DateTime(2026, 1, 10, 12, minute, 0, DateTimeKind.Utc);
        var result = ThreatTrendSpark.Build(Steady(30), now, Day)!;

        result.Start.Should().Be(result.Hours[0].Time);
        result.End.Should().Be(new DateTime(2026, 1, 10, 12, 0, 1, DateTimeKind.Utc));
        result.Stops[0].Position.Should().Be(0);
        result.Stops[^1].Position.Should().BeApproximately(100, 0.01);

        // The drawn line itself reaches both edges: the sparkline keeps only points before its end.
        var path = NetworkOptimizer.Web.Services.Monitoring.SparklinePath.Build(result.Points, null, result.End, result.End - result.Start,
            0, result.DomainHigh, maxGap: TimeSpan.FromHours(2));
        path.Line.Should().StartWith("M0,");
        path.EndX.Should().BeGreaterThan(99.99);
    }

    [Fact]
    public void Build_StopsRunAlongTheWindow_InTheHoursColors()
    {
        var buckets = Steady(30);
        buckets[0] = At(0, 30, critical: 1);
        var result = ThreatTrendSpark.Build(buckets, Now, Day)!;

        result.Stops.Select(s => s.Position).Should().BeInAscendingOrder();
        result.Stops[0].Position.Should().Be(0);
        result.Stops[^1].Position.Should().BeApproximately(100, 0.01);
        result.Stops[^1].Color.Should().Be(ThreatTrendSpark.HighColor);
        result.Stops[0].Color.Should().Be(ThreatTrendSpark.NormalColor);
        result.Hours[^1].Color.Should().Be(ThreatTrendSpark.HighColor);
        result.Hours[^2].Color.Should().Be(ThreatTrendSpark.NormalColor);
    }

    [Fact]
    public void Build_NormalHourBesideAHighOne_BlendsThroughTheElevatedColor()
    {
        var buckets = Steady(30);
        buckets[0] = At(0, 30, critical: 1);
        var result = ThreatTrendSpark.Build(buckets, Now, Day)!;

        // Between the last two hours the gradient passes amber, never a straight teal-to-red mix.
        result.Stops.TakeLast(5).Select(s => s.Color).Should().Contain(ThreatTrendSpark.ElevatedColor);
    }

    [Theory]
    [InlineData(100, 0, 0, 0)]      // 2x normal: calm
    [InlineData(150, 0, 0, 1)]      // 3x: fully elevated
    [InlineData(300, 0, 0, 2)]      // 6x: fully high
    [InlineData(1000, 0, 0, 2)]     // capped
    [InlineData(50, 4, 0, 0)]       // a few High events: no change
    [InlineData(50, 5, 0, 1)]       // enough High events: elevated at normal volume
    [InlineData(50, 25, 0, 2)]      // many High events: high
    [InlineData(10, 0, 1, 2)]       // any Critical event: high
    [InlineData(150, 25, 0, 2)]     // the worse of volume and severity
    public void Heat_IsTheWorseOfVolumeAndSeverity(int count, int high, int critical, double expected)
    {
        ThreatTrendSpark.Heat(count, high, critical, normal: 50).Should().BeApproximately(expected, 1e-9);
    }

    [Fact]
    public void Heat_BetweenBands_Blends()
    {
        ThreatTrendSpark.Heat(125, 0, 0, normal: 50).Should().BeApproximately(0.5, 1e-9);
    }

    [Fact]
    public void ColorAt_HitsTheBandColorsAndBlendsBetween()
    {
        ThreatTrendSpark.ColorAt(0).Should().Be(ThreatTrendSpark.NormalColor);
        ThreatTrendSpark.ColorAt(1).Should().Be(ThreatTrendSpark.ElevatedColor);
        ThreatTrendSpark.ColorAt(2).Should().Be(ThreatTrendSpark.HighColor);
        ThreatTrendSpark.ColorAt(0.5).Should().Be("#899f56");
    }
}
