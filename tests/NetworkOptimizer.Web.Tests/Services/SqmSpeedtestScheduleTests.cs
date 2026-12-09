using FluentAssertions;
using NetworkOptimizer.Sqm.Models;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>Adaptive SQM's speed test schedule: per-test on/off, the evening test off by default on a metered WAN, and its data use.</summary>
public class SqmSpeedtestScheduleTests
{
    private static readonly List<WanInterfaceInfo> Wans =
    [
        new() { Name = "Fiber", Interface = "eth4", NetworkGroup = "WAN" },
        new() { Name = "Cellular", Interface = "gre1", NetworkGroup = "WAN3" },
        new() { Name = "Cable", Interface = "eth5", NetworkGroup = "WAN4" },
        new() { Name = "Satellite", Interface = "eth6", NetworkGroup = "WAN2" },
    ];

    private static readonly List<WanDataUsageConfig> Configs =
    [
        new() { WanKey = "WAN", Name = "Fiber", Enabled = true, DataCapGb = 0 },
        new() { WanKey = "wan3", Name = "Cellular", Enabled = true, DataCapGb = 15 },
        new() { WanKey = "WAN4", Name = "Cable", Enabled = true, DataCapGb = 1229 },
        new() { WanKey = "WAN2", Name = "Satellite", Enabled = false, DataCapGb = 50 },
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
    [InlineData(null, true, false)]   // a metered WAN: off by default
    [InlineData(true, true, true)]    // the user's choice wins
    [InlineData(false, false, false)]
    public void EveningRuns_UserChoiceElseOffWhenMetered(bool? choice, bool metered, bool runs)
    {
        SqmSpeedtestSchedule.EveningRuns(choice, metered).Should().Be(runs);
    }

    [Theory]
    [InlineData(ConnectionType.CellularHome, null, true)]   // Fixed LTE/5G, with or without a cap
    [InlineData(ConnectionType.DocsisCable, 15.0, true)]    // a metered cap
    [InlineData(ConnectionType.DocsisCable, null, false)]
    [InlineData(ConnectionType.Starlink, null, false)]
    public void IsMetered_CellularOrAMeteredCap(ConnectionType type, double? capGb, bool metered)
    {
        SqmSpeedtestSchedule.IsMetered(type, capGb).Should().Be(metered);
    }

    [Fact]
    public void MonthlyCalibrationGb_IsTheByteBudgetPerTestFor30Days()
    {
        SqmSpeedtestSchedule.MonthlyCalibrationGb(1).Should().Be(3);
        SqmSpeedtestSchedule.MonthlyCalibrationGb(2).Should().Be(6);
        SqmSpeedtestSchedule.ShareOfCap(6, 15).Should().Be(40);
    }

    [Fact]
    public void CapGb_MatchesTheWanByItsNetworkGroup()
    {
        SqmSpeedtestSchedule.CapGb("gre1", Wans, Configs).Should().Be(15);
        SqmSpeedtestSchedule.CapGb("eth4", Wans, Configs).Should().BeNull("a cap of 0 is no cap");
        SqmSpeedtestSchedule.CapGb("eth5", Wans, Configs).Should().BeNull("a cap of 1 TB or more is not metered");
        SqmSpeedtestSchedule.CapGb("eth6", Wans, Configs).Should().BeNull("Data Usage tracking is off for it");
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
