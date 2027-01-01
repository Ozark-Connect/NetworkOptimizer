using FluentAssertions;
using Xunit;

namespace NetworkOptimizer.AgentProtocol.Tests;

public class GatewayBlocklistRulesTests
{
    private static readonly string[] Rules = GatewayBlocklistRules.Chain("NETOPT_BLOCK", "guard", "block", "out", "NETOPT_OUT:", 30);

    private static int IndexOf(string fragment) => Array.FindIndex(Rules, r => r.Contains(fragment));

    [Fact]
    public void OutboundIsCheckedBeforeTheServerExemption()
    {
        // The server on the site's LAN must not reach a listed address.
        IndexOf("out dst -j DROP").Should().BeLessThan(IndexOf("guard src -j RETURN"));
        IndexOf("-j LOG").Should().BeLessThan(IndexOf("out dst -j DROP"));
    }

    [Fact]
    public void TheServerIsNeverExemptByDestination()
    {
        // Port forwards to the server would let blocked sources through after NAT.
        Rules.Should().NotContain(r => r.Contains("guard dst"));
    }

    [Fact]
    public void BlockedSourcesDropOnlyNewConnections_AfterTheServerExemption()
    {
        Rules[^1].Should().Be("-A NETOPT_BLOCK -m set --match-set block src -m state --state NEW -j DROP");
        IndexOf("guard src -j RETURN").Should().BeLessThan(Rules.Length - 1);
    }

    [Fact]
    public void Teardown_RemovesEveryJumpTheChainAndEachSet_AndAlwaysSucceeds()
    {
        var script = GatewayBlocklistRules.Teardown("NETOPT_BLOCK", ["set_a", "set_b"]);

        script.Should().Contain("for t in iptables ip6tables")
            .And.Contain("for c in FORWARD INPUT; do while $t -D $c -j NETOPT_BLOCK")
            .And.Contain("$t -F NETOPT_BLOCK").And.Contain("$t -X NETOPT_BLOCK")
            .And.Contain("for s in set_a set_b; do ipset destroy ${s}_tmp")
            .And.EndWith("; true");
        // Jumps go before the chain, or -X refuses a chain still referenced.
        script.IndexOf("-D $c", StringComparison.Ordinal).Should().BeLessThan(script.IndexOf("-X NETOPT_BLOCK", StringComparison.Ordinal));
    }

    private const string InputListing = """
        -P INPUT ACCEPT
        -A INPUT -j TOR
        -A INPUT -j NETOPT_BLOCK
        -A INPUT -j NETOPT_BLOCK
        -A INPUT -i lo -j LO_IPS
        -A INPUT -j UBIOS_INPUT_JUMP
        """;

    [Fact]
    public void CountJumps_CountsEachUnconditionalJump()
    {
        GatewayBlocklistRules.CountJumps(InputListing, "INPUT", "NETOPT_BLOCK").Should().Be(2);
    }

    [Fact]
    public void CountJumps_IgnoresOtherBuiltinsChainsAndConditionalJumps()
    {
        const string listing = "-A FORWARD -j NETOPT_BLOCK\n-A INPUT -i br0 -j NETOPT_BLOCK\n-A INPUT -j NETOPT_BLOCK_X\n";
        GatewayBlocklistRules.CountJumps(listing, "INPUT", "NETOPT_BLOCK").Should().Be(0);
        GatewayBlocklistRules.CountJumps(listing, "FORWARD", "NETOPT_BLOCK").Should().Be(1);
    }

    [Fact]
    public void CountJumps_ReadsCrlfListings()
    {
        GatewayBlocklistRules.CountJumps("-A INPUT -j NETOPT_BLOCK\r\n", "INPUT", "NETOPT_BLOCK").Should().Be(1);
    }

    [Theory]
    [InlineData(false, "netopt_guard_v4", "netopt_out_v4", "icmp")]
    [InlineData(true, "netopt_guard_v6", "netopt_out_v6", "ipv6-icmp")]
    public void OwnChain_OnlyLogs_SkipsTheServerAndPings(bool v6, string guard, string outSet, string icmp)
    {
        GatewayBlocklistRules.OwnChain(v6).Should().Equal(
            $"-A NETOPT_OWN -m set --match-set {guard} dst -j RETURN",
            $"-A NETOPT_OWN ! -p {icmp} -m set --match-set {outSet} dst -m limit --limit 30/min --limit-burst 30 -j LOG --log-prefix NETOPT_OWN: --log-level 6");
    }

    [Fact]
    public void CountJumps_WithAMatch_CountsOnlyThatJump()
    {
        const string listing = "-P OUTPUT ACCEPT\n-A OUTPUT -m state --state NEW -j NETOPT_OWN\n-A OUTPUT -j NETOPT_OWN\n-A OUTPUT -j OTHER\n";
        GatewayBlocklistRules.CountJumps(listing, "OUTPUT", GatewayBlocklistRules.OwnChainName, GatewayBlocklistRules.OwnJumpMatch).Should().Be(1);
    }

    [Fact]
    public void Teardown_RemovesTheOwnConnectionChain_BeforeTheSetsItMatches()
    {
        var script = GatewayBlocklistRules.Teardown("NETOPT_BLOCK", ["set_a"]);

        var jump = script.IndexOf("-D OUTPUT -m state --state NEW -j NETOPT_OWN", StringComparison.Ordinal);
        var chain = script.IndexOf("-X NETOPT_OWN", StringComparison.Ordinal);
        jump.Should().BePositive().And.BeLessThan(chain);
        chain.Should().BeLessThan(script.IndexOf("ipset destroy", StringComparison.Ordinal));
    }
}
