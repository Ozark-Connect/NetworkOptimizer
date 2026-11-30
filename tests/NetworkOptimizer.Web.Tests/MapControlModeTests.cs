using NetworkOptimizer.Web.Services.LanFlowMap;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class MapControlModeTests
{
    [Theory]
    [InlineData("orbit")]
    [InlineData("Orbit")]
    [InlineData(" ORBIT ")]
    public void Normalize_Orbit_InAnyCase(string mode)
    {
        Assert.Equal(MapControlMode.Orbit, MapControlMode.Normalize(mode));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("map")]
    [InlineData("trackball")]
    public void Normalize_AnythingElse_IsTheDefaultMap(string? mode)
    {
        Assert.Equal(MapControlMode.Map, MapControlMode.Normalize(mode));
    }

    [Fact]
    public void Key_IsNotSiteScoped()
    {
        Assert.DoesNotContain(":", MapControlMode.Key);
    }
}
