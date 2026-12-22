using FluentAssertions;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.UniFi.Models;
using Xunit;
using static NetworkOptimizer.Audit.Tests.Analyzers.PolicyFixture;

namespace NetworkOptimizer.Audit.Tests.Analyzers;

public class FixedIpReferenceAnalyzerTests
{
    private const string Address = "192.0.2.50";

    private static readonly List<UniFiNetworkConfig> Configs = System.Text.Json.JsonSerializer.Deserialize<List<UniFiNetworkConfig>>("""
        [{"_id":"n-lan","name":"Default","purpose":"corporate","enabled":true,"dhcpd_enabled":true,"dhcpd_start":"192.0.2.10","dhcpd_stop":"192.0.2.99"}]
        """)!;

    private static readonly KnownClient Holder = new() { Mac = HardwareMac, Name = "Server1", Ip = Address, LastSeen = 10 };

    private static List<AuditIssue> Run(KnownClient[] clients, string[] policies, UniFiPortForwardRule[]? forwards = null, params string[] infrastructure) =>
        FixedIpReferenceAnalyzer.Analyze(Parse(policies), forwards, Configs, Clients(clients), infrastructure.ToHashSet());

    private static readonly string Named = Policy("To Server", destination: Ips(Address));

    [Fact]
    public void ANamedAddressDhcpCanMove_IsOneFindingListingWhatNamesIt()
    {
        UniFiPortForwardRule forward = new() { Name = "Web", Enabled = true, Fwd = Address, DstPort = "443" };

        var issue = Run([Holder], [Named, Policy("From Server", source: Ips(Address + "/32"))], [forward]).Should().ContainSingle().Subject;

        issue.Type.Should().Be(IssueTypes.RuleAddressNotFixed);
        issue.Severity.Should().Be(AuditSeverity.Informational);
        issue.ScoreImpact.Should().Be(0);
        issue.Message.Should().Contain("Server1 (192.0.2.50)").And.Contain("\"To Server\"").And.Contain("\"From Server\"").And.Contain("port forward \"Web\"");
    }

    [Fact]
    public void NoFinding_WhenTheAddressStaysOrIsNotKnown()
    {
        Run([Holder with { FixedIp = Address }], [Named]).Should().BeEmpty();
        Run([Holder with { Ip = null }], [Named]).Should().BeEmpty("nothing known holds it, so a reservation may exist");
        Run([Holder, new KnownClient { Mac = PrivateMac, Name = "User1", FixedIp = Address }], [Named]).Should().BeEmpty("it is reserved for another device");
        Run([Holder with { Ip = "192.0.2.5" }], [Policy("Static", destination: Ips("192.0.2.5"))]).Should().BeEmpty("it is outside the DHCP range");
        Run([Holder], [Named], null, Address).Should().BeEmpty("a UniFi device holds it");
        Run([Holder], [Policy("Range", destination: Ips("192.0.2.0/24", "192.0.2.50-192.0.2.60"))]).Should().BeEmpty();
        Run([Holder], [Policy("Not", destination: NotIps(Address))]).Should().ContainSingle("an all-but list names the device too");
        Run([Holder], [Named.With("""{"enabled":false}""")]).Should().BeEmpty();
        Run([Holder], [], [new() { Name = "Off", Enabled = false, Fwd = Address }]).Should().BeEmpty();
    }

    [Fact]
    public void AnAddressThatMoved_NamesItsLatestHolder()
    {
        var later = new KnownClient { Mac = PrivateMac, Name = "User1", Ip = Address, LastSeen = 20 };

        Run([Holder, later], [Named]).Should().ContainSingle().Which.ClientName.Should().Be("User1");
    }
}
