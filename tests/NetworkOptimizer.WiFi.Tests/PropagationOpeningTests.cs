using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.WiFi.Data;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Services;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

/// <summary>
/// Doors and windows by their height band (the wall beside them above and below), a crawl space outline's earth below
/// its raised bottom, and the grade's slope outdoors.
/// </summary>
public class PropagationOpeningTests
{
    private readonly PropagationService _svc = new(new AntennaPatternLoader(NullLogger<AntennaPatternLoader>.Instance), NullLogger<PropagationService>.Instance);

    private const double Lat0 = 36.0, Lng0 = -94.0;
    private static readonly double MPerDegLng = 111_320 * Math.Cos(Lat0 * Math.PI / 180);
    private static double LngAt(double east) => Lng0 + east / MPerDegLng;
    private static double LatAt(double north) => Lat0 + north / 110_540;

    private static PropagationAp Ap() => new()
    {
        Mac = "aa:bb:cc:dd:ee:01", Model = "U6-Pro", Latitude = Lat0, Longitude = Lng0, Floor = 1,
        TxPowerDbm = 20, AntennaGainDbi = 3, MountType = "ceiling",
    };

    // A north-south wall at `east` meters: host, opening (crossing the ray), host.
    private static PropagationWall Run(double east, string host, string opening, WallSpanValue? hostSpan = null, WallSpanValue? openingSpan = null) => new()
    {
        Points = new()
        {
            new LatLng { Lat = LatAt(-3), Lng = LngAt(east) }, new LatLng { Lat = LatAt(-0.5), Lng = LngAt(east) },
            new LatLng { Lat = LatAt(0.5), Lng = LngAt(east) }, new LatLng { Lat = LatAt(3), Lng = LngAt(east) },
        },
        Material = host,
        Materials = new() { host, opening, host },
        Spans = new() { hostSpan, openingSpan, hostSpan },
    };

    private double Loss(PropagationWall wall, List<BuildingFloorInfo>? buildings = null)
    {
        var with = new Dictionary<int, List<PropagationService.WallSegment>> { [1] = _svc.PrecomputeWallSegments(new() { wall }) };
        var a = _svc.ComputeSignalAtPoint(Ap(), Lat0, LngAt(10), 1, "5", 5500, new(), buildings);
        var b = _svc.ComputeSignalAtPoint(Ap(), Lat0, LngAt(10), 1, "5", 5500, with, buildings);
        return a - b;
    }

    private static double Full(string material) => MaterialAttenuation.GetAttenuation(material, "5");

    // A 6 m square building, its west edge at the AP (east 0 to 6, north -3 to 3), with the given floors.
    private static BuildingFloorInfo Box(params int[] floors)
    {
        var outline = new List<LatLng>
        {
            new() { Lat = LatAt(-3), Lng = LngAt(0) }, new() { Lat = LatAt(-3), Lng = LngAt(6) }, new() { Lat = LatAt(3), Lng = LngAt(6) },
            new() { Lat = LatAt(3), Lng = LngAt(0) }, new() { Lat = LatAt(-3), Lng = LngAt(0) },
        };
        return new BuildingFloorInfo
        {
            SwLat = LatAt(-6), SwLng = LngAt(-1), NeLat = LatAt(6), NeLng = LngAt(8),
            FloorMaterials = floors.ToDictionary(f => f, _ => "floor_wood"),
            Footprints = floors.ToDictionary(f => f, _ => outline),
        };
    }

    private double SlabLoss(BuildingFloorInfo b, double pointEast, int apFloor = 2)
    {
        var ap = Ap();
        ap.Floor = apFloor;
        ap.Longitude = LngAt(0.2);
        // The same building with every slab open, so only the slab differs (never no building: the path would be outdoors).
        var noSlab = Box(b.FloorMaterials.Keys.ToArray());
        noSlab.Openings = b.Footprints.ToDictionary(f => f.Key, f => new List<List<LatLng>> { f.Value });
        var lone = _svc.ComputeSignalAtPoint(ap, Lat0, LngAt(pointEast), 1, "5", 5500, new(), new() { noSlab });
        var inBox = _svc.ComputeSignalAtPoint(ap, Lat0, LngAt(pointEast), 1, "5", 5500, new(), new() { b });
        return lone - inBox;
    }

    [Fact]
    public void AnApOnAFloorTheBuildingLacks_PaysNoSlab()
    {
        // A one-storey building: an AP placed on floor 2 is mounted high on it, with no slab under it.
        SlabLoss(Box(1), 4).Should().BeApproximately(0, 1e-3);
    }

    [Fact]
    public void ARayCrossingTheSlabOutsideTheOutline_PaysNoSlab()
    {
        // Floor 2 exists. Under the AP inside, the ray crosses the slab inside the outline; to a point west of the
        // building it crosses the slab's height outside it (it left through the wall).
        SlabLoss(Box(1, 2), 4).Should().BeApproximately(Full("floor_wood"), 1e-3);
        SlabLoss(Box(1, 2), -10).Should().BeApproximately(0, 1e-3);
    }

    [Fact]
    public void AboveADoor_TheRayMeetsTheWallBesideIt()
    {
        // From a ceiling AP the ray crosses 0.5 m out at about 2.3 m, over the 2.03 m door head.
        Loss(Run(0.5, "concrete", "door_wood")).Should().BeApproximately(Full("concrete"), 1e-3);
        // Near the client it crosses at about 1.1 m, through the door.
        Loss(Run(9.5, "concrete", "door_wood")).Should().BeApproximately(Full("door_wood"), 1e-3);
    }

