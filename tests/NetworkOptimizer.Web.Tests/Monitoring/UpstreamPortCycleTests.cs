using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Firmware;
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
    public void IsRestored_rejects_port_security_left_on_when_the_old_entry_set_forward()
    {
        var snapshot = (JsonObject)JsonNode.Parse("""{"port_idx":7,"forward":"all"}""")!;
        var stored = Array("""[{"port_idx":7,"forward":"all","port_security_enabled":true,"port_security_mac_address":[]}]""");
        UpstreamPortCycle.IsRestored(stored, 7, snapshot).Should().BeFalse();
        UpstreamPortCycle.IsRestored(Array("""[{"port_idx":7,"forward":"all"}]"""), 7, snapshot).Should().BeTrue();
    }

    [Fact]
    public void Resolve_marks_a_port_taken_from_the_last_uplink()
    {
        UpstreamPortCycle.Resolve(Offline(), [Switch(), Offline()]).Port!.FromLastUplink.Should().BeTrue();
        UpstreamPortCycle.Resolve(Connected(), [Switch(), Connected()]).Port!.FromLastUplink.Should().BeFalse();
    }

    [Fact]
    public void Resolve_refuses_a_recorded_port_another_device_is_live_on()
    {
        var other = new DiscoveredDevice
        {
            Mac = "00:11:22:33:44:66", Name = "AP1", Type = DeviceType.AccessPoint, HardwareType = DeviceType.AccessPoint,
            State = 1, UplinkMac = SwitchMac, UplinkPort = 7, UplinkType = "wire",
        };
        var (port, reason) = UpstreamPortCycle.Resolve(Offline(), [Switch(), Offline(), other]);
        port.Should().BeNull();
        reason.Should().Contain("AP1");

        // A device that is itself disconnected holds no port, and a live uplink is never second-guessed.
        other.State = 0;
        UpstreamPortCycle.Resolve(Offline(), [Switch(), Offline(), other]).Port.Should().NotBeNull();
        other.State = 1;
        UpstreamPortCycle.Resolve(Connected(), [Switch(), Connected(), other]).Port.Should().NotBeNull();
    }

    [Fact]
    public void A_wired_client_on_a_recorded_port_blocks_the_bounce()
    {
        var recorded = new UpstreamPort(SwitchMac, "Switch1", 7) { FromLastUplink = true };
        var onPort = new UniFiClientResponse { Mac = "00:11:22:33:44:77", Hostname = "Client1", IsWired = true, SwMac = SwitchMac.ToUpperInvariant(), SwPort = 7 };
        var elsewhere = new UniFiClientResponse { Mac = "00:11:22:33:44:78", IsWired = true, SwMac = SwitchMac, SwPort = 8 };
        var wireless = new UniFiClientResponse { Mac = "00:11:22:33:44:79", IsWired = false, SwMac = SwitchMac, SwPort = 7 };
        var self = new UniFiClientResponse { Mac = DeviceMac, IsWired = true, SwMac = SwitchMac, SwPort = 7 };

        UpstreamPortCycle.OccupiedByClient(recorded, DeviceMac, [elsewhere, wireless, self]).Should().BeNull();
        UpstreamPortCycle.OccupiedByClient(recorded, DeviceMac, [elsewhere, onPort]).Should().Contain("Client1");
        UpstreamPortCycle.OccupiedByClient(new UpstreamPort(SwitchMac, "Switch1", 7), DeviceMac, [onPort])
            .Should().BeNull("a live uplink means the device itself is on the port");
    }

    private const string GatewayMac = "00:11:22:33:44:01";
    private const string LeafMac = "00:11:22:33:44:02";

    /// <summary>Gateway - Switch1 - Switch2 (the checked device) - Leaf.</summary>
    private static List<RolloutDeviceObservation> Tree() =>
    [
        new() { Mac = GatewayMac, IsGateway = true },
        new() { Mac = SwitchMac, UplinkMac = GatewayMac },
        new() { Mac = DeviceMac, LastUplinkMac = SwitchMac },
        new() { Mac = LeafMac, UplinkMac = DeviceMac },
    ];

    private static RolloutObserverPositions Positions(string? console, params (string Key, string? Attach)[] vantages) =>
        new(console, false, vantages.ToDictionary(v => v.Key, v => v.Attach, StringComparer.OrdinalIgnoreCase));

    [Theory]
    // The console hangs off the device, or off something below it.
    [InlineData(DeviceMac, null, null, true, true)]
    [InlineData(LeafMac, null, null, true, true)]
    // The console is the gateway or sits above the device: the restore still reaches the switch.
    [InlineData(null, null, null, true, false)]
    [InlineData(SwitchMac, null, null, true, false)]
    // This server reaches the default site's console; an agent there does not carry it.
    [InlineData(null, LeafMac, null, true, true)]
    [InlineData(null, SwitchMac, LeafMac, true, false)]
    // Any other site is reached through its agents.
    [InlineData(null, LeafMac, null, false, false)]
    [InlineData(null, null, DeviceMac, false, true)]
    [InlineData(null, null, GatewayMac, false, false)]
    public void Cut_off_only_when_the_console_or_the_observer_sits_behind_the_device(
        string? console, string? server, string? agent, bool defaultSite, bool blocked)
    {
        var vantages = new List<(string, string?)>();
        if (server != null) vantages.Add((RolloutObserverLocator.ServerVantage, server));
        if (agent != null) vantages.Add(("agent-1", agent));
        var reason = UpstreamPortCycle.CutOffReason(
            DeviceMac.ToUpperInvariant(), new UpstreamPort(SwitchMac, "Switch1", 7), Tree(), Positions(console, [.. vantages]), defaultSite);
        (reason != null).Should().Be(blocked);
    }

    [Fact]
    public void An_observer_nobody_could_place_does_not_block()
    {
        var positions = new RolloutObserverPositions(null, true, new Dictionary<string, string?> { [RolloutObserverLocator.ServerVantage] = null });
        UpstreamPortCycle.CutOffReason(DeviceMac, new UpstreamPort(SwitchMac, "Switch1", 7), Tree(), positions, defaultSite: true).Should().BeNull();
    }

    private static UniFiDeviceResponse SwitchState(long? provisionedAt, bool? up, string? stp = null)
    {
        var device = new UniFiDeviceResponse();
        if (provisionedAt != null)
            device.AdditionalData = new Dictionary<string, JsonElement> { ["provisioned_at"] = JsonDocument.Parse(provisionedAt.ToString()!).RootElement.Clone() };
        if (up != null)
            device.PortTable = [new SwitchPort { PortIdx = 7, Up = up.Value, StpState = stp }];
        return device;
    }

    [Fact]
    public void A_port_already_down_shows_the_disable_only_through_a_new_provision()
    {
        var before = UpstreamPortCycle.Baseline(SwitchState(100, up: false, stp: "disabled"), 7);
        before.Observable.Should().BeTrue();
        UpstreamPortCycle.DisableApplied(before, SwitchState(100, up: false, stp: "disabled"), 7).Should().BeFalse();
        UpstreamPortCycle.DisableApplied(before, SwitchState(160, up: false, stp: "disabled"), 7).Should().BeTrue();
    }

    [Fact]
    public void A_port_that_was_up_shows_the_disable_by_going_down_or_stp_disabled()
    {
        var before = UpstreamPortCycle.Baseline(SwitchState(null, up: true, stp: "forwarding"), 7);
        before.Observable.Should().BeTrue();
        UpstreamPortCycle.DisableApplied(before, SwitchState(null, up: true, stp: "forwarding"), 7).Should().BeFalse();
        UpstreamPortCycle.DisableApplied(before, SwitchState(null, up: false, stp: "forwarding"), 7).Should().BeTrue();
        UpstreamPortCycle.DisableApplied(before, SwitchState(null, up: true, stp: "Disabled"), 7).Should().BeTrue();
    }

    [Fact]
    public void A_down_port_with_no_provision_time_can_show_nothing()
    {
        UpstreamPortCycle.Baseline(SwitchState(null, up: false, stp: "disabled"), 7).Observable.Should().BeFalse();
        UpstreamPortCycle.Baseline(SwitchState(null, up: null), 7).Observable.Should().BeFalse();
        var before = UpstreamPortCycle.Baseline(SwitchState(null, up: false, stp: "disabled"), 7);
        UpstreamPortCycle.DisableApplied(before, SwitchState(null, up: false, stp: "disabled"), 7).Should().BeFalse();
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
