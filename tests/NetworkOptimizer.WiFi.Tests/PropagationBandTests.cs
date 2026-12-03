using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.WiFi.Data;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Services;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

/// <summary>
/// RF by ray height (3D map realism plan, section 9): a wall or guardrail with a height band attenuates only where the
/// straight ray from the AP to the point crosses it inside that band; full walls, and doors and windows with nothing
/// beside them, keep full loss (PropagationOpeningTests covers an opening in a wall).
/// </summary>
public class PropagationBandTests
{
    private readonly PropagationService _svc = new(new AntennaPatternLoader(NullLogger<AntennaPatternLoader>.Instance), NullLogger<PropagationService>.Instance);

    private const double Lat0 = 36.0, Lng0 = -94.0;
    private static readonly double MPerDegLng = 111_320 * Math.Cos(Lat0 * Math.PI / 180);
    private static double LngAt(double east) => Lng0 + east / MPerDegLng;

    private static PropagationAp Ap(int floor = 1, string mount = "ceiling") => new()
    {
        Mac = "aa:bb:cc:dd:ee:01", Model = "U6-Pro", Latitude = Lat0, Longitude = Lng0, Floor = floor,
        TxPowerDbm = 20, AntennaGainDbi = 3, MountType = mount,
    };

    // A north-south wall crossing the ray east of the AP at `east` meters.
    private static PropagationWall Wall(double east, string material, WallSpanValue? span = null) => new()
    {
        Points = new() { new LatLng { Lat = Lat0 - 0.0001, Lng = LngAt(east) }, new LatLng { Lat = Lat0 + 0.0001, Lng = LngAt(east) } },
        Material = material,
        Materials = new() { material },
        Spans = span == null ? null : new() { span },
    };

    // The loss a wall adds: signal without it minus signal with it, point 10 m east.
    private double Loss(PropagationWall wall, int apFloor = 1, int wallFloor = 1, int pointFloor = 1, double receiverHeightM = 1.0, PropagationAp? ap = null)
    {
        ap ??= Ap(apFloor);
        var with = new Dictionary<int, List<PropagationService.WallSegment>> { [wallFloor] = _svc.PrecomputeWallSegments(new() { wall }) };
        var without = new Dictionary<int, List<PropagationService.WallSegment>>();
        var a = _svc.ComputeSignalAtPoint(ap, Lat0, LngAt(10), pointFloor, "5", 5500, without, null, receiverHeightM: receiverHeightM);
        var b = _svc.ComputeSignalAtPoint(ap, Lat0, LngAt(10), pointFloor, "5", 5500, with, null, receiverHeightM: receiverHeightM);
        return a - b;
    }

    private static double Full(string material) => MaterialAttenuation.GetAttenuation(material, "5");

    [Fact]
    public void SameFloor_CeilingAp_GuardrailCostsNothing()
    {
        Loss(Wall(5, "guardrail_wood")).Should().BeApproximately(0, 1e-3);
        Loss(Wall(9.5, "guardrail_metal")).Should().BeApproximately(0, 1e-3);
    }

    [Fact]
    public void HalfWallFromTheFloor_BlocksNearThePoint_NotNearTheAp()
    {
        var half = new WallSpanValue { Top = 1.45 };
        Loss(Wall(9.5, "drywall", half)).Should().BeApproximately(Full("drywall"), 1e-3);
        Loss(Wall(0.5, "drywall", half)).Should().BeApproximately(0, 1e-3);
    }

    [Fact]
    public void WallFromTheCeiling_BlocksNearTheAp()
    {
        Loss(Wall(0.5, "drywall", new WallSpanValue { Bottom = 2.03 })).Should().BeApproximately(Full("drywall"), 1e-3);
    }

