using FluentAssertions;
using NetworkOptimizer.Web.Services.LanFlowMap;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.LanFlowMap;

/// <summary>
/// The placements-table key a repositioned WAN globe saves under: its WAN and the ISP's ASN, so a new ISP
/// on the WAN starts from the automatic spot. It shares the table with device MACs, so it can never be one.
/// </summary>
public class WanGlobeKeyTests
{
    [Fact]
    public void Key_IsWanAndAsn()
    {
        LanFlowMapService.WanGlobeKey("wan2", 64500).Should().Be("wan2@64500");
    }

    [Fact]
    public void Key_WithoutAsn_EndsAtTheSeparator()
    {
        LanFlowMapService.WanGlobeKey("wan", null).Should().Be("wan@");
    }

    [Fact]
    public void Key_IgnoresCaseAndPadding()
    {
        LanFlowMapService.WanGlobeKey(" WAN2 ", 64500).Should().Be(LanFlowMapService.WanGlobeKey("wan2", 64500));
    }

    [Fact]
    public void Key_DiffersByIsp()
    {
        LanFlowMapService.WanGlobeKey("wan", 64500).Should().NotBe(LanFlowMapService.WanGlobeKey("wan", 64501));
    }

    [Fact]
    public void Key_FitsThePlacementColumn_AndIsNeverAMac()
    {
        // ApLocation.ApMac is MaxLength(17); a MAC never holds '@'.
        var key = LanFlowMapService.WanGlobeKey("wan10", int.MaxValue);
        key.Length.Should().BeLessThanOrEqualTo(17);
        key.Should().Contain("@");
    }
}
