using FluentAssertions;
using NetworkOptimizer.Web.Services.LanFlowMap;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.LanFlowMap;

public class MeshLinkBandTests
{
    [Theory]
    [InlineData("na", "6e", "6")]
    [InlineData("6e", "na", "6")]
    [InlineData("ng", "na", "5")]
    [InlineData("na", null, "5")]
    [InlineData("ad", "na", "5")]
    [InlineData(null, null, null)]
    public void MloMeshLinkTakesItsHighestBand(string? first, string? second, string? expected)
        => LanFlowMapService.HighestBand([first, second]).Should().Be(expected);

    [Fact]
    public void NoLinksGivesNoBand() => LanFlowMapService.HighestBand([]).Should().BeNull();
}
