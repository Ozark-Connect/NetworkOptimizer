using System.Text.Json;
using FluentAssertions;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Monitoring.PathMap;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring.PathMap;

public class DefaultPathTrustTests
{
    private static string Gateway(string uplink, int state = 1) => $$"""
        {
          "type": "udm",
          "mac": "aa:bb:cc:dd:ee:01",
          "state": {{state}},
          "uplink": { "uplink_ifname": "{{uplink}}" },
          "wan1": { "uplink_ifname": "eth4", "ifname": "eth4", "up": true },
          "wan2": { "uplink_ifname": "ppp0", "ifname": "eth5", "up": true }
        }
        """;

    private const string Switch = """{ "type": "usw", "mac": "aa:bb:cc:dd:ee:03", "state": 1 }""";

    private static List<UniFiDeviceResponse> Devices(params string[] devices) =>
        JsonSerializer.Deserialize<List<UniFiDeviceResponse>>($"[{string.Join(",", devices)}]")!;

    private static NetworkInfo Wan(string group, string? lbType) => new()
    {
        Name = group,
        Purpose = "wan",
        Enabled = true,
        WanNetworkgroup = group,
        WanLoadBalanceType = lbType,
    };

    private static readonly NetworkInfo[] Failover = [Wan("WAN", null), Wan("WAN2", "failover-only")];

    [Fact]
    public void PrimaryUplink_IsTrusted()
    {
        DefaultPathTrust.Distrust(true, Devices(Switch, Gateway("eth4")), Failover).Should().BeNull();
    }

    [Fact]
    public void ConsoleUnreachable_IsNotTrusted()
    {
        DefaultPathTrust.Distrust(false, [], []).Should().NotBeNull();
    }

    [Fact]
    public void ConnectedConsoleWithNoDevices_IsNotTrusted()
    {
        DefaultPathTrust.Distrust(true, [], Failover).Should().NotBeNull();
    }

    [Fact]
    public void GatewayOffline_IsNotTrusted()
    {
        DefaultPathTrust.Distrust(true, Devices(Gateway("eth4", state: 0)), Failover).Should().NotBeNull();
    }

    [Fact]
    public void UplinkOnTheBackupWan_IsNotTrusted()
    {
        DefaultPathTrust.Distrust(true, Devices(Gateway("ppp0")), Failover).Should().Contain("WAN2");
    }

    [Fact]
    public void BackupWanConfiguredAsPrimary_IsTrustedOnItsOwnUplink()
    {
        NetworkInfo[] networks = [Wan("WAN", "failover-only"), Wan("WAN2", null)];

        DefaultPathTrust.Distrust(true, Devices(Gateway("ppp0")), networks).Should().BeNull();
    }

    [Fact]
    public void LoadBalancedSite_IsTrustedOnAnyUplink()
    {
        NetworkInfo[] networks = [Wan("WAN", null), Wan("WAN2", "weighted")];

        DefaultPathTrust.Distrust(true, Devices(Gateway("ppp0")), networks).Should().BeNull();
    }

    [Fact]
    public void NoManagedGateway_IsTrusted()
    {
        DefaultPathTrust.Distrust(true, Devices(Switch), Failover).Should().BeNull();
    }

    [Fact]
    public void UplinkTheGatewayDoesNotName_IsTrusted()
    {
        DefaultPathTrust.Distrust(true, Devices(Gateway("br0")), Failover).Should().BeNull();
    }

    [Fact]
    public void EthernetOverrides_NameTheUplinksGroup()
    {
        // The port behind wan2 is assigned to the primary group: the wan key alone would read it as WAN2.
        var gateway = """
            {
              "type": "udm",
              "mac": "aa:bb:cc:dd:ee:01",
              "state": 1,
              "uplink": { "uplink_ifname": "ppp0" },
              "wan2": { "uplink_ifname": "ppp0", "ifname": "eth5", "up": true },
              "ethernet_overrides": [{ "ifname": "eth5", "networkgroup": "WAN" }]
            }
            """;

        DefaultPathTrust.Distrust(true, Devices(gateway), Failover).Should().BeNull();
    }
}
