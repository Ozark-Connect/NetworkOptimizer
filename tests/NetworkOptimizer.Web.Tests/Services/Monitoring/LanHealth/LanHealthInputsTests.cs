using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>
/// LAN Health's inputs and storage: speed test attribution and norms, Port Anomalies, the stored incident JSON,
/// and the tolerant converters on the new UniFi fields.
/// </summary>
public class LanHealthInputsTests
{
    private static readonly DateTime Now = new(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);
    private const string Gw = "aa:bb:cc:00:00:01", Sw = "aa:bb:cc:00:00:02", Ap = "aa:bb:cc:00:00:03";

    private static LinkRecord Wired(string id, string up, string down, int speed = 2500, DeviceType upType = DeviceType.Gateway, string downName = "Switch A") => new()
    {
        Id = id, Kind = LinkKind.FabricWired, SpeedMbps = speed,
        Upstream = new LinkEnd { DeviceMac = up, DeviceName = "Gateway A", DeviceType = upType, PortIdx = 1 },
        Downstream = new LinkEnd { DeviceMac = down, DeviceName = downName, DeviceType = DeviceType.Switch },
    };

    private static readonly List<LinkRecord> Links = [Wired("gw-sw", Gw, Sw), Wired("sw-ap", Sw, Ap, upType: DeviceType.Switch, downName: "AP 1")];

    private static LanHealthSpeedTests.Test Test(DateTime at, double down, double up = 100, string shape = "s1", bool routed = false, params string[] hops) =>
        new(at, down, up, 0, shape, "ServerToDevice", routed, hops.Length > 0 ? hops : [Gw, Sw, Ap]);

    // ---- Speed tests ----

    [Fact]
    public void FromResults_KeepsSuccessfulTestsWithAPath_InHopOrder()
    {
        var path = new PathAnalysisResult { Path = new NetworkPath { TheoreticalMaxMbps = 2500, RequiresRouting = false, Hops = [new() { Order = 2, DeviceMac = "AA-BB-CC-00-00-03" }, new() { Order = 1, DeviceMac = Sw }] } };
        var ok = new Iperf3Result { Success = true, TestTime = Now, DownloadBitsPerSecond = 900e6, UploadBitsPerSecond = 800e6, Direction = SpeedTestDirection.ServerToDevice, ParallelStreams = 4, PathAnalysis = path };
        var failed = new Iperf3Result { Success = false, TestTime = Now, PathAnalysis = path };
        var noPath = new Iperf3Result { Success = true, TestTime = Now };
        var t = LanHealthSpeedTests.FromResults([ok, failed, noPath]).Single();
        t.HopMacs.Should().Equal(Sw, Ap);
        t.DownMbps.Should().Be(900);
        t.Shape.Should().Be("2500|2|ServerToDevice|4|False");
    }

    [Theory]
    [InlineData(HopType.Tailscale, false)]
    [InlineData(HopType.Teleport, false)]
    [InlineData(HopType.Vpn, false)]
    [InlineData(HopType.Wan, false)]
    [InlineData(HopType.Client, true)]
    public void FromResults_DropsExternalTests_TheyRunAtTheTunnelsOrTheWansSpeed(HopType edge, bool external)
    {
        // A remote client's or a WAN test crosses LAN links but is limited by the tunnel or the WAN, so it judges none of them.
        var path = new NetworkPath { Hops = [new() { Order = -1, Type = edge }, new() { Order = 0, Type = HopType.Gateway, DeviceMac = Gw }, new() { Order = 1, Type = HopType.Switch, DeviceMac = Sw }] };
        var result = new Iperf3Result { Success = true, TestTime = Now, Direction = SpeedTestDirection.BrowserToServer, PathAnalysis = new PathAnalysisResult { Path = path } };
        LanHealthSpeedTests.FromResults([result]).Should().HaveCount(external ? 1 : 0);
    }

    [Fact]
    public void FromResults_DropsAPathMarkedExternal()
    {
        var path = new NetworkPath { IsExternalPath = true, Hops = [new() { Order = 0, Type = HopType.Gateway, DeviceMac = Gw }, new() { Order = 1, Type = HopType.Client }] };
        var result = new Iperf3Result { Success = true, TestTime = Now, Direction = SpeedTestDirection.OpenSpeedTestWan, PathAnalysis = new PathAnalysisResult { Path = path } };
        LanHealthSpeedTests.FromResults([result]).Should().BeEmpty();
    }

