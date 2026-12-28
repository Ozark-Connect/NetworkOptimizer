using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.WiFi.Data;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Services;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

/// <summary>Which part of an antenna pattern each mount turns toward the floors above and below.</summary>
public class PropagationMountPatternTests
{
    private const double Lat0 = 36.0, Lng0 = -94.0;

    // Pattern indexes, as Ubiquiti's data has them. Azimuth: U-tips 270, bottom edge 90, sides 0 and 180.
    // Elevation 90 deg cut: face 0, U-tips 90, back 180, bottom edge 270.
    private static float[] Cut(int length, int at, float gain) =>
        Enumerable.Range(0, length).Select(i => Math.Min(Math.Abs(i - at), length - Math.Abs(i - at)) <= 40 ? gain : 0f).ToArray();

    private static float Signal(string model, string mount, AntennaPattern pattern, int apFloor, int pointFloor, double northM = 0.2, double eastM = 0)
    {
        var loader = new AntennaPatternLoader(NullLogger<AntennaPatternLoader>.Instance,
            new() { [model] = new() { ["5"] = pattern } });
        var svc = new PropagationService(loader, NullLogger<PropagationService>.Instance);
        var ap = new PropagationAp
        {
            Mac = "aa:bb:cc:dd:ee:01", Model = model, Latitude = Lat0, Longitude = Lng0, Floor = apFloor,
            TxPowerDbm = 20, MountType = mount, OrientationDeg = 0, HeightM = 1.5,
        };
        return svc.ComputeSignalAtPoint(ap, Lat0 + northM / 111320, Lng0 + eastM / (111320 * Math.Cos(Lat0 * Math.PI / 180)), pointFloor, "5", 5500, new(), null);
    }

    private static AntennaPattern Pattern(float[]? azimuth = null, float[]? elevation = null) =>
        new() { Azimuth = azimuth ?? new float[360], Elevation = elevation ?? new float[359], Elevation0 = new float[359] };

    private static float Change(string model, string mount, AntennaPattern pattern, int apFloor, int pointFloor) =>
        Signal(model, mount, pattern, apFloor, pointFloor) - Signal(model, mount, Pattern(), apFloor, pointFloor);

    [Theory]
    [InlineData("U7-Pro", 270, 90)] // U-tips up: the bottom edge looks down
    [InlineData("UX7", 90, 270)]    // screen up, U-tips down
    [InlineData("UX", 90, 270)]
    public void OnAWall_EachFloorReadsTheEdgeThatFacesIt(string model, int below, int above)
    {
        Change(model, "wall", Pattern(elevation: Cut(359, below, -20)), 2, 1).Should().BeApproximately(-20, 0.01f);
        Change(model, "wall", Pattern(elevation: Cut(359, above, -20)), 2, 1).Should().BeApproximately(0, 0.01f);
        Change(model, "wall", Pattern(elevation: Cut(359, above, -20)), 1, 2).Should().BeApproximately(-20, 0.01f);
        Change(model, "wall", Pattern(elevation: Cut(359, below, -20)), 1, 2).Should().BeApproximately(0, 0.01f);
    }

    [Fact]
    public void OnAWall_TheSidesDoNotReachOtherFloors()
    {
        var sides = Cut(360, 0, -20).Zip(Cut(360, 180, -20), Math.Min).ToArray();
        Change("U7-Pro", "wall", Pattern(azimuth: sides), 2, 1).Should().BeApproximately(0, 0.01f);
    }

    [Fact]
    public void OnAWall_AWeakFaceCountsOnce_TowardAnotherFloor()
    {
        // 30 m out and a floor down, the ray leaves through the face, which both elevation cuts hold.
        var face = Pattern(elevation: Cut(359, 0, -20));
        face.Elevation0 = Cut(359, 0, -20);
        var change = Signal("U7-Pro", "wall", face, 2, 1, 30) - Signal("U7-Pro", "wall", Pattern(), 2, 1, 30);
        change.Should().BeApproximately(-20, 0.01f);
    }