    [Fact]
    public void AcrossFloors_CeilingHungWallBlocksOnlyWhereTheRayIsInItsBand()
    {
        // AP at the upper floor's ceiling, client below, a wall hung from 2.03 m to the floor above: the ray is inside
        // the wall's band over only part of its path, so the wall blocks at 7 m and not at 9 m.
        var hung = new WallSpanValue { Bottom = 2.03 };
        Loss(Wall(7, "concrete", hung), apFloor: 2, wallFloor: 1, pointFloor: 1).Should().BeApproximately(Full("concrete"), 1e-3);
        Loss(Wall(9, "concrete", hung), apFloor: 2, wallFloor: 1, pointFloor: 1).Should().BeApproximately(0, 1e-3);
        Loss(Wall(7, "guardrail_glass"), apFloor: 2, wallFloor: 1, pointFloor: 1).Should().BeApproximately(0, 1e-3);
    }

    [Fact]
    public void TwoCeilingAps_ACeilingHungWallBetweenThemBlocks()
    {
        // From AP to AP the ray stays at ceiling height, inside a ceiling-hung wall's band; a client-height ray would
        // pass under it at mid-span.
        var hung = new WallSpanValue { Bottom = 2.03 };
        Loss(Wall(5, "concrete", hung), receiverHeightM: PropagationService.ResolveApHeight(Ap())).Should().BeApproximately(Full("concrete"), 1e-3);
        Loss(Wall(5, "concrete", hung)).Should().BeApproximately(0, 1e-3);
    }

    [Fact]
    public void DoApsInterfere_SeesTheCeilingHungWall()
    {
        var ap1 = Ap();
        var ap2 = new PropagationAp { Mac = "aa:bb:cc:dd:ee:02", Model = "U6-Pro", Latitude = Lat0, Longitude = LngAt(10), Floor = 1, TxPowerDbm = 20, AntennaGainDbi = 3, MountType = "ceiling" };
        var walls = new Dictionary<int, List<PropagationWall>> { [1] = new() { Wall(5, "concrete", new WallSpanValue { Bottom = 2.03 }) } };
        var none = new Dictionary<int, List<PropagationWall>>();
        // A very high threshold: interference within a dB tells whether the wall's ~15 dB counts.
        var segs = new Dictionary<int, List<PropagationService.WallSegment>> { [1] = _svc.PrecomputeWallSegments(walls[1]) };
        var withWall = _svc.ComputeSignalAtPoint(ap1, ap2.Latitude, ap2.Longitude, 1, "5", 5500, segs, null, receiverHeightM: PropagationService.ResolveApHeight(ap2));
        var noWall = _svc.ComputeSignalAtPoint(ap1, ap2.Latitude, ap2.Longitude, 1, "5", 5500, new(), null, receiverHeightM: PropagationService.ResolveApHeight(ap2));
        _svc.DoApsInterfere(ap1, ap2, "5", walls, null, thresholdDbm: withWall + 0.5).Should().BeFalse();
        _svc.DoApsInterfere(ap1, ap2, "5", none, null, thresholdDbm: withWall + 0.5).Should().BeTrue();
        ((double)(noWall - withWall)).Should().BeApproximately(Full("concrete"), 1e-3);
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(9.5)]
    public void FullWallsDoorsAndWindows_CostWhatTheyCostBefore(double east)
    {
        Loss(Wall(east, "drywall")).Should().BeApproximately(Full("drywall"), 1e-3);
        Loss(Wall(east, "door_wood")).Should().BeApproximately(Full("door_wood"), 1e-3);
        Loss(Wall(east, "window_2_pane", new WallSpanValue { Bottom = 0.75, Top = 2.0 })).Should().BeApproximately(Full("window_2_pane"), 1e-3);
    }

    [Fact]
    public void ApHeight_ByMountOrSaved()
    {
        // Just under the standard 8 ft ceiling; a saved height clamps to one storey.
        PropagationService.ResolveApHeight(Ap(mount: "ceiling")).Should().BeApproximately(WallHeights.StandardWallHeightM - 0.1, 1e-9);
        PropagationService.ResolveApHeight(Ap(mount: "wall")).Should().Be(2.1);
        PropagationService.ResolveApHeight(Ap(mount: "desktop")).Should().Be(0.8);
        var saved = Ap(); saved.HeightM = 7;
        PropagationService.ResolveApHeight(saved).Should().Be(WallHeights.StandardStoreyHeightM);
    }
}
