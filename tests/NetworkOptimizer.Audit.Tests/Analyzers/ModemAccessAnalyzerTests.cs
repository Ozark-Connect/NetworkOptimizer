using FluentAssertions;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core.Enums;
using AuditSeverity = NetworkOptimizer.Audit.Models.AuditSeverity;
using Xunit;
using static NetworkOptimizer.Audit.Tests.Analyzers.PolicyFixture;

namespace NetworkOptimizer.Audit.Tests.Analyzers;

public class ModemAccessAnalyzerTests
{
    private const string Modem = "192.168.100.1";

    private static readonly NetworkInfo Lan = Network("n-lan", "Default", "192.168.1.0/24");
    private static readonly NetworkInfo Iot = Network("n-iot", "IoT", "192.168.20.0/24", NetworkPurpose.IoT);
    private static readonly NetworkInfo Guest = Network("n-guest", "Guest", "192.168.30.0/24", NetworkPurpose.Guest);

    private static string Out(string name, string action, int index, string source, string destination, string more = "{}") =>
        Policy(name, action, index, source, destination, to: External, more: more);

    private static readonly string Default = Out("Allow All Traffic", "ALLOW", 30000, Any, Any, """{"predefined":true}""");

    private static List<AuditIssue> Run(ModemManagementAddress[] modems, params string[] policies) => Run(modems, [], [Lan, Iot, Guest], policies);

    private static List<AuditIssue> Run(ModemManagementAddress[] modems, ModemManagementAddress[] unifi, NetworkInfo[] networks, params string[] policies) =>
        ModemAccessAnalyzer.Analyze(new()
        {
            Rules = Parse([.. policies, Default]),
            Networks = networks,
            ExternalZoneId = External,
            Modems = modems,
            UniFiModems = unifi,
            ManagementHosts = [new("192.168.20.9", "Site Agent")],
            ZoneNames = ZoneNames,
        });

    [Fact]
    public void AnOpenModem_IsOneFindingForAllNetworksAndNames()
    {
        var issue = Run([new(Modem, "Dish", 9200), new(Modem, "Cable Modem", 80)]).Should().ContainSingle().Subject;

        issue.Type.Should().Be(IssueTypes.ModemManagementExposed);
        issue.Severity.Should().Be(AuditSeverity.Recommended);
        issue.ScoreImpact.Should().Be(3);
        issue.Message.Should().Contain("IoT").And.Contain("Guest").And.NotContain("Default")
            .And.Contain("Dish and Cable Modem (192.168.100.1)").And.Contain("22, 80, 443, 9200");
        issue.RecommendedAction.Should().Contain("Keep an Allow policy for Site Agent");
    }

    [Fact]
    public void BlockedPorts_AreLeftOut()
    {
        Run([new(Modem, "Dish")], Out("Block Modem", "BLOCK", 100, Any, Ips(Modem))).Should().BeEmpty();
        Run([new(Modem, "Dish")], Out("Block Private", "BLOCK", 100, Nets("n-iot", "n-guest"), Ips("192.168.0.0/16"))).Should().BeEmpty();
        Run([new(Modem, "Dish")], Out("Block Web", "BLOCK", 100, Any, Ips(Modem).With(Ports("80,443")), """{"protocol":"tcp"}"""))
            .Should().ContainSingle().Which.Message.Should().EndWith("on TCP 22.");
        Run([new(Modem, "Dish")], Out("Device Allow", "ALLOW", 50, Ips("192.168.20.9"), Any), Out("Block Modem", "BLOCK", 100, Any, Ips(Modem)))
            .Should().BeEmpty("one device is not the network");
    }

    [Fact]
    public void ABlockThatCannotBeJudged_IsNoFinding()
    {
        Run([new(Modem, "Dish")], Out("Group", "BLOCK", 100, Any, """{"matching_target":"IP","ip_group_id":"gone"}""")).Should().BeEmpty();
        Run([new(Modem, "Dish")], Out("To WAN", "BLOCK", 100, Any, Nets("n-wan"))).Should().BeEmpty();
        Run([new(Modem, "Dish")], Out("IPsec", "BLOCK", 100, Any, Any, """{"match_ip_sec":true}""")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("192.168.1.1", false)]
    [InlineData("192.168.20.200", false)]
    [InlineData("203.0.113.9", false)]
    [InlineData("modem.example", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("192.0.0.1", true)]
    [InlineData("10.0.0.138", true)]
    public void OnlyAddressesBehindAWan_AreChecked(string address, bool expected) =>
        Run([new(address, "Modem")]).Should().HaveCount(expected ? 1 : 0);

    [Fact]
    public void AUniFiModem_IsCheckedAtWhateverAddressItReports_UnlessOnTheLan()
    {
        Run([], [new("192.0.0.1", "Cellular")], [Lan, Iot]).Should().ContainSingle();
        Run([], [new("203.0.113.9", "Cellular")], [Lan, Iot]).Should().ContainSingle();
        Run([], [new("192.168.1.77", "Cellular")], [Lan, Iot]).Should().BeEmpty();
    }

    // UniFi stores this one with any destination, though it applies on one cellular WAN only.
    private static readonly string SingleWanBlock = Out("Block Non-Permitted Networks Out WAN 5G", "BLOCK", 30, NotIps("203.0.113.0/24"), Any,
        """{"predefined":true}""");

    [Fact]
    public void ABlockOnOneCellularWan_CoversOnlyThatWansModem()
    {
        Run([new(Modem, "Dish")], SingleWanBlock).Should().ContainSingle();
        Run([], [new("192.0.0.1", "Cellular")], [Lan, Iot], SingleWanBlock).Should().BeEmpty();
    }

    [Fact]
    public void InternetAccessOff_StopsThePredefinedAllow()
    {
        var offline = Network("n-iot", "IoT", "192.168.20.0/24", NetworkPurpose.IoT, internet: false);

        Run([new(Modem, "Dish")], [], [Lan, offline]).Should().BeEmpty();
        Run([new(Modem, "Dish")], [], [Lan, offline], Out("Let Out", "ALLOW", 50, Nets("n-iot"), Any)).Should().ContainSingle();
    }
}
