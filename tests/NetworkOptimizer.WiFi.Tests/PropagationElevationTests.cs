using FluentAssertions;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Services;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

public class PropagationElevationTests
{
    private static BuildingFloorInfo Building(double swLat, double swLng, double size, double elevationM) => new()
    {
        SwLat = swLat, SwLng = swLng, NeLat = swLat + size, NeLng = swLng + size, ElevationM = elevationM,
        FloorMaterials = new() { [1] = "floor_wood" },
    };

    [Fact]
    public void NoRaisedBuilding_IsTheDatum()
    {
        var b = new List<BuildingFloorInfo> { Building(0, 0, 0.0001, 0), Building(0.001, 0.001, 0.0001, 0) };
        PropagationService.ElevationAt(b, 0.0005, 0.0005).Should().Be(0);
        PropagationService.ElevationAt(null, 0, 0).Should().Be(0);
    }

    [Fact]
    public void InsideABuilding_IsItsElevation()
    {
        var b = new List<BuildingFloorInfo> { Building(0, 0, 0.0001, 3), Building(0.001, 0.001, 0.0001, -1) };
        PropagationService.ElevationAt(b, 0.00005, 0.00005).Should().Be(3);
        PropagationService.ElevationAt(b, 0.00105, 0.00105).Should().Be(-1);
    }

    [Fact]
    public void BetweenBuildings_BlendsTowardTheNearer()
    {
        var b = new List<BuildingFloorInfo> { Building(0, 0, 0.0001, 4), Building(0.001, 0, 0.0001, 0) };
        var nearRaised = PropagationService.ElevationAt(b, 0.0002, 0.00005);
        var middle = PropagationService.ElevationAt(b, 0.00055, 0.00005);
        nearRaised.Should().BeGreaterThan(middle);
        middle.Should().BeApproximately(2, 0.01);
        nearRaised.Should().BeInRange(0, 4);
    }
}
