using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using NetworkOptimizer.Audit.Dns;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Audit.Services;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.Audit.Tests.Dns;

/// <summary>
/// A port 53 coverage finding that names the network holding a LAN DNS server says to block port 53 there
/// around the server and never to redirect it, which can loop the server's own lookups. Once blocked, it is no DNAT gap.
/// </summary>
[Collection("ThirdPartyDns")]
public class DnsResolverNetworkHintTests : IDisposable
{
    private const string External = "zone-external";
    private static readonly string[] Port53Findings = [IssueTypes.DnsNo53Block, IssueTypes.Dns53PartialCoverage, IssueTypes.DnsDnatPartialCoverage];

    private readonly DnsSecurityAnalyzer _analyzer;
    private readonly FirewallZoneLookup _zones = new(
    [
        new UniFiFirewallZone { Id = "zone-internal", Name = "Internal", ZoneKey = "internal" },
        new UniFiFirewallZone { Id = External, Name = "External", ZoneKey = "external" },
    ]);

    public DnsResolverNetworkHintTests()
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
    public async Task UncoveredNetworkHoldingTheDnsServer_GetsTheHint()
    {
        var result = await Analyze([Home("198.51.100.53"), DnsNet()], excludedVlans: null);

        var finding = result.Issues.First(i => Port53Findings.Contains(i.Type));
        finding.Metadata!["configurable_setting"].Should().Be(
            "If DNS holds only DNS servers, tick Port 53 under DNS Security Exclusions.");
        finding.RecommendedAction.Should().Contain(ResolverStep);
    }

    [Fact]
    public async Task ResolverNetworkAlreadyExcluded_GetsNoHint()
    {
        var result = await Analyze([Home("198.51.100.53"), DnsNet()], excludedVlans: [50]);

        result.Issues.Should().NotContain(i => HasResolverHint(i));
    }

    [Fact]
    public async Task DnsServerOutsideEveryNetwork_GetsNoHint()
    {
        var result = await Analyze([Home("203.0.113.53")], excludedVlans: null);

        result.Issues.Should().NotContain(i => HasResolverHint(i));
    }

    [Fact]
    public async Task GatewayAsDnsServer_GetsNoHint()
    {
        var result = await Analyze([Home("192.0.2.1"), DnsNet()], excludedVlans: null);

        result.Issues.Should().NotContain(i => HasResolverHint(i));
    }

    private const string ResolverStep = "DNS (198.51.100.53) holds your DNS server: block port 53 there for every other device. " +
        "Do not add a DNAT rule there, it can loop the server's own lookups and take DNS down.";

    private const string Dnat = IssueTypes.DnsDnatPartialCoverage;

    [Fact]
    public async Task BlockedResolverNetwork_AsTheOnlyDnatGap_RaisesNothing()
    {
        var result = await AnalyzeRules([Home("198.51.100.53"), Net("Office", 20), DnsNet()], [Block("net-dns", "net-office", "net-home")], "net-home", "net-office");

        result.DnatUncoveredNetworks.Should().Equal("DNS");
        result.Issues.Should().NotContain(i => Port53Findings.Contains(i.Type));
    }

    [Fact]
    public async Task BlockedResolverNetwork_BesideAnotherGap_IsNotListed()
    {
        var result = await AnalyzeRules([Home("198.51.100.53"), Net("Office", 20), Net("Lab", 30), DnsNet()],
            [Block("net-dns", "net-office", "net-home", "net-lab")], "net-home", "net-office");

        var finding = result.Issues.Single(i => i.Type == Dnat);
        finding.Severity.Should().Be(AuditSeverity.Informational);
        finding.Message.Should().Contain("(Lab not covered)");
        finding.RecommendedAction.Should().StartWith("Add DNAT rules to match your other networks: Lab.").And.NotContain("DNS (");
        result.Issues.Should().NotContain(i => HasResolverHint(i));
    }

    [Fact]
    public async Task UnblockedResolverNetwork_KeepsItsPoints_AndIsNeverToldToRedirect()
    {
        var result = await AnalyzeRules([Home("198.51.100.53"), Net("Office", 20), DnsNet()], [], "net-home", "net-office");

        var findings = result.Issues.Where(i => Port53Findings.Contains(i.Type)).ToList();
        findings.Sum(i => i.ScoreImpact).Should().BeGreaterThan(0);
        findings.Should().AllSatisfy(i => IsOnlyTheResolverStep(i));
    }

    [Fact]
    public async Task UnblockedResolverNetwork_BesideAnotherGap_OnlyTheOtherIsRedirected()
    {
        var result = await AnalyzeRules([Home("198.51.100.53"), Net("Office", 20), Net("Lab", 30), DnsNet()], [], "net-home", "net-office");

        result.Issues.Single(i => i.Type == Dnat).RecommendedAction.Should().StartWith("Add DNAT rules for Lab,").And.EndWith(ResolverStep);
    }

    [Fact]
    public async Task ABlockMissingTheResolverNetwork_NeverSuggestsDnatThere()
    {
        var result = await AnalyzeRules([Home("198.51.100.53"), Net("Office", 20), DnsNet()], [Block("net-home", "net-office")]);

        result.Issues.Where(i => Port53Findings.Contains(i.Type)).Should().NotBeEmpty()
            .And.AllSatisfy(i => IsOnlyTheResolverStep(i));
    }

