using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.UniFi.Tests;

public class SatisfactionReasonParsingTests
{
    private sealed class Holder
    {
        [JsonPropertyName("v")]
        [JsonConverter(typeof(FlexibleNullableIntListConverter))]
        public List<int?>? V { get; set; }
    }

    private static List<int?>? ReadList(string json) => JsonSerializer.Deserialize<Holder>($$"""{"v":{{json}}}""")!.V;

    [Fact]
    public void IntList_ReadsNumbers()
        => ReadList("[-1,100,60]").Should().Equal(-1, 100, 60);

    [Fact]
    public void IntList_KeepsIndices_PastEntriesItCannotRead()
        => ReadList("""[100,"60","x",null,{"a":1},[2],true,99.0]""").Should().Equal(100, 60, null, null, null, null, null, 99);

    [Theory]
    [InlineData("null")]
    [InlineData("\"-1,100\"")]
    [InlineData("{\"a\":[1]}")]
    [InlineData("5")]
    public void IntList_NotAnArray_IsNull(string json) => ReadList(json).Should().BeNull();

    [Fact]
    public void IntList_DoesNotFailTheObjectAroundIt()
    {
        var holder = JsonSerializer.Deserialize<Holder>("""{"v":{"nested":[1,2]},"other":1}""");
        holder!.V.Should().BeNull();
    }

    [Fact]
    public void IntList_WritesBack() =>
        JsonSerializer.Serialize(new Holder { V = [1, null] }).Should().Be("""{"v":[1,null]}""");

    [Theory]
    [InlineData("2048", 2048)]
    [InlineData("\"1024\"", 1024)]
    [InlineData("null", null)]
    [InlineData("\"\"", null)]
    public void StatSta_SatisfactionReason_ReadsAnyShape(string json, int? expected)
    {
        var client = JsonSerializer.Deserialize<UniFiClientResponse>($$"""{"mac":"aa:bb:cc:dd:ee:ff","satisfaction":96,"anomalies":0,"satisfaction_reason":{{json}}}""");

        client!.SatisfactionReason.Should().Be(expected);
        client.Anomalies.Should().Be(0, "the console's anomalies stays 0 while satisfaction_reason carries the reason");
    }

    [Fact]
    public void StatSta_WithoutTheField_IsNull() =>
        JsonSerializer.Deserialize<UniFiClientResponse>("""{"mac":"aa:bb:cc:dd:ee:ff","satisfaction":100}""")!
            .SatisfactionReason.Should().BeNull();
}
