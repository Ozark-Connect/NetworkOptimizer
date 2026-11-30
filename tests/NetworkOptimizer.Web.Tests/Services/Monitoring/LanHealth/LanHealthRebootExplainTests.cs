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

    [Fact]
    public void PowerLossOfDownstreamOnly_LeavesOtherReasonsAlone()
    {
        var other = new ExplainWindow(Hour, Hour.AddMinutes(5), CoreMac, ExplainReason.DeviceUpgrading, "Upgrading");
        var crash = Reboot("aabbcc000004", 39, "Watchdog");
        LanHealthEvidenceBuilder.PowerLossOfDownstreamOnly([other, crash, Reboot("aabbcc000009", 10)], CoreMac, AccessMac)
            .Should().Equal(other, crash, Reboot("aabbcc000009", 10) with { Detail = null });
    }
}
