using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Alerts.Models;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using NetworkOptimizer.Web.Tests.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>LAN Health alerts: sustained both ways, one per loop, quiet for excluded or rollout links, recoveries paired.</summary>
public class LanHealthAlertTests
{
    private static readonly DateTime T0 = new(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);


    private static LinkHealth Link(string id, bool fabric = true, ExclusionLevel? exclusion = null, params string[] classes)
    {
        var l = new LinkHealth
        {
            Link = new LinkRecord
            {
                Id = id, Kind = fabric ? LinkKind.FabricWired : LinkKind.Access,
                Upstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:02", DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 3 },
                Downstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:03", DeviceName = "AP 1", DeviceType = DeviceType.AccessPoint },
            },
            Exclusion = exclusion,
            Score = 60,
        };
        foreach (var c in classes) l.Findings.Add(new LinkFinding { LinkId = id, Class = c, Title = $"{c}: {l.Link.Name}", Body = "body" });
        return l;
    }

    private static LanHealthReport Report(params LinkHealth[] links) => new() { Links = links.ToList(), Findings = links.SelectMany(l => l.Findings).ToList() };

    private static LanHealthAlertEvaluator Evaluator(CapturingBus bus, string slug = "default") => new(bus, NullLogger.Instance, slug, null);

    private static readonly IReadOnlySet<string> None = new HashSet<string>();

    [Fact]
    public async Task Flapping_OpensOnlyAfterItHoldsFiveMinutes_AndRecoversTheSameWay()
    {
        var bus = new CapturingBus();
        var e = Evaluator(bus);
        await e.EvaluateAsync(Report(Link("l1", classes: "Link Flapping")), None, T0);
        bus.Published.Should().BeEmpty();
        await e.EvaluateAsync(Report(Link("l1", classes: "Link Flapping")), None, T0.AddMinutes(6));
        bus.Published.Should().ContainSingle(a => a.EventType == LanHealthAlertEvaluator.Flapping);
        var opened = bus.Published[0];
        opened.Severity.Should().Be(AlertSeverity.Warning, "a fabric link");
        opened.SourceUrl.Should().Be("/monitoring?tab=lan-health&link=l1");
        opened.Context["link_id"].Should().Be("l1");

        await e.EvaluateAsync(Report(Link("l1")), None, T0.AddMinutes(10));
        await e.EvaluateAsync(Report(Link("l1")), None, T0.AddMinutes(16));
        bus.Published.Should().HaveCount(2);
        bus.Published[1].EventType.Should().Be(LanHealthAlertEvaluator.Stable);
        bus.Published[1].Title.Should().StartWith("Link Stable: ");
    }

    [Fact]
    public async Task Flapping_RecoversOnceItsFindingDecaysToNothing()
    {
        var bus = new CapturingBus();
        var e = Evaluator(bus);
        await e.EvaluateAsync(Report(Link("l1", classes: "Link Flapping")), None, T0);
        await e.EvaluateAsync(Report(Link("l1", classes: "Link Flapping")), None, T0.AddMinutes(6));
        bus.Published.Should().ContainSingle(a => a.EventType == LanHealthAlertEvaluator.Flapping);

        // The finding stays in the window, but 36 hours without a drop left it no points.
        LanHealthReport Decayed()
        {
            var l = Link("l1");
            l.Findings.Add(new LinkFinding { LinkId = "l1", Class = "Link Flapping", Title = "Link Flapping: l1", Body = "body", Points = 0, FullPoints = 20 });
            return Report(l);
        }
        await e.EvaluateAsync(Decayed(), None, T0.AddMinutes(10));
        await e.EvaluateAsync(Decayed(), None, T0.AddMinutes(16));
        bus.Published.Should().HaveCount(2);
        bus.Published[1].EventType.Should().Be(LanHealthAlertEvaluator.Stable);
    }

