using System.Text.Json;
using FluentAssertions;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.UniFi.Tests;

public class QuickScanSupportTests
{
    [Theory]
    [InlineData("""{"wifi_caps2":48}""", false)]
    [InlineData("""{"wifi_caps2":0}""", false)]
    [InlineData("""{"wifi_caps2":5246704}""", true)]
    [InlineData("""{"wifi_caps2":4255733}""", true)]
    [InlineData("""{"wifi_caps2":"4255733"}""", true)]
    [InlineData("""{"wifi_caps2":-128}""", true)]
    [InlineData("""{"wifi_caps2":null}""", true)]
    [InlineData("{}", true)]
    public void SupportsQuickScan_ReadsTheCapabilityBit(string json, bool expected)
    {
        JsonSerializer.Deserialize<UniFiDeviceResponse>(json)!.SupportsQuickScan.Should().Be(expected);
    }
}
