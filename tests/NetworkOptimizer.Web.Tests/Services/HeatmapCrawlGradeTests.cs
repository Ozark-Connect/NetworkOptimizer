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
    public void SomeWallsOnTheFloor_MeetEachWall_AsAPartialCrawlSpace()
    {
        // South stands full height (buried: floor 1's level); east, north, west hang. The grade meets each wall.
        var r = HeatmapDataCache.CrawlGrade(new() { Square(0, 0.5, 0.3, 0.1) }, null, 1)!.Value;
        r.Whole.Should().BeFalse();
        var storey = WallHeights.StandardStoreyHeightM;
        r.Plane.At(P(5, -0.05).Lat, P(5, -0.05).Lng).Should().BeApproximately(0, 0.15);
        r.Plane.At(P(10.05, 5).Lat, P(10.05, 5).Lng).Should().BeApproximately(0.5 - storey, 0.15);
        r.Plane.At(P(-0.05, 5).Lat, P(-0.05, 5).Lng).Should().BeApproximately(0.1 - storey, 0.15);
    }

    [Fact]
    public void NoWallRaised_IsNoGrade()
    {
        HeatmapDataCache.CrawlGrade(new() { Square(0, 0, 0, 0) }, null, 1).Should().BeNull();
    }
    [Fact]
    public void AllRaised_IsWhole()
    {
        HeatmapDataCache.CrawlGrade(new() { Square(0.3, 0.5, 0.3, 0.1) }, null, 1)!.Value.Whole.Should().BeTrue();
    }
}
