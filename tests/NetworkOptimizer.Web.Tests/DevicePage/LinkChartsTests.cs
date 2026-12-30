using System.Text.Json;
using FluentAssertions;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests.DevicePage;

public class LinkChartsTests
{
    [Fact]
    public void Mesh_SpansWholeBuckets_HalfABucketPastEachEnd()
    {
        var from = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);
        var at = from.AddHours(1);
        MeshBackhaulLine[] lines = [new(RadioBand.Band6GHz, true, [new(at, 2.4e9)], [new(at, -61)])];

        var json = JsonSerializer.SerializeToElement(LinkCharts.Mesh(new LinkRecord(), lines, from, from.AddHours(24), TimeSpan.FromHours(1)));

        long Ms(DateTime t) => new DateTimeOffset(t).ToUnixTimeMilliseconds();
        json.GetProperty("from").GetInt64().Should().Be(Ms(from.AddMinutes(-30)));
        json.GetProperty("to").GetInt64().Should().Be(Ms(from.AddHours(23.5)));
        var line = json.GetProperty("lines")[0];
        line.GetProperty("band").GetString().Should().Be("6g");
        line.GetProperty("child").GetBoolean().Should().BeTrue();
        line.GetProperty("speed")[0].GetProperty("v").GetDouble().Should().Be(2.4e9);
        line.GetProperty("signal")[0].GetProperty("t").GetInt64().Should().Be(Ms(at));
    }
}
