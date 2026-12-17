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

    [Fact]
    public void LowestSatisfaction_PrefersAClientWithANamedReason()
    {
        var pick = PickLowestSatisfaction(new[]
        {
            new SatisfactionCandidate("00:11:22:33:44:01", 40, Reason: null),
            new SatisfactionCandidate("00:11:22:33:44:02", 60, Reason: 1024),
            new SatisfactionCandidate("00:11:22:33:44:03", 99, Reason: 2),
        });
        Assert.Equal("00:11:22:33:44:02", pick);
    }

    [Fact]
    public void LowestSatisfaction_FallsBackToTheLowestScore()
    {
        var pick = PickLowestSatisfaction(new[]
        {
            new SatisfactionCandidate("00:11:22:33:44:01", 90, Reason: 0),
            new SatisfactionCandidate("00:11:22:33:44:02", 70, Reason: 1 << 13),
        });
        Assert.Equal("00:11:22:33:44:02", pick);
    }

    [Fact]
    public void LowestSatisfaction_NothingWhenEveryClientScores100()
    {
        Assert.Null(PickLowestSatisfaction(new[]
        {
            new SatisfactionCandidate("00:11:22:33:44:01", 100, Reason: 0),
            new SatisfactionCandidate("00:11:22:33:44:02", null, Reason: null),
        }));
    }

    [Fact]
    public void LowestSatisfaction_DropsTheStepWhenUnresolved() =>
        Assert.Null(Fill("/wifi-optimizer?tab=client&client={!lowest-satisfaction-client-mac}",
            new Dictionary<string, string?> { ["lowest-satisfaction-client-mac"] = null }));
}
