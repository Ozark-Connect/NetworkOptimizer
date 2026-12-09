using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>Adaptive SQM's speed test schedule: a WAN with a data cap runs the morning test only.</summary>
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
    public void Cron_ACappedWanRunsTheMorningTestOnly()
    {
        SqmSpeedtestSchedule.Cron(5, 52, 18, 18, capped: false).Should().Equal("52 5 * * *", "18 18 * * *");
        SqmSpeedtestSchedule.Cron(5, 52, 18, 18, capped: true).Should().Equal("52 5 * * *");
    }

    [Fact]
    public void CapGb_MatchesTheWanByItsNetworkGroup()
    {
        SqmSpeedtestSchedule.CapGb("gre1", Wans, Configs).Should().Be(15);
        SqmSpeedtestSchedule.CapGb("eth4", Wans, Configs).Should().BeNull("a cap of 0 is no cap");
        SqmSpeedtestSchedule.CapGb("eth9", Wans, Configs).Should().BeNull("an interface the console does not list");
        SqmSpeedtestSchedule.CapGb(null, Wans, Configs).Should().BeNull();
    }
}
