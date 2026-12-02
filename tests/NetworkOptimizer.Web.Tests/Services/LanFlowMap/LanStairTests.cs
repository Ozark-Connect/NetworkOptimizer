using FluentAssertions;
using NetworkOptimizer.Web.Services.LanFlowMap;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.LanFlowMap;

public class LanStairTests
{
    private static readonly Func<double, double, (double X, double Y)> Project = (lat, lng) => (lng * 100, lat * 100);

    [Fact]
    public void Stair_ProjectsPointsAndKeepsItsFields()
    {
        var stair = new PropagationStair
        {
            Points = new() { new LatLng { Lat = 1, Lng = 2 }, new LatLng { Lat = 3, Lng = 4 } },
            WidthM = 1.1, FloorEnd = 1, To = "down", Shape = "switchback", Turn = "left", Rails = false,
        };

        var lan = LanFlowMapService.ToLanStair(stair, Project);

        lan.Points.Should().HaveCount(2);
        lan.Points[0].X.Should().Be(200);
        lan.Points[1].Y.Should().Be(300);
        lan.WidthM.Should().Be(1.1);
        lan.FloorEnd.Should().Be(1);
        lan.To.Should().Be("down");
        lan.Shape.Should().Be("switchback");
        lan.Turn.Should().Be("left");
        lan.Rails.Should().BeFalse();
    }

    [Fact]
    public void Stair_ClampsWidthAndNormalizesValues()
    {
        var stair = new PropagationStair
        {
            Points = new() { new LatLng(), new LatLng { Lat = 1 }, new LatLng { Lat = 2 } },
            WidthM = 9, FloorEnd = 7, To = "sideways", Shape = "switchback", Turn = "up",
        };

        var lan = LanFlowMapService.ToLanStair(stair, Project);

        lan.WidthM.Should().Be(3.0);
        lan.FloorEnd.Should().Be(0);
        lan.To.Should().Be("up");
        lan.Shape.Should().Be("straight");   // a switchback is a two-point stair only
        lan.Turn.Should().Be("right");
        lan.Rails.Should().BeTrue();   // unset: handrails
        lan.Material.Should().BeNull();   // unset: Auto
    }

    [Theory]
    [InlineData("painted", "painted")]
    [InlineData("wood", "wood")]
    [InlineData(" Metal ", "metal")]
    [InlineData("CONCRETE", "concrete")]
    [InlineData("marble", null)]
    [InlineData(null, null)]
    public void Stair_MaterialKnownOrAuto(string? stored, string? expected)
    {
        var stair = new PropagationStair { Points = new() { new LatLng(), new LatLng { Lat = 1 } }, Material = stored };

        LanFlowMapService.ToLanStair(stair, Project).Material.Should().Be(expected);
    }
}
