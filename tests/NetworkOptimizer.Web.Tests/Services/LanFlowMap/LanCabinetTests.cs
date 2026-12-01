using FluentAssertions;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.LanFlowMap;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.LanFlowMap;

/// <summary>Cabinets: the 3D snapshot (ToLanCabinet) and the walls RF reads (HeatmapDataCache.CabinetWalls).</summary>
public class LanCabinetTests
{
    private static readonly Func<double, double, (double X, double Y)> Project = (lat, lng) => (lng * 1e5, lat * 1e5);

    private static List<LatLng> Rect() => new()
    {
        new() { Lat = 0, Lng = 0 }, new() { Lat = 0, Lng = 0.00002 }, new() { Lat = 0.000006, Lng = 0.00002 }, new() { Lat = 0.000006, Lng = 0 },
    };

    [Fact]
    public void ToLanCabinet_KeepsKnownValues()
    {
        var cab = new PropagationCabinet { Points = Rect(), Kind = "Upper", Style = "glass", Color = "#AABBCC", Counter = "wood", Front = 2 };
        var lan = LanFlowMapService.ToLanCabinet(cab, Project)!;
        lan.Kind.Should().Be("upper");
        lan.Style.Should().Be("glass");
        lan.Color.Should().Be("#aabbcc");
        lan.Counter.Should().Be("wood");
        lan.Front.Should().Be(2);
        lan.Points.Should().HaveCount(4);
    }

    [Fact]
    public void ToLanCabinet_UnknownValuesReadAsAuto()
    {
        var cab = new PropagationCabinet { Points = Rect(), Kind = "sideways", Style = "chrome", Color = "blue", Counter = "gold", Front = 7 };
        var lan = LanFlowMapService.ToLanCabinet(cab, Project)!;
        lan.Kind.Should().Be("base");
        lan.Style.Should().BeNull();
        lan.Color.Should().BeNull();
        lan.Counter.Should().BeNull();
        lan.Front.Should().BeNull();
    }

    [Fact]
    public void ToLanCabinet_NotARectangle_Dropped()
    {
        LanFlowMapService.ToLanCabinet(new PropagationCabinet { Points = Rect().Take(3).ToList() }, Project).Should().BeNull();
    }

    [Fact]
    public void CabinetWalls_ClosedWoodWallAtItsKindsHeight()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new { points = Rect().Select(p => new { lat = p.Lat, lng = p.Lng }), kind = "base" },
            new { points = Rect().Select(p => new { lat = p.Lat, lng = p.Lng }), kind = "upper" },
        });
        var walls = HeatmapDataCache.CabinetWalls(json, null);
        walls.Should().HaveCount(2);
        walls[0].Material.Should().Be("wood");
        walls[0].Points.Should().HaveCount(5);
        walls[0].Points[4].Lat.Should().Be(walls[0].Points[0].Lat);
        walls[0].Spans!.Should().AllSatisfy(s => { s!.Bottom.Should().BeNull(); s.Top.Should().Be(0.87); });
        walls[1].Spans!.Should().AllSatisfy(s => { s!.Bottom.Should().Be(1.37); s.Top.Should().Be(2.13); });
    }

    [Fact]
    public void CabinetWalls_LowCeilingCapsTheTop_BadJsonIsEmpty()
    {
        var json = "[{\"points\":[{\"lat\":0,\"lng\":0},{\"lat\":0,\"lng\":1e-5},{\"lat\":1e-5,\"lng\":1e-5},{\"lat\":1e-5,\"lng\":0}],\"kind\":\"tall\"}]";
        HeatmapDataCache.CabinetWalls(json, 2.0)[0].Spans![0]!.Top.Should().BeApproximately(1.95, 1e-9);
        HeatmapDataCache.CabinetWalls("{not json", null).Should().BeEmpty();
        HeatmapDataCache.CabinetWalls(null, null).Should().BeEmpty();
        // Valid JSON with nulls skips the bad run, never throws.
        HeatmapDataCache.CabinetWalls("[null,{\"points\":null},{\"points\":[null,null,null,null]}]", null).Should().BeEmpty();
        // The same for stairs: their openings skip the bad entry.
        var floors = new[]
        {
            new NetworkOptimizer.Storage.Models.FloorPlan { FloorNumber = 1, StairsJson = "[null,{\"points\":null},{\"points\":[null,null]}]" },
            new NetworkOptimizer.Storage.Models.FloorPlan { FloorNumber = 2 },
        };
        HeatmapDataCache.StairOpenings(floors).Should().BeEmpty();
    }
}
