using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.WiFi;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class WiFiOptimizerQuickScanTests
{
    private const string Modern = "aa:bb:cc:dd:ee:01";
    private const string Older = "aa:bb:cc:dd:ee:02";
    private const string MeshChild = "aa:bb:cc:dd:ee:03";
    private const string Unlisted = "aa:bb:cc:dd:ee:04";

    private static readonly AccessPointSnapshot[] Aps =
    [
        new() { Mac = Modern, Name = "AP1" },
        new() { Mac = Older, Name = "AP2", SupportsQuickScan = false },
        new() { Mac = MeshChild, Name = "AP3", IsMeshChild = true, SupportsQuickScan = false },
    ];

    [Fact]
    public void BuildScanGaps_MarksApsWithoutQuickScan_AndLeavesOutMeshChildren()
    {
        var scans = new[] { Modern, Older, MeshChild, Unlisted }
            .Select(mac => new ChannelScanResult { ApMac = mac, Band = RadioBand.Band5GHz });

        WiFiOptimizerService.BuildScanGaps(scans, Aps)
            .Select(g => (g.ApMac, g.SupportsQuickScan))
            .Should().Equal((Modern, true), (Older, false), (Unlisted, true));
    }

    [Fact]
    public void BuildStaleScanTargets_LeavesOutApsWithoutQuickScan_AndMeshChildren()
    {
        var flagged = new[] { Modern, Older, MeshChild }
            .Select(mac => new ApChannelRecommendation { ApMac = mac, Band = RadioBand.Band5GHz });

        WiFiOptimizerService.BuildStaleScanTargets(flagged, Aps)
            .Select(g => g.ApMac).Should().Equal(Modern);
    }

    [Fact]
    public async Task ScanApBands_ReturnsRejectedAndFailedBands_NotTheOneThatRan()
    {
        var provider = new Mock<IWiFiDataProvider>();
        provider.Setup(p => p.TriggerQuickScanAsync(Modern, "ng", 20, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        provider.Setup(p => p.TriggerQuickScanAsync(Modern, "na", 20, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        provider.Setup(p => p.TriggerQuickScanAsync(Modern, "6e", 20, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException());

        (await Scan(provider)).Should().Equal((Modern, "ng"), (Modern, "6e"));
    }

    [Fact]
    public async Task ScanApBands_StillSurfacesAPermissionError()
    {
        var provider = new Mock<IWiFiDataProvider>();
        provider.Setup(p => p.TriggerQuickScanAsync(Modern, It.IsAny<string>(), 20, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UniFiPermissionException("denied"));

        await FluentActions.Awaiting(() => Scan(provider)).Should().ThrowAsync<UniFiPermissionException>();
    }

    private static Task<List<(string ApMac, string BandCode)>> Scan(Mock<IWiFiDataProvider> provider) =>
        WiFiOptimizerService.ScanApBandsSequentiallyAsync(
            provider.Object, Modern, ["ng", "na", "6e"], new Dictionary<(string Mac, string BandCode), int>(),
            null, NullLogger.Instance, CancellationToken.None);
}
