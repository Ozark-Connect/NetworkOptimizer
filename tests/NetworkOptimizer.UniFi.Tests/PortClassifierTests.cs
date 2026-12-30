using System.Text.Json;
using FluentAssertions;
using NetworkOptimizer.UniFi.Helpers;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.UniFi.Tests;

public class PortClassifierTests
{
    private static UniFiDeviceResponse Device(string json) => JsonSerializer.Deserialize<UniFiDeviceResponse>(json)!;

    [Theory]
    [InlineData("customize", "custom", "Trunk")]
    [InlineData("customize", "auto", "Trunk")]
    [InlineData("all", null, "Trunk")]
    [InlineData("all", "auto", "Trunk")]
    [InlineData("customize", "block_all", "Access")]
    [InlineData("all", "block_all", "Access")]
    [InlineData("native", null, "Access")]
    [InlineData("disabled", "block_all", null)]
    [InlineData("", null, null)]
    public void Switch_port_follows_its_vlan_mode(string forward, string? tagged, string? expected)
    {
        var device = new UniFiDeviceResponse
        {
            PortTable = [new SwitchPort { PortIdx = 3, Forward = forward, TaggedVlanMgmt = tagged }],
        };

        new PortClassifier("switch", device).CategoryOf("Desk", 3).Should().Be(expected);
    }

    [Fact]
    public void Switch_port_takes_its_mode_from_its_profile()
    {
        var device = new UniFiDeviceResponse
        {
            PortTable = [new SwitchPort { PortIdx = 1, Forward = "all", PortConfId = "p1" }],
        };
        var profiles = new Dictionary<string, UniFiPortProfile>
        {
            ["p1"] = new() { Id = "p1", Forward = "native", TaggedVlanMgmt = "block_all" },
        };

        new PortClassifier("switch", device, profiles).CategoryOf("Port 1", 1).Should().Be("Access");
        new PortClassifier("switch", device).CategoryOf("Port 1", 1).Should().Be("Trunk");
    }

    [Fact]
    public void Switch_interface_without_a_port_has_no_category() =>
        new PortClassifier("switch", null).CategoryOf("vlan1", null).Should().BeNull();

    private const string Gateway = """
        { "wan1": { "name": "eth4", "ifname": "eth4", "uplink_ifname": "eth4.100", "port_idx": 5 },
          "wan2": { "ifname": "gre1", "uplink_ifname": "gre1" } }
        """;

    [Theory]
    [InlineData("eth4", 5, "WAN")]
    [InlineData("eth4.100", 5, "WAN")]
    [InlineData("eth4.200", null, "WAN")]
    [InlineData("Fiber", 5, "WAN")]
    [InlineData("gre1", null, "WAN")]
    [InlineData("ppp0", null, "WAN")]
    [InlineData("ifb0", null, "WAN")]
    [InlineData("ifbeth4.100", null, "WAN")]
    [InlineData("modem0", null, "WAN")]
    [InlineData("wgclt2", null, "VPN")]
    [InlineData("wgsrv1", null, "VPN")]
    [InlineData("tlprt0", null, "VPN")]
    [InlineData("tunovpnc1", null, "VPN")]
    [InlineData("WireGuard Server", null, "VPN")]
    [InlineData("One-Click VPN", null, "VPN")]
    [InlineData("VPN Box", 3, "LAN")]
    [InlineData("eth0", 1, "LAN")]
    [InlineData("eth0.20", 1, "LAN")]
    [InlineData("br20", null, "LAN")]
    [InlineData("switch0", null, "LAN")]
    [InlineData("sit0", null, null)]
    [InlineData("gretap0", null, null)]
    public void Gateway_interface_is_wan_vpn_or_lan(string ifName, int? port, string? expected) =>
        new PortClassifier("gateway", Device(Gateway), wanSideInterfaces: ["modem0"])
            .CategoryOf(ifName, port).Should().Be(expected);