    [Fact]
    public async Task BlockedNetworkWithoutAResolver_IsStillADnatGap()
    {
        var result = await AnalyzeRules([Home("192.0.2.1"), Net("Office", 20, "192.0.2.1"), DnsNet()], [Block("net-dns", "net-office", "net-home")], "net-home", "net-office");

        result.Issues.Single(i => i.Type == Dnat).Message.Should().Contain("(DNS not covered)");
    }

    [Theory]
    [InlineData("192.0.2.1")]      // its own gateway address
    [InlineData("198.51.100.1")]   // the gateway's address on another network
    [InlineData("1.1.1.1")]        // a public resolver
    public async Task WithoutALanResolver_TheAdviceIsUnchanged(string dns)
    {
        var result = await AnalyzeRules([Home(dns), Net("Office", 20, dns), DnsNet()], [], "net-home", "net-office");

        var findings = result.Issues.Where(i => Port53Findings.Contains(i.Type)).ToList();
        findings.Should().NotBeEmpty().And.AllSatisfy(i => i.RecommendedAction.Should().Contain("DNAT").And.NotContain("Do not add"));
        findings.Should().NotContain(i => HasResolverHint(i));
    }

    [Fact]
    public async Task NoProtectionAnywhere_WarnsAboutTheResolverNetwork_AndKeepsTheRest()
    {
        var result = await AnalyzeRules([Home("198.51.100.53"), Net("Office", 20), DnsNet()], []);

        result.Issues.Single(i => i.Type == IssueTypes.DnsNo53Block).RecommendedAction.Should().Be(
            "Create firewall rule: Block outbound UDP port 53 to Internet for all VLANs (except gateway), or configure DNAT rules to redirect DNS traffic. " +
            ResolverStep + " " + DnsSecurityAnalyzer.ExcludeNetworkStep);
    }

    private static void IsOnlyTheResolverStep(AuditIssue issue) =>
        issue.RecommendedAction!.Replace(DnsSecurityAnalyzer.ExcludeNetworkStep, "").Trim().Should().Be(ResolverStep);

    private Task<DnsSecurityResult> AnalyzeRules(List<NetworkInfo> networks, List<FirewallRule> rules, params string[] dnatNetworks)
    {
        var nat = JsonDocument.Parse("[" + string.Join(",", dnatNetworks.Select((n, i) =>
            $$"""{ "_id": "nat{{i}}", "description": "Redirect {{n}}", "type": "DNAT", "enabled": true, "protocol": "udp", "ip_address": "198.51.100.53", "destination_filter": { "filter_type": "ADDRESS_AND_PORT", "port": "53", "invert_address": false, "invert_port": false }, "source_filter": { "filter_type": "NETWORK_CONF", "network_conf_id": "{{n}}" } }""")) + "]").RootElement;
        return _analyzer.AnalyzeAsync(Settings(), rules, null, networks, null, null, nat, null, External, _zones);
    }

    private static FirewallRule Block(params string[] networkIds) => new()
    {
        Id = "block-53", Name = "Block DNS", Enabled = true, Action = "BLOCK", Protocol = "udp", DestinationPort = "53",
        SourceMatchingTarget = "NETWORK", SourceNetworkIds = [.. networkIds], DestinationZoneId = External
    };

    private static NetworkInfo Net(string name, int vlan, string dns = "198.51.100.53") => new()
    {
        Id = $"net-{name.ToLowerInvariant()}", Name = name, VlanId = vlan, Subnet = $"203.0.113.{vlan * 2}/28", Gateway = $"203.0.113.{vlan * 2 + 1}",
        FirewallZoneId = "zone-internal", InternetAccessEnabled = true, DnsServers = [dns]
    };

    private static bool HasResolverHint(AuditIssue issue) =>
        issue.Metadata?.TryGetValue("configurable_setting", out var hint) == true && hint.ToString()!.Contains("holds only DNS servers");

    private Task<DnsSecurityResult> Analyze(List<NetworkInfo> networks, List<int>? excludedVlans) =>
        _analyzer.AnalyzeAsync(Settings(), [], null, networks, null, null, null, excludedVlans, External, _zones);

    private static JsonElement Settings() =>
        JsonDocument.Parse("""[{ "key": "doh", "state": "auto", "server_names": ["cloudflare"] }]""").RootElement;

    private static NetworkInfo Home(string dnsServer) => new()
    {
        Id = "net-home", Name = "Home", VlanId = 10, Subnet = "192.0.2.0/24", Gateway = "192.0.2.1",
        FirewallZoneId = "zone-internal", InternetAccessEnabled = true, DnsServers = [dnsServer]
    };

    private static NetworkInfo DnsNet() => new()
    {
        Id = "net-dns", Name = "DNS", VlanId = 50, Subnet = "198.51.100.0/24", Gateway = "198.51.100.1",
        FirewallZoneId = "zone-internal", InternetAccessEnabled = true
    };
}
