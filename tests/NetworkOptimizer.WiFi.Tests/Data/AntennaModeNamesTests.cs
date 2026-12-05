using FluentAssertions;
using NetworkOptimizer.WiFi.Data;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests.Data;

/// <summary>antenna_table names from either firmware scheme map to the names the app keys on.</summary>
public class AntennaModeNamesTests
{
    [Theory]
    [InlineData("External - Omni", "OMNI")]
    [InlineData("Built-in", "Internal")]
    [InlineData("Panel Antenna", "Panel")]
    [InlineData("Reflector (Narrow Angle) - High Gain", "Narrow")]
    [InlineData("Reflector (Wide Angle) - Medium Gain", "Wide")]
    public void NetworkAppLabels_MapToTheOlderNames(string label, string expected)
    {
        AntennaModeNames.Canonical(label).Should().Be(expected);
    }

    [Theory]
    [InlineData("OMNI")]
    [InlineData("Internal")]
    [InlineData("Combined")]
    [InlineData("External - Custom")]
    [InlineData(null)]
    public void OlderAndUnmappedNames_PassThrough(string? name)
    {
        AntennaModeNames.Canonical(name).Should().Be(name);
    }
}