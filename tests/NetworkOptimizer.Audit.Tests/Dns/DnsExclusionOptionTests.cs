using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using NetworkOptimizer.Audit.Dns;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Audit.Services;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.Audit.Tests.Dns;

/// <summary>
/// The options that leave a network out of DNS enforcement (DNS Security Exclusions / Excluded VLANs, and Allow Guest / Hotspot
/// Public DNS): each clears every finding it should, for that network only, and the findings point at it.
/// </summary>
[Collection("ThirdPartyDns")]
public class DnsExclusionOptionTests : IDisposable
{
    private const string External = "zone-external";
    private const string Hotspot = "zone-hotspot";
    private const string LanDns = "10.0.10.53";

    private readonly DnsSecurityAnalyzer _analyzer;
    private readonly FirewallZoneLookup _zones = new(
    [
        new UniFiFirewallZone { Id = "zone-internal", Name = "Internal", ZoneKey = "internal" },
        new UniFiFirewallZone { Id = Hotspot, Name = "Hotspot", ZoneKey = "hotspot" },
        new UniFiFirewallZone { Id = External, Name = "External", ZoneKey = "external" },
    ]);

    public DnsExclusionOptionTests()
    {
        DohProviderRegistry.DnsResolver = _ => Task.FromResult<string?>(null);

        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage { StatusCode = HttpStatusCode.NotFound });
        var detector = new ThirdPartyDnsDetector(Mock.Of<ILogger<ThirdPartyDnsDetector>>(), new HttpClient(handler.Object));
        _analyzer = new DnsSecurityAnalyzer(Mock.Of<ILogger<DnsSecurityAnalyzer>>(), detector);
    }

    public void Dispose() => DohProviderRegistry.ResetDnsResolver();

    // Port 53, DNAT

    [Fact]
    public async Task DnatExclusion_LeavesTheNetworkOutOfThePort53Finding_AndKeepsTheOthers()
    {
        var result = await Analyze([Net("Work", 40), Net("Lab", 50)], dnat: [40]);

        var finding = result.Issues.Single(i => i.Type == IssueTypes.Dns53PartialCoverage);
        finding.Message.Should().Contain("Lab").And.NotContain("Work");
        finding.ScoreImpact.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task DnatExclusionOfEveryUncoveredNetwork_ClearsThePort53Finding()
    {
        var result = await Analyze([Net("Work", 40)], dnat: [40]);

        result.Issues.Should().NotContain(i => i.Type == IssueTypes.Dns53PartialCoverage || i.Type == IssueTypes.DnsNo53Block);
        result.Dns53ProvidesFullCoverage.Should().BeTrue();
    }

    [Fact]
    public async Task DnatExclusion_LeavesTheOtherChecksAlone()
    {
        var result = await Analyze([Net("Work", 40)], dnat: [40]);

        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDotBlock && i.Message.Contains("Work"));
        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDoqBlock && i.Message.Contains("Work"));
    }

    [Fact]
    public async Task DohAndDotDoqExclusions_LeaveThePort53FindingAlone()
    {
        var result = await Analyze([Net("Work", 40)], doh: [40], dotDoq: [40]);

        result.Issues.Should().Contain(i => i.Type == IssueTypes.Dns53PartialCoverage && i.Message.Contains("Work"));
        result.Issues.Should().NotContain(i => (i.Type == IssueTypes.DnsNoDotBlock || i.Type == IssueTypes.DnsNoDoqBlock) && i.Message.Contains("Work"));
    }

    [Fact]
    public void AnalyzeCoverage_LeavesTheExcludedNetworkOutToo()
    {
        var result = DnsSecurityAnalyzer.AnalyzeCoverage([Block("a", "b")], Site(Net("Work", 40)), null, External, _zones, null, dnatExcludedVlanIds: [40]);

        result.Dns53UncoveredNetworks.Should().BeEmpty();
        result.ExcludedFromCoverageNetworks.Should().Equal("Work");
    }

    // The DNS servers a network hands out

    [Fact]
    public async Task PublicDns_IsFlaggedOnlyOnTheNetworkNotExcluded()
    {
        var result = await Analyze([Net("Work", 40, "8.8.8.8"), Net("Lab", 50, "8.8.8.8")], dnat: [40]);

        var finding = result.Issues.Single(i => i.Type == IssueTypes.DnsExternalBypass);
        finding.Message.Should().Contain("Lab").And.NotContain("Work");
        finding.ScoreImpact.Should().Be(8);
    }

    [Fact]
    public async Task PublicDnsOnAnExcludedNetwork_IsNotFlagged()
    {
        var result = await Analyze([Net("Work", 40, "8.8.8.8")], dnat: [40]);

        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsExternalBypass);
    }

    [Fact]
    public async Task PublicDns_IsStillFlaggedWithOnlyTheEncryptedDnsChecksExcluded()
    {
        var result = await Analyze([Net("Work", 40, "8.8.8.8")], doh: [40], dotDoq: [40]);

        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsExternalBypass && i.Message.Contains("Work"));
    }

    [Fact]
    public async Task PrivateDnsOutsideEverySubnet_IsFlaggedEvenWhenExcluded()
    {
        var result = await Analyze([Net("Work", 40, "172.16.9.9")], dnat: [40]);

        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsExternalBypass && i.Message.Contains("Work"), "it may be a typo, not a choice");
    }

    [Fact]
    public async Task NetworkNotUsingTheLanDnsServer_IsFlaggedUnlessExcluded()
    {
        var result = await Analyze([Net("Work", 40, "10.0.40.1"), Net("Lab", 50, "10.0.50.1")], dnat: [40]);

        var finding = result.Issues.Single(i => i.Type == IssueTypes.DnsInconsistentConfig);
        finding.Message.Should().Contain("Lab").And.NotContain("Work");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NetworkOnADifferentLanDnsServer_IsFlaggedUnlessExcluded(bool excluded)
    {
        var result = await Analyze([Net("Work", 40, "10.0.10.99")], dnat: excluded ? [40] : null);

        result.Issues.Any(i => i.Type == IssueTypes.DnsInconsistentConfig && i.Message.Contains("Work")).Should().Be(!excluded);
    }

    // Allow Guest / Hotspot Public DNS

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("10.0.70.1")]
    [InlineData(LanDns)]
    public async Task AllowGuestPublicDns_LeavesNoFindingNamingGuest(string guestDns)
    {
        var result = await Analyze([Guest(guestDns)], allowGuestPublicDns: true);

        result.Issues.Should().NotContain(i => i.Message.Contains("Guest"));
    }

    [Fact]
    public async Task AllowGuestPublicDns_StillFlagsPublicDnsOnOtherNetworks()
    {
        var result = await Analyze([Guest("8.8.8.8"), Net("Lab", 50, "8.8.8.8")], allowGuestPublicDns: true);

        result.Issues.Single(i => i.Type == IssueTypes.DnsExternalBypass).Message.Should().Contain("Lab").And.NotContain("Guest");
    }

    [Fact]
    public async Task ExcludingTheGuestVlan_ClearsTheSameFindingsAsTheGuestOption()
    {
        var result = await Analyze([Guest("8.8.8.8")], dnat: [70], doh: [70], dotDoq: [70]);

        result.Issues.Should().NotContain(i => i.Message.Contains("Guest"));
    }

    // Pointing at the options

    [Fact]
    public async Task PublicDnsFindingNamingGuest_PointsAtTheGuestOption()
    {
        var result = await Analyze([Guest("8.8.8.8")]);

        result.Issues.Single(i => i.Type == IssueTypes.DnsExternalBypass).Metadata!["configurable_setting"].Should().Be(DnsSecurityAnalyzer.GuestPublicDnsHint);
        DnsSecurityAnalyzer.GuestPublicDnsHint.Should().Contain("Allow Guest / Hotspot Public DNS").And.Contain("DNS Security Exclusions");
    }

    [Theory]
    [InlineData("Lab", "8.8.8.8")]
    [InlineData("Guest", "172.16.9.9")]
    public async Task DnsServerFindingTheGuestOptionCannotClear_DoesNotPointAtIt(string name, string dns)
    {
        var result = await Analyze([name == "Guest" ? Guest(dns) : Net(name, 50, dns)]);

        result.Issues.Single(i => i.Type == IssueTypes.DnsExternalBypass).Metadata!.Should().NotContainKey("configurable_setting");
    }

    [Fact]
    public async Task Port53AndNoProtectionFindings_SayHowToLeaveANetworkOut()
    {
        var partial = await Analyze([Net("Work", 40)]);
        var none = await _analyzer.AnalyzeAsync(Settings(), [], null, Site(), null, null, null, null, External, _zones);

        partial.Issues.Single(i => i.Type == IssueTypes.Dns53PartialCoverage).RecommendedAction.Should().EndWith(DnsSecurityAnalyzer.ExcludeNetworkStep);
        none.Issues.Single(i => i.Type == IssueTypes.DnsNo53Block).RecommendedAction.Should().EndWith(DnsSecurityAnalyzer.ExcludeNetworkStep);
    }

    /// <summary>Home and Office, on the LAN DNS server and blocked on 53 and 853, plus the networks under test, which no rule covers.</summary>
    private Task<DnsSecurityResult> Analyze(List<NetworkInfo> uncovered, List<int>? dnat = null, List<int>? doh = null, List<int>? dotDoq = null,
        bool allowGuestPublicDns = false) =>
        _analyzer.AnalyzeAsync(Settings(), [Block("a", "b")], null, Site([.. uncovered]), null, null, null, dnat, External, _zones,
            allowGuestPublicDns: allowGuestPublicDns, dohExcludedVlanIds: doh, dotDoqExcludedVlanIds: dotDoq);

    private static List<NetworkInfo> Site(params NetworkInfo[] more) =>
        [Net("Home", 10, id: "a"), Net("Office", 20, id: "b"), .. more];

    private static NetworkInfo Net(string name, int vlan, string dns = LanDns, string? id = null) => new()
    {
        Id = id ?? $"net-{vlan}", Name = name, VlanId = vlan, Subnet = $"10.0.{vlan}.0/24", Gateway = $"10.0.{vlan}.1", DhcpEnabled = true,
        DnsServers = [dns], FirewallZoneId = "zone-internal", InternetAccessEnabled = true, Purpose = NetworkPurpose.Home
    };

    private static NetworkInfo Guest(string dns) => new()
    {
        Id = "net-guest", Name = "Guest", VlanId = 70, Subnet = "10.0.70.0/24", Gateway = "10.0.70.1", DhcpEnabled = true, DnsServers = [dns],
        FirewallZoneId = Hotspot, InternetAccessEnabled = true, Purpose = NetworkPurpose.Guest, IsUniFiGuestNetwork = true
    };

    private static FirewallRule Block(params string[] networkIds) => new()
    {
        Id = "dns", Name = "Block External DNS", Enabled = true, Action = "BLOCK", Index = 1, Protocol = "tcp_udp", DestinationPort = "53,853",
        SourceZoneId = "zone-internal", SourceMatchingTarget = "NETWORK", SourceNetworkIds = [.. networkIds],
        DestinationZoneId = External, DestinationMatchingTarget = "ANY"
    };

    private static JsonElement Settings() =>
        JsonDocument.Parse("""[{ "key": "doh", "state": "auto", "server_names": ["cloudflare"] }]""").RootElement;
}
