using System.Text.Json;
using FluentAssertions;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class ModemDiscoveryTests
{
    private static readonly UniFiNetworkConfig Wan = new() { Id = "wan", Purpose = "wan" };
    private static readonly UniFiNetworkConfig Lan = new() { Id = "lan", Purpose = "corporate", IpSubnet = "192.168.1.1/24" };
    private static readonly UniFiNetworkConfig VpnClient = new() { Id = "vpn", Purpose = "vpn-client", IpSubnet = "10.8.0.2/32" };

    private static List<string> Candidates(UniFiNetworkConfig[] networks, UniFiStaticRoute[]? routes = null, UniFiTrafficRouteResponse[]? trafficRoutes = null,
        string devices = "[]", params string[] known)
    {
        using var doc = JsonDocument.Parse(devices);
        return ModemDiscovery.Candidates(new(networks, routes ?? [], trafficRoutes ?? [], doc.RootElement), known);
    }

    [Fact]
    public void AddressesOnTheLan_AndKnownOnes_AreLeftOut()
    {
        var candidates = Candidates([Wan, Lan], known: "192.168.100.1");

        candidates.Should().Contain(["192.168.18.1", "192.168.5.1", "192.168.0.1"]);
        candidates.Should().NotContain(["192.168.1.1", "192.168.1.254"], "they are on the LAN").And.NotContain("192.168.100.1", "monitoring has it");
    }

    [Fact]
    public void AnAddressOverAVpn_IsLeftOut_AndOneRoutedToAWanIsNot()
    {
        var siteToSite = new UniFiNetworkConfig { Id = "s2s", Purpose = "site-vpn", RemoteVpnSubnets = ["192.168.0.0/24"] };
        UniFiStaticRoute[] routes =
        [
            new() { Enabled = true, Network = "192.168.5.0/24", InterfaceId = "vpn" },
            new() { Enabled = true, Network = "192.168.8.0/24" },
            new() { Enabled = false, Network = "192.168.11.0/24", InterfaceId = "vpn" },
            new() { Enabled = true, Network = "192.168.100.1/32", InterfaceId = "wan" },
        ];
        UniFiTrafficRouteResponse[] trafficRoutes =
        [
            new() { Enabled = true, NetworkId = "vpn", IpAddresses = [new() { IpOrSubnet = "192.168.18.0/24" }] },
            new() { Enabled = true, NetworkId = "wan", IpAddresses = [new() { IpOrSubnet = "192.168.100.0/24" }] },
        ];

        Candidates([Wan, Lan, VpnClient, siteToSite], routes, trafficRoutes).Should().Equal("192.168.100.1", "192.168.11.1");
    }

    [Fact]
    public void AWansPrivateNextHop_IsACandidate_AndAPublicOneIsNot()
    {
        const string devices = """
            [{"type":"udm","uplink":{"gateways":["192.168.77.1","203.0.113.1"]}},{"type":"usw","uplink":{"gateways":["192.168.66.1"]}},{"type":"uxg","uplink":"none"}]
            """;
        var staticWan = new UniFiNetworkConfig { Id = "wan2", Purpose = "wan", WanGateway = "10.0.0.1" };

        Candidates([Wan, staticWan, Lan], devices: devices).Should().Contain(["192.168.77.1", "10.0.0.1"]).And.NotContain(["203.0.113.1", "192.168.66.1"]);
    }

    [Fact]
    public void AVantageOnTheLan_IsToldFromOneElsewhere()
    {
        ModemDiscovery.IsOnLan([Wan, Lan], ["192.168.1.20"]).Should().BeTrue();
        ModemDiscovery.IsOnLan([Wan, Lan, VpnClient], ["172.17.0.2", "10.8.0.2"]).Should().BeFalse();
        ModemDiscovery.IsOnLan([Wan, Lan], []).Should().BeFalse();
    }

    private sealed class Dialer(params string[] open) : IDeviceDialer
    {
        public ValueTask<Stream> DialAsync(string host, int port, CancellationToken cancellationToken) =>
            open.Contains($"{host}:{port}") ? new(new MemoryStream()) : throw new IOException("refused");

        public Task<(string Host, int Port)> ResolveAsync(string host, int port) => Task.FromResult((host, port));
    }

    [Fact]
    public async Task OneOpenWebPort_IsFound()
    {
        var found = await ModemDiscovery.FindAsync(new Dialer("192.168.18.1:443", "192.168.5.1:80", "192.168.8.1:22"),
            ["192.168.18.1", "192.168.5.1", "192.168.8.1", "192.168.0.1"]);

        found.Select(m => m.Address).Should().Equal("192.168.18.1", "192.168.5.1");
        found.Should().OnlyContain(m => m.Found && m.Name == null);
    }

    [Fact]
    public async Task ExtraPorts_CountOnlyForTheDeviceThatAnswersOnThem()
    {
        var dialer = new Dialer("192.168.5.1:5510", "192.168.100.1:80", "192.168.8.1:23", "192.168.8.1:5510", "192.168.8.1:8080", "192.168.8.1:8443");

        (await ModemDiscovery.OpenExtraPortsAsync(dialer, ["192.168.5.1", "192.168.5.1", "192.168.100.1", "192.168.8.1"]))
            .Should().Equal([new("192.168.5.1", null, 5510)], "one opens none of them, and one answers on all, as a proxy does");
    }

    [Fact]
    public async Task EveryAddressAnswering_IsAProxy_NotModems()
    {
        string[] all = ["192.168.18.1", "192.168.5.1", "192.168.8.1"];
        (await ModemDiscovery.FindAsync(new Dialer([.. all.Select(a => $"{a}:80")]), all)).Should().BeEmpty();
        (await ModemDiscovery.FindAsync(new Dialer("192.168.18.1:80"), ["192.168.18.1"])).Should().ContainSingle("one candidate proves no proxy");
        (await ModemDiscovery.FindAsync(new Dialer(), [])).Should().BeEmpty();
    }
}
