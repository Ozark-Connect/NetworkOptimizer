using FluentAssertions;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core.Enums;
using AuditSeverity = NetworkOptimizer.Audit.Models.AuditSeverity;
using Xunit;
using static NetworkOptimizer.Audit.Tests.Analyzers.PolicyFixture;

namespace NetworkOptimizer.Audit.Tests.Analyzers;

public class IncompleteBlockAnalyzerTests
{
    private const string Remote = "10.20.0.0/16";
    private const string DefaultAllow = "Allow All Traffic";

    private static readonly NetworkInfo Lan = Network("n-lan", "Default", "192.168.1.0/24");
    private static readonly NetworkInfo Iot = Network("n-iot", "IoT", "192.168.20.0/24", NetworkPurpose.IoT);

    private static readonly KnownClient Phone = new() { Mac = HardwareMac, Name = "VoIP Adapter", NetworkId = "n-iot", Ip = "192.168.20.9" };

    private static string Out(string name, string action, int index, string source, string destination, string more = "{}") =>
        Policy(name, action, index, source, destination, to: External, more: more);

    private static readonly string Default = Out(DefaultAllow, "ALLOW", 30000, Any, Any, """{"predefined":true}""");
    private static readonly string LanBlock = Out("Protect Site", "BLOCK", 100, Nets("n-lan"), Ips(Remote));
    private static readonly string IotBlock = Out("Protect Site IoT", "BLOCK", 101, Nets("n-iot"), Ips(Remote));

    private static List<AuditIssue> Run(params string[] policies) => Run(Iot, null, policies);

    private static List<AuditIssue> Run(NetworkInfo iot, ManagementHost[]? hosts, params string[] policies) => IncompleteBlockAnalyzer.Analyze(new()
    {
        Rules = Parse([.. policies, Default]),
        Networks = [Lan, iot],
        ExternalZoneId = External,
        Clients = Clients(Phone),
        ManagementHosts = hosts ?? [],
        ZoneNames = ZoneNames,
    });

    [Fact]
    public void AnUntrustedNetworkTheBlockLeavesOut_IsOneFinding()
    {
        var issue = Run(LanBlock).Should().ContainSingle().Subject;

        issue.Type.Should().Be(IssueTypes.IncompleteBlock);
        issue.Severity.Should().Be(AuditSeverity.Recommended);
        issue.ScoreImpact.Should().Be(5);
        issue.CurrentNetwork.Should().Be("IoT");
        issue.Message.Should().Contain(Remote).And.Contain("block it for Default").And.NotContain(DefaultAllow);
        issue.RecommendedAction.Should().Contain("Source Zone Internal, Source Network IoT").And.Contain($"Destination IP {Remote}");
    }

    [Fact]
    public void NoFinding_WithoutTheOperatorsOwnBlock()
    {
        Run().Should().BeEmpty();
        Run(LanBlock.With("""{"enabled":false}""")).Should().BeEmpty();
        Run(LanBlock.With("""{"predefined":true}""")).Should().BeEmpty();
        Run(LanBlock.With("""{"schedule":{"mode":"CUSTOM"}}""")).Should().BeEmpty("a timed block does not say the subnet is always off limits");
        Run(Out("Device Block", "BLOCK", 100, Ips("192.168.1.5"), Ips(Remote))).Should().BeEmpty("a block for one device protects no network");
        Run(Out("Public Block", "BLOCK", 100, Nets("n-lan"), Ips("203.0.113.0/24"))).Should().BeEmpty("a public address is not a protected subnet");
        Run(Out("Own Subnet", "BLOCK", 100, Nets("n-lan"), Ips("192.168.20.0/24"))).Should().BeEmpty("that subnet is not behind the External zone");
    }

    [Fact]
    public void ACoveringBlock_InAnyForm_IsComplete()
    {
        Run(LanBlock, IotBlock).Should().BeEmpty();
        Run(LanBlock, Out("Halves", "BLOCK", 101, Nets("n-iot"), Ips("10.20.0.0/17", "10.20.128.0/17"))).Should().BeEmpty();
        Run(LanBlock, Out("No Internet", "BLOCK", 101, Nets("n-iot"), Any)).Should().BeEmpty();
        Run(LanBlock, Out("Only One Host", "BLOCK", 101, Nets("n-iot"), NotIps("203.0.113.9"))).Should().BeEmpty();
        Run(LanBlock, Out("TCP and UDP", "BLOCK", 101, Nets("n-iot"), Ips(Remote), """{"protocol":"tcp_udp"}""")).Should().BeEmpty();
    }

    [Fact]
    public void APartialBlock_LeavesTheRestOpen()
    {
        Run(LanBlock, Out("TCP Only", "BLOCK", 101, Nets("n-iot"), Ips(Remote), """{"protocol":"tcp"}""")).Should().ContainSingle();
        Run(LanBlock, Out("Half", "BLOCK", 101, Nets("n-iot"), Ips("10.20.0.0/17"))).Should().ContainSingle();
        Run(LanBlock, IotBlock.With("""{"index":200}"""), Out("Allow First", "ALLOW", 150, Nets("n-iot"), Any))
            .Should().ContainSingle().Which.Message.Should().Contain("through Allow policy \"Allow First\"");
    }

