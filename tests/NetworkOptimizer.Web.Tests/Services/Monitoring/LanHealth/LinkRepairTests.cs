using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Alerts.Models;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using NetworkOptimizer.Web.Tests.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>
/// A repair marked by resolving a Link Errors or Link Flapping alert: the finding reads Resolved only after a clean day
/// with the traffic its run would have erred in, says so when the faults outlive it, and the alert reopens only on a new one.
/// </summary>
public class LinkRepairTests
{
    private static readonly DateTime T0 = new(2026, 11, 21, 0, 0, 0, DateTimeKind.Utc);

    private static LinkRecord Fabric() => new()
    {
        Id = "l1", Kind = LinkKind.FabricWired, SpeedMbps = 10000, ClientsBehind = 10,
        Upstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:01", DeviceName = "Gateway", DeviceType = DeviceType.Gateway, PortIdx = 5 },
        Downstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:02", DeviceName = "Switch A", DeviceType = DeviceType.Switch },
    };

    private static LinkIncident Burst(int hour, double? load = null) => new()
    {
        Start = T0.AddHours(hour), End = T0.AddHours(hour).AddSeconds(30), Kind = IncidentKind.ErrorBurst, Count = 40,
        LoadDownBps = load, LoadUpBps = load,
    };

    private static LinkHourSample Hour(int i, double mean) => new(T0.AddHours(i), mean, null, mean, null, null, null, null, null, null);

    /// <summary>Bursts at hours 1, 3, 5, 7; a repair at hour 8; 48 hours of evidence with the given traffic per hour.</summary>
    private static (LinkEvidence Ev, List<LinkIncident> Bursts) Errored(Func<int, double> traffic, params int[] extraBursts)
    {
        var ev = new LinkEvidence
        {
            Link = Fabric(), From = T0, To = T0.AddHours(48),
            Upstream = new EndCounters { RxErrors = 0 },
            Downstream = new EndCounters { RxErrors = 40 * (4 + extraBursts.Length) },
            Hours = Enumerable.Range(0, 48).Select(i => Hour(i, traffic(i))).ToList(),
        };
        ev.Repairs = [new LinkRepair(T0.AddHours(8), "User1", LanHealthAlertEvaluator.Errors)];
        return (ev, new[] { 1, 3, 5, 7 }.Concat(extraBursts).Select(h => Burst(h)).ToList());
    }

    [Fact]
    public void LinkErrors_ReadResolved_AfterACleanDayWithTheTrafficItErredIn()
    {
        var (ev, bursts) = Errored(_ => 1e6);
        var f = LanHealthDetectors.StableLinkErrors(ev, bursts, FindingText.Utc)!;
        // 4 bursts over 7 hours of traffic: 5 expected by hour 17, so the 24 clean hours decide (hour 8 + 24).
        f.ClearedAt.Should().Be(T0.AddHours(32));
        f.Points.Should().Be(0);
        f.Severity.Should().Be(FindingSeverity.Info);
        f.Body.Should().Contain("\nRepaired: ");
    }

    [Fact]
    public void LinkErrors_StayOpen_WhenTheLinkSatIdleSinceTheRepair()
    {
        var (ev, bursts) = Errored(i => i <= 8 ? 1e6 : 0);
        var f = LanHealthDetectors.StableLinkErrors(ev, bursts, FindingText.Utc)!;
        f.ClearedAt.Should().BeNull("an idle link proves nothing");
        f.Body.Should().Contain("Repaired: ");
    }

    [Fact]
    public void LinkErrors_StayOpen_UntilTheRunWouldHaveShownFiveBursts()
    {
        // A tenth of the run's traffic since the repair: 24 clean hours carry about 1.4 expected bursts.
        var (ev, bursts) = Errored(i => i <= 8 ? 1e6 : 1e5);
        LanHealthDetectors.StableLinkErrors(ev, bursts, FindingText.Utc)!.ClearedAt.Should().BeNull();
    }