    [Fact]
    public void ARoundMeshAp_StandsOnADesk_AsOnAWall()
    {
        var p = Pattern(Cut(360, 270, -6), Cut(359, 90, -12));
        foreach (var floor in new[] { 1, 2 })
            Signal("U7-Mesh", "desktop", p, 1, floor, 8).Should().Be(Signal("U7-Mesh", "wall", p, 1, floor, 8));
    }

    [Fact]
    public void AMeshPro_LiesFlatOnADesk()
    {
        var p = Pattern(Cut(360, 270, -6), Cut(359, 90, -12));
        Signal("U6-Mesh-Pro", "desktop", p, 1, 1, 8).Should().NotBe(Signal("U6-Mesh-Pro", "wall", p, 1, 1, 8));
    }

    [Theory]
    [InlineData(8, -10)]  // toward the weak U-tips side: once, not twice
    [InlineData(-8, 0)]   // toward the strong side: not at all
    public void AnUprightMeshAp_CountsItsWeakSideOnce_AndOnlyThere(double northM, float expected)
    {
        var weakTips = Pattern(Cut(360, 270, -10), Cut(359, 90, -10));
        var change = Signal("U7-Mesh", "wall", weakTips, 1, 1, northM) - Signal("U7-Mesh", "wall", Pattern(), 1, 1, northM);
        change.Should().BeApproximately(expected, 0.05f);
    }

    [Fact]
    public void AnUprightMeshAp_TurnsItsBaseToTheFloorBelow()
    {
        Change("U7-Mesh", "wall", Pattern(elevation: Cut(359, 180, -20)), 2, 1).Should().BeApproximately(-20, 0.2f);
        Change("U7-Mesh", "wall", Pattern(elevation: Cut(359, 180, -20)), 1, 2).Should().BeApproximately(0, 0.2f);
    }

    [Fact]
    public void AMeshApOnACeiling_HangsUpsideDown_ItsTopToTheFloorBelow()
    {
        var top = Pattern(elevation: Cut(359, 0, -20));
        Change("U7-Mesh", "ceiling", top, 2, 1).Should().BeApproximately(-20, 0.2f);
        Change("U7-Mesh", "ceiling", top, 1, 2).Should().BeApproximately(0, 0.2f);
        Change("U7-Mesh", "ceiling", Pattern(elevation: Cut(359, 180, -20)), 2, 1).Should().BeApproximately(0, 0.2f);
    }

    [Theory]
    [InlineData(8, -10)] // the U-tips side still points along Facing
    [InlineData(-8, 0)]
    public void AMeshApOnACeiling_SpreadsItsAzimuthCutLevel(double northM, float expected)
    {
        var weakTips = Pattern(Cut(360, 270, -10), Cut(359, 90, -10));
        var change = Signal("U7-Mesh", "ceiling", weakTips, 1, 1, northM) - Signal("U7-Mesh", "ceiling", Pattern(), 1, 1, northM);
        change.Should().BeApproximately(expected, 0.05f);
    }

    [Theory]
    [InlineData("wall", 180)]
    [InlineData("ceiling", 0)] // upside down, its left and right swap
    public void AMeshApsEastSide_ReadsTheAzimuthCutFromAbove(string mount, int east)
    {
        float East(int weakAt) => Signal("U7-Mesh", mount, Pattern(Cut(360, weakAt, -10)), 1, 1, 0, 8)
            - Signal("U7-Mesh", mount, Pattern(), 1, 1, 0, 8);
        East(east).Should().BeApproximately(-10, 0.05f);
        East(180 - east).Should().BeApproximately(0, 0.05f);
    }

    [Theory]
    [InlineData("U6-Mesh-Pro")]
    [InlineData("UAP-AC-M")]
    [InlineData("UAP-AC-M-PRO")]
    public void AMeshApOnAWall_SpreadsItsAzimuthCutLevel(string model)
    {
        float North(AntennaPattern p) => Signal(model, "wall", p, 1, 1, 8) - Signal(model, "wall", Pattern(), 1, 1, 8);
        North(Pattern(azimuth: Cut(360, 270, -10))).Should().BeApproximately(-10, 0.05f);
        North(Pattern(elevation: Cut(359, 0, -10))).Should().BeApproximately(0, 0.05f);
    }

