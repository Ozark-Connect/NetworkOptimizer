using FluentAssertions;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using Xunit;
using static NetworkOptimizer.Audit.Tests.Analyzers.PolicyFixture;

namespace NetworkOptimizer.Audit.Tests.Analyzers;

public class FirewallRuleCoverageTests
{
    private const long Day = 86400;

    private static readonly List<NetworkInfo> Networks =
    [
        Network("n-lan", "Default", "192.0.2.0/24"),
        Network("n-iot", "IoT", "198.51.100.0/24"),
    ];

    private static KnownClient Client(string mac, string? fixedIp, long seenDays = 0) =>
        new() { Mac = mac, Name = "User1", FixedIp = fixedIp, FirstSeen = 1000, LastSeen = 1000 + seenDays * Day };

    private static FirewallRuleCoverage Coverage(params KnownClient[] clients) => new(Networks, null, Clients(clients));

    private static bool Covers(string outer, string inner, params KnownClient[] clients)
    {
        var rules = Parse(outer, inner);
        return Coverage(clients).Covers(rules[0], rules[1]) != null;
    }

    private static bool MayOverlap(string a, string b)
    {
        var rules = Parse(a, b);
        return Coverage().MayOverlap(rules[0], rules[1]);
    }

    public static TheoryData<string, string, bool> Sides => new()
    {
        { Any, Ips("192.0.2.5"), true },
        { Ips("192.0.2.5"), Any, false },
        { Ips("192.0.2.0/24"), Ips("192.0.2.5", "192.0.2.8-192.0.2.9"), true },
        { Ips("192.0.2.5"), Ips("192.0.2.5", "192.0.2.6"), false },
        { NotIps("192.0.2.5"), Ips("192.0.2.6"), true },
        { NotIps("192.0.2.5"), Ips("192.0.2.0/24"), false },
        { NotIps("192.0.2.5"), NotIps("192.0.2.0/24"), true },
        { Ips("192.0.2.5"), NotIps("192.0.2.5"), false },
        { Nets("n-lan", "n-iot"), Nets("n-lan"), true },
        { Nets("n-lan"), Nets("n-lan", "n-iot"), false },
        { NotNets("n-iot"), Nets("n-lan"), true },
        { NotNets("n-iot"), Nets("n-iot"), false },
        { NotNets("n-iot"), NotNets("n-iot", "n-lan"), true },
        { Nets("n-lan"), Ips("192.0.2.5"), true },
        { Nets("n-lan"), Ips("198.51.100.5"), false },
        { Ips("192.0.2.0/24"), Nets("n-lan"), true },
        { Ips("192.0.2.0/25"), Nets("n-lan"), false },
        { Nets("n-unknown"), Ips("192.0.2.5"), false },
        { Macs(HardwareMac, PrivateMac), Macs(PrivateMac), true },
        { Macs(HardwareMac), Macs(HardwareMac, PrivateMac), false },
        { Nets("n-lan"), Macs(HardwareMac), false },
    };

    [Theory]
    [MemberData(nameof(Sides))]
    public void Covers_ComparesTheSource(string outer, string inner, bool expected) =>
        Covers(Policy("outer", source: outer), Policy("inner", source: inner)).Should().Be(expected);

    [Theory]
    [InlineData("""{"protocol":"tcp_udp"}""", """{"protocol":"tcp"}""", true)]
    [InlineData("""{"protocol":"tcp"}""", """{"protocol":"tcp_udp"}""", false)]
    [InlineData("""{"protocol":"tcp_udp"}""", "{}", false)]
    [InlineData("""{"protocol":"icmp","match_opposite_protocol":true}""", """{"protocol":"tcp"}""", true)]
    [InlineData("""{"protocol":"icmp","match_opposite_protocol":true}""", """{"protocol":"icmp"}""", false)]
    [InlineData("""{"protocol":"icmp","icmp_typename":"ECHO_REQUEST"}""", """{"protocol":"icmp","icmp_typename":"ANY"}""", false)]
    [InlineData("""{"protocol":"icmp","icmp_typename":"ANY"}""", """{"protocol":"icmp","icmp_typename":"ECHO_REQUEST"}""", true)]
    [InlineData("""{"ip_version":"IPV4"}""", """{"ip_version":"IPV6"}""", false)]
    [InlineData("""{"schedule":{"mode":"CUSTOM"}}""", "{}", false)]
    [InlineData("{}", """{"schedule":{"mode":"CUSTOM"}}""", true)]
    [InlineData("""{"connection_state_type":"CUSTOM","connection_states":["NEW"]}""", "{}", false)]
    [InlineData("""{"match_ip_sec":true,"match_ip_sec_type":"MATCH_IP_SEC"}""", "{}", false)]
    [InlineData("""{"match_ip_sec":false,"match_ip_sec_type":"MATCH_NON_IP_SEC"}""", "{}", true)]
    public void Covers_ComparesEveryOtherField(string outer, string inner, bool expected) =>
        Covers(Policy("outer", more: outer), Policy("inner", more: inner)).Should().Be(expected);

