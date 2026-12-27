using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;
using static NetworkOptimizer.Storage.Services.MonitoringInfluxClient;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>
/// The hour's receive errors reach the aligner as one count, which it attaches to a drop in that hour. Raw readings take
/// back only what they prove came apart from the drop.
/// </summary>
public class LanHealthDropErrorsTests
{
    private const string GatewayMac = "aa:bb:cc:00:00:01";
    private const string SwitchMac = "aa:bb:cc:00:00:02";
    private static readonly DateTime Hour = new(2026, 1, 1, 19, 0, 0, DateTimeKind.Utc);
    private static readonly IReadOnlyDictionary<(string, string), int> NoNames = new Dictionary<(string, string), int>();

    private static LinkRecord Trunk(LinkKind kind = LinkKind.FabricWired) => new()
    {
        Id = $"{GatewayMac}|5-{SwitchMac}", Kind = kind, SpeedMbps = 10000, ClientsBehind = 1,
        Upstream = new LinkEnd { DeviceMac = GatewayMac, DeviceName = "Gateway", DeviceType = DeviceType.Gateway, PortIdx = 5, IfName = "eth4" },
        Downstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch", DeviceType = DeviceType.Switch, PortIdx = 9, IfName = "Port 9" },
    };

    private static DateTime T(double minute) => Hour.AddMinutes(minute);

    private static PortFieldStats Gw(double minute, double v) => LanHealthBurstLoad.Sample(T(minute), GatewayMac, "eth4", "eth4", InfluxFieldNames.PortRxErrors, v);

    private static PortFieldStats Sw(double minute, double v) => LanHealthBurstLoad.Sample(T(minute), SwitchMac, "Port 9", "9", "errors_in", v);

    private static LinkEvent Errors(LinkSide side, double count) => new(Hour, Hour.AddHours(1), LinkEventType.ErrorBurst,
        side == LinkSide.Upstream ? LinkSource.PortTableCounters : LinkSource.SnmpCounters, side, Count: count);

    /// <summary>The aligner's own output for a 20 s drop at 19:25 in an hour with errors at the ends given.</summary>
    private static List<LinkIncident> Aligned(double upErrors, double downErrors, IReadOnlyList<ExplainWindow>? explain = null, double dropMinute = 25)
    {
        List<LinkEvent> events =
        [
            new(T(dropMinute), T(dropMinute), LinkEventType.LinkDown, LinkSource.GatewaySwitchChip, LinkSide.Upstream),
            new(T(dropMinute).AddSeconds(5), T(dropMinute).AddSeconds(5), LinkEventType.LinkUp, LinkSource.GatewaySwitchChip, LinkSide.Upstream, SpeedMbps: 10000),
        ];
        if (upErrors > 0) events.Add(Errors(LinkSide.Upstream, upErrors));
        if (downErrors > 0) events.Add(Errors(LinkSide.Downstream, downErrors));
        return LinkEventAligner.Align(events, explain ?? [], [], new HashSet<string> { GatewayMac, SwitchMac });
    }

    private static bool Split(List<LinkIncident> incidents, List<PortFieldStats> samples, IReadOnlyList<ExplainWindow>? explain = null, LinkRecord? link = null) =>
        LanHealthDropErrors.Split(link ?? Trunk(), incidents, samples, explain ?? [], NoNames, Hour, Hour.AddHours(1));

    private static void NothingMoved(List<LinkIncident> incidents, double errors)
    {
        incidents.Should().ContainSingle();
        incidents[0].Kind.Should().Be(IncidentKind.Drop);
        incidents[0].AttachedErrors.Should().Be(errors);
    }

    [Fact]
    public void ErrorsBeforeTheDrop_AtBothEnds_BecomeTheirOwnBursts()
    {
        var incidents = Aligned(138, 148);
        incidents.Should().ContainSingle().Which.AttachedErrors.Should().Be(286, "the aligner attaches the whole hour");

        Split(incidents, [Gw(17, 0), Gw(18, 40), Gw(19, 132), Gw(22, 138), Gw(40, 138), Sw(16, 18), Sw(18, 45), Sw(19, 96), Sw(23, 166), Sw(40, 166)])
            .Should().BeTrue();

        var drop = incidents.Single(i => i.Kind == IncidentKind.Drop);
        drop.AttachedErrors.Should().Be(0);
        drop.DownSeconds.Should().Be(5);
        var bursts = incidents.Where(i => i.Kind == IncidentKind.ErrorBurst).ToList();
        bursts.Should().HaveCount(2);
        bursts.Single(b => LanHealthBurstLoad.SideOf(b) == LinkSide.Upstream).Count.Should().Be(138);
        bursts.Single(b => LanHealthBurstLoad.SideOf(b) == LinkSide.Downstream).Count.Should().Be(148);
        bursts.Should().OnlyContain(b => b.ErrorsAt == T(18));
    }

    [Theory]
    [InlineData(24.5, 25.2, "they rose across the drop")]
    [InlineData(23.8, 24.3, "a failing link errors in its last minute")]
    [InlineData(26.5, 27.4, "the port table shows them up to 90 s late")]
    [InlineData(20, 31, "the device was not polled around the drop")]
    [InlineData(25.5, 31, "the first reading after the drop came minutes later")]
    public void TheDropsOwnErrors_StayOnIt(double before, double at, string because)
    {
        var incidents = Aligned(0, 6);
        Split(incidents, [Sw(before, 2), Sw(at, 8), Sw(50, 8)]).Should().BeFalse(because);
        NothingMoved(incidents, 6);
    }