    [Fact]
    public void Norms_NeedThreeTestsOfAShape()
    {
        var norms = LanHealthSpeedTests.Norms([Test(Now, 900), Test(Now, 940), Test(Now, 920), Test(Now, 100, shape: "s2"), Test(Now, 110, shape: "s2")]);
        norms.Should().ContainKey("s1").WhoseValue.Down.Should().Be(920);
        norms.Should().NotContainKey("s2");
    }

    [Fact]
    public void Attribute_PutsATestOnEveryLinkItCrossed_InTheWindow()
    {
        var tests = new[] { Test(Now.AddDays(-3), 900), Test(Now.AddDays(-2), 920), Test(Now.AddDays(-1), 940), Test(Now.AddHours(-1), 400), Test(Now.AddHours(-2), 300, hops: [Gw, Sw]) };
        var byLink = LanHealthSpeedTests.Attribute(tests, Links, Now.AddHours(-48), Now);
        byLink["gw-sw"].Should().HaveCount(4, "three whole-path tests from the window's start on, and the one to the switch; the 3-day-old one is out");
        byLink["sw-ap"].Should().HaveCount(3).And.OnlyContain(t => t.NormDownMbps == 900, "the median of every whole-path test");
    }

    [Fact]
    public void NewestSince_TheNewestTestOnEachAskedLink_WithItsNorm()
    {
        var tests = new[]
        {
            Test(Now.AddDays(-40), 990), Test(Now.AddDays(-9), 900), Test(Now.AddDays(-7), 920), Test(Now.AddDays(-5), 940, hops: [Gw, Sw]),
            Test(Now.AddDays(-6), 910),
        };
        var newest = LanHealthSpeedTests.NewestSince(tests, Links, new HashSet<string> { "gw-sw", "sw-ap" }, Now - LanHealthSpeedTests.TestedWithin);
        newest["gw-sw"].DownMbps.Should().Be(940, "the 5-day-old test to the switch is the newest across that link");
        newest["sw-ap"].DownMbps.Should().Be(910);
        newest["sw-ap"].NormDownMbps.Should().Be(920, "the median of every test of its shape, the 40-day-old one included");
        LanHealthSpeedTests.NewestSince(tests, Links, new HashSet<string> { "sw-ap" }, Now - LanHealthSpeedTests.TestedWithin).Keys.Should().Equal("sw-ap");
        LanHealthSpeedTests.NewestSince([Test(Now.AddDays(-40), 990)], Links, new HashSet<string> { "sw-ap" }, Now - LanHealthSpeedTests.TestedWithin)
            .Should().BeEmpty("a test older than 30 days does not show");
    }

    [Fact]
    public void Attribute_AHairpinTest_IsOneTestOnEachLinkItCrossesTwice()
    {
        // A routed test from below the AP to a server below it: AP, switch, gateway, switch, AP.
        var hairpin = Test(Now.AddHours(-1), 9800, routed: true, hops: [Ap, Sw, Gw, Sw, Ap]);
        var byLink = LanHealthSpeedTests.Attribute([hairpin], Links, Now.AddHours(-48), Now);
        byLink["gw-sw"].Should().ContainSingle();
        byLink["sw-ap"].Should().ContainSingle();
        LanHealthSpeedTests.Crossed(hairpin, Links).Select(l => l.Id).Should().Equal("sw-ap", "gw-sw");
    }

    [Fact]
    public void Attribute_TwoTestsAtTheSameTime_StayTwo()
    {
        var a = Test(Now.AddHours(-1), 900, hops: [Gw, Sw]);
        var b = Test(Now.AddHours(-1), 900, hops: [Gw, Sw]);
        LanHealthSpeedTests.Attribute([a, b], Links, Now.AddHours(-48), Now)["gw-sw"].Should().HaveCount(2, "only a repeat within one test's path collapses");
    }

