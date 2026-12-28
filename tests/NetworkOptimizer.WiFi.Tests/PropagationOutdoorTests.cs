using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.WiFi.Data;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Services;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

/// <summary>Open-air path loss between buildings, rays that clear a building or enter it from above, and antenna tilt.</summary>
public class PropagationOutdoorTests
{
    private const double Lat0 = 36.0, Lng0 = -94.0;
    private static readonly double MPerDegLng = 111_320 * Math.Cos(Lat0 * Math.PI / 180);
    private static double LngAt(double east) => Lng0 + east / MPerDegLng;
    private static double LatAt(double north) => Lat0 + north / 110_540;

    private static PropagationService Service(AntennaPattern? pattern = null) => new(
        new AntennaPatternLoader(NullLogger<AntennaPatternLoader>.Instance, new() { ["Test"] = new() { ["5"] = pattern ?? Flat() } }),
        NullLogger<PropagationService>.Instance);

    private static AntennaPattern Flat() => new() { Azimuth = new float[360], Elevation = new float[359], Elevation0 = new float[359] };

    // 0 dB within 20 degrees of the face, -20 dB elsewhere, in both cuts through the face.
    private static AntennaPattern Beam()
    {
        static float[] Cut() => Enumerable.Range(0, 359).Select(i => Math.Min(i, 359 - i) <= 20 ? 0f : -20f).ToArray();
        return new AntennaPattern { Azimuth = new float[360], Elevation = Cut(), Elevation0 = Cut() };
    }

    private static PropagationAp Ap(int floor = 1, int tilt = 0, string mount = "wall") => new()
    {
        Mac = "aa:bb:cc:dd:ee:01", Model = "Test", Latitude = Lat0, Longitude = Lng0, Floor = floor,
        TxPowerDbm = 20, MountType = mount, OrientationDeg = 90, TiltDeg = tilt,
    };

    private static List<LatLng> Square(double west, double east) => new()
    {
        new() { Lat = LatAt(-5), Lng = LngAt(west) }, new() { Lat = LatAt(-5), Lng = LngAt(east) }, new() { Lat = LatAt(5), Lng = LngAt(east) },
        new() { Lat = LatAt(5), Lng = LngAt(west) }, new() { Lat = LatAt(-5), Lng = LngAt(west) },
    };

    // A one-storey metal building between two eastings.
    private static (List<BuildingFloorInfo> Buildings, Dictionary<int, List<PropagationWall>> Walls) Building(double west, double east) => (
        new()
        {
            new BuildingFloorInfo
            {
                SwLat = LatAt(-5), SwLng = LngAt(west), NeLat = LatAt(5), NeLng = LngAt(east),
                FloorMaterials = new() { [1] = "floor_concrete" }, Footprints = new() { [1] = Square(west, east) },
            },
        },
        new() { [1] = new() { new PropagationWall { Points = Square(west, east), Material = "metal" } } });

    private static double Signal(PropagationService svc, PropagationAp ap, double east, (List<BuildingFloorInfo> Buildings, Dictionary<int, List<PropagationWall>> Walls) site, bool walls = true) =>
        svc.ComputeSignalAtPoint(ap, Lat0, LngAt(east), 1, "5", 5500,
            walls ? svc.PrecomputeWallSegments(site.Walls, ap.Floor, 1) : new(), site.Buildings);

    [Fact]
    public void DistanceLoss_IsIndoorInsideAndOpenAirOutside()
    {
        PropagationService.DistanceLoss(50, 50, 200).Should().BeApproximately(28 * Math.Log10(50), 1e-9);
        PropagationService.DistanceLoss(50, 0, 200).Should().BeApproximately(21 * Math.Log10(50), 1e-9);
        PropagationService.DistanceLoss(50, 10, 200).Should().BeInRange(21 * Math.Log10(50), 28 * Math.Log10(50));
        // Past the breakpoint it falls 40 dB per decade.
        (PropagationService.DistanceLoss(2000, 0, 200) - PropagationService.DistanceLoss(200, 0, 200)).Should().BeApproximately(40, 1e-9);
    }

