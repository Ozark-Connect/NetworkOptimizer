using FluentAssertions;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.WiFi.Data;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>The grade a crawl space's outline wall bottoms give the RF model (HeatmapDataCache.CrawlGrade).</summary>
public class HeatmapCrawlGradeTests
{
    private const double Lat0 = 36.0, Lng0 = -94.0;
    private static readonly double MPerDegLng = 111_320 * Math.Cos(Lat0 * Math.PI / 180);
    private static LatLng P(double east, double north) => new() { Lat = Lat0 + north / 110_540, Lng = Lng0 + east / MPerDegLng };

    // A closed 10 m square: south, east, north, west, with the given bottoms in meters.
    private static PropagationWall Square(double s, double e, double n, double w, string? doorOnSouth = null)
    {
        var pts = new List<LatLng> { P(0, 0), P(10, 0), P(10, 10), P(0, 10), P(0, 0) };
        var mats = new List<string> { "concrete", "concrete", "concrete", "concrete" };
        var spans = new List<WallSpanValue?> { new() { Bottom = s }, new() { Bottom = e }, new() { Bottom = n }, new() { Bottom = w } };
        if (doorOnSouth != null) { mats[0] = doorOnSouth; spans[0] = new() { Bottom = s, Top = 2.0 }; }
        return new() { Points = pts, Material = "concrete", Materials = mats, Spans = spans };
    }

    [Fact]
    public void RaisedBottoms_FitTheSlope_BelowFloorOne()
    {
        // Bottoms rise east: west 0.1 m, east 0.5 m, one storey under floor 1.
        var r = HeatmapDataCache.CrawlGrade(new() { Square(0.3, 0.5, 0.3, 0.1) }, null, 1)!.Value;
        r.Plane.PerEast.Should().BeApproximately(0.04, 1e-3);
        r.Plane.At(P(5, 5).Lat, P(5, 5).Lng).Should().BeApproximately(0.3 - WallHeights.StandardStoreyHeightM, 1e-3);
    }

    [Fact]
    public void ADoorWithASill_Counts()
    {
        HeatmapDataCache.CrawlGrade(new() { Square(0.3, 0.5, 0.3, 0.1, doorOnSouth: "door_wood") }, null, 1).Should().NotBeNull();
    }

    [Fact]
    public void SomeWallsOnTheFloor_FitTheRaisedOnes_AsAPartialCrawlSpace()
    {
        // South on the floor; east, north, west raised: the plane through those three, not a whole crawl space.
        var r = HeatmapDataCache.CrawlGrade(new() { Square(0, 0.5, 0.3, 0.1) }, null, 1)!.Value;
        r.Whole.Should().BeFalse();
        r.Plane.PerEast.Should().BeApproximately(0.04, 1e-3);
    }

    [Fact]
    public void AFullHeightWall_IsBuried_TheSlopeCarriesOnNearTheHangingOnes_AndFarFromThemIsGrade()
    {
        // South stands full height; east, north, west hang. At the south wall's middle the ground is at floor 1's level;
        // 6 m off the west wall it is still the plane; 20 m south, over 18 m from every hanging wall, it is grade.
        var r = HeatmapDataCache.CrawlGrade(new() { Square(0, 0.5, 0.3, 0.1) }, null, 1)!.Value;
        r.Plane.At(P(5, -0.05).Lat, P(5, -0.05).Lng).Should().BeGreaterThan(-0.15);
        r.Plane.At(P(-6, 5).Lat, P(-6, 5).Lng).Should().BeLessThan(-2.0);
        r.Plane.At(P(5, -20).Lat, P(5, -20).Lng).Should().BeApproximately(0, 1e-6);
    }

    [Fact]
    public void FewerThanThreeRaised_IsNoGrade()
    {
        HeatmapDataCache.CrawlGrade(new() { Square(0, 0, 0.3, 0.1) }, null, 1).Should().BeNull();
        HeatmapDataCache.CrawlGrade(new() { Square(0, 0, 0, 0) }, null, 1).Should().BeNull();
    }

    [Fact]
    public void AllRaised_IsWhole()
    {
        HeatmapDataCache.CrawlGrade(new() { Square(0.3, 0.5, 0.3, 0.1) }, null, 1)!.Value.Whole.Should().BeTrue();
    }
}
