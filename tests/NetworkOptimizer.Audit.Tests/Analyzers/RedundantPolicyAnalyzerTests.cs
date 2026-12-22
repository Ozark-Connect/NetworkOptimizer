using FluentAssertions;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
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
    [InlineData("""{"predefined":true}""", "{}")]
    [InlineData("""{"enabled":false}""", "{}")]
    [InlineData("{}", """{"logging":true}""")]
    [InlineData("{}", """{"create_allow_respond":true}""")]
    [InlineData("""{"action":"BLOCK"}""", "{}")]
    [InlineData("""{"action":"BLOCK"}""", """{"action":"REJECT"}""")]
    [InlineData("{}", """{"predefined":true}""")]
    public void NoFinding_WhenRemovingItWouldChangeSomething(string broad, string narrow) =>
        Run(Broad(1, more: broad), Narrow(2, more: narrow)).Should().BeEmpty();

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
