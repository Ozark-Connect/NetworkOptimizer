using FluentAssertions;
using NetworkOptimizer.Web.Services.LanFlowMap;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.LanFlowMap;

public class MeshVendorPortTests
{
    // Two Sonos prefixes from the curated table; the rest of each MAC is made up.
    private const string SonosA = "5c:aa:fd:00:11:22";
    private const string SonosB = "94:9f:3e:00:11:33";
    private const string Other = "00:11:22:33:44:55";

    [Fact]
    public void A_port_of_only_Sonos_devices_is_a_mesh_port() =>
        LanFlowMapService.IsMeshVendorPort(new[] { SonosA, SonosB }).Should().BeTrue();

    [Fact]
    public void A_port_mixing_in_any_other_device_stays_wired() =>
        LanFlowMapService.IsMeshVendorPort(new[] { SonosA, Other }).Should().BeFalse();

    [Fact]
    public void A_member_without_a_MAC_keeps_the_port_wired() =>
        LanFlowMapService.IsMeshVendorPort(new[] { SonosA, null }).Should().BeFalse();

    [Fact]
    public void An_empty_port_is_not_a_mesh_port() =>
        LanFlowMapService.IsMeshVendorPort(Array.Empty<string?>()).Should().BeFalse();
}
