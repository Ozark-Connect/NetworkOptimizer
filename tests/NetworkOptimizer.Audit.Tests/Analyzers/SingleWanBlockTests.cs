using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core.Enums;
using Xunit;
using static NetworkOptimizer.Audit.Tests.Analyzers.PolicyFixture;

namespace NetworkOptimizer.Audit.Tests.Analyzers;

/// <summary>
/// UniFi's predefined block for networks left off a cellular WAN names any destination, but the gateway enforces it on
/// that WAN only. It must not read as "no internet", and a real internet block must still read as one.
/// </summary>
public class SingleWanBlockTests
{
    private const string Name = "Block Non-Permitted Networks Out WAN 5G";

    private static readonly NetworkInfo Cameras = Network("n-cam", "Security Cameras", "192.168.40.0/24", NetworkPurpose.Security);

    private static readonly string SingleWan = Out(Name, 30001, "BLOCK", NotIps("192.168.1.0/24"), """{"predefined":true,"ip_version":"IPV4"}""");
    private static readonly string FullBlock = Out("No Internet", 10000, "BLOCK", Nets("n-cam"), "{}");
    private static readonly string LateFullBlock = Out("No Internet", 30002, "BLOCK", Ips("192.168.40.0/24"), """{"predefined":true}""");
    private static readonly string DefaultAllow = Out("Allow All Traffic", 40000, "ALLOW", Any, """{"predefined":true}""");

    private static string Out(string name, int index, string action, string source, string more) =>
        Policy(name, action, index, source, Any, to: External, more: more);

    public static TheoryData<string, string[], bool> Cases => new()
    {
        { "only the single-WAN block", [SingleWan], false },
        { "no block", [], false },
        { "a full block", [FullBlock], true },
        { "a full block ahead of it", [FullBlock, SingleWan], true },
        { "a full block behind it", [SingleWan, LateFullBlock], true },
        { "a custom policy that only shares its name", [Out(Name, 10000, "BLOCK", Nets("n-cam"), "{}")], true },
        { "another predefined block", [Out("Block 192.168.40.0/24 Internet Access", 30001, "BLOCK", Ips("192.168.40.0/24"), """{"predefined":true}""")], true },
        { "an allow ahead of a full block", [Out("Let Out", 9000, "ALLOW", Nets("n-cam"), "{}"), FullBlock, SingleWan], false },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void InternetBlock_CountsOnlyWhenItCoversEveryWan(string because, string[] policies, bool blocked)
    {
        var rules = Parse([.. policies, DefaultAllow]);

        FirewallRuleAnalyzer.IsInternetBlocked(Cameras, rules, External).Should().Be(blocked, because);
        FirewallRuleAnalyzer.IsInternetTrafficBlocked(Cameras, rules, External, "53", "udp").Should().Be(blocked, because);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void SecurityNetworkWithInternet_IsAFinding_UnlessReallyBlocked(string because, string[] policies, bool blocked)
    {
        var analyzer = new FirewallRuleAnalyzer(NullLogger<FirewallRuleAnalyzer>.Instance, new FirewallRuleParser(NullLogger<FirewallRuleParser>.Instance));

        var issues = new VlanAnalyzer(NullLogger<VlanAnalyzer>.Instance)
            .AnalyzeInternetAccess([Cameras], "Gateway", Parse([.. policies, DefaultAllow]), External, analyzer);

        issues.Should().HaveCount(blocked ? 0 : 1, because);
    }

    [Fact]
    public void InternetAccessOff_IsStillBlocked()
    {
        var offline = Network("n-cam", "Security Cameras", "192.168.40.0/24", NetworkPurpose.Security, internet: false);

        FirewallRuleAnalyzer.IsInternetBlocked(offline, Parse(SingleWan, DefaultAllow), External).Should().BeTrue();
    }
}
