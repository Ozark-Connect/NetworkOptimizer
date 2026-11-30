using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;
using static NetworkOptimizer.Storage.Services.MonitoringInfluxClient;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>A device reboot explains the drops on its links, keyed by the bare MAC the reboot records carry.</summary>
public class LanHealthRebootExplainTests
{
    private const string CoreMac = "aa:bb:cc:00:00:02";
    private const string AccessMac = "aa:bb:cc:00:00:04";
    private const string OtherMac = "aa:bb:cc:00:00:09";
    private static readonly DateTime Hour = new(2026, 1, 1, 2, 0, 0, DateTimeKind.Utc);

    private static LinkRecord CoreToAccess() => new()
    {
        Id = $"{CoreMac}|6-{AccessMac}|2",
        Kind = LinkKind.FabricWired,
        Upstream = new LinkEnd { DeviceMac = CoreMac, DeviceName = "Switch Core", DeviceType = DeviceType.Switch, PortIdx = 6, PortName = "Port 6" },
        Downstream = new LinkEnd { DeviceMac = AccessMac, DeviceName = "Switch Access", DeviceType = DeviceType.Switch, PortIdx = 2 },
        SpeedMbps = 10000,
        FullDuplex = true,
    };

    /// <summary>The switch saw three relinks on the port this hour; <paramref name="explain"/> is what the engine found.</summary>
    private static LanHealthEvidenceBuilder.LinkHour ThreeRelinks(params ExplainWindow[] explain)
    {
        var link = CoreToAccess();
        var ports = new[] { new PortFieldStats(Hour, CoreMac, "Port 6", "pt:6", "link_down_count", 1, 4, 1, 4, null) };
        return LanHealthEvidenceBuilder.BuildHour(link,
            new LanHealthEvidenceBuilder.HourInputs { Hour = Hour, Ports = ports, Explain = explain },
            new Dictionary<string, LinkRecord> { [AccessMac] = link }, new Dictionary<string, HashSet<string>>(), 1);
    }

    private static ExplainWindow Reboot(string recordMac, int minute, string? cause = "PowerLoss") =>
        new(Hour.AddMinutes(minute - 3), Hour.AddMinutes(minute + 3), LanLinkBuilder.Mac(recordMac), ExplainReason.DeviceRebooted, cause);

