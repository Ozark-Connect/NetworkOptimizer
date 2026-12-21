using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Monitoring.HealthChecks;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

public class UpstreamPortCycleTests
{
    private const string SwitchMac = "00:11:22:33:44:55";
    private const string DeviceMac = "aa:bb:cc:dd:ee:ff";

    private static DiscoveredDevice Switch(int? ownUplinkPort = 1) => new()
    {
        Mac = SwitchMac, Name = "Switch1", Type = DeviceType.Switch, HardwareType = DeviceType.Switch,
        State = 1, LocalUplinkPort = ownUplinkPort,
    };

    private static DiscoveredDevice Connected(int port = 7) => new()
    {
        Mac = DeviceMac, Name = "Switch2", Type = DeviceType.Switch, HardwareType = DeviceType.Switch,
        State = 1, UplinkMac = SwitchMac, UplinkPort = port, UplinkType = "wire",
    };

    private static DiscoveredDevice Offline(int? lastPort = 7, string lastType = "wire") => new()
    {
        Mac = DeviceMac, Name = "Switch2", Type = DeviceType.Switch, HardwareType = DeviceType.Switch,
        State = 0, LastUplinkMac = SwitchMac, LastUplinkPort = lastPort, LastUplinkType = lastType,
    };

    private static JsonArray Array(string json) => (JsonArray)JsonNode.Parse(json)!;

    [Fact]
    public void Resolve_uses_the_live_uplink_while_connected()
    {
        var (port, reason) = UpstreamPortCycle.Resolve(Connected(), [Switch(), Connected()]);
        reason.Should().BeNull();
        port!.SwitchMac.Should().Be(SwitchMac);
        port.PortIdx.Should().Be(7);
        port.Display.Should().Be("Switch1 port 7");
    }

    [Fact]
    public void Resolve_falls_back_to_the_last_uplink_while_disconnected()
    {
        var (port, _) = UpstreamPortCycle.Resolve(Offline(), [Switch(), Offline()]);
        port!.PortIdx.Should().Be(7);
    }

    [Fact]
    public void Resolve_refuses_a_wireless_uplink()
    {
        var (port, reason) = UpstreamPortCycle.Resolve(Offline(lastType: "wireless"), [Switch(), Offline(lastType: "wireless")]);
        port.Should().BeNull();
        reason.Should().Contain("wireless");
    }

    [Fact]
    public void Resolve_refuses_a_gateway()
    {
        var gateway = new DiscoveredDevice { Mac = DeviceMac, Type = DeviceType.Gateway, HardwareType = DeviceType.Gateway, UplinkMac = SwitchMac, UplinkPort = 7 };
        UpstreamPortCycle.Resolve(gateway, [Switch(), gateway]).Port.Should().BeNull();
    }

    [Fact]
    public void Resolve_refuses_the_upstream_switch_own_uplink()
    {
        var (port, reason) = UpstreamPortCycle.Resolve(Connected(port: 1), [Switch(ownUplinkPort: 1), Connected(port: 1)]);
        port.Should().BeNull();
        reason.Should().Contain("own uplink");
    }

    [Fact]
    public void Resolve_refuses_when_the_upstream_device_is_not_listed()
    {
        UpstreamPortCycle.Resolve(Connected(), [Connected()]).Port.Should().BeNull();
    }

    [Fact]
    public void Resolve_refuses_when_no_port_is_recorded()
    {
        UpstreamPortCycle.Resolve(Offline(lastPort: null), [Switch(), Offline(lastPort: null)]).Port.Should().BeNull();
    }

    [Fact]
    public void WithDisabled_adds_an_entry_for_a_port_on_defaults()
    {
        var before = Array("""[{"port_idx":3,"name":"Other"}]""");
        var after = UpstreamPortCycle.WithDisabled(before, 7);

        after.Should().HaveCount(2);
        UpstreamPortCycle.IsDisabled(UpstreamPortCycle.EntryFor(after, 7)!).Should().BeTrue();
        before.Should().HaveCount(1, "the input array is never changed");
    }

