using NetworkOptimizer.Web.Services.LanFlowMap;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.LanFlowMap;

public class SavedMountTests
{
    [Theory]
    [InlineData(LanNodeKind.AccessPoint, "UX7", "desktop", true)]
    [InlineData(LanNodeKind.AccessPoint, "U7-Pro", null, true)]
    [InlineData(LanNodeKind.Gateway, "UX7", "wall", true)]
    [InlineData(LanNodeKind.Gateway, "UX", "wall", true)]
    [InlineData(LanNodeKind.Gateway, "UX7", "desktop", false)]
    [InlineData(LanNodeKind.Gateway, "UX7", null, false)]
    [InlineData(LanNodeKind.Gateway, "UDW", "wall", false)]
    [InlineData(LanNodeKind.Gateway, null, "wall", false)]
    [InlineData(LanNodeKind.Switch, "UX7", "wall", false)]
    public void DrawsSavedMount_EveryAp_AndADesktopGatewayOnAWall(LanNodeKind kind, string? model, string? mount, bool expected) =>
        Assert.Equal(expected, LanFlowMapService.DrawsSavedMount(kind, model, mount));
}
