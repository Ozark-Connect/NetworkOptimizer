using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Alerts.Models;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Endpoints;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.DevicePage;
using NetworkOptimizer.Web.Services.Firmware;
using NetworkOptimizer.Web.Services.Monitoring;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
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
    [InlineData(14, true, "/firmware-rollout?report=7")]   // minutes after the return the step saw
    [InlineData(40, true, null)]                           // a later reboot of its own
    [InlineData(40, false, "/firmware-rollout?report=7")]  // no return seen: the step still owns its first hour
    [InlineData(70, false, null)]
    [InlineData(-30, true, null)]
    public void Reboot_OpensTheRolloutThatCausedIt(int minutes, bool cameBack, string? expected)
    {
        var steps = new[]
        {
            new DeviceEventLinks.RolloutStep(7, "AA-BB-CC-DD-EE-FF", At, cameBack ? At.AddMinutes(10) : null),
            new DeviceEventLinks.RolloutStep(8, "00:11:22:33:44:55", At, At.AddMinutes(60)),
        };
        var link = DeviceEventLinks.ForReboot(Mac, At.AddMinutes(minutes), steps);
        if (expected != null) link.Href.Should().Be(expected);
        else link.Card.Should().Be("device-chart-cpu");
    }

    [Fact]
    public void Reboot_InTwoRollouts_OpensTheLaterOne()
    {
        var steps = new[] { new DeviceEventLinks.RolloutStep(7, Mac, At, At.AddMinutes(10)), new DeviceEventLinks.RolloutStep(8, Mac, At.AddMinutes(8), null) };
        DeviceEventLinks.ForReboot(Mac, At.AddMinutes(11), steps).Href.Should().Be("/firmware-rollout?report=8");
    }

    [Fact]
    public void RolloutAlertOnADevice_OpensItsReport()
    {
        DeviceEventLinks.ForAlert(RolloutAlerts.ResourceRegression, "https://h.example.com" + RolloutAlerts.PlanUrl(7) + "&site=main", null, Mac, At)
            .Should().Be(new DeviceEventLink("/firmware-rollout?report=7&site=main", "View in Firmware Rollout"));
    }

    [Theory]
    [InlineData("AA-BB-CC-DD-EE-FF", true)]
    [InlineData("aabbccddeeff", true)]
    [InlineData("00:11:22:33:44:55", true)]
    [InlineData("00:11:22:33:44:56", false)]
    [InlineData("", false)]
    public void Touches_MatchesEitherEnd(string mac, bool expected)
    {
        LanLinkBuilder.Touches(LanLinkBuilder.WiredId(Mac, 5, "00:11:22:33:44:55", 9), mac).Should().Be(expected);
        LanLinkBuilder.Touches(LanLinkBuilder.MeshId(Mac, "00:11:22:33:44:55"), mac).Should().Be(expected);
    }

    [Fact]
    public void Touches_AnAccessLink_IsItsSwitchOnly()
    {
        LanLinkBuilder.Touches(LanLinkBuilder.AccessId(Mac, 7), Mac).Should().BeTrue();
        LanLinkBuilder.Touches(LanLinkBuilder.AccessId(Mac, 7), "00:11:22:33:44:55").Should().BeFalse();
    }

    [Fact]
    public async Task LinkAlert_ShowsOnBothEnds_OfAPageAboutOneDevice_AndOnceOnEveryDevicesCharts()
    {
        const string down = "00:11:22:33:44:55", other = "00:11:22:33:44:66";
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<NetworkOptimizerDbContext>().UseSqlite(connection).Options;
        await using var db = new NetworkOptimizerDbContext(options);
        await db.Database.EnsureCreatedAsync();
        AlertHistoryEntry Alert(string title, string? device, string? context, DateTime? at = null) => new()
        {
            EventType = "monitoring.link_errors", Source = "monitoring", Title = title, Message = "m", DeviceId = device,
            ContextJson = context, TriggeredAt = at ?? At,
        };
        db.AlertHistory.AddRange(
            Alert("trunk", Mac, JsonSerializer.Serialize(new Dictionary<string, string> { ["link_id"] = LanLinkBuilder.WiredId(Mac, 5, down, 9) })),
            Alert("access", Mac, JsonSerializer.Serialize(new Dictionary<string, string> { ["link_id"] = LanLinkBuilder.AccessId(Mac, 7) })),
            Alert("own", "001122334455", null),
            Alert("wan", "wan3", "{\"wan\":\"wan3\"}"),
            Alert("broken", Mac, "{\"link_id\":"),
            Alert("old", Mac, JsonSerializer.Serialize(new Dictionary<string, string> { ["link_id"] = LanLinkBuilder.WiredId(Mac, 5, down, 9) }), At.AddDays(-2)));
        await db.SaveChangesAsync();

        async Task<IEnumerable<string>> On(bool farEnds, params string[] macs)
        {
            var map = macs.ToDictionary(m => m.Replace(":", ""), m => (Key: m, Name: m));
            var alerts = await DeviceHealthChartEndpoints.DeviceAlertsAsync(db, map, At.AddHours(-1), At.AddHours(1), farEnds, CancellationToken.None);
            return alerts.Select(a => $"{a.Title}@{a.Series.Key}");
        }

        (await On(true, down)).Should().BeEquivalentTo([$"trunk@{down}", $"own@{down}"]);
        (await On(true, Mac)).Should().BeEquivalentTo([$"trunk@{Mac}", $"access@{Mac}", $"broken@{Mac}"]);
        (await On(true, other)).Should().BeEmpty();
        (await On(false, Mac, down, other)).Should().BeEquivalentTo([$"trunk@{Mac}", $"access@{Mac}", $"broken@{Mac}", $"own@{down}"]);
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