    [Fact]
    public void DistanceLoss_NeverFallsAsThePathGrows()
    {
        var last = double.MinValue;
        for (var d = 0.1; d < 1000; d *= 1.05)
        {
            var loss = PropagationService.DistanceLoss(d, Math.Min(d, 12), 80);
            loss.Should().BeGreaterThanOrEqualTo(last);
            last = loss;
        }
    }

    [Fact]
    public void WithNoBuildings_ThePathIsIndoors()
    {
        // A map with no plan is most often a home nobody traced: never open air.
        var svc = Service();
        double At(double east) => svc.ComputeSignalAtPoint(Ap(), Lat0, LngAt(east), 1, "5", 5500, new(), null);
        (At(10) - At(100)).Should().BeApproximately(28, 0.1);
    }

    [Fact]
    public void BetweenBuildings_ThePathIsOpenAir()
    {
        var far = Building(-60, -50);
        var svc = Service();
        (Signal(svc, Ap(), 10, far) - Signal(svc, Ap(), 100, far)).Should().BeApproximately(21, 0.1);
    }

    [Fact]
    public void AnApMountedHigh_SeesOverABuilding_ALowOneThroughIt()
    {
        // A building 4 to 6 m out, a client 40 m out. From 4.84 m up the ray is still 4.3 m up there, over the roof.
        var site = Building(4, 6);
        var svc = Service();
        (Signal(svc, Ap(floor: 2), 40, site, walls: false) - Signal(svc, Ap(floor: 2), 40, site)).Should().BeApproximately(0, 1e-3);
        (Signal(svc, Ap(floor: 1), 40, site, walls: false) - Signal(svc, Ap(floor: 1), 40, site))
            .Should().BeApproximately(2 * MaterialAttenuation.GetAttenuation("metal", "5"), 1e-3);
    }

    [Fact]
    public void ARayEnteringFromAbove_PaysTheRoof_NeverTheWallItClears()
    {
        // The ray to a client 9 m out passes over the near wall at 5 m and comes down through the roof.
        var site = Building(4, 12);
        var svc = Service();
        var open = Building(-60, -50);
        var inside = Signal(svc, Ap(floor: 2), 9, site);
        var clear = Signal(svc, Ap(floor: 2), 9, open);
        Signal(svc, Ap(floor: 2), 9, site, walls: false).Should().BeApproximately((float)inside, 1e-3f);
        (clear - inside).Should().BeGreaterThan(MaterialAttenuation.GetAttenuation("floor_wood", "5"));
    }

    [Fact]
    public void AnApMountedHighOnABuilding_PaysNoRoofToItsOwnRooms()
    {
        var site = Building(-3, 8);
        var svc = Service();
        // Only distance: the part above the roof line in open air, the part under it indoors.
        var d = Math.Sqrt(5 * 5 + 3.84 * 3.84);
        double Free(double n) => 20 - (n * Math.Log10(d) + 20 * Math.Log10(5500) - 27.55);
        Signal(svc, Ap(floor: 2), 5, site, walls: false).Should().BeInRange((float)Free(28) - 0.1f, (float)Free(21) + 0.1f);
    }

    [Fact]
    public void ThePath_ReadsTheSameFromEitherEnd()
    {
        var site = Building(10, 20);
        var svc = Service();
        var a = Ap();
        var b = Ap();
        b.Longitude = LngAt(45);
        double Between(PropagationAp from, PropagationAp to) => svc.ComputeSignalAtPoint(from, to.Latitude, to.Longitude, 1, "5", 5500,
            svc.PrecomputeWallSegments(site.Walls, 1, 1), site.Buildings, receiverHeightM: PropagationService.ResolveApHeight(to));
        Between(a, b).Should().BeApproximately(Between(b, a), 1e-3f);
    }