    [Fact]
    public void LinkErrors_ThatOutliveTheRepair_SaySo_AndStayOpen()
    {
        var (ev, bursts) = Errored(_ => 1e6, 12);
        var f = LanHealthDetectors.StableLinkErrors(ev, bursts, FindingText.Utc)!;
        f.ClearedAt.Should().BeNull();
        f.Body.Should().Contain("repair: still erroring").And.NotContain("Repaired: ");
        f.Points.Should().BeGreaterThan(0);
    }

    [Fact]
    public void LoadTiedErrors_CountOnlyHoursThatReachedTheirLoad()
    {
        // Every burst came at 1 Gbps in hours that peaked there; since the repair the link carried only light traffic.
        var (ev, _) = Errored(i => i <= 8 ? 1e9 : 1e6);
        var bursts = new[] { 1, 3, 5, 7 }.Select(h => Burst(h, 1e9)).ToList();
        LanHealthDetectors.StableLinkErrors(ev, bursts, FindingText.Utc)!.ClearedAt.Should().BeNull();
        // Heavy traffic since the repair counts, and clears it after the clean day.
        var (busy, _) = Errored(_ => 1e9);
        LanHealthDetectors.StableLinkErrors(busy, bursts, FindingText.Utc)!.ClearedAt.Should().Be(T0.AddHours(32));
    }

    [Fact]
    public void ARepairBeforeAnyIncident_IsNeitherAfterNorOutlived()
    {
        var (ev, bursts) = Errored(_ => 1e6);
        ev.Repairs = [new LinkRepair(T0, "User1", LanHealthAlertEvaluator.Errors)];
        var r = LanHealthDetectors.RepairOf(ev, bursts);
        r.After.Should().BeNull();
        r.Outlived.Should().NotBeNull("bursts came after it");
    }

    [Fact]
    public void AnHourWideBurst_DatesByWhenItsErrorsCame()
    {
        // Stored bursts span their hour: the errors at 7:18 came before a repair at 7:26, though the hour ends at 8:00.
        var (ev, bursts) = Errored(_ => 1e6);
        var hourWide = new LinkIncident { Start = T0.AddHours(7), End = T0.AddHours(8), ErrorsAt = T0.AddHours(7).AddMinutes(18), Kind = IncidentKind.ErrorBurst, Count = 40 };
        var run = bursts.Take(3).Append(hourWide).ToList();
        ev.Repairs = [new LinkRepair(T0.AddHours(7).AddMinutes(26), "User1", LanHealthAlertEvaluator.Errors)];
        var r = LanHealthDetectors.RepairOf(ev, run);
        r.After.Should().NotBeNull();
        r.Outlived.Should().BeNull();
    }

    // ---- The alert ----

    private static LinkHealth Health(DateTime? outlived, params LinkRepair[] repairs)
    {
        var l = new LinkHealth { Link = Fabric(), Score = 60, Repairs = repairs.ToList() };
        l.Findings.Add(new LinkFinding { LinkId = "l1", Class = "Link Errors", Title = "Link Errors: l1", Body = "body", Points = 10, FullPoints = 20, RepairOutlivedAt = outlived });
        return l;
    }

    private static LanHealthReport Report(LinkHealth l) => new() { Links = [l], Findings = l.Findings.ToList() };

    [Fact]
    public async Task ARepair_ClosesTheAlertQuietly_AndOnlyANewBurstReopensIt()
    {
        var bus = new CapturingBus();
        var e = new LanHealthAlertEvaluator(bus, NullLogger.Instance, "default", null);
        var now = new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);
        var none = new HashSet<string>();
        await e.EvaluateAsync(Report(Health(null)), none, now);
        await e.EvaluateAsync(Report(Health(null)), none, now.AddMinutes(6));
        bus.Published.Should().ContainSingle(a => a.EventType == LanHealthAlertEvaluator.Errors);
        bus.Published[0].Message.Should().EndWith("\n\n" + LanHealthAlertEvaluator.RepairHint);

