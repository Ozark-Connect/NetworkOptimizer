using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;
using static NetworkOptimizer.Storage.Services.MonitoringInfluxClient;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>
/// An Error burst's reading that rose and the link's load just before it: context on the Timeline, never an explanation.
/// The readings replay a 10 GbE gateway-to-switch trunk under a bidirectional speed test, whose port-table errors
/// showed 84 s after the traffic.
/// </summary>
public class LanHealthBurstLoadTests
{
    private const string GatewayMac = "aa:bb:cc:00:00:01";
    private const string SwitchMac = "aa:bb:cc:00:00:02";
    private static readonly DateTime Hour = new(2026, 1, 1, 16, 0, 0, DateTimeKind.Utc);
    private static readonly IReadOnlyDictionary<(string, string), int> NoNames = new Dictionary<(string, string), int>();

    private static LinkRecord Trunk(int? speedMbps = 10000) => new()
    {
        Id = $"{GatewayMac}|5-{SwitchMac}|9",
        Kind = LinkKind.FabricWired,
        Upstream = new LinkEnd { DeviceMac = GatewayMac, DeviceName = "Gateway", DeviceType = DeviceType.Gateway, PortIdx = 5, IfName = "eth4", PortName = "Port 5" },
        Downstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch", DeviceType = DeviceType.Switch, PortIdx = 9, IfName = "Port 9" },
        SpeedMbps = speedMbps,
        FullDuplex = true,
    };

    private static DateTime T(int minute, double second) => Hour.AddMinutes(minute).AddSeconds(second);

    private static PortFieldStats Gw(DateTime t, string field, double v) => LanHealthBurstLoad.Sample(t, GatewayMac, "eth4", "eth4", field, v);

    private static PortFieldStats Sw(DateTime t, string field, double v) => LanHealthBurstLoad.Sample(t, SwitchMac, "Port 9", "9", field, v);

    /// <summary>The gateway's port-table error readings around the test: 56 until 16:41:34, then 64.</summary>
    private static List<PortFieldStats> GatewayErrors() =>
    [
        Gw(T(39, 34.4), InfluxFieldNames.PortRxErrors, 56),
        Gw(T(40, 1.3), InfluxFieldNames.PortRxErrors, 56),
        Gw(T(40, 34.4), InfluxFieldNames.PortRxErrors, 56),
        Gw(T(41, 1.4), InfluxFieldNames.PortRxErrors, 56),
        Gw(T(41, 34.4), InfluxFieldNames.PortRxErrors, 64),
        Gw(T(42, 4.4), InfluxFieldNames.PortRxErrors, 64),
    ];

    /// <summary>The gateway's rate readings: idle, the 10 s test at 16:40:01-16:40:17 (overshooting line rate), idle.</summary>
    private static List<PortFieldStats> GatewayRates() =>
    [
        Gw(T(39, 57.1), "rate_in_bps", 860_430), Gw(T(39, 57.1), "rate_out_bps", 6_580_091),
        Gw(T(40, 1.5), "rate_in_bps", 9_110_418_584), Gw(T(40, 1.5), "rate_out_bps", 9_121_345_755),
        Gw(T(40, 6.1), "rate_in_bps", 11_243_678_120), Gw(T(40, 6.1), "rate_out_bps", 11_253_413_360),
        Gw(T(40, 17.3), "rate_in_bps", 7_540_154_645), Gw(T(40, 17.3), "rate_out_bps", 7_539_844_859),
        Gw(T(40, 28.2), "rate_in_bps", 606_658), Gw(T(40, 28.2), "rate_out_bps", 4_884_882),
        Gw(T(41, 32.8), "rate_in_bps", 639_929), Gw(T(41, 32.8), "rate_out_bps", 6_336_791),
    ];

    private static LinkIncident HourBurst(LinkSide side)
    {
        var i = new LinkIncident { Start = Hour, End = Hour.AddHours(1), Kind = IncidentKind.ErrorBurst, Count = 8 };
        var source = side == LinkSide.Upstream ? LinkSource.PortTableCounters : LinkSource.SnmpCounters;
        i.Events.Add(new LinkEvent(Hour, Hour.AddHours(1), LinkEventType.ErrorBurst, source, side, Count: 8));
        i.SeenBy.Add(source);
        return i;
    }

