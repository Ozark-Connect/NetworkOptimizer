using FluentAssertions;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.DevicePage;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.DevicePage;

public class DeviceEventLinksTests
{
    private const string Mac = "aa:bb:cc:dd:ee:ff";
    private const string Page = "/monitoring/device/aa%3Abb%3Acc%3Add%3Aee%3Aff";
    private static readonly DateTime At = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const string AtMs = "1767225600000";

    [Theory]
    [InlineData("https://old-name.example.com/monitoring?tab=lan-health&link=a%7C5-b%7C9&site=main")]
    [InlineData("/monitoring?tab=lan-health&link=a%7C5-b%7C9&site=main")]
    public void LinkAlert_OpensItsLink_OnThisHost(string sourceUrl)
    {
        DeviceEventLinks.ForAlert("monitoring.link_errors_cleared", sourceUrl, """{"link_id":"a|5-b|9"}""", Mac, At)
            .Should().Be(new DeviceEventLink("/monitoring?tab=lan-health&link=a%7C5-b%7C9&site=main", "View in LAN Health"));
    }

    [Fact]
    public void TargetAlert_OpensThatTarget_AtThatTime()
    {
        var link = DeviceEventLinks.ForAlert("monitoring.target_offline", "/monitoring?tab=performance&category=Fabric&wan=all",
            """{"target_id":"fabric-x"}""", Mac, At);
        link.Href.Should().Contain("tab=performance").And.Contain("target=fabric-x").And.Contain($"at={AtMs}").And.Contain("wan=lan");
        link.Card.Should().BeNull();
    }

    [Theory]
    [InlineData(DeviceHealthAlertEvaluator.HighCpuEventType, "/monitoring/device/x?at=1", "device-chart-cpu")]
    [InlineData(DeviceHealthAlertEvaluator.HighTemperatureEventType, "https://h.example.com/monitoring?tab=devices&at=1&device=x", "device-chart-temp")]
    [InlineData("device.offline", null, "device-chart-latency")]
    [InlineData("some.other", null, "device-health-charts-container")]
    public void AlertAboutTheDevice_StaysOnItsPage(string type, string? sourceUrl, string card)
    {
        var link = DeviceEventLinks.ForAlert(type, sourceUrl, null, Mac, At);
        link.Card.Should().Be(card);
        link.Href.Should().Be($"{Page}?at={AtMs}");
    }

    [Fact]
    public void PortAlert_StaysOnPortStatistics()
    {
        var link = DeviceEventLinks.ForAlert("some.port", "https://h.example.com/monitoring/device/x?site=main#port-statistics", null, Mac, At);
        link.Card.Should().Be(MonitoringLinks.PortStatisticsAnchor);
        link.Href.Should().Be($"{Page}?at={AtMs}#port-statistics");
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("//evil.example.com/x")]
    [InlineData("not a url")]
    public void LocalPath_RefusesAnythingButThisApp(string url) => DeviceEventLinks.LocalPath(url).Should().BeNull();

    [Theory]
    [InlineData(4, true, "/firmware-rollout?report=7")]    // inside the step
    [InlineData(4, false, "/firmware-rollout")]            // still running: no report yet
    [InlineData(14, true, "/firmware-rollout?report=7")]   // minutes after the return the step saw
    [InlineData(40, true, null)]                           // a later reboot of its own
    [InlineData(-30, true, null)]
    public void Reboot_OpensTheRolloutThatCausedIt(int minutes, bool hasReport, string? expected)
    {
        var steps = new[]
        {
            new DeviceEventLinks.RolloutStep(7, hasReport, "AA-BB-CC-DD-EE-FF", At, At.AddMinutes(10)),
            new DeviceEventLinks.RolloutStep(8, true, "00:11:22:33:44:55", At, At.AddMinutes(60)),
        };
        var link = DeviceEventLinks.ForReboot(Mac, At.AddMinutes(minutes), steps);
        if (expected != null) link.Href.Should().Be(expected);
        else link.Card.Should().Be("device-chart-cpu");
    }

    [Fact]
    public void ShapedWans_AreOnlyThoseWithSmartQueuesOn()
    {
        var wans = DeviceProcessMonitor.ShapedWans(
        [
            new WanInterfaceInfo { Name = "Example Dish", Interface = "eth0", TcInterface = "ifbeth0", WanIndex = 2, SmartqEnabled = false },
            new WanInterfaceInfo { Name = "Example Fiber", Interface = "eth6", TcInterface = "ifbeth6", WanIndex = 1, SmartqEnabled = true },
        ], new HashSet<string> { "eth6" });
        wans.Should().ContainSingle().Which.Should().Be(new DeviceShapedWan("WAN1", "WAN1 - Example Fiber", "eth6", "ifbeth6", true));
    }
}
