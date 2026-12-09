using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>Adaptive SQM's speed test schedule: per-test on/off, and the evening test off by default on a capped WAN.</summary>
public class SqmSpeedtestScheduleTests
{
    private static readonly List<WanInterfaceInfo> Wans =
    [
        new() { Name = "Fiber", Interface = "eth4", NetworkGroup = "WAN" },
        new() { Name = "Cellular", Interface = "gre1", NetworkGroup = "WAN3" },
    ];

    private static readonly List<WanDataUsageConfig> Configs =
    [
        new() { WanKey = "WAN", Name = "Fiber", DataCapGb = 0 },
        new() { WanKey = "wan3", Name = "Cellular", DataCapGb = 15 },
    ];

    [Fact]
    public void Cron_OneEntryPerTestThatRuns()
    {
        SqmSpeedtestSchedule.Cron(5, 52, true, 18, 18, true).Should().Equal("52 5 * * *", "18 18 * * *");
        SqmSpeedtestSchedule.Cron(5, 52, true, 18, 18, false).Should().Equal("52 5 * * *");
        SqmSpeedtestSchedule.Cron(5, 52, false, 18, 18, true).Should().Equal("18 18 * * *");
        SqmSpeedtestSchedule.Cron(5, 52, false, 18, 18, false).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData(null, true, false)]   // a capped WAN: off by default
    [InlineData(true, true, true)]    // the user's choice wins over the cap
    [InlineData(false, false, false)]
    public void EveningRuns_UserChoiceElseOffWhenCapped(bool? choice, bool capped, bool runs)
    {
        SqmSpeedtestSchedule.EveningRuns(choice, capped).Should().Be(runs);
    }

    [Fact]
    public void CapGb_MatchesTheWanByItsNetworkGroup()
    {
        SqmSpeedtestSchedule.CapGb("gre1", Wans, Configs).Should().Be(15);
        SqmSpeedtestSchedule.CapGb("eth4", Wans, Configs).Should().BeNull("a cap of 0 is no cap");
        SqmSpeedtestSchedule.CapGb("eth9", Wans, Configs).Should().BeNull("an interface the console does not list");
        SqmSpeedtestSchedule.CapGb(null, Wans, Configs).Should().BeNull();
    }

    [Fact]
    public void ScheduledSpeedtestTimes_SkipsTestsTurnedOff_KeepsAnAutomaticEvening()
    {
        var wan = new SqmWanConfiguration { SpeedtestMorningHour = 6, SpeedtestEveningHour = 18, SpeedtestEveningMinute = 30 };
        wan.ScheduledSpeedtestTimes().Should().Equal((6, 0), (18, 30));

        wan.SpeedtestMorningEnabled = false;
        wan.SpeedtestEveningEnabled = false;
        wan.ScheduledSpeedtestTimes().Should().BeEmpty();
    }
}