    private const string WifiGateway = """
        { "type": "udm", "model": "UDMA67A", "wan1": { "name": "eth4", "ifname": "eth4", "port_idx": 5 },
          "radio_table": [ { "name": "wifi0", "radio": "ng" }, { "name": "wifi1", "radio": "na" }, { "name": "wifi2", "radio": "6e" } ],
          "vap_table": [ { "name": "wifi1ap2", "radio": "na", "essid": "Home" } ] }
        """;

    [Theory]
    [InlineData("wifi0", null, "2.4 GHz")]
    [InlineData("wifi0ap1.30", null, "2.4 GHz")]
    [InlineData("wifi1ap2", null, "5 GHz")]
    [InlineData("wifi2ap6", null, "6 GHz")]
    [InlineData("vwireap4", null, "Mesh")]
    [InlineData("vwireap4.30", null, "Mesh")]
    [InlineData("mld-wifi0", null, null)]
    [InlineData("eth0", 1, "LAN")]
    [InlineData("br30", null, "LAN")]
    [InlineData("eth4", 5, "WAN")]
    [InlineData("wgsrv1", null, "VPN")]
    public void Gateway_with_wifi_keeps_wifi_out_of_lan(string ifName, int? port, string? expected) =>
        new PortClassifier("gateway", Device(WifiGateway)).CategoryOf(ifName, port).Should().Be(expected);

    [Fact]
    public void Gateway_without_wifi_ignores_the_radios_its_firmware_reports() =>
        new PortClassifier("gateway", Device(WifiGateway.Replace("UDMA67A", "UXGA6AA"))).CategoryOf("wifi1ap2", null).Should().BeNull();

    private const string Ap = """
        { "radio_table": [ { "name": "wifi0", "radio": "ng" }, { "name": "wifi1", "radio": "na" }, { "name": "wifi2", "radio": "6e" } ],
          "vap_table": [ { "name": "wifi1ap6", "radio": "na", "essid": "Home" } ] }
        """;

    [Theory]
    [InlineData("eth0", null, "Uplink")]
    [InlineData("eth0.20", null, "Uplink")]
    [InlineData("bond0", null, "Uplink")]
    [InlineData("LAN Port", 2, "Uplink")]
    [InlineData("vwireap10", null, "Mesh")]
    [InlineData("vwireap10.sta1", null, "Mesh")]
    [InlineData("vwiresta7.20", null, "Mesh")]
    [InlineData("vwap10s1.20", null, "Mesh")]
    [InlineData("wifi0", null, "2.4 GHz")]
    [InlineData("wifi0ap3.20", null, "2.4 GHz")]
    [InlineData("wifi1ap6", null, "5 GHz")]
    [InlineData("wifi2ap11.20", null, "6 GHz")]
    [InlineData("wifi3", null, null)]
    [InlineData("mld0", null, null)]
    [InlineData("br0", null, null)]
    public void Ap_interface_is_uplink_mesh_or_its_band(string ifName, int? port, string? expected) =>
        new PortClassifier("ap", Device(Ap)).CategoryOf(ifName, port).Should().Be(expected);

    [Fact]
    public void MediaTek_ap_names_its_mesh_vap_only_by_ssid()
    {
        var ap = Device("""
            { "radio_table": [ { "name": "ra0", "radio": "ng" }, { "name": "rai0", "radio": "na" } ],
              "vap_table": [ { "name": "ra1", "radio": "ng", "essid": "Home" }, { "name": "rai3", "radio": "na", "essid": "vwire-0123" } ] }
            """);
        var classifier = new PortClassifier("ap", ap);

        classifier.CategoryOf("ra1", null).Should().Be("2.4 GHz");
        classifier.CategoryOf("rai0", null).Should().Be("5 GHz");
        classifier.CategoryOf("rai3.20", null).Should().Be("Mesh");
    }

    [Fact]
    public void Console_down_leaves_only_what_names_decide()
    {
        new PortClassifier("ap", null).CategoryOf("vwireap10", null).Should().Be("Mesh");
        new PortClassifier("ap", null).CategoryOf("wifi1ap6", null).Should().BeNull();
        new PortClassifier("unknown", null).CategoryOf("eth0", 1).Should().BeNull();
    }