    [Fact]
    public void AboveAWindowsHead_TheRayMeetsTheWall_ThroughItTheWindow()
    {
        Loss(Run(0.5, "brick", "window_2_pane")).Should().BeApproximately(Full("brick"), 1e-3);
        Loss(Run(9.5, "brick", "window_2_pane")).Should().BeApproximately(Full("window_2_pane"), 1e-3);
    }

    [Fact]
    public void AGateInARailing_StandsNoTallerThanTheRailing()
    {
        // Midway the ray is at about 1.7 m, over a 0.91 m railing and its gate: open air.
        Loss(Run(5, "guardrail_wood", "door_metal")).Should().BeApproximately(0, 1e-3);
    }

    [Fact]
    public void AnOpeningWithNothingBesideIt_KeepsFullLoss()
    {
        var lone = new PropagationWall
        {
            Points = new() { new LatLng { Lat = LatAt(-1), Lng = LngAt(0.5) }, new LatLng { Lat = LatAt(1), Lng = LngAt(0.5) } },
            Material = "door_wood",
        };
        Loss(lone).Should().BeApproximately(Full("door_wood"), 1e-3);
    }

    [Fact]
    public void BelowACrawlSpaceOutlinesRaisedBottom_IsEarth()
    {
        // A wall standing from 1.5 m: a ray crossing under it at about 1.1 m runs through the soil behind it.
        var raised = new WallSpanValue { Bottom = 1.5 };
        var wall = Run(9.5, "concrete", "concrete", raised, raised);
        Loss(wall).Should().BeApproximately(0, 1e-3);
        wall.BelowGrade = true;
        Loss(wall).Should().BeApproximately(PropagationService.EarthLossDb("5"), 1e-3);
    }

    [Fact]
    public void GradePlane_FitsASlope_AndClamps()
    {
        // Ground falling 0.2 m per meter toward the east.
        var samples = new List<(double, double, double, double)>();
        foreach (var (e, n) in new[] { (0.0, 0.0), (10.0, 0.0), (0.0, 10.0), (10.0, 10.0) })
            samples.Add((LatAt(n), LngAt(e), -0.2 * e, 1));
        var plane = GradePlane.Fit(samples, -2.74, 0)!;
        plane.PerEast.Should().BeApproximately(-0.2, 1e-3);
        plane.PerNorth.Should().BeApproximately(0, 1e-3);
        plane.At(LatAt(5), LngAt(5)).Should().BeApproximately(-1, 1e-3);
        plane.At(LatAt(5), LngAt(40)).Should().Be(-2.74);
        plane.At(LatAt(5), LngAt(-40)).Should().Be(0);
        GradePlane.Fit(samples.Take(2).ToList(), -2.74, 0).Should().BeNull();
    }

    [Fact]
    public void GroundOffset_IsZeroInside_AndFollowsTheSlopeOutside()
    {
        var plane = new GradePlane { CenterLat = Lat0, CenterLng = LngAt(20), PerEast = -0.1, Lo = -2.74, Hi = 0 };
        var b = new List<BuildingFloorInfo>
        {
            new() { SwLat = LatAt(-5), SwLng = LngAt(15), NeLat = LatAt(5), NeLng = LngAt(25), Grade = plane },
        };
        PropagationService.GroundOffsetAt(b, Lat0, LngAt(20)).Should().Be(0);
        PropagationService.GroundOffsetAt(b, Lat0, LngAt(30)).Should().BeApproximately(-1, 1e-3);
        PropagationService.GroundOffsetAt(new() { new BuildingFloorInfo() }, Lat0, LngAt(30)).Should().Be(0);
    }

    [Fact]
    public void Heatmap_AtAHigherReceiver_IsStrongerNearACeilingAp()
    {
        // A grid round a ceiling AP: a receiver 2.2 m up is nearer it than one at the default 1.0 m.
        var walls = new Dictionary<int, List<PropagationWall>>();
        var low = _svc.ComputeHeatmap(LatAt(-2), LngAt(-2), LatAt(2), LngAt(2), "5", new() { Ap() }, walls, 1, 1.0);
        var high = _svc.ComputeHeatmap(LatAt(-2), LngAt(-2), LatAt(2), LngAt(2), "5", new() { Ap() }, walls, 1, 1.0, null, 2.2);
        high.Data.Max().Should().BeGreaterThan(low.Data.Max());
        _svc.ComputeHeatmap(LatAt(-2), LngAt(-2), LatAt(2), LngAt(2), "5", new() { Ap() }, walls, 1, 1.0, null, 1.0).Data
            .Should().Equal(low.Data);
    }

    [Fact]
    public void OnTheSameFloor_TheRayRunsFromTheApsRealHeight()
    {
        // A client right under a ceiling AP is 1.34 m below it, not beside it: the 3D distance is not ~0.
        var under = _svc.ComputeSignalAtPoint(Ap(), Lat0, LngAt(0.01), 1, "5", 5500, new(), null);
        var near = _svc.ComputeSignalAtPoint(Ap(), Lat0, LngAt(0.05), 1, "5", 5500, new(), null);
        Math.Abs(under - near).Should().BeLessThan(1);
    }
}
