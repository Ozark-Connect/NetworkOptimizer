using FluentAssertions;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.UniFi.Tests.PathTrace;

public class RequiresRoutingTests
{
    private static NetworkPath Path(string src, int? srcVlan, string? srcNet, string dst, int? dstVlan, string? dstNet) => new()
    {
        SourceHost = src,
        SourceVlanId = srcVlan,
        SourceNetworkName = srcNet,
        DestinationHost = dst,
        DestinationVlanId = dstVlan,
        DestinationNetworkName = dstNet
    };

    [Fact]
    public void DifferentVlans_ClientServer_Routes()
    {
        var path = Path("192.0.2.10", 1, "Default", "198.51.100.20", 20, "IoT");
        NetworkPathAnalyzer.RequiresRouting(path, serverIsGateway: false).Should().BeTrue();
    }

    [Fact]
    public void SameVlan_ClientServer_DoesNotRoute()
    {
        var path = Path("192.0.2.10", 1, "Default", "192.0.2.20", 1, "Default");
        NetworkPathAnalyzer.RequiresRouting(path, serverIsGateway: false).Should().BeFalse();
    }

    [Fact]
    public void DifferentSubnetsOnly_NoMetadata_Routes()
    {
        var path = Path("192.0.2.10", null, null, "198.51.100.20", null, null);
        NetworkPathAnalyzer.RequiresRouting(path, serverIsGateway: false).Should().BeTrue();
    }

    [Fact]
    public void GatewayServer_AnsweringOnAnotherVlan_DoesNotRoute()
    {
        // The client tests against the gateway's Default LAN address from the IoT VLAN:
        // the traffic ends on the gateway, it is not routed through it.
        var path = Path("192.0.2.1", 1, "Default", "198.51.100.20", 20, "IoT");
        NetworkPathAnalyzer.RequiresRouting(path, serverIsGateway: true).Should().BeFalse();
    }

    private const string GatewayMac = "00:11:22:33:44:55";
    private const string ServerMac = "aa:bb:cc:dd:ee:ff";

    private static NetworkPath Stored(string sourceMac, bool requiresRouting, bool external, params HopType[] hopTypes) => new()
    {
        SourceMac = sourceMac,
        RequiresRouting = requiresRouting,
        IsExternalPath = external,
        Hops = hopTypes.Select((t, i) => new NetworkHop
        {
            Order = i,
            Type = t,
            DeviceMac = t == HopType.Gateway ? GatewayMac : $"02:00:00:00:00:{i:x2}"
        }).ToList()
    };

    [Fact]
    public void IsRouted_StoredGatewayServerResult_IsNotRouted()
    {
        // A result stored before the analyzer fix: the flag is set, but the source is the gateway hop.
        var path = Stored(GatewayMac.ToUpperInvariant(), requiresRouting: true, external: false,
            HopType.WirelessClient, HopType.AccessPoint, HopType.Gateway);
        path.ServerIsGateway.Should().BeTrue();
        path.IsRouted.Should().BeFalse();
    }

    [Fact]
    public void IsRouted_LanServerThroughGateway_StaysRouted()
    {
        var path = Stored(ServerMac, requiresRouting: true, external: false,
            HopType.Client, HopType.Switch, HopType.Gateway, HopType.Switch);
        path.ServerIsGateway.Should().BeFalse();
        path.IsRouted.Should().BeTrue();
    }

    [Theory]
    [InlineData(HopType.Teleport)]
    [InlineData(HopType.Tailscale)]
    [InlineData(HopType.Vpn)]
    public void IsRouted_VpnClientToLanServer_Unchanged(HopType tunnel)
    {
        foreach (var flag in new[] { true, false })
        {
            var path = Stored(ServerMac, requiresRouting: flag, external: true, tunnel, HopType.Gateway, HopType.Switch);
            path.IsRouted.Should().Be(flag);
        }
    }

    [Fact]
    public void IsRouted_NoGatewayHop_FollowsFlag()
    {
        var path = Stored(ServerMac, requiresRouting: true, external: false, HopType.Client, HopType.Switch);
        path.IsRouted.Should().BeTrue();
    }

    [Fact]
    public void IsRouted_IsNotWrittenToStoredJson()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(Stored(GatewayMac, true, false, HopType.Gateway));
        json.Should().NotContain("IsRouted").And.NotContain("ServerIsGateway");
    }
}
