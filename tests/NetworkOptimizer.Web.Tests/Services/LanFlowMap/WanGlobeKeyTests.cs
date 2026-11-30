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

    [Theory]
    [InlineData("wan2@64500", "wan2", 64500)]
    [InlineData("wan@", "wan", null)]
    public void Parse_RoundTripsTheKey(string key, string wan, int? asn)
    {
        LanFlowMapService.TryParseWanGlobeKey(key, out var w, out var a).Should().BeTrue();
        w.Should().Be(wan);
        a.Should().Be(asn);
        LanFlowMapService.WanGlobeKey(w, a).Should().Be(key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("aa:bb:cc:dd:ee:ff")]
    [InlineData("@64500")]
    [InlineData("wan@AS64500")]
    [InlineData("wan@-1")]
    public void Parse_RejectsAnythingElse(string? key)
    {
        LanFlowMapService.TryParseWanGlobeKey(key, out _, out _).Should().BeFalse();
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