    [Theory]
    [InlineData("gre0", true)]
    [InlineData("miireg", true)]
    [InlineData("soc2", true)]
    [InlineData("gre1", false)]
    [InlineData("eth0", false)]
    [InlineData("wifi0", false)]
    public void Stubs_are_the_unused_kernel_devices(string ifName, bool expected) =>
        PortClassifier.IsStub(ifName).Should().Be(expected);

    [Fact]
    public void Allow_all_carries_tagged_vlans_though_it_is_not_a_hand_picked_trunk()
    {
        VlanAnalysisHelper.AllowsTaggedVlans("all", null).Should().BeTrue();
        VlanAnalysisHelper.IsTrunkPort(new EffectivePortVlanSettings { Forward = "all" }).Should().BeFalse();
    }

    [Theory]
    [InlineData("""{ "type": "wire", "name": "eth0", "port_idx": 1 }""", "eth0", null, "Uplink", true)]
    [InlineData("""{ "type": "wire", "name": "eth0", "port_idx": 1 }""", "eth0.100", null, "Uplink", false)]
    [InlineData("""{ "type": "wire", "name": "eth0", "port_idx": 1 }""", "eth1", null, "LAN", false)]
    [InlineData("""{ "type": "wire", "name": "eth0", "port_idx": 1 }""", "eth1", 2, "LAN", false)]
    [InlineData("""{ "type": "wire", "name": "bond0", "port_idx": 1 }""", "eth1", null, "Uplink", false)]
    [InlineData("""{ "type": "wire", "name": "bond0", "port_idx": 1 }""", "bond0", null, "Uplink", true)]
    [InlineData("""{ "type": "wireless", "name": "vwiresta7" }""", "eth0", 1, "LAN", false)]
    [InlineData("""{ "type": "wireless", "name": "vwiresta7" }""", "vwiresta7", null, "Mesh", true)]
    [InlineData("""{ "type": "wireless", "name": "vwiresta7", "mlo_links": [{ "name": "vwiresta4" }, { "name": "vwiresta7" }] }""", "vwiresta4", null, "Mesh", true)]
    [InlineData("""{ "type": "wireless", "name": "vwiresta7" }""", "vwireap4", null, "Mesh", false)]
    [InlineData("{}", "eth1", 2, "Uplink", false)]
    public void Access_point_ports_follow_its_uplink(string uplink, string ifName, int? port, string expected, bool isUplink)
    {
        var classifier = new PortClassifier("ap", Device($$"""{ "uplink": {{uplink}} }"""));

        classifier.CategoryOf(ifName, port).Should().Be(expected);
        classifier.IsUplink(ifName).Should().Be(isUplink);
    }

    [Fact]
    public void Mesh_parent_names_the_child_on_each_interface_unless_several_share_it()
    {
        var device = System.Text.Json.JsonSerializer.Deserialize<NetworkOptimizer.UniFi.Models.UniFiDeviceResponse>("""
            { "downlink_table": [
              { "mac": "02:00:00:00:00:01", "serialno": "aa:bb:cc:dd:ee:01", "is_mlo": true, "name": "vwireap10" },
              { "mac": "02:00:00:00:00:02", "mld_mac": "aa:bb:cc:dd:ee:01", "is_mlo": true, "name": "vwireap14" },
              { "mac": "02:00:00:00:00:03", "serialno": "aa:bb:cc:dd:ee:01", "name": "vwireap4" },
              { "mac": "02:00:00:00:00:04", "serialno": "aa:bb:cc:dd:ee:02", "name": "vwireap4" } ] }
            """)!;
        var classifier = new PortClassifier("ap", device);
        classifier.MeshChildOf("vwireap10").Should().Be("aa:bb:cc:dd:ee:01");
        classifier.MeshChildOf("vwireap14").Should().Be("aa:bb:cc:dd:ee:01");
        classifier.MeshChildOf("vwireap4").Should().BeNull();
        classifier.MeshChildOf("vwireap14.100").Should().BeNull();
        new PortClassifier("ap", null).MeshChildOf("vwireap10").Should().BeNull();
    }
}