    [Fact]
    public void TiltedDown_ABeamReachesTheGroundBelow_AndLeavesTheHorizon()
    {
        var site = Building(-60, -50);
        var svc = Service(Beam());
        double Change(int tilt, double east) => Signal(svc, Ap(floor: 2, tilt: tilt), east, site) - Signal(svc, Ap(floor: 2), east, site);
        // 5 m out the client is about 37 degrees below the AP; 100 m out, about 2.
        Change(30, 5).Should().BeGreaterThan(8);
        Change(30, 100).Should().BeLessThan(-15);
        Change(-30, 5).Should().BeLessThanOrEqualTo(0.1);
        Change(5, 100).Should().BeApproximately(0, 0.1);
    }

    [Fact]
    public void Tilt_ChangesOnlyAWallMount()
    {
        var site = Building(-60, -50);
        var svc = Service(Beam());
        foreach (var mount in new[] { "ceiling", "desktop" })
            Signal(svc, Ap(tilt: 40, mount: mount), 12, site).Should().Be(Signal(svc, Ap(mount: mount), 12, site));
    }

    [Fact]
    public void ACopyForAnotherRadio_KeepsTheWholePlacement()
    {
        var ap = Ap(floor: 2, tilt: 12);
        ap.HeightM = 1.7;
        var copy = ap.WithRadio(23, 6, "OMNI");
        copy.Should().BeEquivalentTo(ap, o => o.Excluding(a => a.TxPowerDbm).Excluding(a => a.AntennaGainDbi).Excluding(a => a.AntennaMode));
        (copy.TxPowerDbm, copy.AntennaGainDbi, copy.AntennaMode).Should().Be((23, 6, "OMNI"));
        ap.TxPowerDbm.Should().Be(20);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void OutsideEveryBuilding_AFullHeightOnFloor1_IsTheFloorItReaches(int viewedFloor)
    {
        const double storey = WallHeights.StandardStoreyHeightM;
        var (buildings, walls) = Building(4, 12);
        var svc = Service(Beam());
        float[] Map(int floor, double height)
        {
            var ap = Ap(floor, tilt: 10);
            ap.HeightM = height;
            return svc.ComputeHeatmap(LatAt(-20), LngAt(-10), LatAt(20), LngAt(40), "5", new() { ap }, walls, viewedFloor, 1, buildings).Data;
        }
        Map(1, storey + 1.2).Should().Equal(Map(2, 1.2), (a, b) => Math.Abs(a - b) < 1e-3f);
        Map(1, 2 * storey + 0.5).Should().Equal(Map(3, 0.5), (a, b) => Math.Abs(a - b) < 1e-3f);
    }

    [Fact]
    public void AnApInABuilding_OrWithNoneDrawn_StaysOnItsFloor()
    {
        var ap = Ap();
        ap.HeightM = 6;
        foreach (var buildings in new List<BuildingFloorInfo>?[] { Building(-3, 8).Buildings, new(), null })
        {
            PropagationService.MaxApHeightAt(buildings, ap.Latitude, ap.Longitude, 1).Should().Be(PropagationService.MaxApHeightMeters);
            PropagationService.OnReachedFloor(ap, buildings).Should().BeSameAs(ap);
        }
        PropagationService.ResolveApHeight(ap).Should().Be(PropagationService.MaxApHeightMeters);
        var outside = Building(20, 30).Buildings;
        PropagationService.MaxApHeightAt(outside, ap.Latitude, ap.Longitude, 1).Should().Be(PropagationService.MaxOutdoorApHeightMeters);
        PropagationService.MaxApHeightAt(outside, ap.Latitude, ap.Longitude, -1).Should().Be(PropagationService.MaxApHeightMeters);
        ap.HeightM.Should().Be(6);
    }

    [Fact]
    public void AnApsHeight_IsItsMountsUntilOneIsSet()
    {
        var ap = Ap();
        PropagationService.ResolveApHeight(ap).Should().Be(PropagationService.DefaultApHeight("wall"));
        ap.HeightM = 1.2;
        PropagationService.ResolveApHeight(ap).Should().Be(1.2);
        ap.HeightM = 9;
        PropagationService.ResolveApHeight(ap).Should().Be(PropagationService.MaxApHeightMeters);
        PropagationService.ClampApHeight(double.NaN).Should().BeNull();
        PropagationService.ClampTilt(200).Should().Be(PropagationService.MaxTiltDeg);
    }
}
