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
/// The VLANs excluded from the DoH check and from the DoT / DoQ check: each check leaves its own excluded networks out of
/// its finding, independently of the other check and of the DNAT exclusion.
/// </summary>
[Collection("ThirdPartyDns")]
public class DnsCheckExclusionTests : IDisposable
{
    private const string External = "zone-external";
    private const string Internal = "zone-internal";
    private static readonly string[] DohDomains = ["dns.google", "cloudflare-dns.com", "dns.quad9.net", "doh.opendns.com"];

    private readonly DnsSecurityAnalyzer _analyzer;
    private readonly FirewallZoneLookup _zones = new(
    [
        new UniFiFirewallZone { Id = Internal, Name = "Internal", ZoneKey = "internal" },
        new UniFiFirewallZone { Id = External, Name = "External", ZoneKey = "external" },
    ]);

    public DnsCheckExclusionTests()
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
    public async Task WithoutExclusions_EachCheckNamesTheUncoveredNetwork()
    {
        var result = await Analyze(HomeBlocks());

        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDotBlock && i.Message.EndsWith("Uncovered networks: Work"));
        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDoqBlock && i.Message.EndsWith("Uncovered networks: Work"));
        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDohBlock && i.Message.EndsWith("Uncovered networks: Work"));
    }

    [Fact]
    public async Task DohExclusion_ClearsOnlyTheDohFinding()
    {
        var result = await Analyze(HomeBlocks(), doh: [20]);

        result.DohExcludedNetworks.Should().Equal("Work");
        result.DohUncoveredNetworks.Should().BeEmpty();
        result.DohProvidesFullCoverage.Should().BeTrue();
        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsNoDohBlock);
        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDotBlock);
        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDoqBlock);
    }

    [Fact]
    public async Task DotDoqExclusion_ClearsDotAndDoq_AndLeavesDoh()
    {
        var result = await Analyze(HomeBlocks(), dotDoq: [20]);

        result.DotProvidesFullCoverage.Should().BeTrue();
        result.DoqProvidesFullCoverage.Should().BeTrue();
        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsNoDotBlock || i.Type == IssueTypes.DnsNoDoqBlock);
        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDohBlock);
    }

    [Fact]
    public async Task TheDnatExclusion_DoesNotExcludeFromEncryptedDnsChecks()
    {
        var result = await _analyzer.AnalyzeAsync(Settings(), HomeBlocks(), null, [Home(), Work()], null, null, null,
            dnatExcludedVlanIds: [20], externalZoneId: External, zoneLookup: _zones);

        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDohBlock && i.Message.EndsWith("Uncovered networks: Work"));
        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDotBlock && i.Message.EndsWith("Uncovered networks: Work"));
    }

    [Fact]
    public async Task APartialFinding_PointsAtItsExclusionSetting()
    {
        var result = await Analyze(HomeBlocks());

        result.Issues.Single(i => i.Type == IssueTypes.DnsNoDohBlock).Metadata!["configurable_setting"].ToString()
            .Should().Be("To leave a network out, tick DoH under DNS Security Exclusions.");
        foreach (var type in new[] { IssueTypes.DnsNoDotBlock, IssueTypes.DnsNoDoqBlock })
            result.Issues.Single(i => i.Type == type).Metadata!["configurable_setting"].ToString()
                .Should().Be("To leave a network out, tick DoT / DoQ under DNS Security Exclusions.");
    }

    [Fact]
    public async Task NoRule_WithSomeNetworksExcluded_StillReportsTheCheck()
    {
        var result = await Analyze([], doh: [20], dotDoq: [20]);

        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDohBlock);
        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDotBlock);
        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDoqBlock);
    }

    [Fact]
    public async Task NoRule_WithEveryNetworkExcluded_ReportsNothingForThatCheck()
    {
        var result = await Analyze([], doh: [10, 20]);

        result.DohExcludedEverywhere.Should().BeTrue();
        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsNoDohBlock);
        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsNoDotBlock);
    }

    [Fact]
    public void CoverageOnly_HonorsTheExclusions()
    {
        var result = DnsSecurityAnalyzer.AnalyzeCoverage(HomeBlocks(), [Home(), Work()], null, External, _zones, null,
            dohExcludedVlanIds: [20], dotDoqExcludedVlanIds: [20]);

        result.DohUncoveredNetworks.Should().BeEmpty();
        result.DotUncoveredNetworks.Should().BeEmpty();
        result.DoqUncoveredNetworks.Should().BeEmpty();
        result.DohCoveredNetworkIds.Should().Equal("net-home");
    }

    private Task<DnsSecurityResult> Analyze(List<FirewallRule> rules, List<int>? doh = null, List<int>? dotDoq = null) =>
        _analyzer.AnalyzeAsync(Settings(), rules, null, [Home(), Work()], null, null, null, null, External, _zones,
            dohExcludedVlanIds: doh, dotDoqExcludedVlanIds: dotDoq);

    private static JsonElement Settings() =>
        JsonDocument.Parse("""[{ "key": "doh", "state": "auto", "server_names": ["cloudflare"] }]""").RootElement;

    private static NetworkInfo Home() => new()
    {
        Id = "net-home", Name = "Home", VlanId = 10, Subnet = "192.0.2.0/24", Gateway = "192.0.2.1",
        FirewallZoneId = Internal, InternetAccessEnabled = true
    };

    private static NetworkInfo Work() => new()
    {
        Id = "net-work", Name = "Work", VlanId = 20, Subnet = "198.51.100.0/24", Gateway = "198.51.100.1",
        FirewallZoneId = Internal, InternetAccessEnabled = true
    };

    /// <summary>Port 53, DoT/DoQ, and DoH blocks from Home only.</summary>
    private static List<FirewallRule> HomeBlocks() =>
    [
        new()
        {
            Id = "dns-home", Name = "Block External DNS", Enabled = true, Action = "BLOCK", Index = 1, Protocol = "tcp_udp", DestinationPort = "53,853",
            SourceZoneId = Internal, SourceMatchingTarget = "NETWORK", SourceNetworkIds = ["net-home"],
            DestinationZoneId = External, DestinationMatchingTarget = "ANY"
        },
        new()
        {
            Id = "doh-home", Name = "Block External DoH", Enabled = true, Action = "BLOCK", Index = 2, Protocol = "tcp", DestinationPort = "443",
            SourceZoneId = Internal, SourceMatchingTarget = "NETWORK", SourceNetworkIds = ["net-home"],
            DestinationZoneId = External, DestinationMatchingTarget = "WEB", WebDomains = [.. DohDomains]
        },
    ];
}