        var repair = new LinkRepair(now.AddMinutes(10), "User1", LanHealthAlertEvaluator.Errors);
        await e.EvaluateAsync(Report(Health(null, repair)), none, now.AddMinutes(11));
        await e.EvaluateAsync(Report(Health(null, repair)), none, now.AddMinutes(20));
        bus.Published.Should().HaveCount(1, "the resolved alert closes with no recovery, and the old finding opens nothing");

        await e.EvaluateAsync(Report(Health(repair.At, repair)), none, now.AddMinutes(26));
        await e.EvaluateAsync(Report(Health(repair.At, repair)), none, now.AddMinutes(32));
        bus.Published.Should().HaveCount(2);
        bus.Published[1].EventType.Should().Be(LanHealthAlertEvaluator.Errors);
    }

    [Fact]
    public async Task MarkRepaired_LeavesTheOpenAlertToItsRecovery()
    {
        var bus = new CapturingBus();
        var e = new LanHealthAlertEvaluator(bus, NullLogger.Instance, "default", null);
        var now = new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);
        var none = new HashSet<string>();
        await e.EvaluateAsync(Report(Health(null)), none, now);
        await e.EvaluateAsync(Report(Health(null)), none, now.AddMinutes(6));
        bus.Published.Should().ContainSingle();

        // No alert was resolved, so the open one closes the usual way: Link Errors Cleared, sustained five minutes.
        var marked = new LinkRepair(now.AddMinutes(10), "User1", null);
        await e.EvaluateAsync(Report(Health(null, marked)), none, now.AddMinutes(11));
        await e.EvaluateAsync(Report(Health(null, marked)), none, now.AddMinutes(17));
        bus.Published.Should().HaveCount(2);
        bus.Published[1].EventType.Should().Be(LanHealthAlertEvaluator.ErrorsCleared);
    }

    [Fact]
    public void RepairMarks_RoundTrip_AndAnUnreadableValueReadsAsNone()
    {
        var at = new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);
        var json = System.Text.Json.JsonSerializer.Serialize(new List<LanHealthEngine.RepairMark> { new(at, "User1") });
        LanHealthEngine.ReadRepairMarks(json).Should().ContainSingle().Which.Should().Be(new LanHealthEngine.RepairMark(at, "User1"));
        LanHealthEngine.ReadRepairMarks("not json").Should().BeEmpty();
        LanHealthEngine.ReadRepairMarks(null).Should().BeEmpty();
    }

    // ---- The Resolve that marks it ----

    [Fact]
    public void OnlyLinkErrorsAndFlapping_MarkARepair()
    {
        AlertConfigService.MarksRepair(LanHealthAlertEvaluator.Errors).Should().BeTrue();
        AlertConfigService.MarksRepair(LanHealthAlertEvaluator.Flapping).Should().BeTrue();
        AlertConfigService.MarksRepair(LanHealthAlertEvaluator.SpeedDegraded).Should().BeFalse();
        AlertConfigService.MarksRepair(LanHealthAlertEvaluator.ErrorsCleared).Should().BeFalse();
    }

    [Fact]
    public void TheMarkedAlert_ReadsBackAsTheLinksRepair()
    {
        var at = new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Unspecified);
        var alert = new AlertHistoryEntry
        {
            EventType = LanHealthAlertEvaluator.Errors, ResolvedAt = at,
            ContextJson = AlertConfigService.WithRepairedBy("{\"link_id\":\"l1\",\"kind\":\"FabricWired\"}", "User1"),
        };
        var unmarked = new AlertHistoryEntry { EventType = LanHealthAlertEvaluator.Errors, ResolvedAt = at, ContextJson = "{\"link_id\":\"l2\"}" };
        var repairs = LanHealthEngine.LinkRepairs([alert, unmarked]);
        repairs.Keys.Should().BeEquivalentTo(["l1"]);
        repairs["l1"].Should().ContainSingle().Which.Should().Be(new LinkRepair(DateTime.SpecifyKind(at, DateTimeKind.Utc), "User1", LanHealthAlertEvaluator.Errors));
        AlertConfigService.WithRepairedBy("not json", "User1").Should().Be("{\"repaired_by\":\"User1\"}");
    }
}
