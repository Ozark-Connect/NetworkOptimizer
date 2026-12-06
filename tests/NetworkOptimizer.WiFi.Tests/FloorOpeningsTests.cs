using NetworkOptimizer.WiFi.Data;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

public class FloorOpeningsTests
{
    // Plan meters about lat/lng 0 (x east, y north).
    private static LatLng P(double x, double y) => new() { Lat = y / 110540.0, Lng = x / 111320.0 };

    private static PropagationWall W(string material, params (double X, double Y)[] pts) =>
        new() { Material = material, Points = pts.Select(p => P(p.X, p.Y)).ToList() };

    // A 10 x 6 m floor: its outline closed, plus whatever else the test adds.
    private static List<PropagationWall> Floor(params PropagationWall[] more)
    {
        var walls = new List<PropagationWall> { W("exterior_residential", (0, 0), (10, 0), (10, 6), (0, 6), (0, 0)) };
        walls.AddRange(more);
        return walls;
    }

    // A wall at x = 7 with a door in it: the rooms east of a railing at x = 4 have a way in.
    private static PropagationWall RoomWall() => new()
    {
        Material = "drywall",
        Materials = new() { "drywall", "door_wood", "drywall" },
        Points = new() { P(7, 0), P(7, 2.5), P(7, 3.4), P(7, 6) },
    };

    private static List<List<LatLng>> Find(List<PropagationWall> walls) =>
        FloorOpenings.Find(walls, walls[0].Points.Take(4).Select(p => (p.Lat, p.Lng)).ToList());

    private static double CenterX(List<LatLng> loop) => loop.Average(p => p.Lng) * 111320.0;

    private static double AreaM2(List<LatLng> loop)
    {
        var a = 0.0;
        for (var i = 0; i < loop.Count; i++)
        {
            var p = loop[i];
            var q = loop[(i + 1) % loop.Count];
            a += p.Lng * 111320.0 * q.Lat * 110540.0 - q.Lng * 111320.0 * p.Lat * 110540.0;
        }
        return Math.Abs(a) / 2;
    }

    [Fact]
    public void RailingAcrossTheFloor_OpensTheDoorlessSide()
    {
        var open = Find(Floor(W("guardrail_metal", (4, 0), (4, 6)), RoomWall()));

        Assert.Single(open);
        Assert.InRange(CenterX(open[0]), 1.5, 2.5);
        Assert.InRange(AreaM2(open[0]), 21.5, 24);
    }

    [Fact]
    public void RailingThatClosesNoRegion_OpensNothing()
    {
        // A short railing beside a stairwell: one end free, so both sides are the same region, which has the door.
        Assert.Empty(Find(Floor(W("guardrail_metal", (4, 0), (4, 3)), RoomWall())));
    }

    [Fact]
    public void RailingWithDoorlessRegionsOnBothSides_OpensNothing()
    {
        Assert.Empty(Find(Floor(W("guardrail_metal", (4, 0), (4, 6)))));
    }

    [Fact]
    public void RailingLoopInTheMiddle_OpensItsInside()
    {
        var open = Find(Floor(W("guardrail_wood", (4, 2), (6, 2), (6, 4), (4, 4), (4, 2))));

        Assert.Single(open);
        Assert.InRange(CenterX(open[0]), 4.8, 5.2);
        Assert.InRange(AreaM2(open[0]), 3, 4);
    }

    [Fact]
    public void NoRailing_OpensNothing()
    {
        Assert.Empty(Find(Floor(RoomWall())));
    }

    [Fact]
    public void NoOutline_OpensNothing()
    {
        var walls = new List<PropagationWall> { W("guardrail_metal", (4, 0), (4, 6)), RoomWall() };
        Assert.Empty(FloorOpenings.Find(walls, null));
    }

    [Theory]
    [InlineData("a", 1.5, 2.5)]   // side A is the left of travel: the railing runs north, so west
    [InlineData("b", 5, 6)]       // side B, the room with the door, opens; the west side closes
    public void OpenBelow_PicksTheSide(string side, double minX, double maxX)
    {
        var rail = W("guardrail_metal", (4, 0), (4, 6));
        rail.OpenBelow = side;

        var open = Find(Floor(rail, RoomWall()));

        Assert.Single(open);
        Assert.InRange(CenterX(open[0]), minX, maxX);
    }

    [Fact]
    public void OpenBelowNone_ClosesWhatAutoOpens()
    {
        var rail = W("guardrail_metal", (4, 0), (4, 6));
        rail.OpenBelow = "none";

        Assert.Empty(Find(Floor(rail, RoomWall())));
    }

    [Fact]
    public void RailingOnTheOutline_IsNotInsideTheFloor()
    {
        // A railing drawn along the outline (an attached deck's side) cuts no region.
        Assert.Empty(Find(Floor(W("guardrail_metal", (0, 0), (10, 0)), RoomWall())));
    }
}
