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

    private static float Signal(string model, string mount, AntennaPattern pattern, int apFloor, int pointFloor, double northM = 0.2)
    {
        var loader = new AntennaPatternLoader(NullLogger<AntennaPatternLoader>.Instance,
            new() { [model] = new() { ["5"] = pattern } });
        var svc = new PropagationService(loader, NullLogger<PropagationService>.Instance);
        var ap = new PropagationAp
        {
            Mac = "aa:bb:cc:dd:ee:01", Model = model, Latitude = Lat0, Longitude = Lng0, Floor = apFloor,
            TxPowerDbm = 20, MountType = mount, OrientationDeg = 0, HeightM = 1.5,
        };
        return svc.ComputeSignalAtPoint(ap, Lat0 + northM / 111320, Lng0, pointFloor, "5", 5500, new(), null);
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
}