    [Fact]
    public void GatewayForwarding_RoutedTestsAgainstNormsFromBeforeTheWindow()
    {
        var tests = new List<LanHealthSpeedTests.Test>
        {
            Test(Now.AddDays(-5), 900, routed: true), Test(Now.AddDays(-4), 900, routed: true), Test(Now.AddDays(-3), 900, routed: true),
            Test(Now.AddHours(-2), 360, up: 0, routed: true), Test(Now.AddHours(-1), 450, up: 0, routed: true), Test(Now.AddHours(-1), 100, up: 0),
        };
        var g = LanHealthSpeedTests.GatewayForwarding(tests, Now.AddHours(-48), Now)!.Value;
        g.Tests.Should().Be(2, "the unrouted test is not the gateway's");
        g.RatioToNorm.Should().BeApproximately(0.45, 1e-9);
        LanHealthSpeedTests.GatewayForwarding(tests.Take(3).ToList(), Now.AddHours(-48), Now).Should().BeNull();
    }

    [Fact]
    public void Suggestions_ForEachUntestedFabricLink_TheCheapestTest()
    {
        var s = LanHealthSpeedTests.Suggestions([Test(Now.AddDays(-2), 900, hops: [Gw, Sw])], Links, Now, mac => mac == Ap).ToList();
        s.Should().ContainSingle().Which.Body.Should().Be("No speed test in 30 days. Run a LAN Speed Test to AP 1.");
        LanHealthSpeedTests.Suggestions([], [Links[0]], Now, _ => false).Single().Body
            .Should().Be("No speed test in 30 days. Run a Client Speed Test from a wired client below Switch A.");
    }

    [Fact]
    public void CrossVlanCandidate_AFastWiredClientOnAnotherNetwork()
    {
        var clients = new List<(string, string, string?, int?, string?)>
        {
            ("aa:bb:cc:00:01:01", "Workstation", "Office", 2500, Sw),
            ("aa:bb:cc:00:01:02", "Printer", "Office", 100, Sw),
            ("aa:bb:cc:00:01:03", "NAS", "Default", 10000, Sw),
        };
        var f = LanHealthSpeedTests.CrossVlanCandidate([], Links, clients, "Default", Now)!;
        f.Title.Should().Be("Cross-VLAN Test: Workstation");
        LanHealthSpeedTests.CrossVlanCandidate([Test(Now.AddDays(-1), 900, routed: true)], Links, clients, "Default", Now).Should().BeNull("a routed test already ran");
    }

    // ---- Port Anomalies ----

    [Fact]
    public void PortInsights_ReadUniFisCurrentScoresPerPort()
    {
        // As a UniFi Network 11.1 console returned it, 2026-11-23.
        var real = JsonDocument.Parse("""[{"mac":"1C:0B:8B:08:C5:A4","port_anomalies":[{"port_idx":9,"score":[{"anomaly_category":"CABLE_POWER","anomaly_score":70}],"unit_id":null}]}]""").RootElement;
        var a = LanHealthPortInsights.Parse(real).Single();
        a.Should().Be(new LanHealthPortInsights.Anomaly("1c:0b:8b:08:c5:a4", 9, "CABLE_POWER", 70));
        LanHealthPortInsights.Parse(JsonDocument.Parse("[]").RootElement).Should().BeEmpty();
        LanHealthPortInsights.Parse(JsonDocument.Parse("""{"data":[{"mac":"x","port_anomalies":"none"}]}""").RootElement).Should().BeEmpty();
    }
    // ---- Stored incidents ----

    [Fact]
    public void IncidentJson_RoundTripsWhatTheDetectorsRead()
    {
        var i = new LinkIncident { Start = Now, End = Now.AddSeconds(4), Kind = IncidentKind.Drop, Count = 1, Explained = ExplainReason.BackhaulChannelChange, ExplainedDetail = "116>36", SpeedAfterMbps = 2500, AttachedErrors = 3 };
        i.SeenBy.Add(LinkSource.ApKernelLog);
        i.MissedBy.Add(LinkSource.SwitchLinkDownCount);
        i.Events.Add(new LinkEvent(Now, Now, LinkEventType.LinkDown, LinkSource.ApKernelLog, LinkSide.Downstream));
        i.Events.Add(new LinkEvent(Now.AddSeconds(4), Now.AddSeconds(4), LinkEventType.LinkUp, LinkSource.ApKernelLog, LinkSide.Downstream));
        var back = LanHealthIncidentJson.Deserialize(LanHealthIncidentJson.Serialize([i])).Single();
        back.Should().BeEquivalentTo(i, o => o.Excluding(x => x.Events));
        back.DownSeconds.Should().Be(i.DownSeconds);
        back.Start.Kind.Should().Be(DateTimeKind.Utc);
        LanHealthIncidentJson.Deserialize("{broken").Should().BeEmpty();
    }