    [Fact]
    public void ErrorsLongAfterTheDrop_BecomeTheirOwnBurst()
    {
        var incidents = Aligned(0, 6);
        Split(incidents, [Sw(25, 2), Sw(40, 2), Sw(40.5, 8)]).Should().BeTrue();
        incidents.Single(i => i.Kind == IncidentKind.ErrorBurst).ErrorsAt.Should().Be(T(40.5));
    }

    [Fact]
    public void ErrorsBesideAndApart_AreSplit_AndNoneIsLost()
    {
        var incidents = Aligned(0, 10);
        Split(incidents, [Sw(5, 0), Sw(5.5, 7), Sw(24.9, 7), Sw(25.4, 10)]).Should().BeTrue();
        incidents.Single(i => i.Kind == IncidentKind.Drop).AttachedErrors.Should().Be(3);
        incidents.Single(i => i.Kind == IncidentKind.ErrorBurst).Count.Should().Be(7);
    }

    [Fact]
    public void ErrorsWithNoReadings_StayOnTheDrop()
    {
        var incidents = Aligned(0, 6);
        Split(incidents, []).Should().BeFalse();
        NothingMoved(incidents, 6);
    }

    [Fact]
    public void ErrorsTheReadingsAccountForOnlyPartly_LeaveTheRestOnTheDrop()
    {
        var incidents = Aligned(0, 10);
        Split(incidents, [Sw(5, 0), Sw(5.5, 4)]).Should().BeTrue();
        incidents.Single(i => i.Kind == IncidentKind.Drop).AttachedErrors.Should().Be(6);
    }

    [Fact]
    public void ACounterReset_LeavesTheDropItsShare()
    {
        // The hour counts only the 3 since the reset; the 50 before it never reached the drop.
        var incidents = Aligned(0, 3);
        Split(incidents, [Sw(5, 0), Sw(5.5, 50), Sw(25.1, 0), Sw(25.6, 3)]).Should().BeFalse();
        NothingMoved(incidents, 3);
    }

    [Fact]
    public void AnotherDropInTheHour_HoldsItsOwnErrors()
    {
        var incidents = Aligned(0, 6);
        incidents.Add(new LinkIncident { Start = T(50), End = T(50.1), Kind = IncidentKind.Drop });
        Split(incidents, [Sw(49.9, 0), Sw(50.3, 6)]).Should().BeFalse();
    }

    [Fact]
    public void ARelinkKnownOnlyToTheHour_ChangesNothing()
    {
        var relink = new LinkIncident { Start = Hour, End = Hour.AddHours(1), Kind = IncidentKind.Relink, AttachedErrors = 6 };
        relink.Events.Add(Errors(LinkSide.Downstream, 6));
        List<LinkIncident> incidents = [relink];
        Split(incidents, [Sw(5, 0), Sw(5.5, 6)]).Should().BeFalse();
        incidents.Should().ContainSingle().Which.AttachedErrors.Should().Be(6);
    }

    [Fact]
    public void AnExplainedDrop_KeepsErrorsInsideAnExplainedSpan_AndGivesUpTheRest()
    {
        List<ExplainWindow> reboot = [new(T(20), T(28), SwitchMac, ExplainReason.DeviceRebooted)];
        var inside = Aligned(0, 6, reboot);
        Split(inside, [Sw(21, 0), Sw(21.5, 6)], reboot).Should().BeFalse();
        inside.Should().ContainSingle().Which.IsExplained.Should().BeTrue();

        var outside = Aligned(0, 6, reboot);
        Split(outside, [Sw(5, 0), Sw(5.5, 6)], reboot).Should().BeTrue();
        outside.Single(i => i.Kind == IncidentKind.ErrorBurst).IsExplained.Should().BeFalse();
        outside.Single(i => i.Kind == IncidentKind.Drop).IsExplained.Should().BeTrue();
    }

    [Theory]
    [InlineData(LinkKind.Access)]
    [InlineData(LinkKind.FabricMesh)]
    [InlineData(LinkKind.FabricMeshMlo)]
    public void AClientsAccessPortAndAMeshBackhaul_AreLeftAlone(LinkKind kind)
    {
        var incidents = Aligned(6, 0);
        Split(incidents, [Gw(5, 0), Gw(5.5, 6)], link: Trunk(kind)).Should().BeFalse();
        NothingMoved(incidents, 6);
    }

    [Fact]
    public void ABurstSplitFromADrop_TakesItsLoadFromItsOwnReadings()
    {
        var incidents = Aligned(0, 10);
        List<PortFieldStats> errors = [Sw(24.9, 0), Sw(25.2, 3), Sw(50, 3), Sw(50.5, 10)];
        Split(incidents, errors).Should().BeTrue();
        var rises = LanHealthBurstLoad.Rises(Trunk(), LinkSide.Downstream, errors, NoNames);
        List<PortFieldStats> rates =
        [
            LanHealthBurstLoad.Sample(T(25), GatewayMac, "eth4", "eth4", "rate_out_bps", 9e9),
            LanHealthBurstLoad.Sample(T(50.2), GatewayMac, "eth4", "eth4", "rate_out_bps", 1e9),
        ];

        LanHealthBurstLoad.Attach(Trunk(), incidents, new Dictionary<LinkSide, List<LanHealthBurstLoad.Rise>> { [LinkSide.Downstream] = rises }, rates, NoNames);

        var burst = incidents.Single(i => i.Kind == IncidentKind.ErrorBurst);
        burst.ErrorsAt.Should().Be(T(50.5));
        burst.LoadDownBps.Should().Be(1e9);
    }
}
