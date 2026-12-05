using FluentAssertions;
using NetworkOptimizer.Web.Services.LanFlowMap;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.LanFlowMap;

public class LanWallExtensionTests
{
    private static readonly Func<double, double, (double X, double Y)> Project = (lat, lng) => (lng * 1e5, lat * 1e5);

    private static PropagationWall Run(string? roof = null, string? surface = null, double? offsetM = null) => new()
    {
        Points = new() { new LatLng { Lat = 0, Lng = 0 }, new LatLng { Lat = 0.00003, Lng = 0 }, new LatLng { Lat = 0.00003, Lng = 0.00004 } },
        Material = "guardrail_wood",
        Roof = roof,
        Surface = surface,
        OffsetM = offsetM,
    };

    [Theory]
    [InlineData("lean-to", "concrete")]
    [InlineData("none", "deck")]
    public void KnownValues_PassThrough(string roof, string surface)
    {
        var lan = LanFlowMapService.ToLanWall(Run(roof, surface), null, Project);

        lan.Roof.Should().Be(roof);
        lan.Surface.Should().Be(surface);
    }

    [Fact]
    public void MixedCaseAndPadding_Normalize()
    {
        var lan = LanFlowMapService.ToLanWall(Run(" Lean-To ", "DECK "), null, Project);

        lan.Roof.Should().Be("lean-to");
        lan.Surface.Should().Be("deck");
    }

    [Theory]
    [InlineData("metal")]
    [InlineData("gable")]
    public void MetalCoverAndGable_PassThrough(string roof) =>
        LanFlowMapService.ToLanWall(Run(roof, null), null, Project).Roof.Should().Be(roof);

    [Theory]
    [InlineData("thatch", "marble")]
    [InlineData("", " ")]
    [InlineData(null, null)]
    public void UnknownOrAbsent_IsNull(string? roof, string? surface)
    {
        var lan = LanFlowMapService.ToLanWall(Run(roof, surface), null, Project);

        lan.Roof.Should().BeNull();
        lan.Surface.Should().BeNull();
    }

    [Theory]
    [InlineData(0.6, 0.6)]
    [InlineData(-1.2, -1.2)]
    [InlineData(5.0, 2.9)]
    [InlineData(-5.0, -2.9)]
    public void Offset_PassesThroughClamped(double stored, double expected)
    {
        LanFlowMapService.ToLanWall(Run(offsetM: stored), null, Project).OffsetM.Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Offset_AbsentZeroOrNotFinite_IsNull(double? stored)
    {
        LanFlowMapService.ToLanWall(Run(offsetM: stored), null, Project).OffsetM.Should().BeNull();
    }
}
