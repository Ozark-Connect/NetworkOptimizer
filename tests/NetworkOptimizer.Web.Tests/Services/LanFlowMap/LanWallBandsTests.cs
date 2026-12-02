using FluentAssertions;
using NetworkOptimizer.Web.Services.LanFlowMap;
using NetworkOptimizer.WiFi.Data;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.LanFlowMap;

public class LanWallBandsTests
{
    // Bands are fractions of the wall height: the standard ceiling plus the framing above it.
    private const double H = WallHeights.StandardStoreyHeightM;
    private static readonly Func<double, double, (double X, double Y)> Project = (lat, lng) => (lng * 1e5, lat * 1e5);

    // Points ~1 m apart along a line of latitude, then a 3 m segment.
    private static List<LatLng> Points(params double[] metersEast)
    {
        const double degPerM = 1 / 111_320.0;
        return metersEast.Select(m => new LatLng { Lat = 0, Lng = m * degPerM }).ToList();
    }

    [Fact]
    public void MixedMaterialsAndSpans_OneBandPerSegment()
    {
        var wall = new PropagationWall
        {
            Points = Points(0, 1, 1.9, 4.9, 7.9),
            Material = "drywall",
            Materials = new() { "drywall", "door_wood", "drywall", "guardrail_metal" },
            Spans = new() { new WallSpanValue { Top = 1.45 }, null, new WallSpanValue { Bottom = 2.03 }, null },
        };

        var lan = LanFlowMapService.ToLanWall(wall, null, Project);

        lan.Bands.Should().HaveCount(4);
        lan.Bands[0][0].Should().Be(0);
        lan.Bands[0][1].Should().BeApproximately(1.45 / H, 1e-9);
        lan.Bands[1][1].Should().BeApproximately(WallHeights.DoorHeadM / H, 1e-9);
        lan.Bands[2][0].Should().BeApproximately(2.03 / H, 1e-9);
        lan.Bands[2][1].Should().Be(1);
        lan.Bands[3][1].Should().BeApproximately(WallHeights.GuardrailHeightM / H, 1e-9);
        lan.Points.Should().HaveCount(5);
        lan.Colors.Should().BeNull();
    }

    [Fact]
    public void NoSpans_WallsAreFullHeight_OpeningsTakeTheirDefaults()
    {
        var wall = new PropagationWall
        {
            Points = Points(0, 3, 4, 7, 9.5),
            Material = "exterior_residential",
            Materials = new() { "exterior_residential", "window_1_pane", "exterior_residential", "door_metal" },
        };

        var lan = LanFlowMapService.ToLanWall(wall, null, Project);

        lan.Bands[0].Should().Equal(0, 1);
        lan.Bands[1][0].Should().BeApproximately(WallHeights.WindowSillM / H, 1e-9);
        lan.Bands[2].Should().Equal(0, 1);
        lan.Bands[3][1].Should().BeApproximately(WallHeights.GarageDoorHeadM / H, 1e-9);   // 2.5 m wide
    }

    [Fact]
    public void ShortListsAndEmptyEntries_FallBackToTheWall()
    {
        var wall = new PropagationWall
        {
            Points = Points(0, 3, 6),
            Material = "guardrail_wood",
            Materials = new() { "" },
            Spans = new() { null },
        };

        var lan = LanFlowMapService.ToLanWall(wall, null, Project);

        lan.Bands.Should().HaveCount(2);
        lan.Bands.Should().OnlyContain(b => Math.Abs(b[1] - WallHeights.GuardrailHeightM / H) < 1e-9);
    }

    [Fact]
    public void Styles_OnlyKnownStylesOnWoodDoors()
    {
        var wall = new PropagationWall
        {
            Points = Points(0, 3, 4, 7, 8, 9),
            Material = "drywall",
            Materials = new() { "drywall", "door_wood", "drywall", "door_metal", "door_wood" },
            Styles = new() { "shaker", " Shaker ", null, "barn", "sideways" },
        };

        var lan = LanFlowMapService.ToLanWall(wall, null, Project);

        lan.Styles.Should().Equal(null, "shaker", null, null, null);
    }

    [Fact]
    public void Styles_NoneSet_NoList()
    {
        var wall = new PropagationWall { Points = Points(0, 1), Material = "door_wood", Styles = new() { "nonsense" } };
        LanFlowMapService.ToLanWall(wall, null, Project).Styles.Should().BeNull();
    }

    [Fact]
    public void Colors_OnePerSegment_BadHexDropped()
    {
        var wall = new PropagationWall
        {
            Points = Points(0, 3, 6, 9),
            Material = "drywall",
            Colors = new()
            {
                new WallColorValue { A = "#5B7A8C", B = null },
                null,
                new WallColorValue { A = "red", B = "#12345" },
            },
        };
        wall.Points.Add(new LatLng { Lat = 0, Lng = 12 / 111_320.0 });
        wall.Colors.Add(new WallColorValue { A = null, B = "Unfinished" });

        var lan = LanFlowMapService.ToLanWall(wall, null, Project);

        lan.Colors.Should().NotBeNull();
        lan.Colors!.Should().HaveCount(4);
        lan.Colors[0].Should().Equal("#5b7a8c", null);
        lan.Colors[1].Should().Equal(null, null);
        lan.Colors[2].Should().Equal(null, null);
        lan.Colors[3].Should().Equal(null, "unfinished");   // the finish value passes, normalized
    }
}
