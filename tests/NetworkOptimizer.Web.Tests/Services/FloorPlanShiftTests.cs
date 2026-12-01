using System.Text.Json.Nodes;
using FluentAssertions;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class FloorPlanShiftTests
{
    [Fact]
    public void Walls_KeepSpansAndColors_PointsMoveByTheDelta()
    {
        const string json = """
            [{"points":[{"lat":1.0,"lng":2.0},{"lat":1.5,"lng":2.5}],"material":"drywall","materials":["drywall"],
              "spans":[{"bottom":null,"top":1.45}],"colors":[{"a":"#5b7a8c","b":null}]}]
            """;

        var shifted = JsonNode.Parse(FloorPlanShift.ShiftPoints(json, 0.25, -0.5)!)!.AsArray();

        var wall = shifted[0]!.AsObject();
        wall["points"]![0]!["lat"]!.GetValue<double>().Should().BeApproximately(1.25, 1e-12);
        wall["points"]![1]!["lng"]!.GetValue<double>().Should().BeApproximately(2.0, 1e-12);
        wall["spans"]![0]!["top"]!.GetValue<double>().Should().Be(1.45);
        wall["colors"]![0]!["a"]!.GetValue<string>().Should().Be("#5b7a8c");
        wall["material"]!.GetValue<string>().Should().Be("drywall");
    }

    [Fact]
    public void Stairs_MoveByTheDelta_AndPascalCaseIsRead()
    {
        const string json = """[{"Points":[{"Lat":10,"Lng":20},{"Lat":11,"Lng":21}],"widthM":0.91,"to":"up"}]""";

        var shifted = JsonNode.Parse(FloorPlanShift.ShiftPoints(json, 1, 1)!)!.AsArray();

        shifted[0]!["Points"]![0]!["Lat"]!.GetValue<double>().Should().Be(11);
        shifted[0]!["Points"]![1]!["Lng"]!.GetValue<double>().Should().Be(22);
        shifted[0]!["widthM"]!.GetValue<double>().Should().Be(0.91);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"points\":[]}")]
    public void NotAShapeArray_IsReturnedUnchanged(string? json)
    {
        FloorPlanShift.ShiftPoints(json, 1, 1).Should().Be(json);
    }
}
