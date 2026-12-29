using FluentAssertions;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.DevicePage;
using Xunit;

namespace NetworkOptimizer.Web.Tests.DevicePage;

public class DeviceNameLookupTests
{
    private static readonly DiscoveredDevice[] Devices =
    [
        new() { Mac = "aa:bb:cc:dd:ee:01", Name = "[Switch] Office" },
        new() { Mac = "aa:bb:cc:dd:ee:02", Name = "Lobby" },
        new() { Mac = "aa:bb:cc:dd:ee:03", Name = "Closet" },
        new() { Mac = "aa:bb:cc:dd:ee:04", Name = "[AP] Closet" },
    ];

    [Theory]
    [InlineData("AA-BB-CC-DD-EE-02", null, "aa:bb:cc:dd:ee:02")]
    [InlineData("aa:bb:cc:dd:ee:02", "Office", "aa:bb:cc:dd:ee:02")]
    [InlineData(null, "Office", "aa:bb:cc:dd:ee:01")]
    [InlineData(null, "[AP] lobby", "aa:bb:cc:dd:ee:02")]
    [InlineData("aa:bb:cc:dd:ee:99", "Lobby", "aa:bb:cc:dd:ee:02")]
    [InlineData(null, "Closet", null)]
    [InlineData(null, "Printer", null)]
    [InlineData(null, "-", null)]
    [InlineData(null, null, null)]
    [InlineData("", "", null)]
    public void Find_ByMacThenByAUniqueName(string? mac, string? name, string? expected)
    {
        var found = DeviceNameLookup.Find(Devices, mac, name)?.Mac;
        found.Should().Be(expected);
    }
}