    [Theory]
    [InlineData("80,443", false, "443", false, true)]
    [InlineData("8000-8100", false, "8080", false, true)]
    [InlineData("443", false, "80,443", false, false)]
    [InlineData("22", true, "443", false, true)]
    [InlineData("22", true, "22", false, false)]
    [InlineData("443", false, "443", true, false)]
    public void Covers_ComparesPorts(string outer, bool outerOpposite, string inner, bool innerOpposite, bool expected) =>
        Covers(Policy("outer", destination: Any.With(Ports(outer, outerOpposite)), more: """{"protocol":"tcp"}"""),
            Policy("inner", destination: Any.With(Ports(inner, innerOpposite)), more: """{"protocol":"tcp"}""")).Should().Be(expected);

    [Fact]
    public void Covers_AnUnresolvedPortGroup_IsNeverCovering() =>
        Covers(Policy("outer", destination: Any.With("""{"port_matching_type":"OBJECT","port_group_id":"gone"}""")), Policy("inner")).Should().BeFalse();

    [Fact]
    public void Covers_NeedsTheSameZones() => Covers(Policy("outer", to: External), Policy("inner")).Should().BeFalse();

    [Theory]
    [InlineData(HardwareMac, "192.0.2.5", 0, true)]
    [InlineData(HardwareMac, null, 400, false)]
    [InlineData(HardwareMac, "198.51.100.5", 0, false)]
    [InlineData(PrivateMac, "192.0.2.5", 89, false)]
    [InlineData(PrivateMac, "192.0.2.5", 90, true)]
    public void Covers_ADeviceByItsAddress_OnlyWhenTheFixedIpLasts(string mac, string? fixedIp, long days, bool expected)
    {
        var rules = Parse(Policy("outer", source: Ips("192.0.2.0/28")), Policy("inner", source: Macs(mac)));

        var result = Coverage(Client(mac, fixedIp, days)).Covers(rules[0], rules[1]);

        if (expected) result.Should().Be(new FirewallRuleCoverage.Result(ThroughFixedIps: true));
        else result.Should().BeNull();
    }

    [Fact]
    public void Covers_ADeviceByItsAddress_FailsWhenItsNetworkHasIpv6()
    {
        var rules = Parse(Policy("outer", source: Ips("192.0.2.5")), Policy("inner", source: Macs(HardwareMac)));
        var coverage = new FirewallRuleCoverage([Network("n-lan", "Default", "192.0.2.0/24", ipv6: true)], null,
            Clients(Client(HardwareMac, "192.0.2.5")));

        coverage.Covers(rules[0], rules[1]).Should().BeNull();
    }

    [Fact]
    public void MayOverlap_IsFalseOnlyWhenProvablyApart()
    {
        MayOverlap(Policy("a", source: Ips("192.0.2.5")), Policy("b", source: Ips("192.0.2.6"))).Should().BeFalse();
        MayOverlap(Policy("a", source: Ips("192.0.2.5")), Policy("b", source: Nets("n-iot"))).Should().BeFalse("the network's subnet holds no such address");
        MayOverlap(Policy("a", source: NotNets("n-lan")), Policy("b", source: Nets("n-lan"))).Should().BeFalse();
        MayOverlap(Policy("a", source: Macs(HardwareMac)), Policy("b", source: Macs(PrivateMac))).Should().BeFalse();
        MayOverlap(Policy("a", source: Macs(HardwareMac)), Policy("b", source: Ips("192.0.2.6"))).Should().BeTrue("a device can hold any address");
        MayOverlap(Policy("a", more: """{"protocol":"tcp"}"""), Policy("b", more: """{"protocol":"udp"}""")).Should().BeFalse();
        MayOverlap(Policy("a", destination: Any.With(Ports("80")), more: """{"protocol":"tcp"}"""),
            Policy("b", destination: Any.With(Ports("443")), more: """{"protocol":"tcp"}""")).Should().BeFalse();
        MayOverlap(Policy("a", destination: Any.With(Ports("80")), more: """{"protocol":"tcp"}"""), Policy("b")).Should().BeTrue();
    }
}
