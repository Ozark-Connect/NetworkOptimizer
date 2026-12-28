using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.ApAgent;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ApAgent;

public class MeasuredHistoryPlanTests
{
    private const string Ap = "aa:bb:cc:dd:ee:01";
    private const string OtherAp = "aa:bb:cc:dd:ee:02";
    private static readonly DateTime To = new(2026, 1, 20, 11, 7, 0, DateTimeKind.Utc);
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    /// <summary>One row per window the client was held in, stamped as Flux does: the first at the range start.</summary>
    private static List<MonitoringInfluxClient.WifiClientPresence> Everywhere(MeasuredHistoryPlan plan, string ap = Ap)
    {
        var step = plan.PresenceWindow.Ticks;
        var rows = new List<MonitoringInfluxClient.WifiClientPresence>();
        for (var t = (plan.From - DateTime.UnixEpoch).Ticks / step * step; DateTime.UnixEpoch.AddTicks(t) < plan.To; t += step)
        {
            var at = DateTime.UnixEpoch.AddTicks(t);
            rows.Add(new(at < plan.From ? plan.From : at, ap, "5ghz", 10));
        }
        return rows;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(24)]
    [InlineData(48)]
    public void AShortRangeIsReadInFullWithNoGapOrOverlap(int hours)
    {
        var plan = MeasuredHistoryPlan.For(To.AddHours(-hours), To, FiveMinutes);

        var slices = plan.Reads(Everywhere(plan)).SelectMany(r => r.Slices).OrderBy(s => s.From).ToList();

        plan.IsPartial.Should().BeFalse();
        slices[0].From.Should().Be(To.AddHours(-hours));
        slices[^1].To.Should().Be(To);
        slices.Zip(slices.Skip(1)).Should().OnlyContain(p => p.First.To == p.Second.From);
    }

    [Theory]
    [InlineData(7, 15)]
    [InlineData(30, 60)]
    [InlineData(35, 70)]
    [InlineData(90, 180)]
    public void ALongRangeReadsOneMinutePerStrideAndStaysUnderTheCap(int days, int strideMinutes)
    {
        var plan = MeasuredHistoryPlan.For(To.AddDays(-days), To, Hour);

        var slices = plan.Reads(Everywhere(plan)).SelectMany(r => r.Slices).ToList();

        plan.IsPartial.Should().BeTrue();
        plan.PresenceWindow.Should().Be(TimeSpan.FromMinutes(strideMinutes));
        // The range is not on the stride, so it can touch one window more than it holds.
        slices.Count.Should().BeInRange(days * 24 * 60 / strideMinutes - 1, MeasuredHistoryPlan.MaxSlices + 1);
        slices.Should().OnlyContain(s => s.To - s.From <= TimeSpan.FromMinutes(1) && s.From >= plan.From && s.To <= plan.To);
        slices.Select(s => s.From).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(7, 60)]
    [InlineData(30, 60)]
    [InlineData(90, 60)]
    public void ALoadInTheFirstSecondOfAnHourAsksForNoEmptySlice(int days, int bucketMinutes)
    {
        var to = new DateTime(2026, 1, 20, 12, 0, 0, DateTimeKind.Utc).AddMilliseconds(549);
        var plan = MeasuredHistoryPlan.For(to.AddDays(-days), to, TimeSpan.FromMinutes(bucketMinutes));

        // The queries write whole seconds.
        static DateTime Sent(DateTime t) => t.AddTicks(-(t.Ticks % TimeSpan.TicksPerSecond));
        plan.Reads(Everywhere(plan)).SelectMany(r => r.Slices)
            .Concat(plan.FindInSlices()?.SelectMany(g => g) ?? [])
            .Select(x => Sent(x.To) - Sent(x.From))
            .Should().NotBeEmpty().And.OnlyContain(length => length > TimeSpan.Zero);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(35)]
    [InlineData(90)]
    public void ALongRangeLooksForTheClientInExactlyTheSlicesItReads(int days)
    {
        var plan = MeasuredHistoryPlan.For(To.AddDays(-days), To, Hour);

        var found = plan.FindInSlices()!.SelectMany(g => g).ToList();

        found.Should().Equal(plan.Reads(Everywhere(plan)).SelectMany(r => r.Slices));
        // A row found in a slice leads back to that slice.
        plan.Reads([new(found[5].From, Ap, "5ghz", 2)]).Single().Slices.Should().Equal(found[5]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(14)]
    public void AShorterRangeIsScannedWhole(int days) =>
        MeasuredHistoryPlan.For(To.AddDays(-days), To, days <= 2 ? FiveMinutes : Hour).FindInSlices().Should().BeNull();

    [Fact]
    public void AllTimeStartsAtTheOldestRowsWorthAskingFor()
    {
        MeasuredHistoryPlan.For(DateTime.MinValue, To, Hour).From.Should().Be(To - MeasuredHistoryPlan.MaxRange);
    }

    [Fact]
    public void ReadsOnlyTheRadiosThatHeldTheClientAndOnlyThen()
    {
        var plan = MeasuredHistoryPlan.For(To.AddHours(-24), To, FiveMinutes);
        var early = new DateTime(2026, 1, 19, 12, 0, 0, DateTimeKind.Utc);
        var late = new DateTime(2026, 1, 20, 6, 0, 0, DateTimeKind.Utc);

        var reads = plan.Reads(
        [
            new(early, Ap, "5ghz", 100),
            new(late, OtherAp, "6ghz", 100),
            new(late, OtherAp, "5ghz", 3),
        ]).ToList();

        // Newest first: when the time budget runs out, the oldest part is what is left to the console.
        reads.Should().HaveCount(2);
        reads[0].Radios.Should().BeEquivalentTo(new[] { (OtherAp, "6ghz"), (OtherAp, "5ghz") });
        reads[0].Slices.Should().Equal((late, To));
        reads[1].Radios.Should().Equal((Ap, "5ghz"));
        reads[1].Slices.Should().Equal((early, early.AddHours(6)));
    }

    [Fact]
    public void AClientNoRadioHeldCostsNoRawRead()
    {
        MeasuredHistoryPlan.For(To.AddHours(-24), To, FiveMinutes).Reads([]).Should().BeEmpty();
    }
}
