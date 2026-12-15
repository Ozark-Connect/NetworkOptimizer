using FluentAssertions;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class ThreatTrendSparkTests
{
    private static readonly DateTime Now = new(2026, 1, 10, 12, 20, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    private static ThreatTrendPoint At(int hoursAgo, int count) =>
        new() { Hour = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc).AddHours(-hoursAgo), Count = count };

    [Fact]
    public void Build_NoEvents_ReturnsNull()
    {
        ThreatTrendSpark.Build([], Now, Day).Should().BeNull();
    }

    [Fact]
    public void Build_FillsSkippedHoursWithZero_AndEndsOnTheCurrentHour()
    {
        var result = ThreatTrendSpark.Build([At(23, 7), At(0, 3)], Now, Day)!;

        result.Points.Should().HaveCount(24);
        result.Points[0].Time.Should().Be(new DateTime(2026, 1, 9, 13, 0, 0, DateTimeKind.Utc));
        result.Points[0].Value.Should().Be(7);
        result.Points[1].Value.Should().Be(0);
        result.Points[^1].Time.Should().Be(new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc));
        result.Current.Should().Be(3);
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
        var buckets = Enumerable.Range(0, 24).Select(h => At(h, 1)).ToList();

        ThreatTrendSpark.Build(buckets, Now, Day)!.Normal.Should().Be(ThreatTrendSpark.MinNormal);
    }

    [Fact]
    public void Build_SpikeOverHighMultiple_ReachesTheDangerStopBelowTheTop()
    {
        var buckets = Enumerable.Range(1, 23).Select(h => At(h, 30)).Append(At(0, 30 * 20)).ToList();
        var result = ThreatTrendSpark.Build(buckets, Now, Day)!;

        var danger = result.Stops[3];
        danger.Color.Should().Be("var(--danger-color)");
        danger.Position.Should().BeLessThan(100);
        result.Stops.Select(s => s.Position).Should().BeInAscendingOrder();
    }

    [Fact]
    public void Build_CalmDay_ScaleReachesTheWarningBand()
    {
        var buckets = Enumerable.Range(0, 24).Select(h => At(h, h % 2 == 0 ? 10 : 20)).ToList();
        var result = ThreatTrendSpark.Build(buckets, Now, Day)!;

        result.DomainHigh.Should().BeGreaterThanOrEqualTo(result.Normal * ThreatTrendSpark.ElevatedAt);
    }

    [Fact]
    public void Stops_FlatDay_StayInTheNormalColorAcrossTheChart()
    {
        // A domain that tops out under twice normal never reaches the warning band.
        var stops = ThreatTrendSpark.Stops(normal: 50, domainHigh: 80);

        stops[1].Position.Should().Be(100);
        stops.Select(s => s.Position).Should().BeInAscendingOrder();
    }

    [Theory]
    [InlineData(50, ThreatTrendSpark.NormalColor)]
    [InlineData(149, ThreatTrendSpark.NormalColor)]
    [InlineData(150, "var(--warning-color)")]
    [InlineData(300, "var(--danger-color)")]
    public void ColorFor_UsesTheLineBands(double count, string expected)
    {
        ThreatTrendSpark.ColorFor(count, normal: 50).Should().Be(expected);
    }
}
