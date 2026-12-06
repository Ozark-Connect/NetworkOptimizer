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
}
