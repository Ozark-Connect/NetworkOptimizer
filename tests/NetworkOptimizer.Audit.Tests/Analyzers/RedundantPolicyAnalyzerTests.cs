using FluentAssertions;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.UniFi.Models;
using Xunit;
using static NetworkOptimizer.Audit.Tests.Analyzers.PolicyFixture;

namespace NetworkOptimizer.Audit.Tests.Analyzers;

public class RedundantPolicyAnalyzerTests
{
    private static List<AuditIssue> Run(params string[] policies) => RedundantPolicyAnalyzer.Analyze(Parse(policies),
        new FirewallRuleCoverage([Network("n-lan", "Default", "192.0.2.0/24")], null,
            Clients(new KnownClient { Mac = HardwareMac, Name = "User1", FixedIp = "192.0.2.5" })), ZoneNames);

    private static string Narrow(int index, string action = "ALLOW", string more = "{}") =>
        Policy("Narrow", action, index, Ips("192.0.2.5"), more: more);

    private static string Broad(int index, string action = "ALLOW", string more = "{}") =>
        Policy("Broad", action, index, Ips("192.0.2.0/24"), more: more);

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public void ACoveredPolicy_IsOneInformationalFinding_WhicheverComesFirst(int narrow, int broad)
    {
        var issue = Run(Narrow(narrow), Broad(broad)).Should().ContainSingle().Subject;

        issue.Type.Should().Be(IssueTypes.RedundantRule);
        issue.Severity.Should().Be(AuditSeverity.Informational);
        issue.ScoreImpact.Should().Be(0);
        issue.Message.Should().Contain("\"Narrow\"").And.Contain("\"Broad\"").And.Contain("Internal to Internal").And.NotContain("fixed IPs");
        issue.RecommendedAction.Should().Contain("Remove \"Narrow\"").And.Contain("narrow \"Broad\"");
    }

    [Fact]
    public void AnOppositePolicyBetween_KeepsTheNarrowOne()
    {
        var block = Policy("Block", "BLOCK", 2, Ips("192.0.2.4-192.0.2.6"));

        Run(Narrow(1), block, Broad(3)).Should().BeEmpty("the narrow policy carves its traffic out of the block");
        Run(Narrow(1), block.With("""{"predefined":true}"""), Broad(3)).Should().BeEmpty();
        Run(Broad(1), block, Narrow(3)).Should().ContainSingle("the broad policy takes the traffic first");
        Run(Narrow(1), Policy("Other", "BLOCK", 2, Ips("192.0.2.99")), Broad(3)).Should().ContainSingle("that block never meets it");
        Run(Narrow(1), block.With("""{"enabled":false}"""), Broad(3)).Should().ContainSingle();
    }

    [Fact]
    public void IdenticalPolicies_FlagOnlyTheLaterOnes()
    {
        var issues = Run(Policy("First", index: 1), Policy("Second", index: 2), Policy("Third", index: 3));

        issues.Select(i => i.Metadata!["rule_name"]).Should().Equal("Second", "Third");
        issues.Should().OnlyContain(i => (string)i.Metadata!["covering_rule_name"] == "First");
    }

    [Theory]
    [InlineData("""{"enabled":false}""", "{}")]
    [InlineData("{}", """{"logging":true}""")]
    [InlineData("{}", """{"create_allow_respond":true}""")]
    [InlineData("""{"action":"BLOCK"}""", "{}")]
    [InlineData("""{"action":"BLOCK"}""", """{"action":"REJECT"}""")]
    [InlineData("{}", """{"predefined":true}""")]
    public void NoFinding_WhenRemovingItWouldChangeSomething(string broad, string narrow) =>
        Run(Broad(1, more: broad), Narrow(2, more: narrow)).Should().BeEmpty();

    private const string Predefined = """{"predefined":true}""";
    private static readonly string Isolated = Policy("Isolated Networks", "BLOCK", 30002, Ips("192.0.2.0/24"),
        more: """{"predefined":true,"origin_type":"network_config"}""");
    private static readonly string Replies = Policy("Return", "ALLOW", 30000, more: """{"predefined":true,"connection_state_type":"RESPOND_ONLY"}""");

    private static string FileShares(string ports = "445,2049", string more = """{"protocol":"tcp_udp"}""") =>
        Policy("Block NAS", "BLOCK", 10015, Nets("n-lan"), Ips("198.51.100.20").With(Ports(ports)), more: more);

    [Fact]
    public void APolicyABuiltInOneCovers_IsRedundant_AndMayBeKept()
    {
        var issue = Run(FileShares(), Replies, Isolated).Should().ContainSingle().Subject;

        issue.Severity.Should().Be(AuditSeverity.Informational);
        issue.ScoreImpact.Should().Be(0);
        issue.Message.Should().Contain("\"Block NAS\" (Internal to Internal) is redundant: UniFi's built-in Block policy \"Isolated Networks\"");
        issue.RecommendedAction.Should().Be("Remove \"Block NAS\", or keep it as a second layer.");
    }

    [Fact]
    public void AnAllowABuiltInOneCovers_IsOnlyToBeRemoved() =>
        Run(Narrow(1), Policy("Allow All Traffic", "ALLOW", 2, more: Predefined)).Should().ContainSingle()
            .Which.RecommendedAction.Should().Be("Remove \"Narrow\".");

