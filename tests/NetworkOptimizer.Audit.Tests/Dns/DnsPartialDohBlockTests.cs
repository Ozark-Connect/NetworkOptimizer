using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using NetworkOptimizer.Audit.Dns;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.Audit.Tests.Dns;

/// <summary>
/// DoH blocks that miss a required provider, per address family (#1496): the finding names what is missing, several rules
/// can cover the providers together, and the DNS Security table shows the weaker family.
/// </summary>
[Collection("ThirdPartyDns")]
public class DnsPartialDohBlockTests : IDisposable
{
    private const string External = "zone-external";
    private static readonly string[] AllDomains = ["dns.google", "cloudflare-dns.com", "dns.quad9.net", "doh.opendns.com"];
    private static readonly string[] Ipv4 = ["8.8.8.8", "1.1.1.1", "9.9.9.9", "208.67.222.222"];
    private static readonly string[] ThreeIpv6 = ["2001:4860:4860::8888", "2606:4700:4700::1111", "2620:fe::fe"];
    private const string NoRule = "No firewall rule blocks public DoH providers";

    private readonly DnsSecurityAnalyzer _analyzer;

    public DnsPartialDohBlockTests()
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
    public async Task Ipv6BlockMissingOneProvider_NamesIt_AndTheTableIsPartial()
    {
        var result = await Analyze([IpBlock("v4", Ipv4), IpBlock("v6", ThreeIpv6)], [Home(v6: true)]);

        var issue = Finding(result);
        issue.Message.Should().Be("The DoH block over IPv6 is missing: OpenDNS.");
        issue.RecommendedAction.Should().Be("Add to your DoH block: OpenDNS (doh.opendns.com, 2620:119:35::35, 2620:119:53::53).");
        issue.ScoreImpact.Should().Be(3);
        IpFamilyText.IsIpv6Only(issue.Metadata).Should().BeTrue();
        result.Ipv6DohUnblocked.Should().BeFalse();

        var table = ConfigAuditEngine.BuildDnsSecurityInfo(result)!;
        table.DohBypassBlocked.Should().BeTrue();
        table.DohProvidesFullCoverage.Should().BeFalse();
        table.DohGap.Should().Be("missing OpenDNS over IPv6");
        table.FullyProtected.Should().BeFalse();
    }

