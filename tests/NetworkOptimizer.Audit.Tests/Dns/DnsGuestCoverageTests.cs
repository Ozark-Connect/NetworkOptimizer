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
/// Guest and Hotspot networks in DNS coverage: checked like any other network by default, never covered by UniFi's own
/// Hotspot authorization blocks, and left out only when Allow Guest / Hotspot Public DNS is on.
/// </summary>
[Collection("ThirdPartyDns")]
public class DnsGuestCoverageTests : IDisposable
{
    private const string External = "zone-external";
    private const string Hotspot = "zone-hotspot";
    private static readonly string[] DohDomains = ["dns.google", "cloudflare-dns.com", "dns.quad9.net", "doh.opendns.com"];

    private readonly DnsSecurityAnalyzer _analyzer;
    private readonly FirewallZoneLookup _zones = new(
    [
        new UniFiFirewallZone { Id = "zone-internal", Name = "Internal", ZoneKey = "internal" },
        new UniFiFirewallZone { Id = Hotspot, Name = "Hotspot", ZoneKey = "hotspot" },
        new UniFiFirewallZone { Id = External, Name = "External", ZoneKey = "external" },
    ]);

    public DnsGuestCoverageTests()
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

    [Fact]
    public async Task UniFisHotspotAuthorizationBlocks_DoNotCoverGuest()
    {
        // As UniFi lists the Hotspot to External pair: Allow Public DNS, Allow Hotspot Portal, then two blocks that hold
        // only until a guest is authorized. Read as blocks, they covered Guest for port 53, DoT, and DoQ but not DoH.
        var result = await Analyze(HomeBlocks().Concat(HotspotBuiltIns()).ToList(), allowGuestPublicDns: false);

        result.DotUncoveredNetworks.Should().Equal("Guest");
        result.DoqUncoveredNetworks.Should().Equal("Guest");
        result.DohUncoveredNetworks.Should().Equal("Guest");
        result.GuestNetworks.Should().Equal("Guest");
        result.ExcludedFromCoverageNetworks.Should().BeEmpty();
        result.DotRuleCoverage.Keys.Should().NotContain(["Post-Authorization Restrictions", "Block Unauthorized Traffic", "Internet access blocked by firewall"]);
        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDotBlock && i.Message.Contains("Uncovered networks: Guest"));
        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDohBlock && i.Message.Contains("Uncovered networks: Guest"));
    }

    [Fact]
    public async Task AllowGuestPublicDns_LeavesGuestOutOfEveryDnsCoverageCheck()
    {
        var result = await Analyze(HomeBlocks().Concat(HotspotBuiltIns()).ToList(), allowGuestPublicDns: true);

        result.DotProvidesFullCoverage.Should().BeTrue();
        result.DoqProvidesFullCoverage.Should().BeTrue();
        result.DohProvidesFullCoverage.Should().BeTrue();
        result.DotUncoveredNetworks.Should().BeEmpty();
        result.ExcludedFromCoverageNetworks.Should().Equal("Guest");
        result.GuestNetworks.Should().Equal("Guest");
        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsNoDotBlock || i.Type == IssueTypes.DnsNoDoqBlock || i.Type == IssueTypes.DnsNoDohBlock);
    }

    [Fact]
    public async Task AllowGuestPublicDns_LeavesOutANetworkUniFiFlagsAsGuest_OutsideTheHotspotZone()
    {
        var guest = new NetworkInfo
        {
            Id = "net-visitors", Name = "Visitors", VlanId = 80, Subnet = "198.51.100.0/24", Gateway = "198.51.100.1",
            FirewallZoneId = "zone-internal", IsUniFiGuestNetwork = true, Purpose = NetworkPurpose.Guest, InternetAccessEnabled = true
        };

        var result = await _analyzer.AnalyzeAsync(Settings(), HomeBlocks(), null, [Home(), guest], null, null, null, null, External, _zones,
            allowGuestPublicDns: true);

        result.ExcludedFromCoverageNetworks.Should().Equal("Visitors");
    }

    [Fact]
    public async Task AGuestByNameOnly_IsNotAGuestNetwork()
    {
        // The audit classifies "Guests" as Guest purpose from its name; UniFi does not flag it, so the setting leaves it in.
        var named = new NetworkInfo
        {
            Id = "net-guests", Name = "Guests", VlanId = 81, Subnet = "198.51.100.0/24", Gateway = "198.51.100.1",
            FirewallZoneId = "zone-internal", Purpose = NetworkPurpose.Guest, InternetAccessEnabled = true
        };

        var result = await _analyzer.AnalyzeAsync(Settings(), [], null, [Home(), named], null, null, null, null, External, _zones,
            allowGuestPublicDns: true);

        result.ExcludedFromCoverageNetworks.Should().BeEmpty();
    }

    [Fact]
    public async Task AFindingNamingAGuestNetwork_PointsAtTheGuestSetting()
    {
        var result = await Analyze(HomeBlocks().Concat(HotspotBuiltIns()).ToList(), allowGuestPublicDns: false);

        // After the finding's own Excluded VLANs hint.
        foreach (var type in new[] { IssueTypes.DnsNoDotBlock, IssueTypes.DnsNoDoqBlock, IssueTypes.DnsNoDohBlock })
            result.Issues.Single(i => i.Type == type).Metadata!["configurable_setting"].ToString().Should().EndWith(DnsSecurityAnalyzer.GuestSettingHint);
    }

    [Fact]
    public async Task AFindingNamingOnlyOtherNetworks_HasNoGuestHint()
    {
        // Guest has its own DoT/DoQ block; Home has none, so the DoT finding names Home only.
        var guestDot = new FirewallRule
        {
            Id = "dot-guest", Name = "Block Guest DoT", Enabled = true, Action = "BLOCK", Index = 1, Protocol = "tcp_udp", DestinationPort = "853",
            SourceZoneId = Hotspot, SourceMatchingTarget = "ANY", DestinationZoneId = External, DestinationMatchingTarget = "ANY"
        };

        var result = await Analyze([guestDot], allowGuestPublicDns: false);

        var dot = result.Issues.Single(i => i.Type == IssueTypes.DnsNoDotBlock);
        dot.Message.Should().EndWith("Uncovered networks: Home");
        dot.Metadata!["configurable_setting"].ToString().Should().NotContain("Allow Guest / Hotspot Public DNS");
    }

    [Fact]
    public async Task NoDohRuleAnywhere_AppliesToGuestsToo()
    {
        var result = await Analyze([], allowGuestPublicDns: false);

        result.Issues.Single(i => i.Type == IssueTypes.DnsNoDohBlock).Metadata!["configurable_setting"].Should().Be(DnsSecurityAnalyzer.GuestSettingHint);
    }

    [Fact]
    public async Task WithGuestsAllowedPublicDns_NoFindingCarriesTheGuestHint()
    {
        var result = await Analyze([], allowGuestPublicDns: true);

        result.Issues.Should().NotContain(i => i.Metadata != null && i.Metadata.ContainsKey("configurable_setting")
            && i.Metadata["configurable_setting"].ToString()!.Contains("Allow Guest / Hotspot Public DNS"));
    }

    [Fact]
    public async Task WithoutAZoneLookup_TheRulesAreReadAsGiven()
    {
        var rules = HotspotBuiltIns();

        DnsSecurityAnalyzer.WithoutHotspotAuthorizationBlocks(rules, null).Should().BeSameAs(rules);
        DnsSecurityAnalyzer.WithoutHotspotAuthorizationBlocks(rules, _zones)!.Select(r => r.Name)
            .Should().Equal("Allow Public DNS", "Allow Hotspot Portal", "Allow All Traffic");
    }

    [Fact]
    public async Task GuestOnALanDnsServer_BlockedAtPort53_IsRecommendedDnatLikeTheOtherNetworks()
    {
        var result = await AnalyzeDnatSite(AllBlocked(), allowGuestPublicDns: false);

        var finding = result.Issues.Single(i => i.Type == IssueTypes.DnsDnatPartialCoverage);
        finding.Severity.Should().Be(NetworkOptimizer.Audit.Models.AuditSeverity.Informational);
        finding.ScoreImpact.Should().Be(0);
        finding.Message.Should().Contain("Guest").And.Contain("Family").And.NotContain("just for your awareness");
        finding.RecommendedAction.Should().Be($"Add DNAT rules to match your other networks: Family, Guest. {DnsSecurityAnalyzer.ExcludeNetworkStep}", "DNS holds the DNS server");
        finding.Metadata!["configurable_setting"].ToString().Should().EndWith(DnsSecurityAnalyzer.GuestSettingHint)
            .And.NotContain("To leave a network out", "the recommendation already says how to leave one out");
        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsGuestThirdPartyInfo);
    }

    [Fact]
    public async Task GuestOnALanDnsServer_WithNoBlockOrDnat_IsScoredAsExposed()
    {
        var result = await AnalyzeDnatSite([], allowGuestPublicDns: false);

        var finding = result.Issues.Single(i => i.Type == IssueTypes.DnsDnatPartialCoverage);
        finding.ScoreImpact.Should().BeGreaterThan(0);
        ((IEnumerable<string>)finding.Metadata!["exposed_networks"]).Should().Contain("Guest");
        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsGuestThirdPartyInfo);
    }

    [Fact]
    public async Task GuestOnALanDnsServer_WithNoDnsControlAnywhere_IsNamedAsExposed()
    {
        var result = await AnalyzeDnatSite([], allowGuestPublicDns: false, dnat: false);

        var finding = result.Issues.Single(i => i.Type == IssueTypes.DnsNo53Block);
        ((IEnumerable<string>)finding.Metadata!["exposed_networks"]).Should().Contain("Guest");
        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsGuestThirdPartyInfo);
    }

    [Fact]
    public async Task GuestOnALanDnsServer_WithGuestsAllowedPublicDns_IsLeftOut()
    {
        var result = await AnalyzeDnatSite([], allowGuestPublicDns: true);

        var finding = result.Issues.Single(i => i.Type == IssueTypes.DnsDnatPartialCoverage);
        ((IEnumerable<string>)finding.Metadata!["uncovered_networks"]).Should().Contain("Family").And.NotContain("Guest");
        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsGuestThirdPartyInfo);
    }

    [Fact]
    public async Task DnatOnAMinorityOfNetworks_BlockedAtPort53_StaysANote()
    {
        var result = await AnalyzeDnatSite(AllBlocked(), allowGuestPublicDns: false, redirected: 1);

        var finding = result.Issues.Single(i => i.Type == IssueTypes.DnsDnatPartialCoverage);
        finding.Message.Should().EndWith("This is just for your awareness.");
        finding.RecommendedAction.Should().EndWith("Otherwise, this can be ignored.");
        finding.Metadata!["configurable_setting"].ToString().Should().Contain("tick Port 53 under DNS Security Exclusions");
    }

    [Fact]
    public async Task ACombinedHint_SaysEachThingOnce_AndStaysShort()
    {
        foreach (var redirected in new[] { 1, 3 })
        {
            var result = await AnalyzeDnatSite(AllBlocked(), allowGuestPublicDns: false, redirected: redirected);

            foreach (var hint in result.Issues.Where(i => i.Metadata?.ContainsKey("configurable_setting") == true).Select(i => i.Metadata!["configurable_setting"].ToString()!))
            {
                hint.Split("DNS Security Exclusions").Length.Should().BeLessThanOrEqualTo(2, hint);
                hint.Split(' ').Length.Should().BeLessThanOrEqualTo(45, hint);
            }
        }
    }

    /// <summary>Three LANs redirected to a LAN DNS server (or fewer), and Family, Guest, and the server's own network not.</summary>
    private Task<DnsSecurityResult> AnalyzeDnatSite(List<FirewallRule> rules, bool allowGuestPublicDns, bool dnat = true, int redirected = 3)
    {
        const string server = "10.0.53.53";
        NetworkInfo Lan(string id, string name, int vlan, string zone = "zone-internal", bool guest = false) => new()
        {
            Id = id, Name = name, VlanId = vlan, Subnet = $"10.0.{vlan}.0/24", Gateway = $"10.0.{vlan}.1", DhcpEnabled = true, DnsServers = [server],
            FirewallZoneId = zone, InternetAccessEnabled = true, IsUniFiGuestNetwork = guest, Purpose = guest ? NetworkPurpose.Guest : NetworkPurpose.Home
        };
        var networks = new List<NetworkInfo>
        {
            Lan("a", "Home", 10), Lan("b", "Office", 20), Lan("c", "Media", 30), Lan("d", "Family", 40),
            Lan("e", "Guest", 70, Hotspot, guest: true), Lan("f", "DNS", 53)
        };
        var nat = JsonSerializer.SerializeToElement(networks.Take(redirected).Select(n => new
        {
            _id = $"nat-{n.Id}", description = $"DNS {n.Name}", type = "DNAT", enabled = true, protocol = "tcp_udp", ip_version = "IPV4",
            in_interface = n.Id, ip_address = server,
            destination_filter = new { filter_type = "ADDRESS_AND_PORT", port = "53" },
            source_filter = new { filter_type = "NETWORK_CONF", network_conf_id = n.Id }
        }));
        return _analyzer.AnalyzeAsync(Settings(), rules, null, networks, null, null, dnat ? nat : null, null, External, _zones,
            allowGuestPublicDns: allowGuestPublicDns);
    }

    private static List<FirewallRule> AllBlocked() => [Block53("zone-internal"), Block53(Hotspot)];

    private static FirewallRule Block53(string zone) => new()
    {
        Id = $"dns-{zone}", Name = "Block External DNS", Enabled = true, Action = "BLOCK", Index = 1, Protocol = "udp", DestinationPort = "53",
        SourceZoneId = zone, SourceMatchingTarget = "ANY", DestinationZoneId = External, DestinationMatchingTarget = "ANY"
    };

    private Task<DnsSecurityResult> Analyze(List<FirewallRule> rules, bool allowGuestPublicDns) =>
        _analyzer.AnalyzeAsync(Settings(), rules, null, [Home(), Guest()], null, null, null, null, External, _zones,
            allowGuestPublicDns: allowGuestPublicDns);

    private static JsonElement Settings() =>
        JsonDocument.Parse("""[{ "key": "doh", "state": "auto", "server_names": ["cloudflare"] }]""").RootElement;

    private static NetworkInfo Home() => new()
    {
        Id = "net-home", Name = "Home", VlanId = 10, Subnet = "192.0.2.0/24", Gateway = "192.0.2.1",
        FirewallZoneId = "zone-internal", InternetAccessEnabled = true
    };

    private static NetworkInfo Guest() => new()
    {
        Id = "net-guest", Name = "Guest", VlanId = 70, Subnet = "203.0.113.0/24", Gateway = "203.0.113.1",
        FirewallZoneId = Hotspot, Purpose = NetworkPurpose.Guest, IsUniFiGuestNetwork = true, InternetAccessEnabled = true
    };

    /// <summary>Home's port 53, DoT/DoQ, and DoH blocks; none for Guest.</summary>
    private static List<FirewallRule> HomeBlocks() =>
    [
        new()
        {
            Id = "dns-home", Name = "Block External DNS", Enabled = true, Action = "BLOCK", Index = 1, Protocol = "tcp_udp", DestinationPort = "53,853",
            SourceZoneId = "zone-internal", SourceMatchingTarget = "ANY", DestinationZoneId = External, DestinationMatchingTarget = "ANY"
        },
        new()
        {
            Id = "doh-home", Name = "Block External DoH", Enabled = true, Action = "BLOCK", Index = 2, Protocol = "tcp", DestinationPort = "443",
            SourceZoneId = "zone-internal", SourceMatchingTarget = "ANY", DestinationZoneId = External, DestinationMatchingTarget = "WEB",
            WebDomains = [.. DohDomains]
        },
    ];

    /// <summary>UniFi's predefined Hotspot to External policies, in its order.</summary>
    private static List<FirewallRule> HotspotBuiltIns() =>
    [
        BuiltIn("Allow Public DNS", "ALLOW", 30000, "tcp_udp", "53"),
        BuiltIn("Allow Hotspot Portal", "ALLOW", 30001, "tcp", "443"),
        BuiltIn("Post-Authorization Restrictions", "BLOCK", 30002, "all", null),
        BuiltIn("Block Unauthorized Traffic", "BLOCK", 30003, "all", null),
        BuiltIn("Allow All Traffic", "ALLOW", 2147483647, "all", null),
    ];

    private static FirewallRule BuiltIn(string name, string action, int index, string protocol, string? port) => new()
    {
        Id = $"hotspot-{index}", Name = name, Enabled = true, Action = action, Index = index, Protocol = protocol, DestinationPort = port,
        IpVersion = name == "Allow All Traffic" ? "BOTH" : "IPV4", Predefined = true,
        SourceZoneId = Hotspot, SourceMatchingTarget = "ANY", DestinationZoneId = External, DestinationMatchingTarget = "ANY"
    };
}
