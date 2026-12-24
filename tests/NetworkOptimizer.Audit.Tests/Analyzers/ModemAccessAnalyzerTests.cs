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
            .And.Contain("Dish and Cable Modem (192.168.100.1)").And.Contain("on TCP 22, 80, 443, 9200.");
        issue.RecommendedAction.Should().Contain("Keep an Allow policy for Site Agent");
    }

    private static string EarlierText(AuditIssue issue) => (string)issue.Metadata![ModemAccessAnalyzer.EarlierTextKey];

    [Fact]
    public void TheEarlierText_IsWhatV2128Said_WhateverPortsAnswer()
    {
        const string v2128 = "The firewall lets IoT (IoT) and Guest (Guest) reach the management of Dish (192.168.100.1) on TCP 22, 80, 443, 9200.";
        var quiet = Run([new(Modem, "Dish", 9200)]).Single();
        var answering = Run([new(Modem, "Dish", 9200), new(Modem, null, 23), new(Modem, null, 8080)]).Single();

        quiet.Message.Should().Be(v2128);
        EarlierText(quiet).Should().Be(v2128);
        answering.Message.Should().Contain("8080");
        EarlierText(answering).Should().Be(v2128);
    }

    private static List<string> Access(AuditIssue issue) => (List<string>)issue.Metadata![ModemAccessAnalyzer.AccessKey];

    [Fact]
    public void Access_NamesNetworksById_AndADeviceOnlyWhenItsNetworkIsNotThere()
    {
        Access(Run([new(Modem, "Dish")]).Single()).Should().Equal("n-iot", "n-guest");
        Access(Run([new(Modem, "Dish")], Out("Block Guest", "BLOCK", 100, Nets("n-guest"), Ips(Modem))).Single()).Should().Equal("n-iot");
        Access(ModemAccessAnalyzer.Analyze(Security(Out("NVR Out", "ALLOW", 50, Macs(HardwareMac), Any))).Single())
            .Should().ContainSingle().Which.Should().StartWith("n-sec/NVR");
    }

    [Fact]
    public void TheEarlierText_IsEmpty_WhenANetworkReachesOnlyAPortTheModemAnsweredOn()
    {
        var issue = Run([new(Modem, "Dish"), new(Modem, null, 5510)],
            Out("Block Guest", "BLOCK", 100, Nets("n-guest"), Ips(Modem).With(Ports("22,80,443")), """{"protocol":"tcp"}""")).Single();

        Access(issue).Should().Equal("n-iot", "n-guest");
        EarlierText(issue).Should().BeEmpty("v2.12.8 named IoT alone, and Guest's access is new");
    }

    [Fact]
    public void AFindingV2128DidNotHave_HasNoEarlierText()
    {
        EarlierText(Run([new(Modem, null, Found: true)]).Single()).Should().BeEmpty();
        EarlierText(Run([new(Modem, "Dish"), new(Modem, null, 5510)],
            Out("Block Management", "BLOCK", 100, Any, Ips(Modem).With(Ports("22,80,443")), """{"protocol":"tcp"}""")).Single()).Should().BeEmpty();
        EarlierText(ModemAccessAnalyzer.Analyze(Security(Out("NVR Out", "ALLOW", 50, Macs(HardwareMac), Any))).Single()).Should().BeEmpty();
    }

    [Fact]
    public void BlockedPorts_AreLeftOut()
    {
        Run([new(Modem, "Dish")], Out("Block Modem", "BLOCK", 100, Any, Ips(Modem))).Should().BeEmpty();
        Run([new(Modem, "Dish")], Out("Block Private", "BLOCK", 100, Nets("n-iot", "n-guest"), Ips("192.168.0.0/16"))).Should().BeEmpty();
        Run([new(Modem, "Dish")], Out("Block Web", "BLOCK", 100, Any, Ips(Modem).With(Ports("80,443")), """{"protocol":"tcp"}"""))
            .Should().ContainSingle().Which.Message.Should().EndWith("on TCP 22.");
        Run([new(Modem, "Dish", 9200)], Out("Block Management", "BLOCK", 100, Any, Ips(Modem).With(Ports("22,80,443,9200")), """{"protocol":"tcp"}"""))
            .Should().BeEmpty("a block on the management ports is enough");
        Run([new(Modem, "Dish", 9200), new(Modem, null, 5510)],
                Out("Block Management", "BLOCK", 100, Any, Ips(Modem).With(Ports("22,80,443,9200")), """{"protocol":"tcp"}"""))
            .Should().ContainSingle().Which.Message.Should().Contain("Dish (192.168.100.1)").And.EndWith("on TCP 5510.", "this device answers on it");
        Run([new(Modem, "Dish")], Out("Device Allow", "ALLOW", 50, Ips("192.168.20.9"), Any), Out("Block Modem", "BLOCK", 100, Any, Ips(Modem)))
            .Should().BeEmpty("one device is not the network");
    }

    private static readonly KnownClient Recorder = new() { Mac = HardwareMac, Name = "NVR", NetworkId = "n-sec", Ip = "192.168.40.5" };

    /// <summary>A Security network with Internet Access off, which one recorder leaves through its own policy.</summary>
    private static ModemAccessAnalyzer.Inputs Security(params string[] policies)
    {
        NetworkInfo[] networks = [Lan, Network("n-sec", "Cameras", "192.168.40.0/24", NetworkPurpose.Security, internet: false)];
        var rules = Parse([.. policies, Default]);
        return new()
        {
            Rules = rules,
            Networks = networks,
            ExternalZoneId = External,
            Modems = [new(Modem, "Dish")],
            Clients = Clients(Recorder),
            ZoneNames = ZoneNames,
            IncompleteBlocks = IncompleteBlockAnalyzer.Analyze(new() { Rules = rules, Networks = networks, ExternalZoneId = External, Clients = Clients(Recorder) }),
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADevicesOwnInternetAllow_IsAFinding_WithNoBlockAnywhere(bool byMac)
    {
        var issue = ModemAccessAnalyzer.Analyze(Security(Out("NVR Out", "ALLOW", 50, byMac ? Macs(HardwareMac) : Ips("192.168.40.5"), Any)))
            .Should().ContainSingle().Subject;

        issue.Message.Should().StartWith("Allow policy \"NVR Out\" lets NVR").And.Contain("on Cameras (Security) reach the management of Dish (192.168.100.1) on TCP 22,");
        issue.RecommendedAction.Should().StartWith("Block all traffic to 192.168.100.1").And.Contain("from Cameras");
    }

    [Fact]
    public void ADevicesAllow_IsFine_WhenItCannotReachTheModem()
    {
        var allow = Out("NVR Out", "ALLOW", 50, Macs(HardwareMac), Any);
        ModemAccessAnalyzer.Analyze(Security()).Should().BeEmpty();
        ModemAccessAnalyzer.Analyze(Security(Out("Block Modem", "BLOCK", 40, Any, Ips(Modem)), allow)).Should().BeEmpty("the block comes first");
        ModemAccessAnalyzer.Analyze(Security(Out("NVR Block", "BLOCK", 40, Macs(HardwareMac), Ips(Modem)), allow)).Should().BeEmpty();
        ModemAccessAnalyzer.Analyze(Security(Out("To Modem", "ALLOW", 50, Macs(HardwareMac), Ips(Modem)))).Should().BeEmpty("naming the modem is deliberate");
        ModemAccessAnalyzer.Analyze(Security(Out("Unknown Out", "ALLOW", 50, Macs(PrivateMac), Any))).Should().BeEmpty("its network is not known");
    }

    [Fact]
    public void ADevicesAllow_AboveABlockOnThePortsOnly_IsAFinding()
    {
        var ports = Out("Block Ports", "BLOCK", 100, Any, Ips(Modem).With(Ports("22,80,443")), """{"protocol":"tcp"}""");
        ModemAccessAnalyzer.Analyze(Security(Out("NVR Out", "ALLOW", 50, Macs(HardwareMac), Any), ports)).Should().ContainSingle();
    }

    [Fact]
    public void ADevicesAllow_AnIncompleteBlockAlreadyNames_IsNotReportedTwice()
    {
        var site = Security(Out("NVR Out", "ALLOW", 50, Macs(HardwareMac), Any), Out("Block Modem", "BLOCK", 100, Any, Ips("192.168.100.0/24")));

        site.IncompleteBlocks.Should().ContainSingle();
        ModemAccessAnalyzer.Analyze(site).Should().BeEmpty();
        ModemAccessAnalyzer.Exposures(site).Should().ContainSingle("the fix still has to go above that policy").Which.DeviceOpen.Should().ContainSingle();
    }

    [Fact]
    public void ADeviceOnAnOpenNetwork_AddsNothingToTheMessage()
    {
        var iot = Recorder with { NetworkId = "n-iot", Ip = "192.168.20.5" };
        var issue = ModemAccessAnalyzer.Analyze(new()
        {
            Rules = Parse(Out("TV Out", "ALLOW", 50, Macs(HardwareMac), Any), Default),
            Networks = [Lan, Iot],
            ExternalZoneId = External,
            Modems = [new(Modem, "Dish")],
            Clients = Clients(iot),
        }).Should().ContainSingle().Subject;

        issue.Message.Should().StartWith("The firewall lets IoT").And.NotContain("TV Out");
    }

    [Fact]
    public void AFoundDevice_IsNotCalledAModem_UnlessMonitoringNamesIt()
    {
        Run([new("192.168.18.1", null, Found: true)]).Should().ContainSingle().Which.Message.Should().Contain("a device that answers at 192.168.18.1");
        Run([new("192.168.18.1", null)]).Should().ContainSingle().Which.Message.Should().Contain("the modem or ONT at 192.168.18.1");
        Run([new("192.168.1.1", null, Found: true)]).Should().BeEmpty("it is on the LAN");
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
