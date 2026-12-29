using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.ApAgent;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;
using static NetworkOptimizer.Storage.Services.MonitoringInfluxClient;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

public class LanHealthTests
{
    private const string GatewayMac = "aa:bb:cc:00:00:01";
    private const string SwitchMac = "aa:bb:cc:00:00:02";
    private const string ApMac = "aa:bb:cc:00:00:03";
    private const string Target = "fabric-ap";

    private static LinkRecord ApLink(bool upstreamIsSwitch = false) => new()
    {
        Id = upstreamIsSwitch ? $"{SwitchMac}|5-{ApMac}|1" : $"{GatewayMac}|3-{ApMac}|1",
        Kind = LinkKind.FabricWired,
        Upstream = upstreamIsSwitch
            ? new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 5, PortName = "Port 5" }
            : new LinkEnd { DeviceMac = GatewayMac, DeviceName = "Gateway A", DeviceType = DeviceType.Gateway, PortIdx = 3, IfName = "eth2", PortName = "Port 3" },
        Downstream = new LinkEnd { DeviceMac = ApMac, DeviceName = "AP 1", DeviceType = DeviceType.AccessPoint, PortIdx = 1 },
        SpeedMbps = 2500,
        FullDuplex = true,
        ClientsBehind = 5,
        DevicesBehind = 1,
    };

    private static LanHealthEvidenceBuilder.HourInputs Inputs(DateTime hour, IEnumerable<DateTime> drops, IEnumerable<DateTime> probeCaught,
        IEnumerable<PortFieldStats>? ports = null) => new()
    {
        Hour = hour,
        Events = drops.SelectMany(t => new[]
        {
            new LanEventPoint(t, ApMac, ApAgentLinkEventSink.EventTypes.LinkDown, "eth0", null, null, null),
            new LanEventPoint(t.AddSeconds(3), ApMac, ApAgentLinkEventSink.EventTypes.LinkUp, "eth0", null, "2500", null),
        }).ToList(),
        Loss = probeCaught.Select(t => new ProbeLossPoint(t.AddSeconds(4), Target, 100)).ToList(),
        Probes = new Dictionary<string, (int, double, double?)> { [Target] = (720, 0.04, 0.4) },
        TargetDevices = new Dictionary<string, string> { [Target] = ApMac },
        Ports = (ports ?? [new PortFieldStats(hour, ApMac, "eth0", "eth0", "oper_status", 1, 1, 1, 1, null)]).ToList(),
    };

    private static (Dictionary<string, LinkRecord>, Dictionary<string, HashSet<string>>) Tree(LinkRecord link) =>
        (new() { [ApMac] = link }, new() { [ApMac] = [ApMac] });

    [Fact]
    public void ReferenceReplay_AllDropsFound_OneIncidentEach_CoverageMatches()
    {
        // 30 drops of about 3 s over nine days; the probe catches 26, SNMP link state catches none.
        var link = ApLink();
        var (downstream, subtree) = Tree(link);
        var start = new DateTime(2026, 1, 13, 1, 23, 0, DateTimeKind.Utc);
        var drops = Enumerable.Range(0, 30).Select(i => start.AddMinutes(i * 431)).ToList();
        var missed = drops.Where((_, i) => i % 8 == 3).Take(4).ToHashSet();
        var incidents = new List<LinkIncident>();
        var rows = new List<NetworkOptimizer.Storage.Models.LanHealthLinkHour>();
        foreach (var hour in drops.Select(d => LanHealthEngine.FloorHour(d)).Distinct())
        {
            var inHour = drops.Where(d => LanHealthEngine.FloorHour(d) == hour).ToList();
            var built = LanHealthEvidenceBuilder.BuildHour(link, Inputs(hour, inHour, inHour.Where(d => !missed.Contains(d))), downstream, subtree, 1);
            incidents.AddRange(built.Incidents);
            rows.Add(built.Row);
        }

        incidents.Where(i => i.Kind == IncidentKind.Drop).Should().HaveCount(30);
        incidents.Should().OnlyContain(i => i.Kind == IncidentKind.Drop);
        incidents.Should().OnlyContain(i => i.DownSeconds == 3);
        var coverage = LanHealthReportBuilder.CoverageFromRows(rows).ToDictionary(c => c.Source);
        coverage[LinkSource.ApKernelLog].Should().Match<SourceCoverage>(c => c.Caught == 30 && c.Total == 30);
        coverage[LinkSource.FabricProbe].Should().Match<SourceCoverage>(c => c.Caught == 26 && c.Total == 30);
        coverage[LinkSource.SnmpOperStatus].Should().Match<SourceCoverage>(c => c.Caught == 0 && c.Total == 30);
    }

    [Fact]
    public void ReferenceReplay_FindingNamesTheSignature()
    {
        var link = ApLink();
        var now = new DateTime(2026, 1, 22, 0, 0, 0, DateTimeKind.Utc);
        var incidents = Enumerable.Range(0, 10).Select(i =>
        {
            var t = now.AddHours(-40 + i * 4);
            var inc = new LinkIncident { Start = t, End = t.AddSeconds(3), Kind = IncidentKind.Drop, SpeedAfterMbps = 2500 };
            inc.Events.Add(new LinkEvent(t, t, LinkEventType.LinkDown, LinkSource.ApKernelLog, LinkSide.Downstream));
            inc.Events.Add(new LinkEvent(t.AddSeconds(3), t.AddSeconds(3), LinkEventType.LinkUp, LinkSource.ApKernelLog, LinkSide.Downstream, SpeedMbps: 2500));
            return inc;
        }).ToList();
        var ev = new LinkEvidence
        {
            Link = link, From = now.AddHours(-48), To = now, HistoryDays = 14,
            Upstream = new EndCounters { ErrorsBlind = true },
            Downstream = new EndCounters { RxErrors = 15 },
        };
        var f = LanHealthDetectors.LinkDrops(ev, incidents, FindingText.Utc)!;
        f.Title.Should().Be("Link Flapping: Gateway A Port 3 to AP 1");
        f.Body.Should().StartWith("Drops: 10 in 48h, about 3 seconds each\nRenegotiates: 2.5 Gbps every time\n");
        f.Body.Should().Contain("(none in the 14 days before)");
        f.Body.Should().EndWith("\nErrors: AP 1 side only");
        f.Chips.Should().Contain("Short link drops").And.Contain("Fabric · 5 clients behind it");
        f.Points.Should().BeGreaterThan(0);
    }

    [Fact]
    public void LinkDownCount_Present_CountsDropsAndCovers()
    {
        var link = ApLink(upstreamIsSwitch: true);
        var (downstream, subtree) = Tree(link);
        var hour = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var ports = new[]
        {
            new PortFieldStats(hour, SwitchMac, "Port 5", "pt:5", "link_down_count", 10, 13, 10, 13, null),
            new PortFieldStats(hour, SwitchMac, "Port 5", "pt:5", "pt_rx_errors", 0, 0, 0, 0, null),
        };
        var built = LanHealthEvidenceBuilder.BuildHour(link, Inputs(hour, [], [], ports), downstream, subtree, 1);

        built.Incidents.Should().ContainSingle(i => i.Kind == IncidentKind.Relink && i.Count == 3);
        built.Row.Relinks.Should().Be(3);
        built.Row.UpLinkDownCount.Should().Be(13);
        built.Evidence.Observers.Should().Contain(o => o.Source == LinkSource.SwitchLinkDownCount && o.Observing.Count == 1);
    }

    [Fact]
    public void LinkDownCount_Missing_IsNotReported_NeverZeroDrops_FallsBackToOtherSources()
    {
        // A Flex Mini-class switch: port counters present, no link_down_count.
        var link = ApLink(upstreamIsSwitch: true);
        var (downstream, subtree) = Tree(link);
        var hour = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var ports = new[]
        {
            new PortFieldStats(hour, SwitchMac, "Port 5", "pt:5", "pt_rx_errors", 0, 0, 0, 0, null),
            new PortFieldStats(hour, ApMac, "eth0", "eth0", "last_change", 100, 900, 100, 900, null),
        };
        var drops = new[] { hour.AddMinutes(10), hour.AddMinutes(40) };
        var built = LanHealthEvidenceBuilder.BuildHour(link, Inputs(hour, drops, drops, ports), downstream, subtree, 1);

        built.Row.UpLinkDownCount.Should().BeNull();
        var coverage = LanHealthReportBuilder.CoverageFromRows([built.Row]).ToDictionary(c => c.Source);
        coverage[LinkSource.SwitchLinkDownCount].Observing.Should().BeFalse();
        coverage[LinkSource.SwitchLinkDownCount].Total.Should().Be(0);
        // The drops still come from the far end's kernel log and the probes, and ifLastChange confirms them.
        built.Incidents.Where(i => i.Kind == IncidentKind.Drop).Should().HaveCount(2);
        built.Incidents.Should().NotContain(i => i.Kind == IncidentKind.Relink);
        built.Incidents.Should().Contain(i => i.SeenBy.Contains(LinkSource.SnmpLastChange));
        coverage[LinkSource.ApKernelLog].Caught.Should().Be(2);
    }

    [Fact]
    public void Aligner_DownThenUpMinutesLater_IsOneOutageWithItsDowntime()
    {
        var t = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var events = new List<LinkEvent>
        {
            new(t, t.AddSeconds(1), LinkEventType.LinkDown, LinkSource.ApKernelLog, LinkSide.Downstream),
            new(t.AddSeconds(150), t.AddSeconds(151), LinkEventType.LinkUp, LinkSource.ApKernelLog, LinkSide.Downstream, SpeedMbps: 1000),
        };

        var incidents = LinkEventAligner.Align(events, [], [], new HashSet<string> { ApMac });

        incidents.Should().ContainSingle();
        incidents[0].Kind.Should().Be(IncidentKind.Outage);
        incidents[0].DownSeconds.Should().BeApproximately(150, 1);
    }

    [Fact]
    public void Aligner_ErrorsAfterDropAttach_AndRebootExplains()
    {
        var t = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var events = new List<LinkEvent>
        {
            new(t, t.AddSeconds(1), LinkEventType.LinkDown, LinkSource.ApKernelLog, LinkSide.Downstream),
            new(t.AddSeconds(3), t.AddSeconds(4), LinkEventType.LinkUp, LinkSource.ApKernelLog, LinkSide.Downstream, SpeedMbps: 1000),
            new(t.AddSeconds(5), t.AddSeconds(30), LinkEventType.ErrorBurst, LinkSource.ApCrcCounter, LinkSide.Downstream, Count: 2),
        };
        var incidents = LinkEventAligner.Align(events, [], [], new HashSet<string> { ApMac });
        incidents.Should().ContainSingle();
        incidents[0].Kind.Should().Be(IncidentKind.Drop);
        incidents[0].AttachedErrors.Should().Be(2);

        var explained = LinkEventAligner.Align(events, [new ExplainWindow(t.AddMinutes(-1), t.AddMinutes(2), ApMac, ExplainReason.DeviceRebooted)],
            [], new HashSet<string> { ApMac });
        explained[0].Explained.Should().Be(ExplainReason.DeviceRebooted);
    }

    [Fact]
    public void AccessPort_IdleHour_DropsAreSleep()
    {
        var link = new LinkRecord
        {
            Id = $"{SwitchMac}|7-access", Kind = LinkKind.Access,
            Upstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 7 },
            Downstream = new LinkEnd { DeviceMac = "", DeviceName = "PC", IsUniFi = false },
        };
        var hour = new DateTime(2026, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var ports = new[]
        {
            new PortFieldStats(hour, SwitchMac, "Port 7", "pt:7", "link_down_count", 50, 52, 50, 52, null),
            new PortFieldStats(hour, SwitchMac, "Port 7", "7", "rate_in_bps", 0, 0, 0, 100, 50),
            new PortFieldStats(hour, SwitchMac, "Port 7", "7", "rate_out_bps", 0, 0, 0, 100, 50),
        };
        var built = LanHealthEvidenceBuilder.BuildHour(link, new LanHealthEvidenceBuilder.HourInputs { Hour = hour, Ports = ports },
            new Dictionary<string, LinkRecord>(), new Dictionary<string, HashSet<string>>(), 1);
        built.Incidents.Should().OnlyContain(i => i.Explained == ExplainReason.DeviceAsleep);
        built.Row.DropsExplained.Should().Be(2);
    }

    /// <summary>
    /// <paramref name="relinks"/> relinks in an hour, seen by link_down_count, ifLastChange and ifOperStatus; the port was down for
    /// <paramref name="downShare"/> of it.
    /// </summary>
    private static LanHealthEvidenceBuilder.LinkHour OneRelinkHour(double downShare, int relinks = 1, bool alwaysOn = false)
    {
        var link = new LinkRecord
        {
            Id = $"{SwitchMac}|7-access", Kind = LinkKind.Access, AlwaysOnClient = alwaysOn,
            Upstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 7 },
            Downstream = new LinkEnd { DeviceMac = "", DeviceName = "PC", IsUniFi = false },
        };
        var hour = new DateTime(2026, 1, 1, 7, 0, 0, DateTimeKind.Utc);
        var ports = new[]
        {
            new PortFieldStats(hour, SwitchMac, "Port 7", "pt:7", "link_down_count", 127, 127 + relinks, 127, 127 + relinks, null),
            new PortFieldStats(hour, SwitchMac, "Port 7", "0/7", "last_change", 215_993_300, 216_505_900, 215_993_300, 216_505_900, null),
            new PortFieldStats(hour, SwitchMac, "Port 7", "0/7", "oper_status", 1, 1, 1, 2, 1 + downShare),
            // Busy hours either side of the sleep: the idle-traffic check does not apply.
            new PortFieldStats(hour, SwitchMac, "Port 7", "0/7", "rate_in_bps", 0, 0, 0, 5_000_000, 18_000),
            new PortFieldStats(hour, SwitchMac, "Port 7", "0/7", "rate_out_bps", 0, 0, 0, 50_000_000, 540_000),
        };
        return LanHealthEvidenceBuilder.BuildHour(link, new LanHealthEvidenceBuilder.HourInputs { Hour = hour, Ports = ports },
            new Dictionary<string, LinkRecord>(), new Dictionary<string, HashSet<string>>(), 1);
    }

    [Fact]
    public void AccessPort_ThreeCountersOneRelink_IsOneIncident()
    {
        // Down for about 10 s: a real relink, not sleep, and counted once however many counters saw it.
        var built = OneRelinkHour(10.0 / 3600);
        built.Incidents.Should().ContainSingle(i => i.Kind == IncidentKind.Relink && i.Count == 1 && i.Explained == null);
        built.Incidents.Single().SeenBy.Should().BeEquivalentTo([LinkSource.SwitchLinkDownCount, LinkSource.SnmpLastChange, LinkSource.SnmpOperStatus]);
        built.Row.Relinks.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Aligner_CountersThatDisagree_CountTheMostAnyOneSaw(bool biggerFirst)
    {
        var from = new DateTime(2026, 1, 1, 7, 0, 0, DateTimeKind.Utc);
        var downCount = new LinkEvent(from, from.AddHours(1), LinkEventType.Relink, LinkSource.SwitchLinkDownCount, LinkSide.Upstream, Count: 3);
        var lastChange = new LinkEvent(from, from.AddHours(1), LinkEventType.Relink, LinkSource.SnmpLastChange, LinkSide.Upstream);
        var incidents = LinkEventAligner.Align(biggerFirst ? [downCount, lastChange] : [lastChange, downCount], [], [], new HashSet<string> { SwitchMac });
        incidents.Where(i => i.Kind == IncidentKind.Relink).Sum(i => i.Count).Should().Be(3);
    }

    [Fact]
    public void Aligner_PreciseDropAndCounters_AreOneDrop()
    {
        var t = new DateTime(2026, 1, 1, 7, 20, 0, DateTimeKind.Utc);
        var hour = new DateTime(2026, 1, 1, 7, 0, 0, DateTimeKind.Utc);
        var events = new List<LinkEvent>
        {
            new(t, t.AddSeconds(1), LinkEventType.LinkDown, LinkSource.ApKernelLog, LinkSide.Downstream),
            new(t.AddSeconds(3), t.AddSeconds(4), LinkEventType.LinkUp, LinkSource.ApKernelLog, LinkSide.Downstream, SpeedMbps: 1000),
            new(hour, hour.AddHours(1), LinkEventType.Relink, LinkSource.SwitchLinkDownCount, LinkSide.Upstream),
            new(hour, hour.AddHours(1), LinkEventType.Relink, LinkSource.SnmpLastChange, LinkSide.Upstream),
        };
        var incidents = LinkEventAligner.Align(events, [], [], new HashSet<string> { ApMac });
        incidents.Should().ContainSingle().Which.Kind.Should().Be(IncidentKind.Drop);
    }

    [Fact]
    public void AccessPort_DownForMinutesInsideTheHour_IsSleep()
    {
        // A PC asleep 16 minutes, down and back up inside one hour.
        var built = OneRelinkHour(16.0 / 60);
        built.Incidents.Should().ContainSingle().Which.Explained.Should().Be(ExplainReason.DeviceAsleep);
        built.Row.Relinks.Should().Be(0);
        built.Row.DropsExplained.Should().Be(1);
    }

    [Fact]
    public void AlwaysOnClient_DownForMinutes_IsNotSleep()
    {
        // A server down 16 minutes is a fault, not a nap.
        var built = OneRelinkHour(16.0 / 60, alwaysOn: true);
        built.Incidents.Should().ContainSingle(i => i.Kind == IncidentKind.Relink && i.Explained == null);
        built.Row.Relinks.Should().Be(1);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void AlwaysOnClient_IdleOrTenHundredRelink_IsNotSleep(bool alwaysOn, bool explained)
    {
        var link = new LinkRecord
        {
            Id = $"{SwitchMac}|7-access", Kind = LinkKind.Access, AlwaysOnClient = alwaysOn,
            Upstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 7 },
            Downstream = new LinkEnd { DeviceMac = "", DeviceName = "NAS", IsUniFi = false },
        };
        var hour = new DateTime(2026, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var idle = new[]
        {
            new PortFieldStats(hour, SwitchMac, "Port 7", "pt:7", "link_down_count", 50, 52, 50, 52, null),
            new PortFieldStats(hour, SwitchMac, "Port 7", "7", "rate_in_bps", 0, 0, 0, 100, 50),
            new PortFieldStats(hour, SwitchMac, "Port 7", "7", "rate_out_bps", 0, 0, 0, 100, 50),
        };
        var downshift = new[]
        {
            new PortFieldStats(hour, SwitchMac, "Port 7", "pt:7", "link_down_count", 50, 51, 50, 51, null),
            new PortFieldStats(hour, SwitchMac, "Port 7", "pt:7", NetworkOptimizer.Storage.Services.InfluxFieldNames.LinkSpeedMbps, 1000, 1000, 100, 1000, null),
            new PortFieldStats(hour, SwitchMac, "Port 7", "7", "rate_in_bps", 0, 0, 0, 50_000_000, 5_000_000),
            new PortFieldStats(hour, SwitchMac, "Port 7", "7", "rate_out_bps", 0, 0, 0, 50_000_000, 5_000_000),
        };
        foreach (var ports in new[] { idle, downshift })
        {
            var built = LanHealthEvidenceBuilder.BuildHour(link, new LanHealthEvidenceBuilder.HourInputs { Hour = hour, Ports = ports },
                new Dictionary<string, LinkRecord>(), new Dictionary<string, HashSet<string>>(), 1);
            built.Incidents.Where(i => i.Kind is IncidentKind.Relink or IncidentKind.Drop)
                .Should().NotBeEmpty().And.OnlyContain(i => (i.Explained == ExplainReason.DeviceAsleep) == explained);
        }
    }

    private static LinkEvent Chip(DateTime hour, int minute, int second, bool up, int? speed = null) =>
        new(hour.AddMinutes(minute).AddSeconds(second - 3), hour.AddMinutes(minute).AddSeconds(second),
            up ? LinkEventType.LinkUp : LinkEventType.LinkDown, LinkSource.GatewaySwitchChip, LinkSide.Upstream, SpeedMbps: speed);

    [Fact]
    public void ChipShowsSleep_ConsoleWakingAndSleepingAgain_IsSleep()
    {
        // A game console on a gateway port: down since before the hour, wakes, renegotiates once, sleeps again.
        var h = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        LanHealthEvidenceBuilder.ChipShowsSleep(
            [Chip(h, 43, 31, true, 1000), Chip(h, 43, 34, false), Chip(h, 43, 37, true, 1000), Chip(h, 47, 34, false)], h, h.AddHours(1))
            .Should().BeTrue();
    }

    [Fact]
    public void ChipShowsSleep_WakeOnLanLowPowerLink_IsSleep()
    {
        var h = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        LanHealthEvidenceBuilder.ChipShowsSleep(
            [Chip(h, 11, 23, false), Chip(h, 11, 26, true, 10), Chip(h, 11, 32, false), Chip(h, 11, 35, true, 2500)], h, h.AddHours(1))
            .Should().BeTrue();
    }

    [Theory]
    [InlineData(10, 13)]   // a 3 s flap inside the hour
    [InlineData(0, 1)]     // a flap across the hour's start: up 1 s in
    [InlineData(59, 59)]   // down 1 s before the hour's end
    public void ChipShowsSleep_SecondsLongFlap_IsNotSleep(int downSecond, int upSecond)
    {
        var h = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        List<LinkEvent> events = downSecond == 0
            ? [Chip(h, 0, upSecond, true, 2500)]
            : downSecond == 59 ? [Chip(h, 59, 59, false)] : [Chip(h, 20, downSecond, false), Chip(h, 20, upSecond, true, 2500)];
        LanHealthEvidenceBuilder.ChipShowsSleep(events, h, h.AddHours(1)).Should().BeFalse();
    }

    [Fact]
    public void NeverSleeps_CoversServersCamerasAndHubs_NotPcs()
    {
        LanHealthEvidenceBuilder.NeverSleeps(NetworkOptimizer.Core.Enums.ClientDeviceCategory.Server).Should().BeTrue();
        LanHealthEvidenceBuilder.NeverSleeps(NetworkOptimizer.Core.Enums.ClientDeviceCategory.NAS).Should().BeTrue();
        LanHealthEvidenceBuilder.NeverSleeps(NetworkOptimizer.Core.Enums.ClientDeviceCategory.Camera).Should().BeTrue();
        LanHealthEvidenceBuilder.NeverSleeps(NetworkOptimizer.Core.Enums.ClientDeviceCategory.Unknown).Should().BeFalse();
    }

    [Theory]
    [InlineData("Ubiquiti Inc", true)]
    [InlineData("Ubiquiti Networks Inc.", true)]
    [InlineData("Intel Corporate", false)]
    [InlineData(null, false)]
    public void UbiquitiOui_IsAlwaysOn(string? oui, bool expected) => LanHealthEvidenceBuilder.IsUbiquitiOui(oui).Should().Be(expected);

    [Fact]
    public void AccessPort_ManyShortFlapsAddingUpToMinutes_AreNotSleep()
    {
        // Ten flaps of 15 s: 150 s down in the hour, but seconds each.
        var built = OneRelinkHour(150.0 / 3600, relinks: 10);
        built.Incidents.Should().NotContain(i => i.Explained == ExplainReason.DeviceAsleep);
        built.Row.Relinks.Should().Be(10);
    }

    [Theory]
    [InlineData(1048623, 1000)]
    [InlineData(1048687, 2500)]
    [InlineData(1049064, 10000)]
    [InlineData(1057056, 25000)]
    public void SpeedCaps_DecodeTheFastestSpeed(long caps, int max) => PortSpeedCaps.MaxMbps(caps).Should().Be(max);

    [Fact]
    public void SpeedResolver_FollowsTheTrustRules()
    {
        LinkSpeedResolver.Negotiated(isGatewayPort: true, consoleMbps: 2500, snmpBps: 10_000_000_000).Should().Be(2500);
        LinkSpeedResolver.Negotiated(isGatewayPort: true, consoleMbps: null, snmpBps: 10_000_000_000).Should().BeNull();
        LinkSpeedResolver.Negotiated(isGatewayPort: false, consoleMbps: 1000, snmpBps: 100_000_000).Should().Be(100);
        LinkSpeedResolver.Negotiated(isGatewayPort: true, consoleMbps: 0, snmpBps: 1_000_000_000, isWan: true).Should().Be(1000);
        LinkSpeedResolver.WiredLink(2500, 1000, downstreamIsGateway: false).Should().Be(1000);
        LinkSpeedResolver.WiredLink(2500, 1000, downstreamIsGateway: true).Should().Be(2500);
    }

    [Theory]
    [InlineData("br0", true, false)]
    [InlineData("wgsrv1", true, false)]
    [InlineData("gre1", true, false)]
    [InlineData("ifbeth4", true, false)]
    [InlineData("eth2.100", true, false)]
    [InlineData("ppp0", true, false)]
    [InlineData("eth2", true, true)]
    public void OnlyRealLanPortsScore(string ifName, bool inPortTable, bool scored)
    {
        // Bridges, VPN, GRE, IFB, PPPoE and Wi-Fi never appear in a port table; a VLAN sub-interface is refused by name.
        var port = inPortTable && !ifName.StartsWith("eth2.", StringComparison.Ordinal) && ifName.StartsWith("eth", StringComparison.Ordinal)
            ? new SwitchPort { PortIdx = 3, IfName = ifName } : null;
        if (ifName == "eth2.100") port = new SwitchPort { PortIdx = 3, IfName = "eth2" };
        LanHealthPorts.IsScored(port, ifName, isGateway: true).Should().Be(scored);
    }

    [Fact]
    public void WanPort_IsNotScored() =>
        LanHealthPorts.IsScored(new SwitchPort { PortIdx = 5, IfName = "eth4", IsUplink = true }, "eth4", isGateway: true).Should().BeFalse();

    [Fact]
    public void PortTableFields_TolerateOddTypes()
    {
        const string json = """
            {"port_idx": 3, "link_down_count": "15", "rx_errors": "", "stp_state": 4, "stp_role": true,
             "poe_class": 4, "poe_current": 61.0, "speed_caps": "1048623", "stp_state_change_count": {"change_count": 1},
             "lacp_state": "none", "last_connection": {"mac": 123, "connected_at": "1766591870"}}
            """;
        var port = System.Text.Json.JsonSerializer.Deserialize<SwitchPort>(json)!;
        port.LinkDownCount.Should().Be(15);
        port.RxErrors.Should().BeNull("an empty string is not reported, never 0");
        port.StpState.Should().Be("4");
        port.PoeClass.Should().Be("4");
        port.StpStateChangeCount.Should().ContainSingle().Which.ChangeCount.Should().Be(1, "a lone object is one entry");
        port.LacpState.Should().BeNull();
        port.LastConnection!.ConnectedAt.Should().Be(1766591870);
        PortSpeedCaps.MaxMbps(port.SpeedCaps).Should().Be(1000);
    }

    [Fact]
    public void JumboMismatch_OnlyWhereBothDevicesHaveTheSetting()
    {
        LinkHealth Health(bool downHasSetting) => new()
        {
            Link = new LinkRecord
            {
                Id = "l", Kind = LinkKind.FabricWired,
                Upstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 5, HasJumboSetting = true },
                Downstream = new LinkEnd { DeviceMac = ApMac, DeviceName = "Device B", DeviceType = DeviceType.AccessPoint, PortIdx = 1, HasJumboSetting = downHasSetting },
                UpstreamPort = new PortConfig { Jumbo = true },
                DownstreamPort = new PortConfig { Jumbo = false },
            },
        };
        // Today's APs report no jumboframe_enabled; one that gains the setting is compared like a switch.
        LanSiteDetectors.MtuOnPath(new SiteEvidence { Links = [Health(false)] }).Should().BeEmpty();
        LanSiteDetectors.MtuOnPath(new SiteEvidence { Links = [Health(true)] }).Should().ContainSingle();

        // Config Optimizer's "disabled on this device" result becomes the link finding's cause and fix.
        var cause = new NetworkOptimizer.Diagnostics.Models.PerformanceIssue
        {
            Title = "Jumbo Frames Disabled on Device B", Description = "Device B is off the global setting.",
            Recommendation = "Turn it on for Device B.", DeviceName = "Device B",
        };
        var f = LanSiteDetectors.MtuOnPath(new SiteEvidence { Links = [Health(true)] },
            new Dictionary<string, NetworkOptimizer.Diagnostics.Models.PerformanceIssue> { ["Device B"] = cause }).Single();
        f.Body.Should().EndWith("Device B is off the global setting. Turn it on for Device B.");
    }

    [Fact]
    public void UnusualUtilization_IgnoresCounterSpikes_NeedsSustainedMean()
    {
        var link = ApLink();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var baseline = Enumerable.Range(0, 48).Select(i => new LinkHourSample(start.AddHours(i), 1e8, 1e8, 5e7, 5e7, null, null, null, null, null)).ToList();
        LinkEvidence Ev(LinkHourSample hour) => new() { Link = link, From = start.AddDays(3), To = start.AddDays(3).AddHours(1), Hours = [hour], BaselineHours = baseline };
        var t = start.AddDays(3);
        // A counter jump: one sample above the link's speed in an otherwise quiet hour.
        LanHealthDetectors.UnusualUtilization(Ev(new LinkHourSample(t, 2.9e9, 1e8, 6e7, 5e7, null, null, null, null, null)), FindingText.Utc).Should().BeNull();
        // A busy peak with a quiet mean is not sustained load.
        LanHealthDetectors.UnusualUtilization(Ev(new LinkHourSample(t, 2.4e9, 1e8, 3e8, 5e7, null, null, null, null, null)), FindingText.Utc).Should().BeNull();
        // Sustained: the hour's mean is over half the link and far above its normal.
        LanHealthDetectors.UnusualUtilization(Ev(new LinkHourSample(t, 2.4e9, 1e8, 1.6e9, 5e7, null, null, null, null, null)), FindingText.Utc).Should().NotBeNull();
        // Saturated, with 2 s poll jitter reading 1.4x the link in one sample: still sustained load.
        LanHealthDetectors.UnusualUtilization(Ev(new LinkHourSample(t, 3.5e9, 1e8, 2.3e9, 5e7, null, null, null, null, null)), FindingText.Utc).Should().NotBeNull();
    }

    private static LinkHourSample RateHour(double maxBps, double meanBps) =>
        new(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), maxBps, 1e6, meanBps, 1e6, null, null, null, null, null);

    [Theory]
    [InlineData(3.5e9, 2.25e9, 0.9)]   // line rate with a 1.4x jitter sample: the mean, not 0
    [InlineData(2.9e9, 6e7, 0.024)]    // one relink spike in a quiet hour: the mean stays quiet
    [InlineData(2.4e9, 3e8, 0.12)]     // a busy peak, a quiet mean
    [InlineData(2.6e9, 2.6e9, 1.0)]    // a mean up to 5% over the link is capped at 100%
    [InlineData(3.6e9, 3.6e9, 0.0)]    // a mean well over the link was carried at another speed
    public void Utilization_IsTheMean_NeverZeroedByThePeak(double maxBps, double meanBps, double expected) =>
        LanHealthDetectors.Utilization(ApLink(), RateHour(maxBps, meanBps)).Should().BeApproximately(expected, 0.001);

    [Fact]
    public void Utilization_TheBusierDirection_Counts()
    {
        var h = new LinkHourSample(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 1e6, 3e9, 1e6, 2e9, null, null, null, null, null);
        LanHealthDetectors.Utilization(ApLink(), h).Should().BeApproximately(0.8, 0.001);
    }

    [Fact]
    public void Utilization_WithNoLinkSpeed_IsZero() =>
        LanHealthDetectors.Utilization(new LinkRecord { Id = "x", Upstream = ApLink().Upstream, Downstream = ApLink().Downstream }, RateHour(2e9, 1e9)).Should().Be(0);

    [Fact]
    public void Discards_ReportedOnlyAboveTheCalibratedNormalAndTheLinksBaseline()
    {
        var link = ApLink(); // gateway port egressing to an AP: up to ~515 per million is normal
        LinkEvidence Ev(double discards, double baselineRate) => new()
        {
            Link = link,
            Upstream = new EndCounters { TxDiscards = discards, TxPackets = 100_000_000 },
            BaselineHours = [new LinkHourSample(DateTime.UtcNow.AddDays(-2), null, null, null, null, null, null, null, baselineRate * 100, null, 100_000_000)],
        };
        LanHealthDetectors.Discards(Ev(51_500, 400), []).Should().BeNull("515 per million is normal into an AP");
        LanHealthDetectors.Discards(Ev(200_000, 1_500), []).Should().BeNull("2000 per million is not well above this link's own 1500");
        LanHealthDetectors.Discards(Ev(200_000, 300), []).Should().NotBeNull();
    }

    [Fact]
    public void ChangeDetail_DescribesActorObjectAndFields()
    {
        ChangeDetail.Describe(ChangeDetail.Format("Admin", "Port Profile AP Uplink: Link Speed, Flow Control, and 5 more"))
            .Should().Be("Change by Admin: Port Profile AP Uplink (Link Speed, Flow Control, and 5 more)");
        ChangeDetail.Describe(ChangeDetail.Format(null, "Device Switch A")).Should().Be("Change: Device Switch A");
    }

    [Fact]
    public void PortSwapStep_NamesTheDeviceThatMoves()
    {
        var link = new LinkRecord
        {
            Id = "l", Kind = LinkKind.FabricWired, SwapNeighbor = "AP 2",
            Upstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Gateway A", DeviceType = DeviceType.Gateway, PortIdx = 3 },
            Downstream = new LinkEnd { DeviceMac = ApMac, DeviceName = "AP 1", DeviceType = DeviceType.AccessPoint, PortIdx = 1 },
        };
        LanHealthDetectors.PortSwapStep(link, 3).Should().Be(
            "Swap the cables in Port 3 and Port 2 on Gateway A (AP 2 moves to Port 3). If the drops stay on Port 3, it's the gateway port. If they follow AP 1, it's the AP or its cable.");
    }
    [Fact]
    public void ChronicSince_ReachesBackUntilAThreeDayGap()
    {
        NetworkOptimizer.Storage.Models.LanHealthLinkHour Hour(DateTime h, int drops) => new() { LinkId = "l", HourStart = h, Drops = drops };
        var now = new DateTime(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc);
        var window = new[] { Hour(now.AddHours(-10), 2) };
        var baseline = new[]
        {
            Hour(now.AddDays(-12), 1),            // more than 3 days before the next: a separate run
            Hour(now.AddDays(-7), 1),
            Hour(now.AddDays(-5), 1),
            Hour(now.AddDays(-3), 0),
            Hour(now.AddDays(-2), 1),
        };
        LanHealthReportBuilder.ChronicSince(window, baseline).Should().Be(now.AddDays(-7));
        // The current run is the last drop alone: 38 quiet hours separate it from the one before.
        LanHealthReportBuilder.TroubleSince(window, baseline).Should().Be(now.AddHours(-10));
        LanHealthReportBuilder.CleanDaysBefore(window, baseline).Should().Be(1);
    }

    private static NetworkOptimizer.Storage.Models.LanHealthLinkHour RunHour(DateTime h, int drops = 0, double errors = 0) =>
        new() { LinkId = "l", HourStart = h, Drops = drops, ErrorBursts = errors };

    [Fact]
    public void TroubleSince_ResetsAfterADayOfQuiet()
    {
        var now = new DateTime(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc);
        LanHealthReportBuilder.TroubleSince([RunHour(now.AddHours(-40), drops: 1), RunHour(now.AddHours(-10), drops: 2)], [])
            .Should().Be(now.AddHours(-10));
        // 23 quiet hours between them: still one run.
        LanHealthReportBuilder.TroubleSince([RunHour(now.AddHours(-34), drops: 1), RunHour(now.AddHours(-10), drops: 2)], [])
            .Should().Be(now.AddHours(-34));
    }

    [Fact]
    public void TroubleSince_ElevenHourGaps_StayOneRun()
    {
        // A chronic AP flap: a drop about every 11 hours for three days, across the window and its baseline.
        var now = new DateTime(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc);
        var hours = Enumerable.Range(0, 7).Select(i => RunHour(now.AddHours(-2 - 11 * i), drops: 1)).ToList();
        var window = hours.Where(h => h.HourStart >= now.AddHours(-48)).ToList();
        var baseline = hours.Except(window).ToList();
        LanHealthReportBuilder.TroubleSince(window, baseline).Should().Be(now.AddHours(-68));
    }

    [Fact]
    public void TroubleSince_AnErrorBurstStartsARun_AndLinkErrorsCountsTheRunOnly()
    {
        // One error 44 hours ago, then a 26-error burst: two unrelated events, the second the current one.
        var now = new DateTime(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc);
        var rows = new[] { RunHour(now.AddHours(-44), errors: 1), RunHour(now.AddHours(-3), errors: 26) };
        var since = LanHealthReportBuilder.TroubleSince(rows, []);
        since.Should().Be(now.AddHours(-3));

        LinkIncident Burst(DateTime t, double n) => new() { Start = t, End = t.AddMinutes(5), Kind = IncidentKind.ErrorBurst, Count = n };
        var ev = new LinkEvidence
        {
            Link = ApLink(), From = now.AddHours(-48), To = now, TroubleSince = since,
            Upstream = new EndCounters { RxErrors = 27, RxPackets = 9_000_000 }, Downstream = new EndCounters { RxErrors = 0, RxPackets = 9_000_000 },
        };
        var f = LanHealthDetectors.StableLinkErrors(ev, [Burst(now.AddHours(-44), 1), Burst(now.AddHours(-3), 26)], FindingText.Utc)!;
        f.Body.Should().StartWith("26 receive errors in 48h");
        f.Onset.Should().Be(now.AddHours(-3));
    }

    [Theory]
    // 26 errors in 18M packets: about 1.4 per million, a cable-grade rate.
    [InlineData(18_000_000L, true)]
    // 26 errors in 900M packets: 0.029 per million, within the 10GBASE-T bit error rate.
    [InlineData(900_000_000L, false)]
    public void LinkErrors_PointAtTheCable_OnlyAtACableGradeRate(long packetsPerEnd, bool cable)
    {
        var now = new DateTime(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc);
        var ev = new LinkEvidence
        {
            Link = ApLink(), From = now.AddHours(-48), To = now,
            Upstream = new EndCounters { RxErrors = 26, RxPackets = packetsPerEnd / 2 }, Downstream = new EndCounters { RxErrors = 0, RxPackets = packetsPerEnd / 2 },
        };
        var burst = new LinkIncident { Start = now.AddHours(-3), End = now.AddHours(-3).AddMinutes(5), Kind = IncidentKind.ErrorBurst, Count = 26 };

        var body = LanHealthDetectors.StableLinkErrors(ev, [burst], FindingText.Utc)!.Body;

        if (cable)
            body.Should().EndWith("Check the cable, terminations, and keystones.");
        else
            body.Should().Contain("At this rate the cable is an unlikely cause").And.NotContain("keystones");
    }

    [Theory]
    // 12 errors in 3B packets: 0.004 per million, inside a 1e-12 bit error rate.
    [InlineData(3_000_000_000L, false)]
    // 12 errors in 900M packets: 0.013 per million, just past it.
    [InlineData(900_000_000L, true)]
    public void LinkErrors_WithinSpecRate_IsNothing_EvenPastThePerDayFloor(long packets, bool finding)
    {
        var now = new DateTime(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc);
        var ev = new LinkEvidence
        {
            Link = ApLink(), From = now.AddHours(-48), To = now,
            Upstream = new EndCounters { RxErrors = 12, RxPackets = packets / 2 }, Downstream = new EndCounters { RxErrors = 0, RxPackets = packets / 2 },
        };
        var burst = new LinkIncident { Start = now.AddHours(-3), End = now.AddHours(-3).AddMinutes(5), Kind = IncidentKind.ErrorBurst, Count = 12 };

        var f = LanHealthDetectors.StableLinkErrors(ev, [burst], FindingText.Utc);

        (f != null).Should().Be(finding, "12 in 48h is 6 a day, past the floor; only the rate decides");
    }

    [Fact]
    public void LinkDrops_OnsetIsTheCurrentRun_DurationWeightKeepsTheChronicStart()
    {
        var link = ApLink();
        var now = new DateTime(2026, 1, 22, 0, 0, 0, DateTimeKind.Utc);
        var drops = Enumerable.Range(0, 4).Select(i => new LinkIncident { Start = now.AddHours(-4 + i), End = now.AddHours(-4 + i).AddSeconds(3), Kind = IncidentKind.Drop })
            .Append(new LinkIncident { Start = now.AddHours(-45), End = now.AddHours(-45).AddSeconds(3), Kind = IncidentKind.Drop }).ToList();
        LinkEvidence Ev(DateTime? chronic) => new() { Link = link, From = now.AddHours(-48), To = now, TroubleSince = now.AddHours(-4), ChronicSince = chronic };
        var recent = LanHealthDetectors.LinkDrops(Ev(now.AddHours(-45)), drops, FindingText.Utc)!;
        recent.Onset.Should().Be(now.AddHours(-4));
        var chronic = LanHealthDetectors.LinkDrops(Ev(now.AddDays(-14)), drops, FindingText.Utc)!;
        chronic.Onset.Should().Be(now.AddHours(-4));
        chronic.Points.Should().BeGreaterThan(recent.Points);
    }
    [Fact]
    public void Detectors_SkipWiredChecksOnMeshLinks()
    {
        var link = new LinkRecord
        {
            Id = "m", Kind = LinkKind.FabricMeshMlo, SpeedMbps = 6200,
            Upstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "AP 2", DeviceType = DeviceType.AccessPoint },
            Downstream = new LinkEnd { DeviceMac = ApMac, DeviceName = "AP 1", DeviceType = DeviceType.AccessPoint },
        };
        var ev = new LinkEvidence { Link = link, UsualSpeedMbps = 6700, From = DateTime.UtcNow.AddHours(-48), To = DateTime.UtcNow };
        LanHealthDetectors.Run(ev, [], FindingText.Utc).Should().NotContain(f => f.Detector == Detectors.SpeedDownshift);
    }

    [Fact]
    public void HiddenSwitch_SkipsAServerPort()
    {
        var link = new LinkRecord
        {
            Id = "a", Kind = LinkKind.Access, ServerOnPort = true,
            Upstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 10 },
            Downstream = new LinkEnd { DeviceName = "Hypervisor", IsUniFi = false },
            UpstreamPort = new PortConfig { MacTableCount = 7 },
        };
        LanHealthDetectors.HiddenSwitch(new LinkEvidence { Link = link }).Should().BeNull();
    }
    [Fact]
    public void AccessDegraded_IgnoresBusyHoursAtFullSpeed()
    {
        var link = new LinkRecord
        {
            Id = "a", Kind = LinkKind.Access, SpeedMbps = 10,
            Upstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Gateway A", DeviceType = DeviceType.Gateway, PortIdx = 2 },
            Downstream = new LinkEnd { DeviceName = "PC", IsUniFi = false },
        };
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        LinkHourSample Hour(int h, double bps) => new(t0.AddHours(h), bps, bps, bps, bps, null, null, null, null, null);
        // Busy while awake at 2.5G, idle once it dropped to 10M (asleep): no finding.
        var sleeping = new LinkEvidence
        {
            Link = link, UsualSpeedMbps = 2500,
            Hours = [Hour(0, 5e7), Hour(1, 5e7), Hour(2, 1e3), Hour(3, 1e3)],
            Speeds = [new SpeedReading(t0, 2500, true, LinkSource.PortTableState), new SpeedReading(t0.AddHours(2), 10, true, LinkSource.PortTableState)],
        };
        LanHealthDetectors.AccessDegraded(sleeping).Should().BeNull();
        // Busy at 10M for two hours: degraded.
        var degraded = new LinkEvidence
        {
            Link = link, UsualSpeedMbps = 2500,
            Hours = [Hour(0, 5e7), Hour(2, 5e6), Hour(3, 5e6)],
            Speeds = [new SpeedReading(t0, 2500, true, LinkSource.PortTableState), new SpeedReading(t0.AddHours(2), 10, true, LinkSource.PortTableState)],
        };
        LanHealthDetectors.AccessDegraded(degraded).Should().NotBeNull();
    }
    private const string OldClient = "00:11:22:33:44:01", NewClient = "00:11:22:33:44:02";

    private static LinkRecord SwappedPort(string name = "Console", string? mac = NewClient) => new()
    {
        Id = $"{SwitchMac}|5-access", Kind = LinkKind.Access, SpeedMbps = 1000, ClientMac = mac,
        Upstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 5 },
        Downstream = new LinkEnd { DeviceName = name, IsUniFi = false },
    };

    /// <summary>A 2.5G desktop for ten hours, swapped for a 1G console: the swap hour still peaked at 2.5G.</summary>
    private static List<NetworkOptimizer.Storage.Models.LanHealthLinkHour> SwapHours(string? oldMac = OldClient, string oldName = "Switch A Port 5 to Desktop")
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var link = SwappedPort();
        NetworkOptimizer.Storage.Models.LanHealthLinkHour Row(int h, string name, string? mac, int min, int max) => new()
        {
            LinkId = link.Id, HourStart = t0.AddHours(h), Kind = (int)LinkKind.Access, Name = name, ClientMac = mac,
            SpeedMinMbps = min, SpeedMaxMbps = max, MeanInBps = 5e6, MeanOutBps = 5e6,
        };
        return Enumerable.Range(0, 10).Select(h => Row(h, oldName, oldMac, 2500, 2500))
            .Append(Row(10, link.Name, NewClient, 1000, 2500))
            .Concat(Enumerable.Range(11, 4).Select(h => Row(h, link.Name, NewClient, 1000, 1000))).ToList();
    }

    [Fact]
    public void UsualSpeed_ANewOccupantStartsFresh_WithoutTheSwapHour()
    {
        LanHealthReportBuilder.UsualSpeed(SwappedPort(), SwapHours()).Should().Be(1000);
        // Rows stored before the MAC was: the name tells the occupants apart.
        LanHealthReportBuilder.UsualSpeed(SwappedPort(), SwapHours(oldMac: null)).Should().Be(1000);
    }

    [Fact]
    public void UsualSpeed_ARenamedClientWithTheSameMac_KeepsItsHistory()
    {
        var hours = SwapHours(oldMac: NewClient);
        LanHealthReportBuilder.UsualSpeed(SwappedPort(), hours).Should().Be(2500);
    }

    [Fact]
    public void AccessDegraded_AfterAnOccupantChange_DoesNotFlagTheNewClientsOwnSpeed()
    {
        var link = SwappedPort();
        var hours = SwapHours();
        var ev = LanHealthReportBuilder.EvidenceFromRows(link, hours.Skip(8).ToList(), hours.Take(8).ToList(), hours[8].HourStart, hours[^1].HourStart.AddHours(1), null);
        ev.UsualSpeedMbps.Should().Be(1000);
        LanHealthDetectors.AccessDegraded(ev).Should().BeNull();
        // The same client dropping to 1G after a run at 2.5G still flags.
        var same = SwapHours(oldMac: NewClient, oldName: link.Name);
        var degraded = LanHealthReportBuilder.EvidenceFromRows(link, same.Skip(8).ToList(), same.Take(8).ToList(), same[8].HourStart, same[^1].HourStart.AddHours(1), null);
        LanHealthDetectors.AccessDegraded(degraded).Should().NotBeNull();
    }

    /// <summary>Hourly MLO mesh rows; the hour at <paramref name="basisAt"/> carries a known basis change (-1: none).</summary>
    private static List<NetworkOptimizer.Storage.Models.LanHealthLinkHour> MeshHours(LinkRecord link, DateTime start, int[] signals, int basisAt) =>
        signals.Select((dbm, i) => new NetworkOptimizer.Storage.Models.LanHealthLinkHour
        {
            LinkId = link.Id, Kind = (int)link.Kind, HourStart = start.AddHours(i), MeshSignalDbm = dbm, MeshTxRateKbps = 6_300_000, MloMembers = 2,
            MeshSignalBasis = i == basisAt ? MeshSignalBasis.MloWidebandFrom : null,
        }).ToList();

    private static LinkRecord MloMesh() => new()
    {
        Id = "mesh-1", Kind = LinkKind.FabricMeshMlo,
        Upstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:10", DeviceName = "AP Parent", DeviceType = DeviceType.AccessPoint },
        Downstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:20", DeviceName = "AP Child", DeviceType = DeviceType.AccessPoint },
    };

    private static List<LinkFinding> MeshFindings(LinkRecord link, List<NetworkOptimizer.Storage.Models.LanHealthLinkHour> hours, int windowFrom) =>
        LanHealthDetectors.Mesh(LanHealthReportBuilder.EvidenceFromRows(link, hours.Skip(windowFrom).ToList(), hours.Take(windowFrom).ToList(),
            hours[windowFrom].HourStart, hours[^1].HourStart.AddHours(1), null)).ToList();

    private static bool SignalDrop(LinkRecord link, List<NetworkOptimizer.Storage.Models.LanHealthLinkHour> hours, int windowFrom) =>
        MeshFindings(link, hours, windowFrom).Any(f => f.Class == "Mesh Signal Drop");

    [Fact]
    public void MeshSignalDrop_DatesTheLinkFromTheFirstMeasuredLowHour_AndReadsDegraded()
    {
        var link = MloMesh();
        var t0 = new DateTime(2026, 1, 4, 0, 0, 0, DateTimeKind.Utc);
        // Two days at -42, five hours with no telemetry that hold the live -62, then measured hours at -62.
        // Five dark hours: under the gap that starts the baseline over.
        var hours = MeshHours(link, t0, Enumerable.Repeat(-42, 48).Concat(Enumerable.Repeat(-62, 24)).ToArray(), -1);
        for (var i = 0; i < hours.Count; i++)
            if (i is < 48 or >= 53) (hours[i].MeshWorstSignalDbm, hours[i].MeshWorstSignalRadio) = (hours[i].MeshSignalDbm, "na");
        LinkHealth Build(int windowFrom) => LanHealthReportBuilder.Build([link],
            new Dictionary<string, List<NetworkOptimizer.Storage.Models.LanHealthLinkHour>> { [link.Id] = hours.Skip(windowFrom).ToList() },
            new Dictionary<string, List<NetworkOptimizer.Storage.Models.LanHealthLinkHour>> { [link.Id] = hours.Take(windowFrom).ToList() },
            [], false, null, FindingText.Utc, hours[windowFrom].HourStart, hours[^1].HourStart.AddHours(1)).Links.Single();

        var health = Build(48);
        var finding = health.Findings.Should().ContainSingle(f => f.Points > 0).Subject;
        finding.Class.Should().Be("Mesh Signal Drop");
        health.Score.Should().Be(85);
        health.Status.Should().Be(LinkStatus.Degraded);
        health.Onset.Should().Be(t0.AddHours(53));
        LanHealthScorer.LinkImpact(health, finding).Should().BeApproximately(15, 0.001);
        // The run began before the window: the onset reaches back into the baseline.
        Build(57).Onset.Should().Be(t0.AddHours(53));
    }

    /// <summary>Hourly rows where null is an hour with no telemetry, which stores the live signal and no worst end.</summary>
    private static List<NetworkOptimizer.Storage.Models.LanHealthLinkHour> MeasuredHours(LinkRecord link, DateTime start, params int?[] signals)
    {
        var hours = MeshHours(link, start, signals.Select(s => s ?? signals[^1]!.Value).ToArray(), -1);
        for (var i = 0; i < hours.Count; i++)
            if (signals[i] is int dbm) (hours[i].MeshWorstSignalDbm, hours[i].MeshWorstSignalRadio) = (dbm, "na");
        return hours;
    }

    private static int?[] Signals(params (int? Dbm, int Hours)[] runs) => runs.SelectMany(r => Enumerable.Repeat(r.Dbm, r.Hours)).ToArray();

    [Theory]
    [InlineData(6, -62, true)]
    [InlineData(5, -62, false)]   // a reboot or a short power cut
    [InlineData(6, -49, false)]   // 7 dB lower: the usual normal still holds
    [InlineData(10, -30, false)]  // stronger: nothing to restart for
    public void SignalRestart_NeedsALongGapAndALowerSignal(int dark, int after, bool restarts)
    {
        var hours = MeasuredHours(MloMesh(), new DateTime(2026, 1, 4, 0, 0, 0, DateTimeKind.Utc), Signals((-42, 14), (null, dark), (after, 5)));
        LanHealthReportBuilder.SignalRestart(hours).Should().Be(restarts ? new MeshSignalRestart(hours[14 + dark].HourStart, dark, -42, after) : null);
        // Hours missing altogether are the same gap.
        LanHealthReportBuilder.SignalRestart(hours.Where(h => h.MeshWorstSignalDbm != null)).Should().Be(LanHealthReportBuilder.SignalRestart(hours));
    }

    [Fact]
    public void SignalRestart_ClearsTheDrop_LeavesANote_AndALaterDropStillScores()
    {
        var link = MloMesh();
        var t0 = new DateTime(2026, 1, 4, 0, 0, 0, DateTimeKind.Utc);
        List<LinkFinding> Run(List<NetworkOptimizer.Storage.Models.LanHealthLinkHour> hours, int windowFrom) =>
            LanHealthDetectors.Run(LanHealthReportBuilder.EvidenceFromRows(link, hours.Skip(windowFrom).ToList(), hours.Take(windowFrom).ToList(),
                hours[windowFrom].HourStart, hours[^1].HourStart.AddHours(1), null), [], FindingText.Utc);

        var moved = Run(MeasuredHours(link, t0, Signals((-42, 48), (null, 10), (-62, 14))), 48);
        moved.Should().NotContain(f => f.Points > 0);
        var note = moved.Should().ContainSingle(f => f.Class == "Mesh Signal Changed After Outage").Subject;
        note.Severity.Should().Be(FindingSeverity.Info);
        note.Body.Should().Be("Signal: -62 dBm, was -42 dBm\nNo data: Jan 6 00:00 UTC - Jan 6 10:00 UTC (10 hours)\nNot scored: the AP was probably moved");

        // The pre-move hours outnumber the new ones in the baseline and still never stand as the normal.
        var later = Run(MeasuredHours(link, t0, Signals((-42, 48), (null, 10), (-62, 12), (-72, 24))), 70);
        later.Should().ContainSingle(f => f.Class == "Mesh Signal Drop").Which.Body.Should().Contain("10 dB weaker than its normal -62 dBm");
    }

    [Fact]
    public void Status_AScoredFindingWithNoStatus_IsDegraded_AndNeverHidesAnother()
    {
        LinkStatus Of(params LinkFinding[] findings) => LanHealthScorer.Status(new LinkHealth { Findings = [.. findings] });
        var plain = new LinkFinding { Points = 15 };
        Of(plain).Should().Be(LinkStatus.Degraded);
        Of(plain, new LinkFinding { Points = 5, Status = LinkStatus.Flapping }).Should().Be(LinkStatus.Flapping);
        Of(plain, new LinkFinding { Status = LinkStatus.Busy }).Should().Be(LinkStatus.Degraded);
        Of(new LinkFinding { Status = LinkStatus.Busy }).Should().Be(LinkStatus.Busy);
        Of(new LinkFinding()).Should().Be(LinkStatus.Healthy);
    }

    [Fact]
    public void MeshSignalDrop_NeverComparesAcrossAKnownBasisChange()
    {
        var link = MloMesh();
        var t0 = new DateTime(2026, 1, 4, 0, 0, 0, DateTimeKind.Utc);
        // A 20 MHz basis at -34 dBm, the upgrade hour, then the wideband basis at -43 dBm.
        var step = Enumerable.Repeat(-34, 24).Append(-39).Concat(Enumerable.Repeat(-43, 6)).ToArray();
        SignalDrop(link, MeshHours(link, t0, step, 24), 24).Should().BeFalse();
        // The step shows as a 0-point note instead.
        var note = MeshFindings(link, MeshHours(link, t0, step, 24), 24).Should().ContainSingle(f => f.Class == "Mesh Signal Reading Changed").Subject;
        note.Points.Should().Be(0);
        note.Body.Should().Be("Backhaul signal reads 9 dB lower since firmware 8.9, which measures MLO mesh signal differently. Not a drop.");
        // Any other change (an upgrade not on the list, a reboot) is a real drop to raise, with no note.
        SignalDrop(link, MeshHours(link, t0, step, -1), 24).Should().BeTrue();
        MeshFindings(link, MeshHours(link, t0, step, -1), 24).Should().NotContain(f => f.Class == "Mesh Signal Reading Changed");

        // Once the change is in the baseline, the post-change hours are the normal: a later real drop still flags.
        var later = Enumerable.Repeat(-34, 10).Append(-39).Concat(Enumerable.Repeat(-43, 12)).Concat(Enumerable.Repeat(-53, 3)).ToArray();
        SignalDrop(link, MeshHours(link, t0, later, 10), 23).Should().BeTrue();
        // Mostly pre-change hours in the baseline: their -34 median must not stand as the normal.
        var steady = Enumerable.Repeat(-34, 20).Append(-39).Concat(Enumerable.Repeat(-43, 9)).ToArray();
        SignalDrop(link, MeshHours(link, t0, steady, 20), 27).Should().BeFalse();
        SignalDrop(link, MeshHours(link, t0, steady, -1), 27).Should().BeTrue();
    }

    [Fact]
    public void MeshSignalReadingNote_ShowsOnlyWhileTheUpgradeIsInTheWindow_AgainstTheDayBeforeIt()
    {
        var link = MloMesh();
        var t0 = new DateTime(2026, 1, 4, 0, 0, 0, DateTimeKind.Utc);
        // The new basis, a two-day downgrade to the old one, then the upgrade back at hour 148.
        var hours = MeshHours(link, t0, Enumerable.Repeat(-42, 100).Concat(Enumerable.Repeat(-33, 48)).Append(-38).Concat(Enumerable.Repeat(-43, 200)).ToArray(), 148);
        bool Note(int skip, int windowFrom) =>
            MeshFindings(link, hours.Skip(skip).ToList(), windowFrom - skip).Any(f => f.Class == "Mesh Signal Reading Changed");

        // The day before reads -33, though most of the baseline before the upgrade reads -42.
        Note(0, 140).Should().BeTrue();
        Note(0, 148).Should().BeTrue();
        // The upgrade has left the window: no note, also once the baseline before it is mostly the downgrade's hours.
        Note(0, 149).Should().BeFalse();
        Note(80, 325).Should().BeFalse();
    }

    [Theory]
    [InlineData("8.8.16.17890", "8.9.3.21798", true, "8.9.0")]
    [InlineData("8.8.16", "8.9.0", true, "8.9.0")]
    [InlineData("8.9.3", "8.8.16", true, "8.9.0")]   // a downgrade crosses back
    [InlineData("8.9.3", "8.9.4", true, null)]       // both on the new basis
    [InlineData("8.7.2", "8.8.16", true, null)]      // both on the old basis
    [InlineData("8.10.1", "8.11.0", true, null)]     // numeric, not text: 8.10 is past 8.9
    [InlineData("8.8.16", "8.10.1", true, "8.9.0")]
    [InlineData("8.8.16", "8.9.3", false, null)]     // a non-MLO link did not change
    [InlineData(null, "8.9.3", true, null)]          // an unknown previous version is no known change
    [InlineData("8.8.16", "", true, null)]
    public void MeshSignalBasis_CrossesOnlyBetween88xAnd89x(string? previous, string? current, bool mlo, string? expected)
    {
        MeshSignalBasis.Crossed(previous, current, mlo).Should().Be(expected);
    }

    [Fact]
    public void FirmwareChanges_ComparesEachBootWithTheDevicesPreviousBoot()
    {
        var hour = new DateTime(2026, 1, 4, 15, 0, 0, DateTimeKind.Utc);
        NetworkOptimizer.Storage.Services.MonitoringInfluxClient.DeviceRebootPoint Boot(string mac, DateTime at, string? fw) => new() { DeviceMac = mac, BootedAt = at, FirmwareVersion = fw };
        var points = new[]
        {
            Boot("AA:BB:CC:00:00:10", hour.AddDays(-20), "8.8.16"),
            Boot("aa:bb:cc:00:00:10", hour.AddMinutes(33), "8.9.3"),
            Boot("aa:bb:cc:00:00:10", hour.AddMinutes(38), "8.9.3"),   // a second point of the same boot
            Boot("aa:bb:cc:00:00:30", hour.AddMinutes(10), "8.9.3"),   // not a mesh end
            Boot("aa:bb:cc:00:00:20", hour.AddMinutes(50), "8.9.3"),   // no earlier boot known
        };
        var macs = new HashSet<string> { "aa:bb:cc:00:00:10", "aa:bb:cc:00:00:20" };

        var changes = LanHealthEngine.FirmwareChanges(hour, hour.AddHours(1), macs, points);

        changes.Should().Equal(("aa:bb:cc:00:00:10", "8.8.16", "8.9.3"), ("aa:bb:cc:00:00:10", "8.8.16", "8.9.3"));
        var row = new NetworkOptimizer.Storage.Models.LanHealthLinkHour { MloMembers = 2 };
        LanHealthEngine.SignalBasisChange(MloMesh(), row, changes).Should().Be("8.9.0");
        LanHealthEngine.SignalBasisChange(new LinkRecord { Id = "m", Kind = LinkKind.FabricMesh, Upstream = MloMesh().Upstream, Downstream = MloMesh().Downstream },
            new NetworkOptimizer.Storage.Models.LanHealthLinkHour { MloMembers = 1 }, changes).Should().BeNull("a single-link backhaul did not change");
    }

    [Fact]
    public void KeepStoredIdentity_ARecomputedAccessHourKeepsItsStoredClient()
    {
        var stored = new NetworkOptimizer.Storage.Models.LanHealthLinkHour { LinkId = "a", Kind = (int)LinkKind.Access, Name = "Old client", ClientMac = OldClient, ClientsBehind = 2 };
        var storedFabric = new NetworkOptimizer.Storage.Models.LanHealthLinkHour { LinkId = "f", Kind = (int)LinkKind.FabricWired, Name = "Old name" };
        var fresh = new NetworkOptimizer.Storage.Models.LanHealthLinkHour { LinkId = "a", Kind = (int)LinkKind.Access, Name = "New client", ClientMac = NewClient };
        var freshFabric = new NetworkOptimizer.Storage.Models.LanHealthLinkHour { LinkId = "f", Kind = (int)LinkKind.FabricWired, Name = "New name" };
        var firstStore = new NetworkOptimizer.Storage.Models.LanHealthLinkHour { LinkId = "b", Kind = (int)LinkKind.Access, Name = "Client B", ClientMac = NewClient };
        LanHealthEngine.KeepStoredIdentity([fresh, freshFabric, firstStore], [stored, storedFabric]);
        fresh.Name.Should().Be("Old client");
        fresh.ClientMac.Should().Be(OldClient);
        fresh.ClientsBehind.Should().Be(2);
        freshFabric.Name.Should().Be("New name");
        firstStore.ClientMac.Should().Be(NewClient);
    }

    [Fact]
    public void LinkDrops_WeighsALongRunMore_AndSaysWhenDropsOutliveAChange()
    {
        var link = ApLink();
        var now = new DateTime(2026, 1, 22, 0, 0, 0, DateTimeKind.Utc);
        List<LinkIncident> Drops() => Enumerable.Range(0, 10).Select(i =>
        {
            var t = now.AddHours(-40 + i * 4);
            return new LinkIncident { Start = t, End = t.AddSeconds(3), Kind = IncidentKind.Drop, SpeedAfterMbps = 2500 };
        }).ToList();
        LinkEvidence Ev(DateTime? since) => new() { Link = link, From = now.AddHours(-48), To = now, ChronicSince = since };

        var burst = LanHealthDetectors.LinkDrops(Ev(now.AddHours(-40)), Drops(), FindingText.Utc)!;
        var chronic = LanHealthDetectors.LinkDrops(Ev(now.AddDays(-14)), Drops(), FindingText.Utc)!;
        chronic.Points.Should().BeApproximately(Math.Min(90, burst.Points * 1.5), 0.01);

        var withChange = Drops();
        withChange.Add(new LinkIncident { Start = now.AddHours(-30), End = now.AddHours(-30), Kind = IncidentKind.Relink, Explained = ExplainReason.PortProfileChanged });
        LanHealthDetectors.LinkDrops(Ev(null), withChange, FindingText.Utc)!.Body.Should().Contain(": still dropping");
    }

    [Theory]
    [InlineData(2, 1.0)]
    [InlineData(12, 1.0)]
    [InlineData(18, 0.75)]
    [InlineData(24, 0.1)]
    [InlineData(36, 0)]
    public void IncidentFindings_DecayOnceTheLinkHasBeenQuietFor12Hours(double quietHours, double factor)
    {
        var link = ApLink();
        var now = new DateTime(2026, 1, 22, 0, 0, 0, DateTimeKind.Utc);
        var last = now.AddHours(-quietHours);
        var drops = Enumerable.Range(0, 8).Select(i => new LinkIncident { Start = last.AddMinutes(-i * 5).AddSeconds(-5), End = last.AddMinutes(-i * 5), Kind = IncidentKind.Drop }).ToList();
        var ev = new LinkEvidence { Link = link, From = now.AddHours(-48), To = now };

        var flap = LanHealthDetectors.LinkDrops(ev, drops, FindingText.Utc)!;
        flap.FullPoints.Should().BeGreaterThan(0);
        flap.Points.Should().BeApproximately(flap.FullPoints!.Value * factor, 1e-9);
        if (factor < 1) flap.Body.Should().Contain("Last drop: ");
        else flap.Body.Should().NotContain("Last drop: ");
        // Past a day clear, the finding reads as Info.
        flap.Severity.Should().Be(quietHours > LanHealthDetectors.ClearedHours ? FindingSeverity.Info : FindingSeverity.Warning);

        var errorEv = new LinkEvidence
        {
            Link = link, From = now.AddHours(-48), To = now,
            Upstream = new EndCounters { RxErrors = 200, RxPackets = 9_000_000 }, Downstream = new EndCounters { RxErrors = 0, RxPackets = 9_000_000 },
        };
        var burst = new LinkIncident { Start = last.AddMinutes(-5), End = last, Kind = IncidentKind.ErrorBurst, Count = 200 };
        var errors = LanHealthDetectors.StableLinkErrors(errorEv, [burst], FindingText.Utc)!;
        errors.Points.Should().BeApproximately(errors.FullPoints!.Value * factor, 1e-9);
        errors.Severity.Should().Be(quietHours > LanHealthDetectors.ClearedHours ? FindingSeverity.Info : FindingSeverity.Warning);
    }

    [Fact]
    public void LinkDrops_ThatOutlivedAChangeThenStopped_SaysBoth()
    {
        var link = ApLink();
        var now = new DateTime(2026, 1, 22, 0, 0, 0, DateTimeKind.Utc);
        List<LinkIncident> Drops(DateTime last) => Enumerable.Range(0, 8).Select(i => new LinkIncident
            { Start = last.AddMinutes(-i * 5).AddSeconds(-5), End = last.AddMinutes(-i * 5), Kind = IncidentKind.Drop }).ToList();
        var change = new LinkIncident { Start = now.AddHours(-40), End = now.AddHours(-40), Kind = IncidentKind.Relink, Explained = ExplainReason.PortProfileChanged };
        var ev = new LinkEvidence { Link = link, From = now.AddHours(-48), To = now };

        var cleared = LanHealthDetectors.LinkDrops(ev, [.. Drops(now.AddHours(-20)), change], FindingText.Utc)!.Body;
        cleared.Should().Contain($"After {FindingText.Utc.Time(change.Start)} change: still dropped\nLast drop: {FindingText.Utc.Time(now.AddHours(-20))}");
        cleared.Should().NotContain("still dropping");

        var ongoing = LanHealthDetectors.LinkDrops(ev, [.. Drops(now.AddHours(-2)), change], FindingText.Utc)!.Body;
        ongoing.Should().Contain(": still dropping").And.NotContain("Last drop");
    }

    [Fact]
    public void LinkDrops_ReadsChangeControlChanges_AndNamesOneAfterTheLastDrop()
    {
        var link = ApLink();
        var now = new DateTime(2026, 1, 22, 0, 0, 0, DateTimeKind.Utc);
        var last = now.AddHours(-26);
        var drops = Enumerable.Range(0, 8).Select(i => new LinkIncident
            { Start = last.AddMinutes(-i * 5).AddSeconds(-5), End = last.AddMinutes(-i * 5), Kind = IncidentKind.Drop }).ToList();
        // The change the drops outlived explained no drop of its own; the later one came after they stopped.
        var before = new LinkChange(now.AddHours(-40), ChangeDetail.Format("Admin", "Device Switch A: Port 3 Port Profile"));
        var after = new LinkChange(now.AddHours(-23), ChangeDetail.Format("Admin", "Port Profile AP: Port Mode"));
        var ev = new LinkEvidence { Link = link, From = now.AddHours(-48), To = now, Changes = [before, after] };

        var body = LanHealthDetectors.LinkDrops(ev, drops, FindingText.Utc)!.Body;

        body.Should().Contain($"After {FindingText.Utc.Time(before.At)} change: still dropped\nLast drop: {FindingText.Utc.Time(last)}");
        body.Should().EndWith($"\nPort Profile AP changed: {FindingText.Utc.Time(after.At)}");
    }

    [Fact]
    public void LinkChanges_TakesItsPortAndProfile_EvenWithNoDropToExplain()
    {
        var link = new LinkRecord
        {
            Id = "sw|3-ap", Kind = LinkKind.FabricWired,
            Upstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 3 },
            Downstream = new LinkEnd { DeviceMac = ApMac, DeviceName = "AP 1", DeviceType = DeviceType.AccessPoint, PortIdx = 1 },
            UpstreamPort = new PortConfig { PortProfileId = "profile-ap" },
        };
        var t = new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc);
        var changes = new List<NetworkOptimizer.Storage.Models.ConfigChange>
        {
            new() { Id = 1, OccurredAt = t, ActorName = "Admin", Summary = "Device Switch A: Port 3 Port Profile" },
            new() { Id = 2, OccurredAt = t.AddHours(1), ActorName = "Admin", Summary = "Device Switch A: Port 13 PoE" },
            new() { Id = 3, OccurredAt = t.AddHours(12), ActorName = "Admin", Summary = "Port Profile AP: Port Mode" },
            new() { Id = 4, OccurredAt = t.AddHours(13), ActorName = "Admin", Summary = "Port Profile Other: Port Mode" },
        };
        var objects = new List<NetworkOptimizer.Storage.Models.ConfigChangeObject>
        {
            new() { ChangeId = 1, Collection = "device", ObjectId = "dev-sw", FieldsJson = "[{\"Path\":\"port_overrides[port_idx=3].portconf_id\"}]" },
            // Port 13 on the same switch is another link's.
            new() { ChangeId = 2, Collection = "device", ObjectId = "dev-sw", FieldsJson = "[{\"Path\":\"port_overrides[port_idx=13].poe_mode\"}]" },
            new() { ChangeId = 3, Collection = "portconf", ObjectId = "profile-ap", FieldsJson = "[{\"Path\":\"stp_edge_state\"}]" },
            new() { ChangeId = 4, Collection = "portconf", ObjectId = "profile-other", FieldsJson = "[{\"Path\":\"stp_edge_state\"}]" },
        };
        var macById = new Dictionary<string, string> { ["dev-sw"] = SwitchMac };

        var found = LanHealthEngine.LinkChanges(link, changes, objects, macById);

        found.Select(c => c.At).Should().Equal(t, t.AddHours(12));
        found[1].Detail.Should().Be(ChangeDetail.Format("Admin", "Port Profile AP: Port Mode"));

        // The link page lists the profile change after the drops even though it explained none.
        var health = new LinkHealth { Link = link, Changes = found };
        health.Incidents.Add(new LinkIncident { Start = t.AddSeconds(4), End = t.AddSeconds(10), Kind = IncidentKind.Drop,
            Explained = ExplainReason.PortProfileChanged, ExplainedDetail = found[0].Detail });
        health.Incidents.Add(new LinkIncident { Start = t.AddHours(5), End = t.AddHours(5).AddSeconds(5), Kind = IncidentKind.Drop });
        health.AllChanges().Should().Equal(found);
    }

    [Fact]
    public void HourImpairment_ConditionReadsThePointsBeforeTheQuietDecay()
    {
        // A 20-point flap 18 hours quiet: its points already carry the 0.75 decay, and the condition applies it once.
        var link = ApLink();
        var at = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var open = new List<LinkFinding>
        {
            new() { Detector = Detectors.LinkDrops, LinkId = link.Id, Severity = FindingSeverity.Warning, Points = 15, FullPoints = 20, LastIncidentAt = at.AddHours(-18) },
        };
        LanHealthReportBuilder.HourImpairment([], QuarterSite(), [], false, open, at).Impairment.Should().BeApproximately(0.25 * 0.15 * 0.75, 1e-9);
    }

    [Fact]
    public void Bottleneck_ComparesUsableCapacityWithTheSpeedTestOverheads()
    {
        LinkHealth Wired(string up, string down, int mbps) => new() { Link = new LinkRecord
        {
            Id = $"{up}-{down}", Kind = LinkKind.FabricWired, SpeedMbps = mbps,
            Upstream = new LinkEnd { DeviceMac = up, DeviceName = up, DeviceType = DeviceType.Gateway, PortIdx = 3 },
            Downstream = new LinkEnd { DeviceMac = down, DeviceName = down, DeviceType = DeviceType.AccessPoint },
        } };
        LinkHealth Mesh(string up, string down, int mbps) => new() { Link = new LinkRecord
        {
            Id = $"{up}-{down}", Kind = LinkKind.FabricMeshMlo, SpeedMbps = mbps,
            Upstream = new LinkEnd { DeviceMac = up, DeviceName = up, DeviceType = DeviceType.AccessPoint },
            Downstream = new LinkEnd { DeviceMac = down, DeviceName = down, DeviceType = DeviceType.AccessPoint },
        } };
        // 6.1 Gbps PHY is about 3.4 Gbps usable over mesh: more than a 2.5G uplink's 2.35.
        LanSiteDetectors.Bottleneck(new SiteEvidence { Links = [Wired("gw", "ap1", 2500), Mesh("ap1", "ap2", 6100)] }).Should().ContainSingle();
        // 4 Gbps PHY is about 2.2 Gbps usable: not a bottleneck behind 2.5G.
        LanSiteDetectors.Bottleneck(new SiteEvidence { Links = [Wired("gw", "ap1", 2500), Mesh("ap1", "ap2", 4000)] }).Should().BeEmpty();
    }
    [Fact]
    public void ChipCounters_NeverWriteTheConsoleLinkFields()
    {
        var fields = SwitchPortLinkSink.CounterFields(new NetworkOptimizer.AgentProtocol.SwitchPortCounters { IfName = "eth0", Up = true, SpeedMbps = 10000 })
            .Select(f => f.Key).ToList();
        fields.Should().Contain([NetworkOptimizer.Storage.Services.InfluxFieldNames.ChipLinkSpeedMbps, NetworkOptimizer.Storage.Services.InfluxFieldNames.ChipLinkUp]);
        fields.Should().NotContain([NetworkOptimizer.Storage.Services.InfluxFieldNames.LinkSpeedMbps, NetworkOptimizer.Storage.Services.InfluxFieldNames.LinkUp]);
    }

    [Fact]
    public void Scorer_CombinesFindingsAndWeighsFabricByClients()
    {
        LanHealthScorer.LinkScore([new LinkFinding { Points = 20 }, new LinkFinding { Points = 20 }, new LinkFinding { Points = 0 }]).Should().Be(64);
        var fabric = new LinkHealth { Link = ApLink(), Score = 50 };
        var access = new LinkHealth
        {
            Link = new LinkRecord { Id = "x", Kind = LinkKind.Access, ClientsBehind = 1, Upstream = new LinkEnd { DeviceType = DeviceType.Switch } },
            Score = 0, Exclusion = ExclusionLevel.ExcludeFromScore,
        };
        LanHealthScorer.SiteScore([fabric, access]).Should().BeLessThan(100).And.BeGreaterThan(0);
        LanHealthReportBuilder.ExclusionFor(ApLink(), [new NetworkOptimizer.Storage.Models.LanHealthExclusion { Scope = "device", Key = ApMac, Level = 1 }], false)
            .Should().Be(ExclusionLevel.MuteAlerts, "a fabric link can be muted, never excluded");
    }

    // AP uplink with 5 of 20 clients: share 0.25.
    private static List<LinkRecord> QuarterSite() =>
        [ApLink(), new LinkRecord { Id = "access-1", Kind = LinkKind.Access, ClientsBehind = 15, Upstream = new LinkEnd { DeviceType = DeviceType.Switch } }];

    [Fact]
    public void HourImpairment_ADropCostsItsClientsReconnectTime()
    {
        var link = ApLink();
        var rows = new List<NetworkOptimizer.Storage.Models.LanHealthLinkHour> { new() { LinkId = link.Id, Drops = 1, DownSeconds = 3 } };
        LanHealthReportBuilder.HourImpairment(rows, QuarterSite(), [], false).Impairment
            .Should().BeApproximately(0.25 * 60 / 3600, 1e-9, "an AP's clients reassociate, so a 3 s drop costs a minute");
    }

    [Fact]
    public void HourImpairment_AnOpenFlappingFindingCostsEveryHour()
    {
        var link = ApLink();
        var open = new List<LinkFinding> { new() { Detector = Detectors.LinkDrops, LinkId = link.Id, Severity = FindingSeverity.Warning, Points = 20 } };
        var (impairment, worst) = LanHealthReportBuilder.HourImpairment([], QuarterSite(), [], false, open);
        impairment.Should().BeApproximately(0.25 * 0.15, 1e-9, "the link is unstable between drops too");
        worst.Should().Be(link.Name);
    }

    [Theory]
    [InlineData(Detectors.StableLinkErrors)]
    [InlineData(Detectors.ErrorAsymmetry)]
    public void HourImpairment_LinkErrorFindingsCostTheirConditionOrTheRate_NeverBoth(int detector)
    {
        // Under the error-rate floor the open finding's condition prices the fault, at the Info rate (0.05) whatever its
        // severity: an erroring link still passes traffic. Full points, share 0.25.
        var link = ApLink();
        var open = new List<LinkFinding> { new() { Detector = detector, LinkId = link.Id, Severity = FindingSeverity.Warning, Points = 40 } };
        LanHealthReportBuilder.HourImpairment([], QuarterSite(), [], false, open).Impairment.Should().BeApproximately(0.25 * 0.05, 1e-9);

        // Over the floor the rate alone prices it: 1 in 100 errors is the ramp's top, 1.0, not 1.15.
        var rows = new List<NetworkOptimizer.Storage.Models.LanHealthLinkHour> { new() { LinkId = link.Id, ErrorBursts = 1_000, UpRxPackets = 50_000, DownRxPackets = 50_000 } };
        LanHealthReportBuilder.HourImpairment(rows, QuarterSite(), [], false, open).Impairment.Should().BeApproximately(0.25, 1e-9);
    }

    [Theory]
    [InlineData(20, 0.15)]
    [InlineData(10, 0.075)]
    [InlineData(2, 0.015)]
    [InlineData(60, 0.15)]
    public void HourImpairment_FlappingConditionScalesByPoints(double points, double condition)
    {
        var link = ApLink();
        var open = new List<LinkFinding> { new() { Detector = Detectors.LinkDrops, LinkId = link.Id, Severity = FindingSeverity.Warning, Points = points } };
        LanHealthReportBuilder.HourImpairment([], QuarterSite(), [], false, open).Impairment.Should().BeApproximately(0.25 * condition, 1e-9);
    }

    [Theory]
    [InlineData(1, 1.0)]
    [InlineData(12, 1.0)]
    [InlineData(18, 0.75)]
    [InlineData(24, 0.1)]
    [InlineData(36, 0)]
    public void HourImpairment_FlappingConditionDecaysSinceTheLastDrop(double hoursSince, double factor)
    {
        var link = ApLink();
        var at = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var open = new List<LinkFinding>
        {
            new() { Detector = Detectors.LinkDrops, LinkId = link.Id, Severity = FindingSeverity.Warning, Points = 20, LastIncidentAt = at.AddHours(-hoursSince) },
        };
        LanHealthReportBuilder.HourImpairment([], QuarterSite(), [], false, open, at).Impairment.Should().BeApproximately(0.25 * 0.15 * factor, 1e-9);
    }

    [Fact]
    public void HourImpairment_OneSmallErrorBurstOnAFabricLink_CostsALittle()
    {
        // A gateway-to-switch link carrying most of the site: 26 receive errors in 18.9M packets, under the
        // error rate floor, with its Link Errors finding open. It used to cost a flat 0.15 x share for 48 h.
        var sw = new LinkRecord
        {
            Id = $"{GatewayMac}|5-{SwitchMac}|1", Kind = LinkKind.FabricWired, ClientsBehind = 30, DevicesBehind = 3,
            Upstream = new LinkEnd { DeviceMac = GatewayMac, DeviceName = "Gateway A", DeviceType = DeviceType.Gateway, PortIdx = 5 },
            Downstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 1 },
        };
        var links = new List<LinkRecord> { sw, new() { Id = "access-1", Kind = LinkKind.Access, ClientsBehind = 10, Upstream = new LinkEnd { DeviceType = DeviceType.Switch } } };
        var rows = new List<NetworkOptimizer.Storage.Models.LanHealthLinkHour>
        {
            new() { LinkId = sw.Id, ErrorBursts = 26, UpRxPackets = 9_400_000, DownRxPackets = 9_500_000 },
        };
        var open = new List<LinkFinding> { new() { Detector = Detectors.StableLinkErrors, LinkId = sw.Id, Severity = FindingSeverity.Warning, Points = 3.8 } };
        var (impairment, _) = LanHealthReportBuilder.HourImpairment(rows, links, [], false, open);
        // 0.05 (the Info rate) x 3.8/20 x a share of 30 in 40: under a point of Site Health, not the 11 the flat cost took.
        impairment.Should().BeApproximately(0.05 * 3.8 / 20 * 0.75, 1e-9);
        // A steady error rate still costs: 1 in 1,000 errors on the same link.
        rows[0].ErrorBursts = 18_900;
        LanHealthReportBuilder.HourImpairment(rows, links, [], false, open).Impairment.Should().BeGreaterThan(0.05);
    }

    [Fact]
    public void HourImpairment_AChronicApFlap_KeepsItsCost()
    {
        // A wired AP flapping for days, its finding at about 20 points, drops in the last few hours.
        var link = ApLink();
        var at = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var open = new List<LinkFinding>
        {
            new() { Detector = Detectors.LinkDrops, LinkId = link.Id, Severity = FindingSeverity.Warning, Points = 21, LastIncidentAt = at.AddHours(-2) },
        };
        LanHealthReportBuilder.HourImpairment([], QuarterSite(), [], false, open, at).Impairment.Should().BeApproximately(0.0375, 1e-9);
    }

    [Fact]
    public void HourImpairment_OnlyUnstableFindingsCarryACondition()
    {
        var link = ApLink();
        var open = new List<LinkFinding> { new() { Detector = Detectors.SpeedDownshift, LinkId = link.Id, Severity = FindingSeverity.Warning } };
        LanHealthReportBuilder.HourImpairment([], QuarterSite(), [], false, open).Impairment.Should().Be(0);
    }

    private static readonly DateTime RestartNow = new(2026, 1, 22, 12, 0, 0, DateTimeKind.Utc);

    private static LinkRecord DeskPort(bool server = false, bool alwaysOn = false) => new()
    {
        Id = $"{SwitchMac}|4-access", Kind = LinkKind.Access, SpeedMbps = 10000, ServerOnPort = server, AlwaysOnClient = alwaysOn, ClientsBehind = 1,
        Upstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 4 },
        Downstream = new LinkEnd { DeviceName = "Desktop", IsUniFi = false },
    };

    /// <summary>A crash-and-power-cycle loop: 4 counter-only relinks in one hour and 12 in the next, back at 10 GbE each time.</summary>
    private static (LinkEvidence Ev, List<LinkIncident> Incidents) RestartLoop(LinkRecord link, double errors = 0, int? lowSpeed = null,
        LinkSource seenBy = LinkSource.SwitchLinkDownCount, double? downSeconds = null)
    {
        var h1 = RestartNow.AddHours(-10);
        var h2 = h1.AddHours(1);
        LinkIncident Relink(DateTime h, int n)
        {
            var i = new LinkIncident { Start = h, End = h.AddHours(1), Kind = IncidentKind.Relink, Count = n };
            i.SeenBy.Add(seenBy);
            if (downSeconds is double d)
            {
                i.Events.Add(new LinkEvent(h.AddMinutes(10), h.AddMinutes(10), LinkEventType.LinkDown, seenBy, LinkSide.Upstream));
                i.Events.Add(new LinkEvent(h.AddMinutes(10).AddSeconds(d), h.AddMinutes(10).AddSeconds(d), LinkEventType.LinkUp, seenBy, LinkSide.Upstream));
            }
            return i;
        }
        SpeedReading At(DateTime t, int mbps) => new(t, mbps, true, LinkSource.PortTableState);
        var ev = new LinkEvidence
        {
            Link = link, From = RestartNow.AddHours(-48), To = RestartNow, UsualSpeedMbps = 10000, TroubleSince = h1,
            Upstream = new EndCounters { RxErrors = errors, TxErrors = 0 },
            Speeds = [At(h1, 10000), At(h1.AddMinutes(59), 10000), At(h2, lowSpeed ?? 10000), At(h2.AddMinutes(59), 10000)],
        };
        return (ev, [Relink(h1, 4), Relink(h2, 12)]);
    }

    [Fact]
    public void LinkDrops_AnEndClientRestarting_IsCappedQuietAndSaysRestarted()
    {
        var (ev, incidents) = RestartLoop(DeskPort());
        var f = LanHealthDetectors.LinkDrops(ev, incidents, FindingText.Utc)!;
        f.Points.Should().BeLessThanOrEqualTo(LanHealthDetectors.RestartPointsCap);
        f.Quiet.Should().BeTrue();
        f.Body.Should().StartWith("Restarts: 16 in 48h, back at 10 Gbps with no errors each time");
        f.Class.Should().Be("Link Flapping");
    }

    [Fact]
    public void LinkDrops_RestartsWithAKnownLongDownTime_StillReadAsRestarts()
    {
        var (ev, incidents) = RestartLoop(DeskPort(), seenBy: LinkSource.GatewaySwitchChip, downSeconds: 45);
        LanHealthDetectors.LinkDrops(ev, incidents, FindingText.Utc)!.Quiet.Should().BeTrue();
    }

    public static TheoryData<string> RestartBreakers() => ["errors", "speed", "short", "probe", "server", "always-on"];

    [Theory]
    [MemberData(nameof(RestartBreakers))]
    public void LinkDrops_AnyDropOffTheRestartSignature_KeepsTodaysFinding(string breaker)
    {
        var link = breaker switch { "server" => DeskPort(server: true), "always-on" => DeskPort(alwaysOn: true), _ => DeskPort() };
        var (ev, incidents) = breaker switch
        {
            "errors" => RestartLoop(link, errors: 40),
            "speed" => RestartLoop(link, lowSpeed: 1000),
            "short" => RestartLoop(link, seenBy: LinkSource.GatewaySwitchChip, downSeconds: 3),
            "probe" => RestartLoop(link, seenBy: LinkSource.FabricProbe),
            _ => RestartLoop(link),
        };
        var f = LanHealthDetectors.LinkDrops(ev, incidents, FindingText.Utc)!;
        f.Quiet.Should().BeFalse();
        f.Body.Should().StartWith("Drops: 16 in 48h");
        f.Points.Should().BeGreaterThan(LanHealthDetectors.RestartPointsCap);
    }

    internal static LinkRecord MeshLink(int devicesBehind, int clientsBehind, DeviceType downstream = DeviceType.AccessPoint) => new()
    {
        Id = $"{ApMac}-mesh-{downstream}-{devicesBehind}-{clientsBehind}", Kind = LinkKind.FabricMesh,
        DevicesBehind = devicesBehind, ClientsBehind = clientsBehind,
        Upstream = new LinkEnd { DeviceMac = ApMac, DeviceName = "AP 1", DeviceType = DeviceType.AccessPoint },
        Downstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:09", DeviceName = "Bridge 1", DeviceType = downstream },
    };

    /// <summary>Association-only relinks spread over the window, each its own poll window.</summary>
    internal static List<LinkIncident> MeshRelinks(int n, DateTime now) => Enumerable.Range(0, n).Select(i =>
    {
        var t = now.AddHours(-44 + i * 7).AddMinutes(33);
        var inc = new LinkIncident { Start = t, End = t.AddSeconds(125), Kind = IncidentKind.Relink };
        inc.SeenBy.Add(LinkSource.MeshAssociation);
        return inc;
    }).ToList();

    [Theory]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public void LinkDrops_AMeshLinkFlapsAtSixRelinks(int relinks, bool flags)
    {
        var now = new DateTime(2026, 1, 22, 0, 0, 0, DateTimeKind.Utc);
        var ev = new LinkEvidence { Link = MeshLink(3, 12), From = now.AddHours(-48), To = now };
        (LanHealthDetectors.LinkDrops(ev, MeshRelinks(relinks, now), FindingText.Utc) != null).Should().Be(flags);
    }

    [Fact]
    public void LinkDrops_AWiredFabricLinkStillFlapsAtThree()
    {
        var now = new DateTime(2026, 1, 22, 0, 0, 0, DateTimeKind.Utc);
        var drops = Enumerable.Range(0, 3).Select(i => new LinkIncident { Start = now.AddHours(-6 + i), End = now.AddHours(-6 + i).AddSeconds(3), Kind = IncidentKind.Drop }).ToList();
        var f = LanHealthDetectors.LinkDrops(new LinkEvidence { Link = ApLink(), From = now.AddHours(-48), To = now }, drops, FindingText.Utc)!;
        f.Severity.Should().Be(FindingSeverity.Warning);
        f.Quiet.Should().BeFalse();
        LanHealthDetectors.LinkDrops(new LinkEvidence { Link = ApLink(), From = now.AddHours(-48), To = now }, drops.Take(2).ToList(), FindingText.Utc).Should().BeNull();
    }

    [Theory]
    [InlineData(1, 1, DeviceType.DeviceBridge, true)]
    [InlineData(1, 3, DeviceType.DeviceBridge, true)]
    [InlineData(1, 0, DeviceType.AccessPoint, true)]
    [InlineData(1, 1, DeviceType.AccessPoint, true)]
    [InlineData(1, 6, DeviceType.AccessPoint, false)]
    [InlineData(2, 1, DeviceType.AccessPoint, false)]
    [InlineData(3, 12, DeviceType.AccessPoint, false)]
    public void LinkDrops_ALeafMeshLinkIsInfoAndQuiet_OneFeedingOthersStaysAWarning(int devices, int clients, DeviceType downstream, bool leaf)
    {
        var now = new DateTime(2026, 1, 22, 0, 0, 0, DateTimeKind.Utc);
        var ev = new LinkEvidence { Link = MeshLink(devices, clients, downstream), From = now.AddHours(-48), To = now };
        var f = LanHealthDetectors.LinkDrops(ev, MeshRelinks(7, now), FindingText.Utc)!;
        f.Severity.Should().Be(leaf ? FindingSeverity.Info : FindingSeverity.Warning);
        f.Quiet.Should().Be(leaf);
    }

    /// <summary>
    /// Gateway to a switch carrying 10 clients (6 wired on its ports, 4 on an AP below it), two clients on the gateway's
    /// own ports, a 1-client Device Bridge meshed off the AP, and an idle AP on the switch.
    /// </summary>
    private static List<LinkRecord> SmallSite()
    {
        LinkEnd Dev(string mac, DeviceType type, int? port = null) => new() { DeviceMac = mac, DeviceName = mac, DeviceType = type, PortIdx = port };
        var links = new List<LinkRecord>
        {
            new() { Id = "gw-sw", Kind = LinkKind.FabricWired, ClientsBehind = 11, DevicesBehind = 4, Upstream = Dev(GatewayMac, DeviceType.Gateway, 1), Downstream = Dev(SwitchMac, DeviceType.Switch) },
            new() { Id = "sw-ap", Kind = LinkKind.FabricWired, ClientsBehind = 5, DevicesBehind = 2, Upstream = Dev(SwitchMac, DeviceType.Switch, 9), Downstream = Dev(ApMac, DeviceType.AccessPoint) },
            new() { Id = "ap-udb", Kind = LinkKind.FabricMesh, ClientsBehind = 1, DevicesBehind = 1, Upstream = Dev(ApMac, DeviceType.AccessPoint), Downstream = Dev("aa:bb:cc:00:00:07", DeviceType.DeviceBridge) },
            new() { Id = "sw-idle", Kind = LinkKind.FabricWired, ClientsBehind = 0, DevicesBehind = 1, Upstream = Dev(SwitchMac, DeviceType.Switch, 10), Downstream = Dev("aa:bb:cc:00:00:08", DeviceType.AccessPoint) },
        };
        links.AddRange(Enumerable.Range(1, 6).Select(p => new LinkRecord { Id = $"sw-{p}", Kind = LinkKind.Access, ClientsBehind = 1, Upstream = Dev(SwitchMac, DeviceType.Switch, p) }));
        links.AddRange(Enumerable.Range(2, 2).Select(p => new LinkRecord { Id = $"gw-{p}", Kind = LinkKind.Access, ClientsBehind = 1, Upstream = Dev(GatewayMac, DeviceType.Gateway, p) }));
        return links;
    }

    [Fact]
    public void TotalClients_CountsWiredClientsBehindAFabricSubtreeOnce()
    {
        // 11 behind the switch (its 6 wired, the AP's 5) and the gateway's own 2: 13, not 19.
        LanHealthScorer.TotalClients(SmallSite()).Should().Be(13);
    }

    [Fact]
    public void Share_ALeafWeighsItsOwnClients_ATrunkKeepsTheFloor()
    {
        var links = SmallSite();
        var total = LanHealthScorer.TotalClients(links);
        var floor = LanHealthScorer.FloorShare(links);
        double Of(string id) => LanHealthScorer.Share(links.Single(l => l.Id == id), total, floor);
        Of("ap-udb").Should().BeApproximately(1.0 / 13, 1e-9, "a 1-client Device Bridge is one client's worth");
        Of("sw-idle").Should().BeApproximately(1.0 / 13, 1e-9, "an idle AP weighs one client, not the fabric floor");
        Of("sw-ap").Should().BeApproximately(Math.Max(floor, 5.0 / 13), 1e-9, "a link feeding other devices keeps the floor");
        Of("gw-sw").Should().BeApproximately(11.0 / 13, 1e-9);
        Of("sw-1").Should().BeApproximately(1.0 / 13, 1e-9);
        // A switch with nothing meshed or cabled below it still carries whatever is on its ports.
        var leafSwitch = new LinkRecord { Kind = LinkKind.FabricWired, ClientsBehind = 0, DevicesBehind = 1, Upstream = new LinkEnd { DeviceType = DeviceType.Gateway }, Downstream = new LinkEnd { DeviceType = DeviceType.Switch } };
        LanHealthScorer.Share(leafSwitch, total, floor).Should().Be(floor);
    }

    [Fact]
    public void SiteScore_AFlappingLeafMeshLinkCostsItsOneClient()
    {
        var links = SmallSite();
        var health = links.Select(l => new LinkHealth { Link = l, Score = l.Id == "ap-udb" ? 50 : 100 }).ToList();
        LanHealthScorer.SiteScore(health).Should().BeApproximately(100 - 50.0 / 13, 0.1);
    }

    [Fact]
    public void HourImpairment_ARelinkCostsItsClientsReconnectTime()
    {
        var link = ApLink();
        var rows = new List<NetworkOptimizer.Storage.Models.LanHealthLinkHour> { new() { LinkId = link.Id, Relinks = 1, DownSeconds = 5 } };
        LanHealthReportBuilder.HourImpairment(rows, QuarterSite(), [], false).Impairment
            .Should().BeApproximately(0.25 * 60 / 3600, 1e-9);
    }

    [Fact]
    public async Task FillLinkScores_ScoresTheLastDaysUnscoredHours_AndNoOthers()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<NetworkOptimizer.Storage.Models.NetworkOptimizerDbContext>();
        Microsoft.EntityFrameworkCore.SqliteDbContextOptionsBuilderExtensions.UseSqlite(options, connection);
        NetworkOptimizer.Storage.Models.NetworkOptimizerDbContext Db() => new(options.Options);
        var link = ApLink();
        var latest = new DateTime(2026, 1, 20, 12, 0, 0, DateTimeKind.Utc);
        NetworkOptimizer.Storage.Models.LanHealthLinkHour Row(int hoursAgo, string? id = null, double? score = null) =>
            new() { LinkId = id ?? link.Id, HourStart = latest.AddHours(-hoursAgo), Kind = (int)link.Kind, Score = score };
        await using (var db = Db())
        {
            await db.Database.EnsureCreatedAsync();
            // A link gone from the site, beside a scored one: that hour is done, and stays as it is.
            db.LanHealthLinkHours.AddRange(Row(0, score: 42), Row(0, "gone"), Row(1), Row(24), Row(25));
            await db.SaveChangesAsync();
        }
        var engine = new LanHealthEngine("main", _ => Task.FromResult(Db()), () => throw new InvalidOperationException("never InfluxDB"),
            () => throw new InvalidOperationException("never the console"), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        await engine.FillLinkScoresAsync(new LanHealthEngine.Topology { Links = QuarterSite() }, latest, CancellationToken.None);

        await using var read = Db();
        double? Score(int hoursAgo, string id) => read.LanHealthLinkHours.Single(r => r.LinkId == id && r.HourStart == latest.AddHours(-hoursAgo)).Score;
        Score(0, link.Id).Should().Be(42);
        Score(0, "gone").Should().BeNull();
        Score(1, link.Id).Should().BeInRange(1, 100);
        Score(24, link.Id).Should().BeInRange(1, 100);
        Score(25, link.Id).Should().BeNull();
    }

    [Fact]
    public void ScoreStoredHour_ReadsTheBaseline_AsTheLiveReportDoes()
    {
        // Drops in the window and five days before it: a chronic fault only the baseline shows.
        var link = ApLink();
        var hour = new DateTime(2026, 1, 20, 12, 0, 0, DateTimeKind.Utc);
        NetworkOptimizer.Storage.Models.LanHealthLinkHour Row(DateTime h, int drops)
        {
            var incidents = Enumerable.Range(0, drops).Select(i => new LinkIncident { Start = h.AddMinutes(5 + i), End = h.AddMinutes(5 + i).AddSeconds(3), Kind = IncidentKind.Drop }).ToList();
            return new() { LinkId = link.Id, HourStart = h, Kind = (int)link.Kind, Drops = drops, IncidentsJson = LanHealthIncidentJson.Serialize(incidents) };
        }
        var all = new List<NetworkOptimizer.Storage.Models.LanHealthLinkHour>
        {
            Row(hour.AddDays(-7), 2), Row(hour.AddDays(-5), 2), Row(hour.AddDays(-3), 2), Row(hour.AddHours(-20), 3), Row(hour, 2),
        };
        var topology = new LanHealthEngine.Topology { Links = QuarterSite() };
        var stored = new Dictionary<string, List<NetworkOptimizer.Storage.Models.LanHealthLinkHour>> { [link.Id] = all };
        var (report, _, _) = LanHealthEngine.ScoreStoredHour(hour, [all[^1]], stored, topology);

        var from = hour.AddHours(-47);
        var window = new Dictionary<string, List<NetworkOptimizer.Storage.Models.LanHealthLinkHour>> { [link.Id] = all.Where(r => r.HourStart >= from).ToList() };
        var baseline = new Dictionary<string, List<NetworkOptimizer.Storage.Models.LanHealthLinkHour>> { [link.Id] = all.Where(r => r.HourStart < from).ToList() };
        var live = LanHealthReportBuilder.Build(topology.Links, window, baseline, [], false, null, FindingText.Utc, from, hour.AddHours(1));
        var noBaseline = LanHealthReportBuilder.Build(topology.Links, window, new Dictionary<string, List<NetworkOptimizer.Storage.Models.LanHealthLinkHour>>(), [], false, null, FindingText.Utc, from, hour.AddHours(1));

        double Points(LanHealthReport r) => r.Findings.Single(f => f.Detector == Detectors.LinkDrops && f.LinkId == link.Id).Points;
        Points(report).Should().Be(Points(live));
        report.Score.Should().Be(live.Score);
        Points(report).Should().BeGreaterThan(Points(noBaseline), "the 3-day run back through the baseline weighs a chronic fault more");
    }

    [Fact]
    public void ExclusionChoices_NameEachUniFiEnd_AndCallAMeshBackhaulThisLink()
    {
        var mesh = MeshLink(1, 1, DeviceType.DeviceBridge);
        LanHealthReportBuilder.ExclusionChoices(mesh).Should().Equal(("port", "This link"), ("device-up", "AP 1"), ("device-down", "Bridge 1"));
        LanHealthReportBuilder.ExclusionChoices(ApLink()).Should().Equal(("port", "This port"), ("device-up", "Gateway A"), ("device-down", "AP 1"));
        LanHealthReportBuilder.ExclusionChoices(DeskPort()).Should().Equal(("port", "This port"), ("device-up", "Switch A"), ("access-all", "All access ports on this site"));
    }

    [Fact]
    public void ExclusionChoices_NameThePortProfile_WhenItsNameIsKnown()
    {
        var port = DeskPort();
        LinkRecord WithProfile(string? name) => new()
        {
            Id = port.Id, Kind = port.Kind, Upstream = port.Upstream, Downstream = port.Downstream,
            UpstreamPort = new PortConfig { PortProfileId = "profile-1", PortProfileName = name },
        };
        LanHealthReportBuilder.ExclusionChoices(WithProfile("Cameras")).Should().Contain(("profile", "Port profile: Cameras"));
        LanHealthReportBuilder.ExclusionChoices(WithProfile(null)).Should().Contain(("profile", "Its port profile"));
    }

    [Fact]
    public void ExclusionTarget_EachEndMutesOnlyThatDevice_ThisLinkOnlyTheLink()
    {
        var bridge = MeshLink(1, 1, DeviceType.DeviceBridge);
        var sibling = new LinkRecord
        {
            Id = "ap1-mesh-2", Kind = LinkKind.FabricMesh, DevicesBehind = 1,
            Upstream = bridge.Upstream, Downstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:0a", DeviceName = "AP 3", DeviceType = DeviceType.AccessPoint },
        };
        var uplink = ApLink(); // the parent AP's own wired uplink
        NetworkOptimizer.Storage.Models.LanHealthExclusion Excl(LinkRecord from, string choice)
        {
            var (scope, key) = LanHealthReportBuilder.ExclusionTarget(from, choice);
            return new() { Scope = scope, Key = key };
        }
        bool[] Covers(NetworkOptimizer.Storage.Models.LanHealthExclusion x) =>
            [LanHealthReportBuilder.Applies(bridge, x), LanHealthReportBuilder.Applies(sibling, x), LanHealthReportBuilder.Applies(uplink, x)];

        Covers(Excl(bridge, "port")).Should().Equal(true, false, false);
        Covers(Excl(bridge, "device-down")).Should().Equal(true, false, false);
        Covers(Excl(bridge, "device-up")).Should().Equal(true, true, true);

        // On an access port the only UniFi end is the switch, and the option says so by name.
        var desk = DeskPort();
        Excl(desk, "device-up").Key.Should().Be(SwitchMac);
        Excl(desk, "port").Key.Should().Be(desk.Id);
    }

    private const string OtherApMac = "aa:bb:cc:00:00:0b";

    /// <summary>Gateway to Switch A to AP 1, and the gateway to AP 2 on another branch.</summary>
    private static List<LinkRecord> TestTree()
    {
        LinkEnd Dev(string mac, string name, DeviceType type) => new() { DeviceMac = mac, DeviceName = name, DeviceType = type };
        return
        [
            new() { Id = "gw-sw", Kind = LinkKind.FabricWired, Upstream = Dev(GatewayMac, "Gateway A", DeviceType.Gateway), Downstream = Dev(SwitchMac, "Switch A", DeviceType.Switch) },
            new() { Id = "sw-ap", Kind = LinkKind.FabricWired, Upstream = Dev(SwitchMac, "Switch A", DeviceType.Switch), Downstream = Dev(ApMac, "AP 1", DeviceType.AccessPoint) },
            new() { Id = "gw-ap2", Kind = LinkKind.FabricWired, Upstream = Dev(GatewayMac, "Gateway A", DeviceType.Gateway), Downstream = Dev(OtherApMac, "AP 2", DeviceType.AccessPoint) },
        ];
    }

    private static List<LanHealthSpeedTests.DeviceCandidate> TreeDevices(bool switchRuns = true, bool apRuns = true, bool otherRuns = true) =>
    [
        new(GatewayMac, "192.0.2.1", "Gateway A", false),
        new(SwitchMac, "192.0.2.2", "Switch A", switchRuns),
        new(ApMac, "192.0.2.3", "AP 1", apRuns),
        new(OtherApMac, "192.0.2.4", "AP 2", otherRuns),
    ];

    private static readonly List<LanHealthSpeedTests.ClientCandidate> TreeClients =
    [
        new("00:11:22:33:44:10", "192.0.2.10", SwitchMac),   // a desktop on Switch A
        new("00:11:22:33:44:11", "192.0.2.11", GatewayMac),  // the speed test server on the gateway, or below the switch
    ];

    [Fact]
    public void SuggestTest_PicksTheLinksOwnUniFiDevice_ThenOneBelowIt()
    {
        var links = TestTree();
        var link = links[0];
        LanHealthSpeedTests.SuggestTest(link, links, TreeDevices(), [], TreeClients, "192.0.2.11")
            .Should().Be(new LanHealthSpeedTests.Suggestion(LanHealthSpeedTests.SuggestionKind.UniFiDevice, "192.0.2.2", "Switch A", false));
        LanHealthSpeedTests.SuggestTest(link, links, TreeDevices(switchRuns: false), [], TreeClients, "192.0.2.11")
            .Ip.Should().Be("192.0.2.3", "AP 1 sits below Switch A, so a test to it crosses the link");
    }

    [Fact]
    public void SuggestTest_WithNoUniFiDeviceBelow_TakesASavedDeviceBelow_ThenAClientSpeedTest()
    {
        var links = TestTree();
        var link = links[0];
        var none = TreeDevices(switchRuns: false, apRuns: false);
        List<(string, string)> saved = [("192.0.2.10", "Desktop"), ("192.0.2.99", "Elsewhere")];
        LanHealthSpeedTests.SuggestTest(link, links, none, saved, TreeClients, "192.0.2.11")
            .Should().Be(new LanHealthSpeedTests.Suggestion(LanHealthSpeedTests.SuggestionKind.SavedDevice, "192.0.2.10", "Desktop", false));
        LanHealthSpeedTests.SuggestTest(link, links, none, [("192.0.2.99", "Elsewhere")], TreeClients, "192.0.2.11")
            .Should().Be(new LanHealthSpeedTests.Suggestion(LanHealthSpeedTests.SuggestionKind.ClientSpeedTest, null, null, false));
    }

    [Fact]
    public void SuggestTest_WithTheServerBelowTheLink_TurnsToTheOtherSide()
    {
        var links = TestTree();
        var link = links[0];
        var clients = new List<LanHealthSpeedTests.ClientCandidate> { new("00:11:22:33:44:11", "192.0.2.11", SwitchMac) };
        var s = LanHealthSpeedTests.SuggestTest(link, links, TreeDevices(), [], clients, "192.0.2.11");
        s.Should().Be(new LanHealthSpeedTests.Suggestion(LanHealthSpeedTests.SuggestionKind.UniFiDevice, "192.0.2.4", "AP 2", true),
            "a test from the server to AP 2 leaves the switch's subtree through this link; one to Switch A never reaches it");
        LanHealthSpeedTests.SuggestTest(link, links, TreeDevices(otherRuns: false), [], clients, "192.0.2.11")
            .Should().Be(new LanHealthSpeedTests.Suggestion(LanHealthSpeedTests.SuggestionKind.ClientSpeedTest, null, null, true));
    }

    [Fact]
    public void SuggestTest_AnAccessPort_TakesItsClientAsASavedDevice()
    {
        var links = TestTree();
        var port = new LinkRecord
        {
            Id = $"{SwitchMac}|3-access", Kind = LinkKind.Access, ClientMac = "00:11:22:33:44:10", ClientIp = "192.0.2.10",
            Upstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 3 },
            Downstream = new LinkEnd { DeviceName = "Desktop", IsUniFi = false },
        };
        LanHealthSpeedTests.SuggestTest(port, links, TreeDevices(), [("192.0.2.10", "Desktop")], TreeClients, "192.0.2.11")
            .Kind.Should().Be(LanHealthSpeedTests.SuggestionKind.SavedDevice);
        LanHealthSpeedTests.SuggestTest(port, links, TreeDevices(), [], TreeClients, "192.0.2.11")
            .Kind.Should().Be(LanHealthSpeedTests.SuggestionKind.ClientSpeedTest);
    }

    [Fact]
    public void LiveHours_IncludeTheLastClosedHourUntilItIsStored()
    {
        var now = new DateTime(2026, 11, 23, 19, 9, 0, DateTimeKind.Utc);
        LanHealthEngine.LiveHoursFor(now, previousStored: false).Should().Equal(now.Date.AddHours(18), now.Date.AddHours(19));
        LanHealthEngine.LiveHoursFor(now, previousStored: true).Should().Equal(now.Date.AddHours(19));
    }
}
