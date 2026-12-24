using System.Text.Json;
using FluentAssertions;
using NetworkOptimizer.Audit;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.Audit.Tests.Analyzers;

public class GuestWifiEncryptionAnalyzerTests
{
    private static readonly List<NetworkInfo> Networks =
    [
        new() { Id = "n-home", Name = "Home", VlanId = 1, Purpose = NetworkPurpose.Home },
        new() { Id = "n-guest", Name = "Guest", VlanId = 50, Purpose = NetworkPurpose.Guest },
    ];

    // The shape rest/wlanconf returns.
    private static List<UniFiWlanConfig> Wlan(string security = "open", string owe = "false", string transition = "false",
        string guest = "true", string enabled = "true", string network = "n-guest") =>
        JsonSerializer.Deserialize<List<UniFiWlanConfig>>($$"""
            [{"_id":"w1","name":"Visitors","enabled":{{enabled}},"is_guest":{{guest}},"security":"{{security}}",
              "wpa3_support":{{owe}},"wpa3_transition":{{transition}},"networkconf_id":"{{network}}"}]
            """)!;

    [Fact]
    public void OpenGuestWifi_WithoutOwe_IsCritical()
    {
        var issue = GuestWifiEncryptionAnalyzer.Analyze(Wlan(), Networks).Should().ContainSingle().Subject;

        issue.Type.Should().Be(IssueTypes.GuestWifiNotEncrypted);
        issue.Severity.Should().Be(AuditSeverity.Critical);
        issue.ScoreImpact.Should().BeGreaterThanOrEqualTo(10);
        issue.Message.Should().StartWith("Visitors ");
        issue.CurrentNetwork.Should().Be("Guest");
        issue.CurrentVlan.Should().Be(50);
        issue.Metadata![GuestWifiEncryptionAnalyzer.WlanIdKey].Should().Be("w1");
    }

    [Theory]
    [InlineData("false")] // Enhanced Open (OWE)
    [InlineData("true")]  // Enhanced Open with Transition
    public void EnhancedOpen_IsNoIssue(string transition) =>
        GuestWifiEncryptionAnalyzer.Analyze(Wlan(owe: "true", transition: transition), Networks).Should().BeEmpty();

    [Fact]
    public void TransitionWithoutOwe_IsPlainOpen() =>
        GuestWifiEncryptionAnalyzer.Analyze(Wlan(transition: "true"), Networks).Should().ContainSingle();

    [Theory]
    [InlineData("wpapsk")]
    [InlineData("wpaeap")]
    public void PasswordGuestWifi_IsNoIssue(string security) =>
        GuestWifiEncryptionAnalyzer.Analyze(Wlan(security: security), Networks).Should().BeEmpty();

    [Fact]
    public void DisabledWifi_IsNoIssue() =>
        GuestWifiEncryptionAnalyzer.Analyze(Wlan(enabled: "false"), Networks).Should().BeEmpty();

    [Fact]
    public void OpenWifiOnAGuestNetwork_CountsWithoutTheGuestFlag() =>
        GuestWifiEncryptionAnalyzer.Analyze(Wlan(guest: "false"), Networks).Should().ContainSingle();

    [Fact]
    public void OpenWifiThatIsNotGuest_IsNoIssue() =>
        GuestWifiEncryptionAnalyzer.Analyze(Wlan(guest: "false", network: "n-home"), Networks).Should().BeEmpty();

    [Fact]
    public void GuestWifiOnAnUnknownNetwork_IsStillAnIssue() =>
        GuestWifiEncryptionAnalyzer.Analyze(Wlan(network: ""), Networks).Should().ContainSingle()
            .Which.CurrentNetwork.Should().BeNull();

    [Fact]
    public void MissingOweField_IsPlainOpen()
    {
        var wlans = JsonSerializer.Deserialize<List<UniFiWlanConfig>>("""[{"_id":"w1","name":"Visitors","enabled":true,"is_guest":true,"security":"open"}]""");
        GuestWifiEncryptionAnalyzer.Analyze(wlans, Networks).Should().ContainSingle();
    }

    [Theory]
    [InlineData(true, "set Security Mode to Enhanced Open (OWE).")]
    [InlineData(false, "set Security Mode to Enhanced Open with Transition,")]
    public void Recommendation_FitsAHiddenNetwork(bool hidden, string expected)
    {
        var wlans = Wlan();
        wlans[0].HideSsid = hidden;
        GuestWifiEncryptionAnalyzer.Analyze(wlans, Networks).Single().RecommendedAction.Should().Contain(expected);
    }

    [Fact]
    public void NoWlans_IsNoIssue() => GuestWifiEncryptionAnalyzer.Analyze(null, Networks).Should().BeEmpty();
}
