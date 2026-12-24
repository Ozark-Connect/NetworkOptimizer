using FluentAssertions;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.Audit.Tests.Models;

public class KnownClientTests
{
    private const string Mac = "00:11:22:33:44:55";

    private static readonly NetworkInfo Iot = new() { Id = "n-iot", Name = "IoT", VlanId = 20, Subnet = "192.0.2.0/24", Purpose = NetworkPurpose.IoT };

    private static UniFiClientDetailResponse Offline(string? overrideId, string ip) => new()
    {
        Mac = Mac, LastConnectionNetworkId = "n-home", LastIp = ip, VirtualNetworkOverrideEnabled = overrideId != null, VirtualNetworkOverrideId = overrideId,
    };

    [Theory]
    [InlineData("192.0.2.50", "192.0.2.50")]
    [InlineData("198.51.100.50", null)]
    public void AnOfflineClient_IsOnItsOverride_AndKeepsOnlyAnAddressFromThatNetwork(string lastIp, string? expected)
    {
        var client = KnownClient.Index(null, [Offline("n-iot", lastIp)])[Mac];

        client.NetworkId.Should().Be("n-iot");
        client.IpOn(Iot).Should().Be(expected);
        client.Ip.Should().Be(lastIp);
    }

    [Fact]
    public void WithoutAnOverride_TheLastNetworkAndAddressStand()
    {
        var client = KnownClient.Index(null, [Offline(null, "198.51.100.50")])[Mac];

        (client.NetworkId, client.IpOn(Iot)).Should().Be(("n-home", "198.51.100.50"));
    }

    [Fact]
    public void AnOnlineClient_IsOnTheNetworkUniFiReports()
    {
        var online = new UniFiClientResponse { Mac = Mac, NetworkId = "n-home", Ip = "198.51.100.50", VirtualNetworkOverrideEnabled = true, VirtualNetworkOverrideId = "n-iot" };

        var client = KnownClient.Index([online], [Offline("n-iot", "192.0.2.50")])[Mac];

        (client.NetworkId, client.IpOn(Iot)).Should().Be(("n-home", "198.51.100.50"));
    }
}
