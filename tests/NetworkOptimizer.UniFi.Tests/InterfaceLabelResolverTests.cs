using FluentAssertions;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.UniFi.Tests;

public class InterfaceLabelResolverTests
{
    [Theory]
    [InlineData("wifi2ap10.250", "wifi2ap10 (Guest)")]
    [InlineData("vwireap4.250", "vwireap4 (Guest)")]
    [InlineData("eth0.250", "eth0 (Guest)")]
    [InlineData("wifi2ap10.1", "wifi2ap10 (Default)")]
    [InlineData("wifi2ap10.77", "wifi2ap10 (77)")]
    public void Vlan_sub_interface_names_its_network(string ifName, string expected)
    {
        NetworkInfo[] networks =
        [
            new() { Name = "Remote", Purpose = "remote-user-vpn" },
            new() { Name = "Default", Purpose = "corporate" },
            new() { Name = "Guest", Purpose = "corporate", VlanId = 250 },
        ];

        InterfaceLabelResolver.BuildLabels(new UniFiDeviceResponse(), networks, [ifName])[ifName].Should().Be(expected);
    }

    [Fact]
    public void Untagged_wifi_interface_keeps_its_own_name() =>
        InterfaceLabelResolver.BuildLabels(new UniFiDeviceResponse(), null, ["wifi2ap10"]).Should().BeEmpty();
}