    // ---- Rises ----

    [Fact]
    public void Rise_IsTheReadingThatRose_WithTheReadingBeforeIt()
    {
        var rises = LanHealthBurstLoad.Rises(Trunk(), LinkSide.Upstream, GatewayErrors(), NoNames);

        rises.Should().ContainSingle();
        rises[0].At.Should().Be(T(41, 34.4));
        rises[0].After.Should().Be(T(41, 1.4));
        rises[0].Count.Should().Be(8);
    }

    [Fact]
    public void CounterReset_IsNotARise_ButErrorsAfterItAre()
    {
        List<PortFieldStats> samples =
        [
            Gw(T(10, 0), InfluxFieldNames.PortRxErrors, 56),
            Gw(T(10, 30), InfluxFieldNames.PortRxErrors, 0),
            Gw(T(11, 0), InfluxFieldNames.PortRxErrors, 3),
        ];

        var rises = LanHealthBurstLoad.Rises(Trunk(), LinkSide.Upstream, samples, NoNames);

        rises.Should().ContainSingle().Which.Count.Should().Be(3);
    }

    [Fact]
    public void GatewaySnmpErrorsIn_IsNeverARise()
    {
        // It reads 0 for a few seconds each time the gateway applies a provisioned config.
        List<PortFieldStats> samples = [Gw(T(10, 0), "errors_in", 0), Gw(T(10, 2), "errors_in", 500)];

        LanHealthBurstLoad.Rises(Trunk(), LinkSide.Upstream, samples, NoNames).Should().BeEmpty();
    }

    [Fact]
    public void SwitchEnd_RisesFromItsOwnCounter_NotTheGateways()
    {
        List<PortFieldStats> samples = [.. GatewayErrors(), Sw(T(20, 0), "errors_in", 2), Sw(T(20, 2), "errors_in", 5)];

        var rises = LanHealthBurstLoad.Rises(Trunk(), LinkSide.Downstream, samples, NoNames);

        rises.Should().ContainSingle();
        rises[0].At.Should().Be(T(20, 2));
        rises[0].Count.Should().Be(3);
    }

    [Fact]
    public void AnotherPortsErrors_AreNotThisLinks()
    {
        List<PortFieldStats> samples =
        [
            LanHealthBurstLoad.Sample(T(10, 0), GatewayMac, "eth2", "eth2", InfluxFieldNames.PortRxErrors, 0),
            LanHealthBurstLoad.Sample(T(10, 30), GatewayMac, "eth2", "eth2", InfluxFieldNames.PortRxErrors, 9),
        ];

        LanHealthBurstLoad.Rises(Trunk(), LinkSide.Upstream, samples, NoNames).Should().BeEmpty();
    }

    // ---- Load ----

    [Fact]
    public void Load_ReachesBackPastTheReadingBeforeTheRise_AndCapsAtLinkSpeed()
    {
        var rises = LanHealthBurstLoad.Rises(Trunk(), LinkSide.Upstream, GatewayErrors(), NoNames);

        var (down, up) = LanHealthBurstLoad.Load(Trunk(), rises, GatewayRates(), NoNames);

        down.Should().Be(10_000_000_000);
        up.Should().Be(10_000_000_000);
    }

    [Fact]
    public void Load_WithNoLinkSpeed_IsThePeakAsRead()
    {
        var rises = LanHealthBurstLoad.Rises(Trunk(null), LinkSide.Upstream, GatewayErrors(), NoNames);

        var (down, _) = LanHealthBurstLoad.Load(Trunk(null), rises, GatewayRates(), NoNames);

        down.Should().Be(11_253_413_360);
    }

    [Fact]
    public void Load_UpstreamEnd_OutIsDown_InIsUp()
    {
        var rise = new LanHealthBurstLoad.Rise(T(10, 0), T(10, 30), 4);
        List<PortFieldStats> rates = [Gw(T(10, 10), "rate_out_bps", 900_000_000), Gw(T(10, 10), "rate_in_bps", 20_000_000)];

        var (down, up) = LanHealthBurstLoad.Load(Trunk(), [rise], rates, NoNames);

        down.Should().Be(900_000_000);
        up.Should().Be(20_000_000);
    }