    [Fact]
    public void AnAllowNamingTheSubnetOrAPort_IsADeliberateException()
    {
        Run(LanBlock, Out("To Site", "ALLOW", 101, Nets("n-iot"), Ips(Remote))).Should().BeEmpty();
        Run(LanBlock, IotBlock, Out("DNS", "ALLOW", 50, Nets("n-iot"), Any.With(Ports("53")), """{"protocol":"tcp_udp"}""")).Should().BeEmpty();
    }

    [Fact]
    public void ABlockThatCannotBeJudged_IsNoFinding()
    {
        Run(LanBlock, Out("Group", "BLOCK", 101, Nets("n-iot"), """{"matching_target":"IP","ip_group_id":"gone"}""")).Should().BeEmpty();
        Run(LanBlock, Out("To VPN", "BLOCK", 101, Nets("n-iot"), Nets("n-vpn"))).Should().BeEmpty();
        Run(LanBlock, Out("IPsec", "BLOCK", 101, Any, Any, """{"match_ip_sec":true,"match_ip_sec_type":"MATCH_IP_SEC"}""")).Should().BeEmpty();
        Run(LanBlock, Out("Regions", "BLOCK", 101, Any, """{"matching_target":"REGION","regions":["XX"]}""")).Should().ContainSingle("no private address is in a region");
    }

    [Fact]
    public void InternetAccessOff_StopsThePredefinedAllow_NotACustomOne()
    {
        var offline = Network("n-iot", "IoT", "192.168.20.0/24", NetworkPurpose.IoT, internet: false);

        Run(offline, null, LanBlock).Should().BeEmpty();
        Run(offline, null, LanBlock, Out("Let Out", "ALLOW", 101, Nets("n-iot"), Any)).Should().ContainSingle();
    }

    // UniFi stores this one with any destination, though it applies on one cellular WAN only.
    private static readonly string SingleWanBlock = Out("Block Non-Permitted Networks Out WAN 5G", "BLOCK", 30, NotIps("203.0.113.0/24"), Any,
        """{"predefined":true}""");

    [Fact]
    public void ABlockOnOneCellularWan_IsNotCoverage() =>
        Run(LanBlock.With("""{"index":10}"""), SingleWanBlock).Should().ContainSingle();

    [Fact]
    public void ATrustedNetwork_IsNotChecked() =>
        Run(Network("n-iot", "Office", "192.168.20.0/24", NetworkPurpose.Corporate), null, LanBlock).Should().BeEmpty();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADeviceAllowAheadOfTheBlock_IsOneFindingOnThatPolicy(bool byMac)
    {
        var source = byMac ? Macs(HardwareMac) : Ips("192.168.20.9");

        var issue = Run(LanBlock, IotBlock, Out("VoIP Out", "ALLOW", 50, source, Any)).Should().ContainSingle().Subject;

        issue.ScoreImpact.Should().Be(3);
        issue.Message.Should().StartWith("Allow policy \"VoIP Out\" lets VoIP Adapter").And.Contain(Remote);
        issue.RecommendedAction.Should().Contain("above Allow policy \"VoIP Out\"");
    }

    [Fact]
    public void ADeviceAllow_IsFine_WhenItCannotReachTheSubnet()
    {
        var allow = Out("VoIP Out", "ALLOW", 50, Macs(HardwareMac), Any);
        Run(LanBlock, IotBlock.With("""{"index":40}"""), allow).Should().BeEmpty("the network's block comes first");
        Run(LanBlock, IotBlock, Out("Device Block", "BLOCK", 40, Macs(HardwareMac), Ips(Remote)), allow).Should().BeEmpty();
        Run(LanBlock, IotBlock, Out("Ports", "ALLOW", 50, Macs(HardwareMac), Any.With(Ports("5060")), """{"protocol":"udp"}""")).Should().BeEmpty();
        Run(LanBlock, IotBlock, Out("Unknown", "ALLOW", 50, Macs(PrivateMac), Any)).Should().BeEmpty("the device's network is not known");
        Run(LanBlock, allow).Should().ContainSingle("the whole network already reaches it").Which.ScoreImpact.Should().Be(5);
    }

    [Fact]
    public void AMonitoringHost_IsExempt_AndKeptInTheRecommendation()
    {
        ManagementHost[] hosts = [new("192.168.20.9", "Site Agent")];

        Run(Iot, hosts, LanBlock, IotBlock, Out("Agent Out", "ALLOW", 50, Ips("192.168.20.9"), Any)).Should().BeEmpty();
        Run(Iot, hosts, LanBlock).Should().ContainSingle().Which.RecommendedAction.Should().Contain("Keep an Allow policy for Site Agent (192.168.20.9)");
    }

    [Fact]
    public void NoZones_NoCheck()
    {
        foreach (var zone in new[] { null, FirewallRuleParser.LegacyExternalZoneId })
            IncompleteBlockAnalyzer.Analyze(new() { Rules = Parse(LanBlock, Default), Networks = [Lan, Iot], ExternalZoneId = zone }).Should().BeEmpty();
    }
}