    [Fact]
    public void ABuiltInPolicy_IsNeverTheRedundantOne_EvenWhenBothMatchTheSame()
    {
        var own = Policy("Own", "BLOCK", 10000, Ips("192.0.2.0/24"));

        Run(own, Isolated).Should().ContainSingle().Which.Metadata!["rule_name"].Should().Be("Own");
        Run(Broad(1, "BLOCK"), Policy("Block All Traffic", "BLOCK", 2, Ips("192.0.2.5"), more: Predefined)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Block All Traffic", null, true)]
    [InlineData("Block 192.0.2.0/24 Internet Access", "network_config", true)]
    [InlineData("Post-Authorization Restrictions", null, false)]
    [InlineData("Block Unauthorized Traffic", null, false)]
    [InlineData("Block Non-Permitted Networks Out WAN", null, false)]
    [InlineData("Block Non-Permitted Networks Out WAN", "network_config", false)]
    public void ABuiltInPolicy_Counts_OnlyWhenTheGatewayEnforcesWhatTheApiReports(string name, string? origin, bool covers)
    {
        var builtIn = Policy(name, "BLOCK", 30001, more: Predefined.With($$"""{"origin_type":{{(origin == null ? "null" : $"\"{origin}\"")}}}"""));

        Run(FileShares(), builtIn).Should().HaveCount(covers ? 1 : 0);
    }

    /// <summary>Isolation drops what the isolated network opens, in the zone pairs it is written for. Nothing else.</summary>
    [Fact]
    public void IsolatedNetworks_CoversOnlyTrafficFromTheIsolatedNetwork_InItsZonePair()
    {
        const string iot = "z-iot";
        var isolatedToIot = Policy("Isolated Networks", "BLOCK", 30002, Ips("192.0.2.0/24"), to: iot,
            more: """{"predefined":true,"origin_type":"network_config"}""");
        string Block(string source, string destination, string to = Internal) => Policy("Own", "BLOCK", 10000, source, destination, to: to);

        Run(Block(Ips("192.0.2.0/24"), Ips("198.51.100.0/24")), Isolated).Should().ContainSingle("it is isolated from its own zone");
        Run(Block(Ips("192.0.2.0/24"), Any, iot), isolatedToIot).Should().ContainSingle("and from another");

        Run(Block(Ips("198.51.100.0/24"), Ips("192.0.2.0/24")), Isolated).Should().BeEmpty("other networks can still reach it");
        Run(Block(Any, Any), Isolated).Should().BeEmpty("the block is for every network");
        Run(Block(Ips("192.0.2.0/24", "198.51.100.0/24"), Any), Isolated).Should().BeEmpty("one of the two is not isolated");
        Run(Block(Ips("192.0.2.0/24"), Any, External), Isolated, isolatedToIot).Should().BeEmpty("isolation leaves the internet open");
    }

    [Fact]
    public void AnAllowBeforeTheBuiltInPolicy_KeepsTheBlockAboveIt()
    {
        var allow = Policy("Gaming to Home", "ALLOW", 10016, Nets("n-lan"), Ips("198.51.100.0/24"));

        Run(FileShares(), allow, Replies, Isolated).Should().BeEmpty("the block keeps the shares out of that allow");
        Run(FileShares(), allow.With("""{"enabled":false}"""), Replies, Isolated).Should().ContainSingle();
    }

    [Theory]
    [InlineData("41641", """{"protocol":"udp"}""")]
    [InlineData("445,41641", """{"protocol":"tcp_udp"}""")]
    [InlineData("50000", """{"protocol":"tcp"}""")]
    [InlineData("445", """{"protocol":"all"}""")]
    public void ABlockThatAlsoDropsReplies_IsNotRedundant(string ports, string more)
    {
        Run(FileShares(ports, more), Replies, Isolated).Should().BeEmpty();
        Run(FileShares(ports, more), Isolated).Should().ContainSingle("nothing lets replies through ahead of the built-in block");
    }

    [Fact]
    public void ABlockWithoutPorts_DropsReplies_UnlessItMatchesNewConnectionsOnly()
    {
        var all = Policy("Block all", "BLOCK", 10015, Nets("n-lan"), Ips("198.51.100.20"));

        Run(all, Replies, Isolated).Should().BeEmpty();
        Run(all.With("""{"connection_state_type":"CUSTOM","connection_states":["NEW"]}"""), Replies, Isolated).Should().ContainSingle();
    }

    [Fact]
    public void NetworkOptimizersOwnPolicies_AreNeverRaised_AgainstBuiltInOnes()
    {
        foreach (var name in new[] { ManagedFirewallPolicies.Blocklist, ManagedFirewallPolicies.PublicLists })
            Run(Policy(name, "BLOCK", 10000, Ips("192.0.2.5")), Isolated).Should().BeEmpty();
    }

    [Fact]
    public void ACoverThroughAFixedIp_SaysSo()
    {
        var issue = Run(Policy("Device", source: Macs(HardwareMac), index: 1), Broad(2)).Should().ContainSingle().Subject;

        issue.Message.Should().Contain("while its devices keep their fixed IPs");
    }

    [Fact]
    public void NoPolicies_NoFindings() => RedundantPolicyAnalyzer.Analyze(null,
        new FirewallRuleCoverage([], null, Clients()), null).Should().BeEmpty();
}