    [Fact]
    public void Load_FromTheDownstreamEnd_WhenTheUpstreamHasNoRates()
    {
        var rise = new LanHealthBurstLoad.Rise(T(10, 0), T(10, 30), 4);
        List<PortFieldStats> rates = [Sw(T(10, 10), "rate_in_bps", 900_000_000), Sw(T(10, 10), "rate_out_bps", 20_000_000)];

        var (down, up) = LanHealthBurstLoad.Load(Trunk(), [rise], rates, NoNames);

        down.Should().Be(900_000_000);
        up.Should().Be(20_000_000);
    }

    [Fact]
    public void Load_IgnoresTrafficOutsideTheWindow()
    {
        var rise = new LanHealthBurstLoad.Rise(T(40, 0), T(40, 30), 4);
        List<PortFieldStats> rates =
        [
            Gw(T(30, 0), "rate_out_bps", 9_000_000_000), // ten minutes before: another transfer
            Gw(T(41, 0), "rate_out_bps", 9_000_000_000), // after the reading that rose
            Gw(T(39, 0), "rate_out_bps", 5_000_000),
        ];

        var (down, _) = LanHealthBurstLoad.Load(Trunk(), [rise], rates, NoNames);

        down.Should().Be(5_000_000);
    }

    [Fact]
    public void Load_WithNoRates_IsUnknown_NotZero()
    {
        var rise = new LanHealthBurstLoad.Rise(T(40, 0), T(40, 30), 4);

        LanHealthBurstLoad.Load(Trunk(), [rise], [], NoNames).Should().Be(((double?)null, (double?)null));
    }

    [Fact]
    public void RateSpan_StartsALeadInBeforeTheEarliestReadingBefore()
    {
        var rises = new[] { new LanHealthBurstLoad.Rise(T(10, 0), T(10, 30), 1), new LanHealthBurstLoad.Rise(T(40, 0), T(40, 30), 1) };

        var (from, to) = LanHealthBurstLoad.RateSpan(rises);

        from.Should().Be(T(8, 0));
        to.Should().Be(T(40, 31));
    }

    // ---- Attach ----

    [Fact]
    public void Attach_TimesTheBurst_AndSetsItsLoad_WithoutExplainingIt()
    {
        var burst = HourBurst(LinkSide.Upstream);
        var rises = new Dictionary<LinkSide, List<LanHealthBurstLoad.Rise>>
        {
            [LinkSide.Upstream] = LanHealthBurstLoad.Rises(Trunk(), LinkSide.Upstream, GatewayErrors(), NoNames),
        };

        LanHealthBurstLoad.Attach(Trunk(), [burst], rises, GatewayRates(), NoNames).Should().BeTrue();

        burst.ErrorsAt.Should().Be(T(41, 34.4));
        burst.LoadDownBps.Should().Be(10_000_000_000);
        burst.LoadUpBps.Should().Be(10_000_000_000);
        burst.IsExplained.Should().BeFalse();
        burst.Start.Should().Be(Hour, "the burst keeps its hour; only its reading time is added");
        burst.End.Should().Be(Hour.AddHours(1));
    }

    [Fact]
    public void Attach_SeveralRises_TimesTheFirst_AndTakesThePeakAcrossThem()
    {
        var burst = HourBurst(LinkSide.Upstream);
        var rises = new Dictionary<LinkSide, List<LanHealthBurstLoad.Rise>>
        {
            [LinkSide.Upstream] = [new(T(10, 0), T(10, 30), 9), new(T(20, 0), T(20, 30), 3)],
        };
        List<PortFieldStats> rates = [Gw(T(10, 10), "rate_out_bps", 2_000_000_000), Gw(T(20, 10), "rate_out_bps", 7_000_000_000)];

        LanHealthBurstLoad.Attach(Trunk(), [burst], rises, rates, NoNames);

        burst.ErrorsAt.Should().Be(T(10, 30));
        burst.LoadDownBps.Should().Be(7_000_000_000);
    }

    [Fact]
    public void Attach_ReadsOnlyTheBurstsOwnEnd()
    {
        var burst = HourBurst(LinkSide.Downstream);
        var rises = new Dictionary<LinkSide, List<LanHealthBurstLoad.Rise>>
        {
            [LinkSide.Upstream] = LanHealthBurstLoad.Rises(Trunk(), LinkSide.Upstream, GatewayErrors(), NoNames),
        };

        LanHealthBurstLoad.Attach(Trunk(), [burst], rises, GatewayRates(), NoNames).Should().BeFalse();

        burst.ErrorsAt.Should().BeNull();
        burst.LoadDownBps.Should().BeNull();
    }

