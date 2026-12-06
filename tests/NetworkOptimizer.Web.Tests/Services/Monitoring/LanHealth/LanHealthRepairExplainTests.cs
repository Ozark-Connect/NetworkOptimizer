using FluentAssertions;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.ApAgent;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;
using static NetworkOptimizer.Storage.Services.MonitoringInfluxClient;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>
/// What explains a mesh uplink's drop. A Re-pair Uplink press does. The AP's own "uplink came
/// back" event does not: it follows every drop, so a failing backhaul would explain itself.
/// </summary>
public class LanHealthRepairExplainTests
{
    private const string ApMac = "aa:bb:cc:00:00:03";
    private const string OtherMac = "aa:bb:cc:00:00:04";
    private static readonly DateTime Press = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    private static LanEventPoint Event(DateTime at, string type, string mac = ApMac) =>
        new(at, mac, type, "vwiresta4", null, null, "AP 1");

    /// <summary>A drop and its relink three seconds later, as the AP's kernel log reports them.</summary>
    private static List<LinkEvent> DropAt(DateTime at) =>
    [
        new(at, at.AddSeconds(1), LinkEventType.LinkDown, LinkSource.ApKernelLog, LinkSide.Downstream),
        new(at.AddSeconds(3), at.AddSeconds(4), LinkEventType.LinkUp, LinkSource.ApKernelLog, LinkSide.Downstream, SpeedMbps: 1000),
    ];

    private static LinkIncident AlignOne(DateTime dropAt, IReadOnlyList<ExplainWindow> windows) =>
        LinkEventAligner.Align(DropAt(dropAt), windows, [], new HashSet<string> { ApMac }).Should().ContainSingle().Subject;

    private static List<ExplainWindow> PressWindows(string mac = ApMac) =>
        LanHealthEngine.RepairWindows([Event(Press, MeshOptimizationService.RepairEventType, mac)]).ToList();

    [Fact]
    public void RepairWindows_APress_OpensAWindowForTheRun()
    {
        var window = LanHealthEngine.RepairWindows([Event(Press, MeshOptimizationService.RepairEventType, "AA-BB-CC-00-00-03")])
            .Should().ContainSingle().Subject;

        window.Reason.Should().Be(ExplainReason.RepairUplink);
        window.DeviceMac.Should().Be(ApMac);
        window.Start.Should().Be(Press);
        window.End.Should().Be(Press + LanHealthEngine.RepairUplinkRun);
    }

    [Fact]
    public void RepairWindows_TheApsOwnUplinkEvents_ExplainNothing()
    {
        // The firmware logs the uplink coming back after any drop: it is the symptom, not a cause.
        var events = new[]
        {
            Event(Press, ApAgentLinkEventSink.EventTypes.UplinkReconfigure),
            Event(Press.AddSeconds(-20), ApAgentLinkEventSink.EventTypes.UplinkLost),
            Event(Press, ApAgentLinkEventSink.EventTypes.LinkUp),
        };

        LanHealthEngine.RepairWindows(events).Should().BeEmpty();
    }

    [Fact]
    public void EvidenceStillReadsTheUplinkEvent_AndNowReadsThePress()
    {
        LanHealthEvidenceBuilder.EventTypes.Should().Contain(ApAgentLinkEventSink.EventTypes.UplinkReconfigure,
            "the link page still shows it as evidence");
        LanHealthEvidenceBuilder.EventTypes.Should().Contain(MeshOptimizationService.RepairEventType,
            "a press the roll-up never reads explains nothing");
    }

    [Fact]
    public void ADropBesideOnlyTheUplinkEvent_IsNotExplained()
    {
        // Version 28 explained this drop as a manual link reset from the event alone.
        var windows = LanHealthEngine.RepairWindows([Event(Press.AddSeconds(5), ApAgentLinkEventSink.EventTypes.UplinkReconfigure)]).ToList();

        AlignOne(Press, windows).IsExplained.Should().BeFalse();
    }

    [Theory]
    [InlineData(0)]     // the scan's own blip
    [InlineData(19)]    // the roam the scan starts
    [InlineData(150)]   // the rejoin after two and a half minutes dark
    [InlineData(299)]   // the last second the run and the aligner's margin cover
    public void ADropThatStartsDuringTheRun_IsExplainedByThePress(int secondsAfterPress)
    {
        var incident = AlignOne(Press.AddSeconds(secondsAfterPress), PressWindows());

        incident.Explained.Should().Be(ExplainReason.RepairUplink);
    }

    [Theory]
    [InlineData(-30)]   // the fault that made someone press the button
    [InlineData(-1)]
    [InlineData(301)]   // long after the run
    [InlineData(3600)]
    public void ADropThatStartsOutsideTheRun_IsNotExplained(int secondsAfterPress)
    {
        AlignOne(Press.AddSeconds(secondsAfterPress), PressWindows()).IsExplained.Should().BeFalse();
    }

    [Fact]
    public void APressOnAnotherAp_ExplainsNothingOnThisLink()
    {
        AlignOne(Press.AddSeconds(19), PressWindows(OtherMac)).IsExplained.Should().BeFalse();
    }

    [Fact]
    public void AStrongerCauseListedFirst_KeepsTheIncident()
    {
        // The first window that covers wins, and reboots are listed before a press.
        var reboot = new ExplainWindow(Press.AddMinutes(-1), Press.AddMinutes(5), ApMac, ExplainReason.DeviceRebooted, "PowerLoss");

        AlignOne(Press.AddSeconds(19), [reboot, .. PressWindows()]).Explained.Should().Be(ExplainReason.DeviceRebooted);
    }

    [Fact]
    public void StoredReasonValues_DoNotMove()
    {
        // Rolled hours store the reason as its number.
        ((int)ExplainReason.PortProfileChanged).Should().Be(0);
        ((int)ExplainReason.ManualLinkReset).Should().Be(1);
        ((int)ExplainReason.BackhaulChannelChange).Should().Be(9);
        ((int)ExplainReason.RepairUplink).Should().Be(10);
    }
}