    [Theory]
    [InlineData("ceiling", 2, 1)]
    [InlineData("desktop", 1, 2)]
    public void AFlatMeshAp_TurnsItsFaceToTheNextFloor(string mount, int floor, int faced)
    {
        foreach (var model in new[] { "U6-Mesh-Pro", "UAP-AC-M", "UAP-AC-M-PRO" })
        {
            var face = Pattern(Cut(360, 270, -20), Cut(359, 90, -20));
            Change(model, mount, face, floor, faced).Should().BeApproximately(-20, 0.2f);
            var back = Pattern(Cut(360, 90, -20), Cut(359, 270, -20));
            Change(model, mount, back, floor, faced).Should().BeApproximately(0, 0.2f);
            Change(model, mount, back, faced, floor).Should().BeApproximately(-20, 0.2f);
        }
    }

    [Theory]
    [InlineData("ceiling", 270)]
    [InlineData("desktop", 90)] // face up, its left and right swap
    public void AFlatMeshAp_SpreadsItsElevation0CutLevel(string mount, int east)
    {
        float Level(int weakAt, double northM, double eastM)
        {
            var p = Pattern();
            p.Elevation0 = Cut(359, weakAt, -10);
            return Signal("U6-Mesh-Pro", mount, p, 1, 1, northM, eastM) - Signal("U6-Mesh-Pro", mount, Pattern(), 1, 1, northM, eastM);
        }
        Level(0, 8, 0).Should().BeApproximately(-10, 0.05f);
        Level(east, 0, 8).Should().BeApproximately(-10, 0.05f);
        Level(east, 0, -8).Should().BeApproximately(0, 0.05f);
    }

    [Fact]
    public void AFlatMeshAp_WithoutAnElevation0Cut_TakesItsLevelGainFromTheOtherTwo()
    {
        float Level(float[] azimuth, float[] elevation, double northM, double eastM)
        {
            AntennaPattern Bare(float[] a, float[] e) => new() { Azimuth = a, Elevation = e };
            return Signal("UAP-AC-M", "ceiling", Bare(azimuth, elevation), 1, 1, northM, eastM)
                - Signal("UAP-AC-M", "ceiling", Bare(new float[360], new float[359]), 1, 1, northM, eastM);
        }
        Level(new float[360], Cut(359, 0, -10), 8, 0).Should().BeApproximately(-10, 0.05f);
        Level(Cut(360, 180, -10), new float[359], 0, 8).Should().BeApproximately(-10, 0.05f);
        Level(Cut(360, 180, -10), new float[359], 0, -8).Should().BeApproximately(0, 0.05f);
    }

    [Theory]
    [InlineData("U7-Pro", 270)]
    [InlineData("UX7", 90)] // hangs the other way up, so its left and right swap
    public void OnAWall_TheEastSideReadsItsOwnSideOfTheLevelCut(string model, int east)
    {
        var p = Pattern();
        p.Elevation0 = Cut(359, east, -20);
        float At(AntennaPattern pattern)
        {
            var svc = new PropagationService(new AntennaPatternLoader(NullLogger<AntennaPatternLoader>.Instance,
                new() { [model] = new() { ["5"] = pattern } }), NullLogger<PropagationService>.Instance);
            var ap = new PropagationAp
            {
                Mac = "aa:bb:cc:dd:ee:01", Model = model, Latitude = Lat0, Longitude = Lng0, Floor = 1,
                TxPowerDbm = 20, MountType = "wall", OrientationDeg = 0, HeightM = 1.5,
            };
            return svc.ComputeSignalAtPoint(ap, Lat0, Lng0 + 0.0001, 1, "5", 5500, new(), null);
        }
        // The client is half a meter below the AP, so a trace of the upright cut comes in.
        (At(p) - At(Pattern())).Should().BeApproximately(-20, 0.1f);
    }
}
