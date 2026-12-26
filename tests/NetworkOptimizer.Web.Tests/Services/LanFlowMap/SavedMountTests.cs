using NetworkOptimizer.Web.Services.LanFlowMap;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.LanFlowMap;

public class SavedMountTests
{
    [Theory]
    [InlineData(LanNodeKind.AccessPoint, "ceiling", "ceiling")]
    [InlineData(LanNodeKind.AccessPoint, "desktop", "desktop")]
    [InlineData(LanNodeKind.AccessPoint, null, null)]
    [InlineData(LanNodeKind.Gateway, "desktop", "desktop")]
    [InlineData(LanNodeKind.Gateway, "wall", "wall")]
    [InlineData(LanNodeKind.Gateway, "ceiling", "desktop")]
    [InlineData(LanNodeKind.Gateway, null, null)]
    [InlineData(LanNodeKind.Switch, "wall", null)]
    public void DrawnMount_ApsAndWiFiGateways(LanNodeKind kind, string? saved, string? expected) =>
        Assert.Equal(expected, LanFlowMapService.DrawnMount(kind, saved));
}
