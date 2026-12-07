using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.WiFi.Data;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Services;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

/// <summary>Stair openings in floor slabs (3D map realism plan, 15.4).</summary>
public class StairFootprintTests
{
    private const double Lat0 = 36.0, Lng0 = -94.0;
    private static readonly double MPerDegLng = 111_320 * Math.Cos(Lat0 * Math.PI / 180);
    private static LatLng P(double east, double north) => new() { Lat = Lat0 + north / 110540, Lng = Lng0 + east / MPerDegLng };

    private static PropagationStair Stair(params LatLng[] pts) => new() { Points = pts.ToList(), WidthM = 1.0 };

    [Theory]
    [InlineData(new[] { -1, 1 }, 1, "down")]    // a ground floor over a basement, nothing above
    [InlineData(new[] { 1, 2 }, 1, "up")]        // a floor above
    [InlineData(new[] { -1, 1, 2 }, 1, "up")]    // both: up, the common case
    [InlineData(new[] { 1, 2 }, 2, "down")]      // the top floor
    [InlineData(new[] { 1 }, 1, "up")]           // a single floor: nothing to go to either way
    [InlineData(new[] { -1, 1 }, -1, "up")]      // the basement goes up
    public void DefaultDirection_DownOnlyFromATopFloorWithAFloorBelow(int[] floors, int floor, string expected) =>
        StairFootprint.DefaultDirection(floors, floor).Should().Be(expected);

    [Fact]
    public void Straight_IsOneRectangleAroundItsRun()
    {
        var polys = StairFootprint.Polygons(Stair(P(-1.5, 0), P(1.5, 0)));
        polys.Should().HaveCount(1);
        StairFootprint.Contains(polys[0], P(0, 0.4).Lat, P(0, 0.4).Lng).Should().BeTrue();
        StairFootprint.Contains(polys[0], P(0, 0.6).Lat, P(0, 0.6).Lng).Should().BeFalse();
    }

    [Fact]
    public void LShape_HasTwoFlightsAndALanding()
    {
        StairFootprint.Polygons(Stair(P(0, 0), P(3, 0), P(3, 3))).Should().HaveCount(3);
    }

    [Fact]
    public void Switchback_IsOneRectangleWithItsWell()
    {
        var s = Stair(P(0, 0), P(3, 0));
        s.Shape = "switchback";
        var polys = StairFootprint.Polygons(s);
        polys.Should().HaveCount(1);
        // Turning right from east is south: the well between the flights (z -0.5 to -0.6) is inside.
        StairFootprint.Contains(polys[0], P(1.5, -0.55).Lat, P(1.5, -0.55).Lng).Should().BeTrue();
        StairFootprint.Contains(polys[0], P(1.5, 0.7).Lat, P(1.5, 0.7).Lng).Should().BeFalse();
    }

    private readonly PropagationService _svc = new(new AntennaPatternLoader(NullLogger<AntennaPatternLoader>.Instance), NullLogger<PropagationService>.Instance);

    private float Signal(LatLng point, bool withOpening)
    {
        var ap = new PropagationAp { Mac = "aa:bb:cc:dd:ee:01", Model = "U6-Pro", Latitude = Lat0, Longitude = Lng0, Floor = 2, TxPowerDbm = 20, AntennaGainDbi = 3, MountType = "ceiling" };
        var building = new BuildingFloorInfo
        {
            SwLat = Lat0 - 0.001, SwLng = Lng0 - 0.001, NeLat = Lat0 + 0.001, NeLng = Lng0 + 0.001,
            FloorMaterials = new() { [1] = "floor_wood", [2] = "floor_wood" },
        };
        if (withOpening) building.Openings[2] = StairFootprint.Polygons(Stair(P(-1.5, 0), P(1.5, 0)));
        return _svc.ComputeSignalAtPoint(ap, point.Lat, point.Lng, 1, "5", 5500, new(), new() { building });
    }

    [Fact]
    public void PointBelowTheOpening_PaysNoSlabLoss()
    {
        var below = P(0.1, 0);
        ((double)(Signal(below, true) - Signal(below, false))).Should().BeApproximately(MaterialAttenuation.GetAttenuation("floor_wood", "5"), 1e-3);
    }

    [Fact]
    public void PointToTheSide_StillPaysIt()
    {
        var side = P(0, 5);
        ((double)(Signal(side, true) - Signal(side, false))).Should().BeApproximately(0, 1e-3);
    }
}