    [Theory]
    [InlineData("aabbcc000002", "aa:bb:cc:00:00:02")]
    [InlineData("AABBCC000002", "aa:bb:cc:00:00:02")]
    [InlineData("aa:bb:cc:00:00:02", "aa:bb:cc:00:00:02")]
    [InlineData("AA-BB-CC-00-00-02", "aa:bb:cc:00:00:02")]
    [InlineData(" aabbcc000002 ", "aa:bb:cc:00:00:02")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Mac_BareOrSeparated_IsTheColonForm(string? input, string expected) =>
        LanLinkBuilder.Mac(input).Should().Be(expected);

    [Theory]
    [InlineData("access")]
    [InlineData("aabbcc00000g")]
    [InlineData("aabbcc0000020")]
    public void Mac_NotABareMac_IsLeftAlone(string input) =>
        LanLinkBuilder.Mac(input).Should().Be(input);

    [Fact]
    public void BareMacReboot_OfTheUpstreamSwitch_ExplainsTheRelinks()
    {
        var built = ThreeRelinks(Reboot("aabbcc000002", 38));
        built.Incidents.Should().ContainSingle(i => i.Kind == IncidentKind.Relink && i.Count == 3);
        built.Incidents.Single().Explained.Should().Be(ExplainReason.DeviceRebooted);
        built.Row.DropsExplained.Should().Be(3);
    }

    [Fact]
    public void BareMacReboot_OfTheDownstreamSwitch_ExplainsTheRelinks()
    {
        var built = ThreeRelinks(Reboot("aabbcc000004", 39));
        built.Incidents.Single().Explained.Should().Be(ExplainReason.DeviceRebooted);
    }

    [Fact]
    public void Reboot_OfADeviceOffTheLink_ExplainsNothing()
    {
        var built = ThreeRelinks(Reboot("aabbcc000009", 38));
        built.Incidents.Single().Explained.Should().BeNull();
        built.Row.DropsExplained.Should().Be(0);
    }

    [Fact]
    public void PowerLoss_OfTheDownstreamAlone_StaysAPowerLoss()
    {
        ThreeRelinks(Reboot("aabbcc000004", 39)).Incidents.Single().ExplainedDetail.Should().Be("PowerLoss");
    }

    [Fact]
    public void PowerLoss_WhileTheUpstreamAlsoRebooted_IsNotTheDownstreamsOwn()
    {
        // A site outage: the switch above lost power too, so PoE Power Cycling must not count it.
        var windows = LanHealthEvidenceBuilder.PowerLossOfDownstreamOnly(
            [Reboot("aabbcc000002", 38), Reboot("aabbcc000004", 39)], CoreMac, AccessMac);
        windows.Should().OnlyContain(w => w.Detail == null);
        ThreeRelinks(Reboot("aabbcc000002", 38), Reboot("aabbcc000004", 39)).Incidents.Single().ExplainedDetail.Should().BeNull();
    }

    [Fact]
    public void PowerLoss_WithAnUpstreamRebootHoursAway_StaysAPowerLoss()
    {
        var windows = LanHealthEvidenceBuilder.PowerLossOfDownstreamOnly(
            [new ExplainWindow(Hour.AddHours(-5), Hour.AddHours(-5).AddMinutes(6), CoreMac, ExplainReason.DeviceRebooted, "PowerLoss"), Reboot("aabbcc000004", 39)],
            CoreMac, AccessMac);
        windows.Single(w => w.DeviceMac == AccessMac).Detail.Should().Be("PowerLoss");
        windows.Single(w => w.DeviceMac == CoreMac).Detail.Should().BeNull("only the downstream device's power loss is the link's");
    }

    // ---- Reboot windows and the reboot-loop guard ----

    /// <summary>A reboot record as Influx returns it: bare MAC, the cause as a RebootCategory name.</summary>
    private static DeviceRebootPoint Point(string bareMac, DateTime bootedAt, string category = "Unknown") =>
        new() { DeviceMac = bareMac, BootedAt = bootedAt, Category = category, Summary = "", Source = "DeviceState" };

    /// <summary>The windows the engine builds for the hour, from a day of reboot records.</summary>
    private static List<ExplainWindow> HourWindows(params DeviceRebootPoint[] points) =>
        LanHealthEngine.RebootWindows(points, Hour.AddMinutes(-10)).ToList();

    [Fact]
    public void AnUnknownBoot_ExplainsTheRelinks()
    {
        var windows = HourWindows(Point("aabbcc000004", Hour.AddMinutes(39)));

        windows.Should().ContainSingle().Which.Should().Be(
            new ExplainWindow(Hour.AddMinutes(36), Hour.AddMinutes(42), AccessMac, ExplainReason.DeviceRebooted, "Unknown"));
        var built = ThreeRelinks([.. windows]);
        built.Incidents.Single().Explained.Should().Be(ExplainReason.DeviceRebooted);
        built.Row.DropsExplained.Should().Be(3);
    }

    [Fact]
    public void TwoUnknownBootsInADay_BothExplain()
    {
        HourWindows(Point("aabbcc000004", Hour.AddHours(-6)), Point("aabbcc000004", Hour.AddMinutes(39)))
            .Should().ContainSingle(w => w.Start == Hour.AddMinutes(36));
    }

    [Fact]
    public void TheThirdUnknownBootInADay_IsARebootLoop_AndExplainsNothing()
    {
        var windows = HourWindows(
            Point("aabbcc000004", Hour.AddHours(-20)), Point("aabbcc000004", Hour.AddHours(-9)), Point("aabbcc000004", Hour.AddMinutes(39)));

        windows.Should().BeEmpty();
        var built = ThreeRelinks([.. windows]);
        built.Incidents.Single().Explained.Should().BeNull("a switch rebooting with no reason must leave its link Flapping");
        built.Row.DropsExplained.Should().Be(0);
    }

    [Fact]
    public void UnknownBootsMoreThanADayApart_AreNotALoop()
    {
        HourWindows(Point("aabbcc000004", Hour.AddHours(-50)), Point("aabbcc000004", Hour.AddHours(-25)), Point("aabbcc000004", Hour.AddMinutes(39)))
            .Should().ContainSingle();
    }

    [Fact]
    public void BootsWithACause_AlwaysExplain_AndDoNotCountTowardALoop()
    {
        // Crashes alert on their own; only boots with no known cause need the guard.
        HourWindows(Point("aabbcc000004", Hour.AddHours(-20), "Watchdog"), Point("aabbcc000004", Hour.AddHours(-9), "Watchdog"),
                Point("aabbcc000004", Hour.AddMinutes(39), "Watchdog"))
            .Should().ContainSingle().Which.Detail.Should().Be("Watchdog");
        HourWindows(Point("aabbcc000004", Hour.AddHours(-20)), Point("aabbcc000004", Hour.AddHours(-9), "PowerLoss"),
                Point("aabbcc000004", Hour.AddMinutes(39)))
            .Should().ContainSingle();
    }

    [Fact]
    public void SeveralPointsForOneBoot_CountOnce()
    {
        // A re-probe can leave a second point a few minutes from the first.
        HourWindows(Point("aabbcc000004", Hour.AddHours(-9)), Point("aabbcc000004", Hour.AddHours(-9).AddMinutes(4)),
                Point("aabbcc000004", Hour.AddMinutes(39)))
            .Should().ContainSingle();
    }

    [Fact]
    public void ABootWithAnyPointNamingACause_IsNotUnknown()
    {
        HourWindows(Point("aabbcc000004", Hour.AddHours(-20)), Point("aabbcc000004", Hour.AddHours(-9)),
                Point("aabbcc000004", Hour.AddMinutes(39)), Point("aabbcc000004", Hour.AddMinutes(41), "PowerLoss"))
            .Should().HaveCount(2).And.OnlyContain(w => w.DeviceMac == AccessMac);
    }

    [Fact]
    public void AnotherDevicesUnknownBoots_DoNotCount()
    {
        HourWindows(Point("aabbcc000009", Hour.AddHours(-20)), Point("aabbcc000009", Hour.AddHours(-9)),
                Point("aabbcc000004", Hour.AddMinutes(39)))
            .Should().ContainSingle().Which.DeviceMac.Should().Be(AccessMac);
    }

    [Fact]
    public void BootsBeforeTheHour_OnlyCount_TheyGetNoWindow()
    {
        HourWindows(Point("aabbcc000004", Hour.AddHours(-9), "PowerLoss")).Should().BeEmpty();
    }

    [Fact]
    public void PowerLossOfDownstreamOnly_LeavesOtherReasonsAlone()
    {
        var other = new ExplainWindow(Hour, Hour.AddMinutes(5), CoreMac, ExplainReason.DeviceUpgrading, "Upgrading");
        var crash = Reboot("aabbcc000004", 39, "Watchdog");
        LanHealthEvidenceBuilder.PowerLossOfDownstreamOnly([other, crash, Reboot("aabbcc000009", 10)], CoreMac, AccessMac)
            .Should().Equal(other, crash, Reboot("aabbcc000009", 10) with { Detail = null });
    }
}
