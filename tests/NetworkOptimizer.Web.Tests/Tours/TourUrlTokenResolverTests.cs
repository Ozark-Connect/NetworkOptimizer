using NetworkOptimizer.Web.Services.Tours;
using Xunit;
using static NetworkOptimizer.Web.Services.Tours.TourUrlTokenResolver;

namespace NetworkOptimizer.Web.Tests.Tours;

public class TourUrlTokenResolverTests
{
    [Fact]
    public void PicksTheClientWithTheMostLanTests()
    {
        var pick = PickWifiClient(new[]
        {
            new WifiClientCandidate("192.0.2.10", 2, NamedPhone: true, DetectedPhone: true),
            new WifiClientCandidate("192.0.2.11", 7, NamedPhone: false, DetectedPhone: false),
            new WifiClientCandidate("192.0.2.12", 0, NamedPhone: false, DetectedPhone: false),
        });
        Assert.Equal("192.0.2.11", pick);
    }

    [Fact]
    public void FallsBackToANamedPhoneThenADetectedPhone()
    {
        var named = PickWifiClient(new[]
        {
            new WifiClientCandidate("192.0.2.10", 0, NamedPhone: false, DetectedPhone: true),
            new WifiClientCandidate("192.0.2.11", 0, NamedPhone: true, DetectedPhone: false),
        });
        Assert.Equal("192.0.2.11", named);

        var detected = PickWifiClient(new[]
        {
            new WifiClientCandidate("192.0.2.10", 0, NamedPhone: false, DetectedPhone: false),
            new WifiClientCandidate("192.0.2.11", 0, NamedPhone: false, DetectedPhone: true),
        });
        Assert.Equal("192.0.2.11", detected);
    }

    [Fact]
    public void FallsBackToTheFirstClientAndNullWhenThereAreNone()
    {
        var first = PickWifiClient(new[]
        {
            new WifiClientCandidate("192.0.2.10", 0, NamedPhone: false, DetectedPhone: false),
            new WifiClientCandidate("192.0.2.11", 0, NamedPhone: false, DetectedPhone: false),
        });
        Assert.Equal("192.0.2.10", first);
        Assert.Null(PickWifiClient(Array.Empty<WifiClientCandidate>()));
    }

    [Fact]
    public void WiredPick_PrefersAServerOrNasThenADesktop()
    {
        // A camera with more tests and a longer uptime still loses to a box that is always on and answers ping.
        var pick = PickWiredClient(new[]
        {
            new WiredClientCandidate("192.0.2.10", Core.Enums.ClientDeviceCategory.Camera, 9, 900_000),
            new WiredClientCandidate("192.0.2.11", Core.Enums.ClientDeviceCategory.Desktop, 0, 1_000),
            new WiredClientCandidate("192.0.2.12", Core.Enums.ClientDeviceCategory.NAS, 0, 500),
        });
        Assert.Equal("192.0.2.12", pick);

        var desktop = PickWiredClient(new[]
        {
            new WiredClientCandidate("192.0.2.10", Core.Enums.ClientDeviceCategory.SmartTV, 3, 900_000),
            new WiredClientCandidate("192.0.2.11", Core.Enums.ClientDeviceCategory.Desktop, 0, 1_000),
        });
        Assert.Equal("192.0.2.11", desktop);
    }

    [Fact]
    public void WiredPick_WithinARank_TakesSpeedTestHistoryThenTheLongestConnected()
    {
        var tested = PickWiredClient(new[]
        {
            new WiredClientCandidate("192.0.2.10", Core.Enums.ClientDeviceCategory.Unknown, 0, 900_000),
            new WiredClientCandidate("192.0.2.11", Core.Enums.ClientDeviceCategory.Printer, 2, 10),
        });
        Assert.Equal("192.0.2.11", tested);

        var longest = PickWiredClient(new[]
        {
            new WiredClientCandidate("192.0.2.10", Core.Enums.ClientDeviceCategory.Unknown, 0, 60),
            new WiredClientCandidate("192.0.2.11", Core.Enums.ClientDeviceCategory.Printer, 0, 86_400),
        });
        Assert.Equal("192.0.2.11", longest);
        Assert.Null(PickWiredClient(Array.Empty<WiredClientCandidate>()));
    }

    [Fact]
    public void WiredToken_IsFoundRequiredInAUrl()
    {
        var use = Assert.Single(TourUrlTokens.Used("/client-dashboard?ip={!wired-client-ip}&tab=connection"));
        Assert.Equal(TourUrlTokens.WiredClientIp, use.Name);
        Assert.True(use.Required);
    }
}