    [Fact]
    public async Task FlappingResolvedByHand_StillFlapping_IsNotRaisedAgainAfterRestart()
    {
        var bus = new CapturingBus();
        var stored = OpenAlertTestScope.Alert(LanHealthAlertEvaluator.Flapping, "aa:bb:cc:00:00:02",
            TimeSpan.FromHours(1), context: ("link_id", "l1")).Resolved();
        var e = new LanHealthAlertEvaluator(bus, NullLogger.Instance, "default", OpenAlertTestScope.With(stored));

        await e.EvaluateAsync(Report(Link("l1", classes: "Link Flapping")), None, T0);
        await e.EvaluateAsync(Report(Link("l1", classes: "Link Flapping")), None, T0.AddMinutes(6));

        bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task FlappingThatRecovered_ComesBackAfterRestart_IsRaised()
    {
        var bus = new CapturingBus();
        var opened = OpenAlertTestScope.Alert(LanHealthAlertEvaluator.Flapping, "aa:bb:cc:00:00:02",
            TimeSpan.FromHours(2), context: ("link_id", "l1")).Resolved();
        var recovered = OpenAlertTestScope.Alert(LanHealthAlertEvaluator.Stable, "aa:bb:cc:00:00:02",
            TimeSpan.FromHours(1), AlertSeverity.Info, ("link_id", "l1")).Resolved();
        var e = new LanHealthAlertEvaluator(bus, NullLogger.Instance, "default", OpenAlertTestScope.With(opened, recovered));

        await e.EvaluateAsync(Report(Link("l1", classes: "Link Flapping")), None, T0);
        await e.EvaluateAsync(Report(Link("l1", classes: "Link Flapping")), None, T0.AddMinutes(6));

        bus.Published.Should().ContainSingle(a => a.EventType == LanHealthAlertEvaluator.Flapping);
    }

    [Fact]
    public async Task AccessLinks_AlertAtInfo()
    {
        var bus = new CapturingBus();
        var e = Evaluator(bus);
        await e.EvaluateAsync(Report(Link("a", fabric: false, classes: "Link Errors")), None, T0);
        await e.EvaluateAsync(Report(Link("a", fabric: false, classes: "Link Errors")), None, T0.AddMinutes(6));
        bus.Published.Single().Severity.Should().Be(AlertSeverity.Info);
    }

    [Fact]
    public async Task AQuietFlappingFinding_OpensNoAlert_AnOrdinaryOneStillDoes()
    {
        LinkHealth Flapping(string id, bool quiet)
        {
            var l = Link(id, fabric: false);
            l.Findings.Add(new LinkFinding { LinkId = id, Class = "Link Flapping", Title = "Link Flapping: x", Body = "b", Detector = Detectors.LinkDrops, Quiet = quiet });
            return l;
        }
        var bus = new CapturingBus();
        var e = Evaluator(bus);
        var report = Report(Flapping("restarts", quiet: true), Flapping("flaps", quiet: false));
        await e.EvaluateAsync(report, None, T0);
        await e.EvaluateAsync(report, None, T0.AddMinutes(6));
        var a = bus.Published.Should().ContainSingle().Which;
        a.Context["link_id"].Should().Be("flaps");
        a.EventType.Should().Be(LanHealthAlertEvaluator.Flapping);
        a.Severity.Should().Be(AlertSeverity.Info);
    }

    [Fact]
    public async Task ALeafMeshLinkFlapping_OpensNoAlert_OneFeedingDevicesStillDoesAtWarning()
    {
        var now = T0;
        LinkHealth Mesh(LinkRecord link)
        {
            var ev = new LinkEvidence { Link = link, From = now.AddHours(-48), To = now };
            var l = new LinkHealth { Link = link, Score = 80 };
            l.Findings.Add(LanHealthDetectors.LinkDrops(ev, LanHealthTests.MeshRelinks(7, now), FindingText.Utc)!);
            return l;
        }
        var leaf = Mesh(LanHealthTests.MeshLink(1, 1, DeviceType.DeviceBridge));
        var trunk = Mesh(LanHealthTests.MeshLink(3, 12));
        var bus = new CapturingBus();
        var e = Evaluator(bus);
        await e.EvaluateAsync(Report(leaf, trunk), None, T0);
        await e.EvaluateAsync(Report(leaf, trunk), None, T0.AddMinutes(6));
        var a = bus.Published.Should().ContainSingle().Which;
        a.Context["link_id"].Should().Be(trunk.Link.Id);
        a.Severity.Should().Be(AlertSeverity.Warning);
    }

    [Fact]
    public async Task SpeedDegraded_AlertsOnAFabricSpeedOrDuplexFault_NotAnAccessClientsSlowerLink()
    {
        LinkHealth WithDetector(string id, bool fabric, int detector)
        {
            var l = Link(id, fabric);
            l.Findings.Add(new LinkFinding { LinkId = id, Class = "Link Speed Degraded", Title = "Link Speed Degraded: x", Body = "b", Detector = detector });
            return l;
        }
        var bus = new CapturingBus();
        var e = Evaluator(bus);
        var report = Report(WithDetector("f", true, Detectors.SpeedDownshift), WithDetector("a", false, Detectors.AccessDegraded));
        await e.EvaluateAsync(report, None, T0);
        await e.EvaluateAsync(report, None, T0.AddMinutes(6));
        bus.Published.Should().ContainSingle().Which.Context["link_id"].Should().Be("f");
    }

    [Fact]
    public async Task ExcludedOrRolloutLinks_StayQuiet()
    {
        var bus = new CapturingBus();
        var e = Evaluator(bus);
        var suppressed = new HashSet<string> { "r" };
        for (var m = 0; m <= 10; m += 5)
            await e.EvaluateAsync(Report(Link("x", exclusion: ExclusionLevel.MuteAlerts, classes: "Link Errors"), Link("r", classes: "Link Errors")), suppressed, T0.AddMinutes(m));
        bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task ALoop_IsOneAlert_NotOnePerStormingPort()
    {
        var bus = new CapturingBus();
        var e = Evaluator(bus);
        var a = Link("a", classes: "Broadcast Storm");
        var b = Link("b", classes: "Broadcast Storm");
        var report = Report(a, b);
        report.Findings.Add(new LinkFinding { LinkId = "a", Class = "Network Loop", Title = "Network Loop: 2 ports", Body = "loop" });
        a.Findings.Add(report.Findings[^1]);
        await e.EvaluateAsync(report, None, T0);
        await e.EvaluateAsync(report, None, T0.AddMinutes(6));
        bus.Published.Should().ContainSingle();
        bus.Published[0].Severity.Should().Be(AlertSeverity.Critical);
        bus.Published[0].Context["link_id"].Should().Be("a");
    }

    [Fact]
    public async Task AManagedSite_NamesItselfInTheTitle()
    {
        var bus = new CapturingBus();
        var e = Evaluator(bus, "branch-2");
        await e.EvaluateAsync(Report(Link("l1", classes: "Unusual Link Utilization")), None, T0);
        await e.EvaluateAsync(Report(Link("l1", classes: "Unusual Link Utilization")), None, T0.AddMinutes(6));
        var a = bus.Published.Single();
        a.Title.Should().EndWith(" (site branch-2)");
        a.Severity.Should().Be(AlertSeverity.Info);
    }

    [Fact]
    public void EveryAlertHasARecoveryPair() =>
        LanHealthAlertEvaluator.Pairs.Should().HaveCount(5).And.ContainKeys(
            LanHealthAlertEvaluator.Flapping, LanHealthAlertEvaluator.SpeedDegraded, LanHealthAlertEvaluator.Errors,
            LanHealthAlertEvaluator.Storm, LanHealthAlertEvaluator.Utilization);

    [Fact]
    public void DeviceStates_OnlyInBetweenStatesExplainDrops()
    {
        NetworkOptimizer.Storage.Services.MonitoringInfluxClient.LanEventPoint State(int min, string state) =>
            new(T0.AddMinutes(min), "aa:bb:cc:00:00:03", LanPortSnapshotRecorder.StateEventType, null, null, state, null);
        var w = LanHealthEngine.StateWindows([State(0, "Provisioning"), State(2, "Online"), State(10, "Offline"), State(20, "Online"), State(30, "Upgrading")], T0.AddHours(1)).ToList();
        w.Should().HaveCount(2, "Offline opens no window");
        w[0].Reason.Should().Be(ExplainReason.DeviceProvisioning);
        w[0].End.Should().Be(T0.AddMinutes(3));
        w[1].Reason.Should().Be(ExplainReason.DeviceUpgrading);
        w[1].End.Should().Be(T0.AddHours(1).AddMinutes(1), "still upgrading at the hour's end");
        LanHealthEngine.StateWindows([State(0, "Provisioning"), State(1, "Offline")], T0.AddHours(1)).Single().End
            .Should().Be(T0.AddMinutes(2), "going offline ends the provisioning stretch");
    }

    [Fact]
    public async Task AnOpenFlappingAlert_MarksTheDeviceBehindIt_UntilItRecovers()
    {
        var faults = new LanLinkFaults();
        var e = new LanHealthAlertEvaluator(new CapturingBus(), NullLogger.Instance, "default", null, faults);
        await e.EvaluateAsync(Report(Link("l1", classes: "Link Flapping")), None, T0);
        faults.Has("default", "aa:bb:cc:00:00:03").Should().BeFalse("not sustained yet");
        await e.EvaluateAsync(Report(Link("l1", classes: "Link Flapping")), None, T0.AddMinutes(6));
        faults.Has("default", "AA:BB:CC:00:00:03").Should().BeTrue();
        faults.Has("other-site", "aa:bb:cc:00:00:03").Should().BeFalse();
        await e.EvaluateAsync(Report(Link("l1")), None, T0.AddMinutes(10));
        await e.EvaluateAsync(Report(Link("l1")), None, T0.AddMinutes(16));
        faults.Has("default", "aa:bb:cc:00:00:03").Should().BeFalse("recovered");
    }

    private static NetworkOptimizer.Storage.Models.FirmwareRolloutStep Step(int id, string mac, DateTime back) =>
        new() { Id = id, DeviceMac = mac, DeviceName = "Switch A", FromVersion = "7.1.26.15869", ToVersion = "7.2.10.16000", BackAt = back };

    private static LinkHealth Troubled(DateTime onset, int detector = Detectors.LinkDrops, int clean = 14)
    {
        var l = Link("l1");
        l.Findings.Add(new LinkFinding { LinkId = "l1", Class = "Link Flapping", Title = "Link Flapping: x", Body = "b", Detector = detector });
        l.Onset = onset;
        l.CleanDaysBefore = clean;
        return l;
    }

    [Fact]
    public void UpgradeSuspect_IsAnUpgradeOfEitherEnd_ThatTheTroubleStartedAfter_WithinAWeek()
    {
        var steps = new[] { Step(1, "AA:BB:CC:00:00:02", T0.AddDays(-2)), Step(2, "aa:bb:cc:00:00:99", T0.AddDays(-1)) };
        LanHealthReportBuilder.UpgradeSuspectFor(Troubled(T0), steps)!.StepId.Should().Be(1, "the other step is not on this link");
        LanHealthReportBuilder.UpgradeSuspectFor(Troubled(T0.AddDays(-3)), steps).Should().BeNull("the trouble predates the upgrade");
        LanHealthReportBuilder.UpgradeSuspectFor(Troubled(T0.AddDays(6)), steps).Should().BeNull("more than a week after");
        LanHealthReportBuilder.UpgradeSuspectFor(Troubled(T0, Detectors.SpeedDownshift), steps).Should().BeNull("only drops and errors");
        LanHealthReportBuilder.UpgradeSuspectFor(Troubled(T0, clean: 2), steps).Should().BeNull("trouble 3 days before the onset is before the upgrade: not clean before");
        LanHealthReportBuilder.UpgradeSuspectFor(Troubled(T0, clean: 3), steps).Should().NotBeNull("clean a day before the upgrade");
    }

    private static LinkHealth RateDropped(DateTime? onset, string cls = RadioRateText.MloClass, DateTime? cleared = null)
    {
        var l = Link("l1");
        l.Findings.Add(new LinkFinding { LinkId = "l1", Class = cls, Title = $"{cls}: x", Body = "b", Detector = Detectors.MeshUplink, Onset = onset, ClearedAt = cleared });
        return l;
    }

    [Fact]
    public void UpgradeSuspect_IgnoresARateDropThatAlreadyCleared()
    {
        var steps = new[] { Step(1, "AA:BB:CC:00:00:02", T0.AddDays(-6)) };
        LanHealthReportBuilder.UpgradeSuspectFor(RateDropped(T0, cleared: T0.AddDays(1)), steps).Should().BeNull("nothing is left to roll back for");
    }

    [Fact]
    public void UpgradeSuspect_NamesTheUpgradeAMeshRateDropStartedAfter_WithItsDevice()
    {
        var steps = new[] { Step(1, "AA:BB:CC:00:00:02", T0.AddDays(-6)) };
        var u = LanHealthReportBuilder.UpgradeSuspectFor(RateDropped(T0), steps);
        u!.StepId.Should().Be(1, "a rate drop has no clean-days count: its onset already follows normal hours");
        u.DeviceMac.Should().Be("aa:bb:cc:00:00:02");
        LanHealthReportBuilder.UpgradeSuspectFor(RateDropped(T0.AddDays(-7)), steps).Should().BeNull("the drop predates the upgrade");
        LanHealthReportBuilder.UpgradeSuspectFor(RateDropped(T0.AddDays(2)), steps).Should().BeNull("more than a week after");
        LanHealthReportBuilder.UpgradeSuspectFor(RateDropped(null), steps).Should().BeNull("no onset, nothing to tie");
        LanHealthReportBuilder.UpgradeSuspectFor(RateDropped(T0, "Mesh Parent Change"), steps).Should().BeNull("only rate drops");
    }

    [Fact]
    public async Task AFaultAfterAnUpgrade_RaisesOneRegressionAlert_SayingPowerCycleFirst()
    {
        var bus = new CapturingBus();
        var e = Evaluator(bus);
        LinkHealth L() { var l = Troubled(T0); l.UpgradeSuspect = new UpgradeSuspect(1, "Switch A", "7.1.26.15869", "7.2.10.16000", T0.AddDays(-1)); return l; }
        await e.EvaluateAsync(Report(L()), None, T0);
        await e.EvaluateAsync(Report(L()), None, T0.AddMinutes(6));
        var r = bus.Published.Single(a => a.EventType == NetworkOptimizer.Web.Services.Firmware.RolloutAlerts.LinkRegression);
        r.Message.Should().Be("Switch A Port 3 to AP 1 started dropping after Switch A went from 7.1.26 to 7.2.10, and it was clean before. Power cycle Switch A first; if that doesn't help, roll back.");
        r.Severity.Should().Be(AlertSeverity.Warning);
        // Recovers and comes back: the same upgrade is not blamed twice.
        await e.EvaluateAsync(Report(Link("l1")), None, T0.AddMinutes(10));
        await e.EvaluateAsync(Report(Link("l1")), None, T0.AddMinutes(16));
        await e.EvaluateAsync(Report(L()), None, T0.AddMinutes(20));
        await e.EvaluateAsync(Report(L()), None, T0.AddMinutes(26));
        bus.Published.Count(a => a.EventType == NetworkOptimizer.Web.Services.Firmware.RolloutAlerts.LinkRegression).Should().Be(1);
    }

    // --- Link Speed Degraded: only a link that got better recovers --------------------------

    private static LanHealthReport SpeedReport(int? speed, params int[] detectors)
    {
        var l = new LinkHealth
        {
            Link = new LinkRecord
            {
                Id = "l1", Kind = LinkKind.FabricWired, SpeedMbps = speed,
                Upstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:02", DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 3 },
                Downstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:03", DeviceName = "AP 1", DeviceType = DeviceType.AccessPoint },
            },
        };
        foreach (var d in detectors)
            l.Findings.Add(new LinkFinding { LinkId = "l1", Class = "Link Speed Degraded", Title = "Link Speed Degraded: x", Body = "b", Detector = d });
        return Report(l);
    }

    /// <summary>Runs each report for ten minutes, and returns the recoveries published.</summary>
    private static async Task<List<AlertEvent>> SpeedRecoveries(LanHealthAlertEvaluator e, CapturingBus bus, params LanHealthReport[] reports)
    {
        var at = T0;
        foreach (var report in reports)
            for (var i = 0; i < 3; i++, at = at.AddMinutes(5))
                await e.EvaluateAsync(report, None, at);
        return bus.Published.Where(a => a.EventType == LanHealthAlertEvaluator.SpeedRecovered).ToList();
    }

    [Fact]
    public async Task SpeedDegraded_LinkFaster_Recovers()
    {
        var bus = new CapturingBus();
        (await SpeedRecoveries(Evaluator(bus), bus, SpeedReport(100, Detectors.SpeedDownshift), SpeedReport(1000))).Should().ContainSingle();
        bus.Published.Single(a => a.EventType == LanHealthAlertEvaluator.SpeedDegraded).Context["link_speed_mbps"].Should().Be("100");
    }

    [Fact]
    public async Task SpeedDegraded_FindingGoneAtTheSameSpeed_IsNotARecovery()
    {
        var bus = new CapturingBus();
        (await SpeedRecoveries(Evaluator(bus), bus, SpeedReport(1000, Detectors.SpeedDownshift), SpeedReport(1000))).Should().BeEmpty();
    }

    [Fact]
    public async Task SpeedDegraded_PartialClimb_ThenFindingGone_IsNotARecovery()
    {
        var bus = new CapturingBus();
        (await SpeedRecoveries(Evaluator(bus), bus, SpeedReport(100, Detectors.SpeedDownshift),
            SpeedReport(1000, Detectors.SpeedDownshift), SpeedReport(1000))).Should().BeEmpty();
    }

    [Fact]
    public async Task SpeedDegraded_LinkDown_IsNotARecovery_AndItsReturnAtSpeedIs()
    {
        var bus = new CapturingBus();
        var e = Evaluator(bus);
        (await SpeedRecoveries(e, bus, SpeedReport(100, Detectors.SpeedDownshift), SpeedReport(null))).Should().BeEmpty();
        var at = T0.AddHours(1);
        await e.EvaluateAsync(SpeedReport(1000), None, at);
        await e.EvaluateAsync(SpeedReport(1000), None, at.AddMinutes(6));
        bus.Published.Should().ContainSingle(a => a.EventType == LanHealthAlertEvaluator.SpeedRecovered);
    }

    /// <summary>A duplex fault or its late collisions end with the speed unchanged, and that is a recovery.</summary>
    [Theory]
    [InlineData(Detectors.DuplexMismatch)]
    [InlineData(Detectors.SpeedDownshift, Detectors.DuplexMismatch)]
    public async Task DuplexFaultGone_AtTheSameSpeed_Recovers(params int[] detectors)
    {
        var bus = new CapturingBus();
        (await SpeedRecoveries(Evaluator(bus), bus, SpeedReport(1000, detectors), SpeedReport(1000))).Should().ContainSingle();
    }

    [Theory]
    [InlineData("1000", Detectors.SpeedDownshift, false)]
    [InlineData("100", Detectors.SpeedDownshift, true)]
    [InlineData("1000", Detectors.DuplexMismatch, true)]
    [InlineData(null, Detectors.SpeedDownshift, true)]
    public async Task SpeedDegradedBeforeRestart_RecoversOnlyWhenTheLinkGotBetter(string? storedSpeed, int detector, bool recovers)
    {
        var bus = new CapturingBus();
        var context = new List<(string, string)> { ("link_id", "l1"), ("detector", detector.ToString()) };
        if (storedSpeed != null) context.Add(("link_speed_mbps", storedSpeed));
        var stored = OpenAlertTestScope.Alert(LanHealthAlertEvaluator.SpeedDegraded, "aa:bb:cc:00:00:02", TimeSpan.FromHours(1), context: context.ToArray());
        var e = new LanHealthAlertEvaluator(bus, NullLogger.Instance, "default", OpenAlertTestScope.With(stored));

        (await SpeedRecoveries(e, bus, SpeedReport(1000))).Should().HaveCount(recovers ? 1 : 0);
        bus.Published.Should().NotContain(a => a.EventType == LanHealthAlertEvaluator.SpeedDegraded);
    }
}
