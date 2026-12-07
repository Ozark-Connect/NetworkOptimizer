using FluentAssertions;
using NetworkOptimizer.AgentProtocol;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;
using static NetworkOptimizer.Storage.Services.MonitoringInfluxClient;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>
/// A gateway LAN port's error and discard counters: the switch chip's when it has MAC counters for the port,
/// UniFi's port-table error count when that is higher (never net of drops), and never SNMP's.
/// </summary>
public class LanHealthGatewayCounterTests
{
    private const string GatewayMac = "aa:bb:cc:00:00:01";
    private const string SwitchMac = "aa:bb:cc:00:00:02";
    private static readonly DateTime Hour = new(2026, 1, 1, 17, 0, 0, DateTimeKind.Utc);

    private static LinkRecord Trunk() => new()
    {
        Id = $"{GatewayMac}|5-{SwitchMac}|9",
        Kind = LinkKind.FabricWired,
        Upstream = new LinkEnd { DeviceMac = GatewayMac, DeviceName = "Gateway", DeviceType = DeviceType.Gateway, PortIdx = 5, IfName = "eth4", PortName = "Port 5" },
        Downstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch", DeviceType = DeviceType.Switch, PortIdx = 9 },
        SpeedMbps = 10000,
        FullDuplex = true,
    };

    private static PortFieldStats Rise(string portId, string field, double first, double last, string mac = GatewayMac) =>
        new(Hour, mac, "eth4", portId, field, first, last, Math.Min(first, last), Math.Max(first, last), null);

    /// <summary>The chip's link only: the port the chip answers without MAC counters (chip port 0 on some boards).</summary>
    private static IEnumerable<PortFieldStats> ChipLinkOnly() =>
        [Rise("swchip:eth4", InfluxFieldNames.ChipLinkSpeedMbps, 10000, 10000)];

    private static IEnumerable<PortFieldStats> ChipWithMib(double crcRise, double outDiscardRise = 0) =>
    [
        .. ChipLinkOnly(),
        Rise("swchip:eth4", InfluxFieldNames.ChipRxCrcErrors, 10, 10 + crcRise),
        Rise("swchip:eth4", InfluxFieldNames.ChipOutDiscards, 0, outDiscardRise),
    ];

    private static IEnumerable<PortFieldStats> PortTable(double errorsRise, double droppedRise) =>
    [
        Rise("pt:5", InfluxFieldNames.PortRxErrors, 1, 1 + errorsRise),
        Rise("pt:5", InfluxFieldNames.PortRxDropped, 400, 400 + droppedRise),
    ];

    private static LanHealthEvidenceBuilder.LinkHour Build(IEnumerable<PortFieldStats> ports, IEnumerable<LanEventPoint>? events = null)
    {
        var link = Trunk();
        return LanHealthEvidenceBuilder.BuildHour(link,
            new LanHealthEvidenceBuilder.HourInputs { Hour = Hour, Ports = ports.ToList(), Events = (events ?? []).ToList() },
            new Dictionary<string, LinkRecord> { [SwitchMac] = link }, new Dictionary<string, HashSet<string>>(), 1);
    }

    private static LinkEventAligner.Observer ChipObserver(LanHealthEvidenceBuilder.LinkHour b) =>
        b.Evidence.Observers.Single(o => o.Source == LinkSource.GatewaySwitchChip);

    // ---- The chip follows the link but has no MAC counters for the port ----

    [Fact]
    public void NoMacMib_DropsAlone_AreNotErrors_AndTheEndIsBlind()
    {
        var b = Build([.. ChipLinkOnly(), .. PortTable(errorsRise: 0, droppedRise: 284)]);

        b.Row.UpErrorsBlind.Should().BeTrue();
        b.Row.UpRxErrors.Should().BeNull("a gateway 0 is no evidence without the chip's CRC count");
        b.Row.ErrorBursts.Should().Be(0);
        b.Evidence.Events.Should().NotContain(e => e.Type == LinkEventType.ErrorBurst);
    }