    // ---- Tolerant converters ----

    private sealed class Counters
    {
        [JsonPropertyName("n")]
        [JsonConverter(typeof(FlexibleNullableLongConverter))]
        public long? N { get; set; }

        [JsonPropertyName("items")]
        [JsonConverter(typeof(FlexibleObjectListConverter<Item>))]
        public List<Item>? Items { get; set; }
    }

    private sealed class Item
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }
    }

    [Theory]
    [InlineData("""{"n":12}""", 12L)]
    [InlineData("""{"n":"12"}""", 12L)]
    [InlineData("""{"n":12.9}""", 12L)]
    [InlineData("""{"n":""}""", null)]
    [InlineData("""{"n":true}""", null)]
    [InlineData("""{"n":null}""", null)]
    [InlineData("""{}""", null)]
    public void FlexibleNullableLong_KeepsNotReportedApartFromZero(string json, long? expected) =>
        JsonSerializer.Deserialize<Counters>(json)!.N.Should().Be(expected);

    [Fact]
    public void FlexibleObjectList_SkipsABadItemOrANonArray()
    {
        JsonSerializer.Deserialize<Counters>("""{"items":[{"id":1},{"id":"x"},{"id":3}]}""")!.Items!.Select(i => i.Id).Should().Equal(1, 3);
        // A lone object is one entry (some firmware drops the array); a scalar is no list at all.
        JsonSerializer.Deserialize<Counters>("""{"items":{"id":1},"n":5}""")!.Should().Match<Counters>(c => c.Items!.Single().Id == 1 && c.N == 5);
        JsonSerializer.Deserialize<Counters>("""{"items":"x","n":5}""")!.Should().Match<Counters>(c => c.Items == null && c.N == 5);
    }

    [Theory]
    [InlineData("""{"port_idx":3,"last_connection":{"mac":"aa:bb:cc:00:00:01","last_seen":1763900000}}""", "aa:bb:cc:00:00:01")]
    [InlineData("""{"port_idx":3,"last_connection":"none"}""", null)]
    [InlineData("""{"port_idx":3,"last_connection":[]}""", null)]
    public void LastConnection_AnOddShapeNeverFailsThePort(string json, string? mac)
    {
        var port = JsonSerializer.Deserialize<SwitchPort>(json)!;
        port.PortIdx.Should().Be(3);
        port.LastConnection?.Mac.Should().Be(mac);
        if (mac == null) port.LastConnection.Should().BeNull();
    }

    [Fact]
    public void PortInsightsNotes_OnAFlaggedEnabledPort_UnlessOurOwnFindingCoversIt()
    {
        var link = new LinkHealth { Link = Wired("gw-sw", Gw, Sw) };
        var devices = new List<UniFiDeviceResponse> { new() { Mac = Gw, PortTable = [new SwitchPort { PortIdx = 1, Enable = true }, new SwitchPort { PortIdx = 9, Enable = false }] } };
        var flag = new LanHealthPortInsights.Anomaly(Gw, 1, "CABLE_POWER", 70);
        LanHealthPortInsights.Notes([link], [flag], devices).Single().Body.Should().Be("UniFi Network flags this port: cable power (score 70).");
        LanHealthPortInsights.Notes([link], [flag with { PortIdx = 9 }], devices).Should().BeEmpty("a disabled port is lab work, not the link");
        link.Findings.Add(new LinkFinding { Detector = Detectors.LinkDrops, Points = 20 });
        LanHealthPortInsights.Notes([link], [flag], devices).Should().BeEmpty("our own finding wins");
    }
}