    [Fact]
    public void WithDisabled_keeps_the_entry_settings_and_drops_its_profile()
    {
        var before = Array("""[{"port_idx":7,"name":"Uplink2","portconf_id":"p1","native_networkconf_id":"n1","forward":"customize"}]""");
        var entry = UpstreamPortCycle.EntryFor(UpstreamPortCycle.WithDisabled(before, 7), 7)!;

        entry.ContainsKey("portconf_id").Should().BeFalse();
        entry["name"]!.GetValue<string>().Should().Be("Uplink2");
        // UniFi Network 11's Disable toggle: port security with no allowed MAC and no networks.
        entry["port_security_enabled"]!.GetValue<bool>().Should().BeTrue();
        entry["port_security_mac_address"]!.AsArray().Should().BeEmpty();
        entry["tagged_vlan_mgmt"]!.GetValue<string>().Should().Be("block_all");
        entry["native_networkconf_id"]!.GetValue<string>().Should().BeEmpty();
        entry["setting_preference"]!.GetValue<string>().Should().Be("manual");
        UpstreamPortCycle.IsDisabled(entry).Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"port_idx":5,"port_security_enabled":true,"port_security_mac_address":[]}""", true)]
    [InlineData("""{"port_idx":5,"port_security_enabled":true}""", true)]
    [InlineData("""{"port_idx":5,"port_security_enabled":true,"port_security_mac_address":["00:11:22:33:44:55"]}""", false)]
    [InlineData("""{"port_idx":5,"forward":"disabled"}""", true)]
    [InlineData("""{"port_idx":5,"forward":"all","portconf_id":"p1"}""", false)]
    public void IsDisabled_reads_both_disable_shapes(string json, bool expected) =>
        UpstreamPortCycle.IsDisabled((JsonObject)JsonNode.Parse(json)!).Should().Be(expected);

    [Fact]
    public void WithRestored_puts_the_snapshot_back_and_keeps_other_ports_current()
    {
        var snapshot = (JsonObject)JsonNode.Parse("""{"port_idx":7,"name":"Uplink2","portconf_id":"p1","forward":"customize"}""")!;
        // Port 3 was edited while port 7 was down; the edit stays.
        var current = Array("""[{"port_idx":3,"name":"Edited"},{"port_idx":7,"name":"Uplink2","forward":"disabled"}]""");

        var restored = UpstreamPortCycle.WithRestored(current, 7, snapshot);

        JsonNode.DeepEquals(UpstreamPortCycle.EntryFor(restored, 7), snapshot).Should().BeTrue();
        UpstreamPortCycle.EntryFor(restored, 3)!["name"]!.GetValue<string>().Should().Be("Edited");
        restored.Should().HaveCount(2);
    }

    [Fact]
    public void WithRestored_removes_the_entry_of_a_port_that_had_none()
    {
        var current = Array("""[{"port_idx":3},{"port_idx":7,"forward":"disabled"}]""");
        var restored = UpstreamPortCycle.WithRestored(current, 7, null);
        UpstreamPortCycle.EntryFor(restored, 7).Should().BeNull();
        restored.Should().HaveCount(1);
    }

    [Fact]
    public void WithRestored_adds_the_snapshot_when_the_entry_is_gone()
    {
        var snapshot = (JsonObject)JsonNode.Parse("""{"port_idx":7,"forward":"native"}""")!;
        var restored = UpstreamPortCycle.WithRestored(Array("[]"), 7, snapshot);
        JsonNode.DeepEquals(UpstreamPortCycle.EntryFor(restored, 7), snapshot).Should().BeTrue();
    }

    [Fact]
    public void IsRestored_accepts_defaults_the_console_adds()
    {
        var snapshot = (JsonObject)JsonNode.Parse("""{"port_idx":7,"portconf_id":"p1"}""")!;
        var stored = Array("""[{"port_idx":7,"portconf_id":"p1","autoneg":true}]""");
        UpstreamPortCycle.IsRestored(stored, 7, snapshot).Should().BeTrue();
    }

    [Fact]
    public void IsRestored_rejects_a_port_still_disabled()
    {
        var snapshot = (JsonObject)JsonNode.Parse("""{"port_idx":7,"portconf_id":"p1"}""")!;
        UpstreamPortCycle.IsRestored(Array("""[{"port_idx":7,"forward":"disabled"}]"""), 7, snapshot).Should().BeFalse();
        UpstreamPortCycle.IsRestored(Array("""[{"port_idx":7,"portconf_id":"p1","forward":"disabled"}]"""), 7, snapshot).Should().BeFalse();
        UpstreamPortCycle.IsRestored(Array("""[{"port_idx":7,"forward":"disabled"}]"""), 7, null).Should().BeFalse();
        UpstreamPortCycle.IsRestored(Array("[]"), 7, null).Should().BeTrue();
    }

    [Fact]
    public void ReadOverrides_reads_the_raw_array()
    {
        var device = new UniFiDeviceResponse
        {
            AdditionalData = new Dictionary<string, JsonElement>
            {
                ["port_overrides"] = JsonDocument.Parse("""[{"port_idx":"7","forward":"native"}]""").RootElement.Clone(),
            },
        };
        var overrides = UpstreamPortCycle.ReadOverrides(device);
        UpstreamPortCycle.EntryFor(overrides, 7).Should().NotBeNull("a string port_idx still matches");
        UpstreamPortCycle.ReadOverrides(new UniFiDeviceResponse()).Should().BeEmpty();
    }

    [Fact]
    public void Port_idx_in_any_shape_matches_or_is_skipped_never_throws()
    {
        var overrides = Array("""[{"port_idx":7.0},{"port_idx":7.5},{"port_idx":"x"},{"port_idx":null},{"port_idx":true},{}]""");
        UpstreamPortCycle.EntryFor(overrides, 7).Should().BeSameAs((JsonObject)overrides[0]!);
        UpstreamPortCycle.EntryFor(overrides, 8).Should().BeNull();
    }

    [Fact]
    public void Remedy_fits_switches_and_aps_but_never_a_gateway_or_an_ssh_remedy_on_a_disconnected_check()
    {
        HealthCheckRemedies.SupportedOn(HealthCheckRemedy.CycleUpstreamPort, DeviceType.Switch).Should().BeTrue();
        HealthCheckRemedies.SupportedOn(HealthCheckRemedy.CycleUpstreamPort, DeviceType.AccessPoint).Should().BeTrue();
        HealthCheckRemedies.SupportedOn(HealthCheckRemedy.CycleUpstreamPort, DeviceType.Gateway).Should().BeFalse();
        HealthCheckRemedies.FitsKind(HealthCheckRemedy.CycleUpstreamPort, HealthCheckKind.Disconnected).Should().BeTrue();
        HealthCheckRemedies.FitsKind(HealthCheckRemedy.RebootDevice, HealthCheckKind.Disconnected).Should().BeFalse();
        HealthCheckRemedies.FitsKind(HealthCheckRemedy.RebootDevice, HealthCheckKind.Command).Should().BeTrue();
        HealthCheckRemedies.BuildCommand(HealthCheckRemedy.CycleUpstreamPort, null).Should().BeNull();
    }

    [Theory]
    [InlineData(HealthCheckKind.Disconnected, true, true)]
    [InlineData(HealthCheckKind.Disconnected, false, false)]
    [InlineData(HealthCheckKind.Command, true, false)]
    public void Second_bounce_only_for_a_completed_disconnected_bounce(HealthCheckKind kind, bool firstOk, bool expected)
    {
        var check = new HealthCheckDefinition { Kind = kind, Remedy = HealthCheckRemedy.CycleUpstreamPort };
        var first = new PortCycleResult(firstOk, null, firstOk, firstOk, firstOk ? null : "failed");
        HealthCheckRunner.NeedsSecondBounce(check, first).Should().Be(expected);
    }

    [Fact]
    public void Wording_says_link_never_power()
    {
        HealthCheckRemedies.Label(HealthCheckRemedy.CycleUpstreamPort).Should().Be("Bounce the upstream port's link");
        HealthCheckRemedies.Describe(HealthCheckRemedy.CycleUpstreamPort, "Switch1 port 7").Should().Be("bounced the link on Switch1 port 7");
        NetworkOptimizer.Web.Endpoints.DeviceHealthChartEndpoints.ActionLabel("Check1", "CycleUpstreamPort").Should().Be("Check1: bounced the link");
    }
}