    [Fact]
    public void NoMacMib_ErrorsWithAsManyDrops_AreStillErrors()
    {
        // A line-rate test raised both by 4: an errored frame is counted as dropped too, so the errors are real.
        var b = Build([.. ChipLinkOnly(), .. PortTable(errorsRise: 4, droppedRise: 4)]);

        b.Row.UpRxErrors.Should().Be(4);
        b.Evidence.Events.Should().ContainSingle(e => e.Type == LinkEventType.ErrorBurst).Which.Count.Should().Be(4);
    }

    [Fact]
    public void NoMacMib_TheChipStillWatchesTheLink_ButNotErrors()
    {
        var b = Build(ChipLinkOnly());

        ChipObserver(b).CountsDrops.Should().BeTrue();
        ChipObserver(b).CountsErrors.Should().BeFalse();
        b.Evidence.Observers.Should().NotContain(o => o.CountsErrors && (o.Source == LinkSource.GatewaySwitchChip || o.Source == LinkSource.PortTableCounters));
        b.Row.UpTxDiscards.Should().BeNull("only the chip's discard count is the port's, and there is none");
    }

    [Fact]
    public void NoMacMib_TheChipsLinkEvents_StillCount()
    {
        var down = new LanEventPoint(Hour.AddMinutes(32), GatewayMac, SwitchPortLinkSink.LinkDownEvent, "eth4", null, null, null);
        var up = new LanEventPoint(Hour.AddMinutes(32).AddSeconds(18), GatewayMac, SwitchPortLinkSink.LinkUpEvent, "eth4", null, "10000", null);

        var b = Build(ChipLinkOnly(), [down, up]);

        b.Incidents.Should().ContainSingle(i => i.Kind == IncidentKind.Drop)
            .Which.SeenBy.Should().Contain(LinkSource.GatewaySwitchChip);
    }

    [Fact]
    public void NoMacMib_ErrorsAmongManyMoreDrops_AreKept_NeverNetted()
    {
        // The gateway's totals: 4 receive errors against 284 drops.
        var b = Build([.. ChipLinkOnly(), .. PortTable(errorsRise: 3, droppedRise: 200)]);

        b.Row.UpRxErrors.Should().Be(3);
        b.Row.UpErrorsBlind.Should().BeTrue("one count UniFi reports is kept, but its 0 still proves nothing");
        b.Evidence.Events.Should().ContainSingle(e => e.Type == LinkEventType.ErrorBurst && e.Side == LinkSide.Upstream)
            .Which.Source.Should().Be(LinkSource.PortTableCounters);
    }

    [Fact]
    public void SnmpErrorsIn_OnAGatewayPort_IsNeverRead()
    {
        // SNMP reads 0 for a few seconds whenever the gateway's SNMP agent restarts.
        var b = Build([.. ChipLinkOnly(), Rise("eth4", "errors_in", 0, 7)]);

        b.Row.UpRxErrors.Should().BeNull();
        b.Evidence.Events.Should().NotContain(e => e.Type == LinkEventType.ErrorBurst);
    }

    // ---- The chip has MAC counters for the port ----

    [Fact]
    public void WithMacMib_TheChipCrc_IsTheCount_AndTheEndIsNotBlind()
    {
        var b = Build([.. ChipWithMib(crcRise: 2, outDiscardRise: 9), .. PortTable(0, 0)]);

        b.Row.UpErrorsBlind.Should().BeFalse();
        b.Row.UpRxErrors.Should().Be(2);
        b.Row.UpTxDiscards.Should().Be(9);
        ChipObserver(b).CountsErrors.Should().BeTrue();
        b.Evidence.Events.Single(e => e.Type == LinkEventType.ErrorBurst).Source.Should().Be(LinkSource.GatewaySwitchChip);
    }

    [Fact]
    public void WithMacMib_ACleanChip_ReadsZero_NotUnknown()
    {
        var b = Build([.. ChipWithMib(crcRise: 0), .. PortTable(0, 40)]);

        b.Row.UpRxErrors.Should().Be(0);
        b.Row.UpErrorsBlind.Should().BeFalse();
    }

    [Fact]
    public void WithMacMib_UniFiHigher_Wins()
    {
        var b = Build([.. ChipWithMib(crcRise: 1), .. PortTable(errorsRise: 5, droppedRise: 5)]);

        b.Row.UpRxErrors.Should().Be(5);
        b.Evidence.Events.Single(e => e.Type == LinkEventType.ErrorBurst).Source.Should().Be(LinkSource.PortTableCounters);
    }