    [Fact]
    public void Attach_LeavesOtherIncidentsAlone()
    {
        var drop = new LinkIncident { Start = T(41, 0), End = T(41, 5), Kind = IncidentKind.Drop };
        drop.Events.Add(new LinkEvent(T(41, 0), T(41, 1), LinkEventType.LinkDown, LinkSource.GatewaySwitchChip, LinkSide.Upstream));
        var rises = new Dictionary<LinkSide, List<LanHealthBurstLoad.Rise>>
        {
            [LinkSide.Upstream] = LanHealthBurstLoad.Rises(Trunk(), LinkSide.Upstream, GatewayErrors(), NoNames),
        };

        LanHealthBurstLoad.Attach(Trunk(), [drop], rises, GatewayRates(), NoNames).Should().BeFalse();

        drop.ErrorsAt.Should().BeNull();
        drop.LoadDownBps.Should().BeNull();
    }

    [Fact]
    public void Attach_RiseOutsideTheBurstsHour_DoesNotTimeIt()
    {
        var burst = HourBurst(LinkSide.Upstream);
        var rises = new Dictionary<LinkSide, List<LanHealthBurstLoad.Rise>>
        {
            [LinkSide.Upstream] = [new(Hour.AddMinutes(-3), Hour.AddMinutes(-1), 4)],
        };

        LanHealthBurstLoad.Attach(Trunk(), [burst], rises, GatewayRates(), NoNames).Should().BeFalse();

        burst.ErrorsAt.Should().BeNull();
    }

    // ---- Port keys and storage ----

    [Fact]
    public void PortKeys_CoverEverySeriesNameTheEndCanCarry()
    {
        var names = new Dictionary<(string, string), int> { [(SwitchMac, "Slot: 0 Port: 9 Gigabit")] = 9, [(SwitchMac, "Slot: 0 Port: 8 Gigabit")] = 8 };

        var keys = LanHealthEvidenceBuilder.PortKeys(Trunk().Downstream, names);

        keys.Should().Contain(["Port 9", "pt:9", "swchip:Port 9", "Slot: 0 Port: 9 Gigabit"]);
        keys.Should().NotContain("Slot: 0 Port: 8 Gigabit");
    }

    [Fact]
    public void Json_RoundTripsTheLoad_AndOldRowsReadAsUnknown()
    {
        var burst = HourBurst(LinkSide.Upstream);
        burst.ErrorsAt = T(41, 34.4);
        burst.LoadDownBps = 9_842_000_000.4;
        burst.LoadUpBps = 9_873_000_000;

        var back = LanHealthIncidentJson.Deserialize(LanHealthIncidentJson.Serialize([burst])).Single();

        back.ErrorsAt.Should().Be(T(41, 34.4));
        back.LoadDownBps.Should().Be(9_842_000_000);
        back.LoadUpBps.Should().Be(9_873_000_000);
        back.Count.Should().Be(8);
        back.SeenBy.Should().Contain(LinkSource.PortTableCounters);

        const string beforeLoad = """[{"S":"2026-01-01T16:00:00Z","E":"2026-01-01T17:00:00Z","K":3,"D":null,"C":8,"By":[9],"Miss":[],"X":null,"Xd":null,"Sp":null,"Err":0}]""";
        var old = LanHealthIncidentJson.Deserialize(beforeLoad).Single();
        old.Kind.Should().Be(IncidentKind.ErrorBurst);
        old.ErrorsAt.Should().BeNull();
        old.LoadDownBps.Should().BeNull();
        old.LoadUpBps.Should().BeNull();
    }

    [Fact]
    public void Json_LeavesOutEmptyFields()
    {
        var drop = new LinkIncident { Start = Hour, End = Hour.AddSeconds(5), Kind = IncidentKind.Drop };

        var json = LanHealthIncidentJson.Serialize([drop]);

        json.Should().NotContain("\"Ea\"").And.NotContain("\"Ld\"").And.NotContain("\"Xd\"");
        LanHealthIncidentJson.Deserialize(json).Single().Kind.Should().Be(IncidentKind.Drop);
    }
}
