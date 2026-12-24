using System.Text.Json;
using FluentAssertions;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.UniFi.Tests;

public class LiveUplinksByWanKeyTests
{
    private static Dictionary<string, string> Uplinks(string json) =>
        GatewayWanHelper.LiveUplinksByWanKey(JsonSerializer.Deserialize<UniFiDeviceResponse>(json)!);

    [Theory]
    [InlineData("eth9", "eth9")]
    [InlineData("eth6", "eth6.100")]
    [InlineData("eth4", "ppp0")]
    [InlineData("gre1", "gre1")]
    public void EachConnectionType_ReportsTheDataPathInterface(string physical, string uplink)
    {
        Uplinks($$"""{ "wan1": { "ifname": "{{physical}}", "uplink_ifname": "{{uplink}}", "up": true, "ip": "192.0.2.10" } }""")
            .Should().Equal(new Dictionary<string, string> { ["wan"] = uplink });
    }

    [Fact]
    public void MixedSite_KeysEachWanByItsNetworkGroup()
    {
        // ethernet_overrides decides the group; gre1 has no port there, so its object key does.
        var uplinks = Uplinks("""
            { "ethernet_overrides": [
                { "ifname": "eth6", "networkgroup": "WAN2" }, { "ifname": "eth4", "networkgroup": "WAN" } ],
              "wan1": { "ifname": "eth6", "uplink_ifname": "eth6.100", "up": true, "ip": "192.0.2.10" },
              "wan2": { "ifname": "eth4", "uplink_ifname": "ppp0", "up": true, "ip": "198.51.100.10" },
              "wan3": { "type": "wireless_5g", "ifname": "gre1", "uplink_ifname": "gre1", "up": true, "ip": "203.0.113.10" } }
            """);

        uplinks.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["wan2"] = "eth6.100", ["wan"] = "ppp0", ["wan3"] = "gre1",
        });
    }

    [Theory]
    [InlineData("""{ "ifname": "eth4", "uplink_ifname": "eth4", "up": false }""")]
    [InlineData("""{ "ifname": "eth4", "uplink_ifname": "eth4", "up": true }""")]
    [InlineData("""{ "ifname": "eth4", "uplink_ifname": "eth4", "up": true, "ip": "0.0.0.0" }""")]
    [InlineData("""{ "ifname": "eth4", "uplink_ifname": "eth4", "up": true, "ipv6": ["fe80::1"] }""")]
    [InlineData("""{ "ifname": "eth4", "up": true, "ip": "192.0.2.10" }""")]
    public void WanWithoutAnAddressOrUplink_IsLeftOut(string wan) =>
        Uplinks($$"""{ "wan1": {{wan}} }""").Should().BeEmpty();

    [Fact]
    public void Ipv6OnlyWan_IsLive() =>
        Uplinks("""{ "wan1": { "ifname": "eth4", "uplink_ifname": "ppp0", "up": true, "ipv6": ["fe80::1", "2001:db8::1"] } }""")
            .Should().ContainKey("wan").WhoseValue.Should().Be("ppp0");

    [Fact]
    public void TwoObjectsClaimingOneWan_LeavesItOut() =>
        Uplinks("""
            { "ethernet_overrides": [ { "ifname": "eth9", "networkgroup": "WAN" } ],
              "wan1": { "ifname": "eth8", "uplink_ifname": "eth8", "up": true, "ip": "192.0.2.10" },
              "wan2": { "ifname": "eth9", "uplink_ifname": "eth9", "up": true, "ip": "192.0.2.11" } }
            """).Should().BeEmpty();
}