    [Fact]
    public async Task AddingTheMissingIpv6Provider_ClearsTheFindingAndTheTable()
    {
        var result = await Analyze([IpBlock("v4", Ipv4), IpBlock("v6", [.. ThreeIpv6, "2620:119:35::35"])], [Home(v6: true)]);

        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsNoDohBlock);
        var table = ConfigAuditEngine.BuildDnsSecurityInfo(result)!;
        table.DohProvidesFullCoverage.Should().BeTrue();
        table.DohGap.Should().BeNull();
    }

    [Fact]
    public async Task NoIpv6BlockAtAll_KeepsTheNoRuleFinding_AndTheTableIsPartial()
    {
        var result = await Analyze([IpBlock("v4", Ipv4)], [Home(v6: true)]);

        var issue = Finding(result);
        issue.Message.Should().StartWith(NoRule + " over IPv6.");
        issue.ScoreImpact.Should().Be(5);
        var table = ConfigAuditEngine.BuildDnsSecurityInfo(result)!;
        table.DohBypassBlocked.Should().BeTrue();
        table.DohProvidesFullCoverage.Should().BeFalse();
        table.DohGap.Should().Be("not blocked over IPv6");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ipv4BlockMissingAProvider_NamesIt(bool byDomain)
    {
        var rule = byDomain ? DomainBlock("doh", AllDomains[..3]) : IpBlock("doh", Ipv4[..3]);

        var result = await Analyze([rule], [Home()]);

        result.HasDohBlockRule.Should().BeFalse("a partial block still earns no credit");
        var issue = Finding(result);
        issue.Message.Should().Be("The DoH block is missing: OpenDNS.");
        issue.RecommendedAction.Should().Be("Add to your DoH block: OpenDNS (doh.opendns.com, 208.67.222.222, 208.67.220.220).");
        issue.ScoreImpact.Should().Be(3);
        var table = ConfigAuditEngine.BuildDnsSecurityInfo(result)!;
        table.DohBypassBlocked.Should().BeTrue();
        table.DohProvidesFullCoverage.Should().BeFalse();
        table.DohGap.Should().Be("missing OpenDNS");
    }

    [Fact]
    public async Task TwoProvidersMissing_AreBothNamed()
    {
        var result = await Analyze([DomainBlock("doh", AllDomains[..2])], [Home()]);

        Finding(result).Message.Should().Be("The DoH block is missing: Quad9, OpenDNS.");
    }

    [Fact]
    public async Task ABlockOnOneProvider_IsNotReadAsADohBlock()
    {
        var result = await Analyze([DomainBlock("Block one resolver", AllDomains[..1])], [Home()]);

        var issue = Finding(result);
        issue.Message.Should().StartWith(NoRule + ".");
        issue.ScoreImpact.Should().Be(5);
        ConfigAuditEngine.BuildDnsSecurityInfo(result)!.DohBypassBlocked.Should().BeFalse();
    }

    [Theory]
    [InlineData("udp")]
    [InlineData("icmp")]
    public async Task APartialBlockNotOnTcp_IsNoDohBlock(string protocol)
    {
        var result = await Analyze([DomainBlock("doh", AllDomains[..3], protocol: protocol)], [Home()]);

        Finding(result).Message.Should().StartWith(NoRule + ".");
    }

    [Fact]
    public async Task ADisabledOrAllowRule_IsNoPartialBlock()
    {
        var result = await Analyze([DomainBlock("off", AllDomains[..3], enabled: false), DomainBlock("allow", AllDomains[..3], action: "ALLOW")], [Home()]);

        Finding(result).Message.Should().StartWith(NoRule + ".");
    }

    [Fact]
    public async Task ProvidersSplitAcrossRules_AreFullCoverage()
    {
        var result = await Analyze([DomainBlock("Block Google and Cloudflare", AllDomains[..2]), IpBlock("Block the rest", Ipv4[2..])], [Home()]);

        result.HasDohBlockRule.Should().BeTrue();
        result.DohProvidesFullCoverage.Should().BeTrue();
        result.DohRuleCoverage.Keys.Should().BeEquivalentTo(["Block Google and Cloudflare", "Block the rest"]);
        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsNoDohBlock);
    }

    [Fact]
    public async Task ProvidersSplitAcrossRulesForDifferentNetworks_AreNotCombined()
    {
        var result = await Analyze([DomainBlock("home", AllDomains[..2], "zone-internal"), DomainBlock("iot", AllDomains[2..], "zone-iot")], [Home(), IoT()]);

        result.HasDohBlockRule.Should().BeFalse("no network has every provider blocked");
        Finding(result).Message.Should().Be(
            "Public DoH provider blocking has partial coverage. Uncovered networks: Home (missing Quad9, OpenDNS), IoT (missing Google, Cloudflare)"
                .Replace("Google, Cloudflare", "Cloudflare, Google"));
    }

    [Fact]
    public async Task AFamilySplit_IsNotCombined()
    {
        // Two providers' IPv4 addresses and the other two's IPv6 addresses cover neither family.
        var result = await Analyze([IpBlock("doh", [Ipv4[0], Ipv4[1], "2620:fe::fe", "2620:119:35::35"])], [Home(v6: true)]);

        result.HasDohBlockRule.Should().BeFalse();
        Finding(result).Message.Should().Be("The DoH block is missing: Quad9, OpenDNS.");
    }

    [Fact]
    public async Task OnePartialNetworkBesideACoveredOne_IsNamedWithWhatItMisses()
    {
        var result = await Analyze([DomainBlock("home", AllDomains, "zone-internal"), DomainBlock("iot", AllDomains[..3], "zone-iot")], [Home(), IoT()]);

        var issue = Finding(result);
        issue.Message.Should().Be("Public DoH provider blocking has partial coverage. Uncovered networks: IoT (missing OpenDNS)");
        ((IEnumerable<string>)issue.Metadata!["uncovered_networks"]).Should().Equal("IoT");
        issue.ScoreImpact.Should().Be(3);
    }

    [Fact]
    public async Task OnePartialNetworkBesideAnOpenOne_NamesBoth_AndKeepsBothSteps()
    {
        var result = await Analyze([DomainBlock("home", AllDomains[..3], "zone-internal")], [Home(), IoT()]);

        var issue = Finding(result);
        issue.Message.Should().Be("Public DoH provider blocking has partial coverage. Uncovered networks: Home (missing OpenDNS), IoT");
        issue.RecommendedAction.Should().StartWith("Add to your DoH block: OpenDNS").And.Contain("Extend the DoH blocking rule to cover all networks");
    }

    [Fact]
    public async Task AnExcludedPartialNetwork_LeavesTheFindingAndTheTable()
    {
        var result = await Analyze([DomainBlock("home", AllDomains, "zone-internal"), DomainBlock("iot", AllDomains[..3], "zone-iot")], [Home(), IoT()], dohExcluded: [20]);

        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsNoDohBlock);
        var table = ConfigAuditEngine.BuildDnsSecurityInfo(result)!;
        table.DohProvidesFullCoverage.Should().BeTrue();
        table.DohGap.Should().BeNull();
    }

    [Fact]
    public async Task TheOnlyPartialNetworkExcluded_LeavesTheOpenOneWithNoRule()
    {
        var result = await Analyze([DomainBlock("iot", AllDomains[..3], "zone-iot")], [Home(), IoT()], dohExcluded: [20]);

        Finding(result).Message.Should().StartWith(NoRule + ".");
    }

    [Fact]
    public async Task ANetworkExcludedFromDoh_IsNotNamedOverIpv6()
    {
        var result = await Analyze([IpBlock("v4", Ipv4), IpBlock("v6", ThreeIpv6)], [Home(v6: true)], dohExcluded: [10]);

        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsNoDohBlock);
        ConfigAuditEngine.BuildDnsSecurityInfo(result)!.DohGap.Should().BeNull();
    }

    [Theory]
    [InlineData("853", "tcp")]
    [InlineData("853", "udp")]
    [InlineData("53", "udp")]
    public async Task ABlockOverIpv4Only_IsPartialInTheTable_OnlyWhenTheNetworkHasIpv6(string port, string protocol)
    {
        foreach (var v6 in new[] { true, false })
        {
            var result = await Analyze([PortBlock(port, protocol, "IPV4")], [Home(v6)]);
            var table = ConfigAuditEngine.BuildDnsSecurityInfo(result)!;

            var (blocked, full) = (port, protocol) switch
            {
                ("853", "tcp") => (table.DotBlocked, table.DotProvidesFullCoverage),
                ("853", _) => (table.DoqBlocked, table.DoqProvidesFullCoverage),
                _ => (table.HasDns53BlockRule, table.DnsLeakProtection),
            };
            blocked.Should().BeTrue();
            full.Should().Be(!v6);
            table.DnsLeakPartial.Should().Be(port == "53" && v6);
        }
    }

    private const string ListUrl = "https://example.com/lists/doh.txt";
    private static readonly UnreadNetworkList UnreadIpv4 = new("Provider List", ListUrl, IsIpv6: false);
    private static readonly UnreadNetworkList UnreadIpv6 = new("Provider List v6", "https://example.com/lists/doh6.txt", IsIpv6: true);

    [Fact]
    public async Task AnUnreadList_IsNamedWithItsUrl_AndItsNetworksAreNotCalledUncovered()
    {
        var result = await Analyze([ListBlock("Block DoH", UnreadIpv4)], [Home(), IoT()]);

        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsNoDohBlock);
        var issue = result.Issues.Where(i => i.Type == IssueTypes.DnsDohListUnread).Should().ContainSingle().Subject;
        issue.Message.Should().Be($"The Network List Provider List could not be read from {ListUrl}, so Block DoH may not block DoH. Affected networks: Home, IoT");
        issue.RecommendedAction.Should().Contain("UniFi Network");
        result.HasDohBlockRule.Should().BeFalse("an unread list is never credited");
        var table = ConfigAuditEngine.BuildDnsSecurityInfo(result)!;
        table.DohProvidesFullCoverage.Should().BeFalse();
        table.DohGap.Should().Be("Provider List not read");
        table.FullyProtected.Should().BeFalse();
    }

    [Fact]
    public async Task ANetworkNoRuleCovers_IsStillUncovered_BesideAnUnreadList()
    {
        var result = await Analyze([ListBlock("Block DoH", UnreadIpv4, "zone-internal")], [Home(), IoT()]);

        result.Issues.Single(i => i.Type == IssueTypes.DnsDohListUnread).Message.Should().EndWith("Affected networks: Home");
        Finding(result).Message.Should().EndWith("Uncovered networks: IoT");
        Finding(result).Metadata!["uncovered_networks"].Should().BeEquivalentTo(new[] { "IoT" });
    }

    [Fact]
    public async Task AnUnreadList_SaysNothing_WhereAnotherRuleBlocksEveryProvider()
    {
        var result = await Analyze([ListBlock("Block DoH", UnreadIpv4), DomainBlock("all", AllDomains)], [Home(), IoT()]);

        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsDohListUnread || i.Type == IssueTypes.DnsNoDohBlock);
        ConfigAuditEngine.BuildDnsSecurityInfo(result)!.DohGap.Should().BeNull();
    }

    [Fact]
    public async Task AnUnreadList_ReplacesTheMissingProviders_OfAPartialBlock()
    {
        var result = await Analyze([ListBlock("Block DoH", UnreadIpv4), DomainBlock("some", AllDomains[..3])], [Home()]);

        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsNoDohBlock);
        result.Issues.Should().ContainSingle(i => i.Type == IssueTypes.DnsDohListUnread);
    }

    [Fact]
    public async Task ANetworkExcludedFromDoh_IsNotNamedForAnUnreadList()
    {
        var result = await Analyze([ListBlock("Block DoH", UnreadIpv4)], [Home(), IoT()], dohExcluded: [20]);
        result.Issues.Single(i => i.Type == IssueTypes.DnsDohListUnread).Message.Should().EndWith("Affected networks: Home");

        var all = await Analyze([ListBlock("Block DoH", UnreadIpv4)], [Home(), IoT()], dohExcluded: [10, 20]);
        all.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsDohListUnread || i.Type == IssueTypes.DnsNoDohBlock);
    }

    [Theory]
    [InlineData("allow")]
    [InlineData("disabled")]
    [InlineData("all-except")]
    [InlineData("threat-feed")]
    [InlineData("ipv6-list")]
    public async Task AnUnreadList_ThatCannotBeTheIpv4DohBlock_LeavesTheUsualFinding(string variant)
    {
        var rule = variant switch
        {
            "allow" => ListBlock("Allow DoH", UnreadIpv4, action: "ALLOW"),
            "disabled" => ListBlock("Block DoH", UnreadIpv4, enabled: false),
            "all-except" => ListBlock("Block DoH", UnreadIpv4, opposite: true),
            "threat-feed" => ListBlock("Block Threats", new("Threat Feed", "https://example.com/dns-blocklists/threats.txt", false), port: null),
            _ => ListBlock("Block DoH", UnreadIpv6),
        };

        var result = await Analyze([rule], [Home()]);

        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsDohListUnread);
        Finding(result).Message.Should().StartWith(NoRule);
    }

    [Fact]
    public async Task AnUnreadIpv6List_IsAnIpv6Finding_WhenIpv4IsBlocked()
    {
        var result = await Analyze([IpBlock("v4", Ipv4), ListBlock("Block DoH v6", UnreadIpv6)], [Home(v6: true)]);

        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsNoDohBlock);
        var issue = result.Issues.Where(i => i.Type == IssueTypes.DnsDohListUnread).Should().ContainSingle().Subject;
        issue.Message.Should().Contain("may not block DoH over IPv6");
        IpFamilyText.IsIpv6Only(issue.Metadata).Should().BeTrue();
        var table = ConfigAuditEngine.BuildDnsSecurityInfo(result)!;
        table.DohProvidesFullCoverage.Should().BeFalse();
        table.DohGap.Should().Be("Provider List v6 not read");
    }

    [Theory]
    [InlineData("https://user:secret@example.com/doh.txt?key=secret", "https://example.com/doh.txt")]
    [InlineData("https://example.com:8443/doh.txt", "https://example.com:8443/doh.txt")]
    [InlineData("not a url", "not a url")]
    public void AnUnreadListsUrl_IsShownWithoutSignInOrQuery(string url, string shown) =>
        new UnreadNetworkList("List", url, false).DisplayUrl.Should().Be(shown);

    private static FirewallRule ListBlock(string name, UnreadNetworkList list, string? zone = null, string? port = "443",
        string action = "BLOCK", bool enabled = true, bool opposite = false) => new()
    {
        Id = name, Name = name, Action = action, Enabled = enabled, Index = 1, Protocol = "all", DestinationPort = port,
        SourceZoneId = zone, SourceMatchingTarget = "ANY", DestinationZoneId = External, DestinationMatchingTarget = "IP",
        DestinationMatchOppositeIps = opposite, UnreadDestinationLists = [list]
    };

    private static AuditIssue Finding(DnsSecurityResult result) =>
        result.Issues.Where(i => i.Type == IssueTypes.DnsNoDohBlock).Should().ContainSingle().Subject;

    private Task<DnsSecurityResult> Analyze(List<FirewallRule> rules, List<NetworkInfo> networks, List<int>? dohExcluded = null)
    {
        var settings = JsonDocument.Parse("""[{ "key": "doh", "state": "auto", "server_names": ["cloudflare"] }]""").RootElement;
        return _analyzer.AnalyzeAsync(settings, rules, null, networks, null, null, null, externalZoneId: External, dohExcludedVlanIds: dohExcluded);
    }

    private static NetworkInfo Home(bool v6 = false) => new()
    {
        Id = "net-home", Name = "Home", VlanId = 10, Subnet = "192.0.2.0/24", Gateway = "192.0.2.1", FirewallZoneId = "zone-internal",
        InternetAccessEnabled = true, HasIpv6 = v6, Ipv6Subnets = v6 ? ["2001:db8:10::/64"] : null
    };

    private static NetworkInfo IoT() => new()
    {
        Id = "net-iot", Name = "IoT", VlanId = 20, Subnet = "203.0.113.0/24", Gateway = "203.0.113.1", FirewallZoneId = "zone-iot", InternetAccessEnabled = true
    };

    private static FirewallRule DomainBlock(string name, string[] domains, string? zone = null, string protocol = "tcp", bool enabled = true, string action = "BLOCK") => new()
    {
        Id = name, Name = name, Action = action, Enabled = enabled, Index = 2, Protocol = protocol, DestinationPort = "443",
        SourceZoneId = zone, SourceMatchingTarget = "ANY", DestinationZoneId = External, DestinationMatchingTarget = "WEB", WebDomains = [.. domains]
    };

    private static FirewallRule IpBlock(string name, string[] ips) => new()
    {
        Id = name, Name = name, Action = "BLOCK", Enabled = true, Index = 2, Protocol = "tcp", DestinationPort = "443",
        SourceMatchingTarget = "ANY", DestinationZoneId = External, DestinationMatchingTarget = "IP", DestinationIps = [.. ips]
    };

    private static FirewallRule PortBlock(string port, string protocol, string ipVersion) => new()
    {
        Id = port, Name = port, Action = "BLOCK", Enabled = true, Index = 1, IpVersion = ipVersion, Protocol = protocol, DestinationPort = port,
        SourceMatchingTarget = "ANY", DestinationZoneId = External, DestinationMatchingTarget = "ANY"
    };
}