    [Fact]
    public void WithMacMib_ChipHigher_Wins_AndDropsAloneAddNothing()
    {
        var b = Build([.. ChipWithMib(crcRise: 3), .. PortTable(errorsRise: 1, droppedRise: 40)]);

        b.Row.UpRxErrors.Should().Be(3);
        b.Evidence.Events.Single(e => e.Type == LinkEventType.ErrorBurst).Source.Should().Be(LinkSource.GatewaySwitchChip);
    }

    [Fact]
    public void AChipOnAnotherSpeed_IsNotThisPort_AndItsCountersAreDropped()
    {
        var b = Build(
        [
            Rise("swchip:eth4", InfluxFieldNames.ChipLinkSpeedMbps, 1000, 1000),
            Rise("swchip:eth4", InfluxFieldNames.ChipRxCrcErrors, 0, 6),
            .. PortTable(0, 0),
        ]);

        b.Row.UpErrorsBlind.Should().BeTrue();
        b.Row.UpRxErrors.Should().BeNull();
        b.Evidence.Observers.Should().NotContain(o => o.Source == LinkSource.GatewaySwitchChip);
    }

    // ---- What the link page reads from the stored hours ----

    private static LinkEvidence FromRows(params LanHealthEvidenceBuilder.LinkHour[] hours) =>
        LanHealthReportBuilder.EvidenceFromRows(Trunk(), hours.Select(h => h.Row).ToList(), [], Hour, Hour.AddHours(hours.Length), 14);

    [Fact]
    public void Report_ABlindEndsCount_ReachesTheFindings()
    {
        var ev = FromRows(Build(ChipLinkOnly()), Build([.. ChipLinkOnly(), .. PortTable(errorsRise: 3, droppedRise: 200)]));

        ev.Upstream.ErrorsBlind.Should().BeTrue();
        ev.Upstream.RxErrors.Should().Be(3);
    }

    [Fact]
    public void Report_ABlindEndWithNoCount_StaysUnknown()
    {
        var ev = FromRows(Build(ChipLinkOnly()), Build([.. ChipLinkOnly(), .. PortTable(0, 284)]));

        ev.Upstream.ErrorsBlind.Should().BeTrue();
        ev.Upstream.RxErrors.Should().BeNull("a gateway 0 never clears a link");
    }

    // ---- Other ends are unchanged ----

    [Fact]
    public void ASwitchEnd_StillReadsSnmpErrorsIn()
    {
        var link = Trunk();
        var ports = new[] { Rise("0/9", "errors_in", 3, 8, mac: SwitchMac) with { IfName = "Port 9" } };
        var b = LanHealthEvidenceBuilder.BuildHour(link,
            new LanHealthEvidenceBuilder.HourInputs { Hour = Hour, Ports = ports },
            new Dictionary<string, LinkRecord> { [SwitchMac] = link }, new Dictionary<string, HashSet<string>>(), 1);

        b.Row.DownRxErrors.Should().Be(5);
    }

    // ---- What the sink stores ----

    [Fact]
    public void Sink_NoMacMib_StoresTheLinkOnly()
    {
        var fields = SwitchPortLinkSink.CounterFields(new SwitchPortCounters { IfName = "eth4", NoMacMib = true, Up = true, SpeedMbps = 10000 })
            .Select(f => f.Key).ToList();

        fields.Should().BeEquivalentTo([InfluxFieldNames.ChipLinkUp, InfluxFieldNames.ChipLinkSpeedMbps]);
    }

    [Fact]
    public void Sink_WithMacMib_StoresTheCounters_EvenAtZero()
    {
        var fields = SwitchPortLinkSink.CounterFields(new SwitchPortCounters { IfName = "eth0", Up = true, SpeedMbps = 1000 })
            .Select(f => f.Key).ToList();

        fields.Should().Contain([InfluxFieldNames.ChipRxCrcErrors, InfluxFieldNames.ChipTxCrcErrors, InfluxFieldNames.ChipOutDiscards,
            InfluxFieldNames.ChipLateCollisions, InfluxFieldNames.ChipRxPauseFrames]);
    }
}
