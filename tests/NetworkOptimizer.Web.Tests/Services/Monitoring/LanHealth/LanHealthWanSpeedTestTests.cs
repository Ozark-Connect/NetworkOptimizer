using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>
/// WAN Speed Tests on LAN Health's Timeline: a WAN test that crossed a link during an incident is shown as context for
/// it, and never reaches the norms, the scoring, or the Speed Tests card.
/// </summary>
public class LanHealthWanSpeedTestTests
{
    private const string Gw = "aa:bb:cc:00:00:01", Sw = "aa:bb:cc:00:00:02", Server = "aa:bb:cc:00:00:09";
    private static readonly DateTime Hour = new(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime TestAt = Hour.AddMinutes(43).AddSeconds(59);

    private static LinkRecord Trunk() => new()
    {
        Id = "gw-sw", Kind = LinkKind.FabricWired, SpeedMbps = 10000,
        Upstream = new LinkEnd { DeviceMac = Gw, DeviceName = "Gateway", DeviceType = DeviceType.Gateway, PortIdx = 5 },
        Downstream = new LinkEnd { DeviceMac = Sw, DeviceName = "Switch", DeviceType = DeviceType.Switch, PortIdx = 9 },
    };

    // A WAN test from a server behind the switch: WAN, Gateway, Switch, server.
    private static Iperf3Result WanResult(SpeedTestDirection direction = SpeedTestDirection.UwnWan, string? wan = "WAN", int id = 7117) => new()
    {
        Id = id, Success = true, TestTime = TestAt, Direction = direction, DurationSeconds = 8, WanNetworkGroup = wan,
        DownloadBitsPerSecond = 997e6, UploadBitsPerSecond = 930e6,
        PathAnalysis = new PathAnalysisResult
        {
            Path = new NetworkPath
            {
                IsExternalPath = true,
                Hops = [new() { Order = 0, Type = HopType.Wan }, new() { Order = 1, Type = HopType.Gateway, DeviceMac = Gw },
                    new() { Order = 2, Type = HopType.Switch, DeviceMac = Sw }, new() { Order = 3, Type = HopType.Server, DeviceMac = Server }],
            },
        },
    };

    private static LinkSpeedTest LanTest(DateTime at, double down) =>
        new(at, down, down, 0, "s1", "ServerToDevice", null, null, false, ResultId: 1);

    private static LinkSpeedTest WanTest(bool errorsDuring) =>
        new(TestAt, 997, 930, 0, "w", "UwnWan", null, null, false, ResultId: 7117, Direction: SpeedTestDirection.UwnWan,
            DurationSeconds: 8, ErrorsDuring: errorsDuring, Href: "/wan-speedtest?wan=wan&result=7117");

    private static LinkIncident HourWide(IncidentKind kind = IncidentKind.ErrorBurst) => new() { Start = Hour, End = Hour.AddHours(1), Kind = kind };

    // ---- Reading results ----

    [Theory]
    [InlineData(SpeedTestDirection.CloudflareWan)]
    [InlineData(SpeedTestDirection.UwnWan)]
    [InlineData(SpeedTestDirection.OpenSpeedTestWan)]
    public void FromWanResults_KeepsAWanTestWithItsLanHops(SpeedTestDirection direction)
    {
        var t = LanHealthSpeedTests.FromWanResults([WanResult(direction)]).Single();
        t.HopMacs.Should().Equal(Gw, Sw, Server);
        t.ResultId.Should().Be(7117);
        t.DurationSeconds.Should().Be(8);
    }

    [Fact]
    public void FromWanResults_LinksTheResultOnWanSpeedTest_OnItsWan()
    {
        LanHealthSpeedTests.FromWanResults([WanResult(wan: "WAN2")]).Single().Href.Should().Be("/wan-speedtest?wan=wan2&result=7117");
    }

    [Theory]
    [InlineData(SpeedTestDirection.ServerToDevice)]
    [InlineData(SpeedTestDirection.ClientToServer)]
    [InlineData(SpeedTestDirection.BrowserToServer)]
    public void FromWanResults_LeavesLanTestsOut(SpeedTestDirection direction)
    {
        LanHealthSpeedTests.FromWanResults([WanResult(direction)]).Should().BeEmpty();
    }

    [Fact]
    public void FromResults_NeverKeepsAWanTest_EvenOnAPathNotMarkedExternal()
    {
        var r = WanResult();
        r.PathAnalysis!.Path!.IsExternalPath = false;
        r.PathAnalysis.Path.Hops.RemoveAt(0);
        LanHealthSpeedTests.FromResults([r]).Should().BeEmpty();
    }

    [Fact]
    public void FromWanResults_DropsAFailedTestOrOneWithoutAPath()
    {
        var failed = WanResult();
        failed.Success = false;
        var noPath = WanResult();
        noPath.PathAnalysis = null;
        LanHealthSpeedTests.FromWanResults([failed, noPath]).Should().BeEmpty();
    }

    // ---- Attribution ----

    [Fact]
    public void Attribute_PutsAWanTestOnTheLinksItCrossed_WithNoNorm()
    {
        var wan = LanHealthSpeedTests.FromWanResults([WanResult()]);
        var t = LanHealthSpeedTests.Attribute(wan, [Trunk()], Hour, Hour.AddHours(1))["gw-sw"].Single();
        t.IsWan.Should().BeTrue();
        t.Href.Should().Be("/wan-speedtest?wan=wan&result=7117");
        t.NormDownMbps.Should().BeNull();
    }

    [Fact]
    public void Attribute_WanTestsNeverShapeALanNorm()
    {
        var lan = Enumerable.Range(0, 3).Select(k => new LanHealthSpeedTests.Test(Hour.AddMinutes(k), 9000, 9000, 0, "s1", "ServerToDevice", false, [Gw, Sw]));
        // Same shape on purpose: only the direction keeps a 1 Gbps WAN test out of the 9 Gbps norm.
        var wan = Enumerable.Range(0, 5).Select(k => new LanHealthSpeedTests.Test(Hour.AddMinutes(10 + k), 1000, 900, 0, "s1", "UwnWan", false, [Gw, Sw],
            Direction: SpeedTestDirection.UwnWan));
        var t = LanHealthSpeedTests.Attribute(lan.Concat(wan).ToList(), [Trunk()], Hour, Hour.AddHours(1))["gw-sw"];
        t.Where(x => !x.IsWan).Should().OnlyContain(x => x.NormDownMbps == 9000);
    }

    [Fact]
    public void SplitWan_TakesWanTestsOutOfTheLinkList()
    {
        var attributed = new Dictionary<string, List<LinkSpeedTest>>
        {
            ["gw-sw"] = [LanTest(TestAt, 9000), WanTest(true)],
            ["other"] = [WanTest(false)],
        };
        var wan = LanHealthSpeedTests.SplitWan(attributed);
        attributed["gw-sw"].Should().ContainSingle().Which.IsWan.Should().BeFalse();
        attributed.Should().NotContainKey("other");
        wan["gw-sw"].Should().ContainSingle().Which.ResultId.Should().Be(7117);
        wan["other"].Should().ContainSingle();
    }

    // ---- Marking ----

    [Fact]
    public void ErrorBurst_MarksAWanTestThatSawTheErrors()
    {
        var burst = HourWide();
        var t = LanHealthReportBuilder.WanTestsDuring([WanTest(true)], [burst]).Single();
        t.MarkedBy.Should().BeSameAs(burst);
    }

    [Fact]
    public void ErrorBurst_LeavesAWanTestWithoutErrorsDuringIt()
    {
        LanHealthReportBuilder.WanTestsDuring([WanTest(false)], [HourWide()]).Should().BeEmpty();
    }

    [Fact]
    public void ExplainedIncident_MarksNoWanTest()
    {
        var burst = HourWide();
        burst.Explained = ExplainReason.DeviceProvisioning;
        LanHealthReportBuilder.WanTestsDuring([WanTest(true)], [burst]).Should().BeEmpty();
    }

    [Fact]
    public void DiscardBurst_MarksNoWanTest()
    {
        LanHealthReportBuilder.WanTestsDuring([WanTest(true)], [HourWide(IncidentKind.DiscardBurst)]).Should().BeEmpty();
    }

    [Fact]
    public void Build_PutsWanTestsOnTheTimelineOnly_NeverInSpeedTests()
    {
        var link = Trunk();
        var burst = HourWide();
        var row = new LanHealthLinkHour { LinkId = link.Id, HourStart = Hour, ErrorBursts = 1, IncidentsJson = LanHealthEvidenceBuilder.StoredIncidents([burst]) };
        var rows = new Dictionary<string, List<LanHealthLinkHour>> { [link.Id] = [row] };
        var report = LanHealthReportBuilder.Build([link], rows, new Dictionary<string, List<LanHealthLinkHour>>(), [], false, null, FindingText.Utc,
            Hour, Hour.AddHours(1), speedTests: new Dictionary<string, List<LinkSpeedTest>> { [link.Id] = [LanTest(Hour.AddMinutes(5), 9000)] },
            wanTests: new Dictionary<string, List<LinkSpeedTest>> { [link.Id] = [WanTest(true)] });
        var health = report.Links.Single();
        health.SpeedTests.Should().ContainSingle().Which.IsWan.Should().BeFalse();
        var wan = health.WanTestsDuring.Should().ContainSingle().Subject;
        wan.MarkedBy.Should().NotBeNull();
        wan.MarkedBy!.Kind.Should().Be(IncidentKind.ErrorBurst);
    }
}
