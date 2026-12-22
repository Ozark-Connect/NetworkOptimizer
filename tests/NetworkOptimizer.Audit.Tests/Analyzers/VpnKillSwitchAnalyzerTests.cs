using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Audit;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.Audit.Tests.Analyzers;

public class VpnKillSwitchAnalyzerTests
{
    private const string Internal = "z-int";
    private const string External = "z-ext";
    private const string Lan = "n-lan";
    private const string Iot = "n-iot";
    private const string Fiber = "n-wan1";
    private const string Starlink = "n-wan2";
    private const string Vpn = "n-vpn";
    private const string LaptopMac = "aa:bb:cc:dd:ee:ff";

    // rest/networkconf: WANs and VPN clients share the External zone, as zone-based firewall places them.
    private const string NetworkConfigJson = """
        [
          {"_id":"n-lan","name":"Default","purpose":"corporate","firewall_zone_id":"z-int","ip_subnet":"192.0.2.1/24"},
          {"_id":"n-iot","name":"IoT","purpose":"corporate","firewall_zone_id":"z-int","ip_subnet":"198.51.100.1/24"},
          {"_id":"n-wan1","name":"Fiber","purpose":"wan","wan_networkgroup":"WAN","firewall_zone_id":"z-ext","wan_type_v6":"dhcpv6"},
          {"_id":"n-wan2","name":"Starlink","purpose":"wan","wan_networkgroup":"WAN2","firewall_zone_id":"z-ext"},
          {"_id":"n-vpn","name":"VPN","purpose":"vpn-client","vpn_type":"wireguard-client","firewall_zone_id":"z-ext"}
        ]
        """;

    private static readonly List<NetworkInfo> InternalNetworks =
    [
        new() { Id = Lan, Name = "Default", VlanId = 1, FirewallZoneId = Internal, Subnet = "192.0.2.0/24", HasIpv6 = true },
        new() { Id = Iot, Name = "IoT", VlanId = 20, FirewallZoneId = Internal, Subnet = "198.51.100.0/24" },
    ];

    // The predefined default that lets every internal device out to the External zone.
    private const string DefaultAllow = """
        {"_id":"p-default","name":"Allow All Traffic","action":"ALLOW","enabled":true,"index":30000,"predefined":true,
         "protocol":"all","ip_version":"BOTH","connection_state_type":"ALL","schedule":{"mode":"ALWAYS"},
         "source":{"matching_target":"ANY","zone_id":"z-int","port_matching_type":"ANY"},
         "destination":{"matching_target":"ANY","zone_id":"z-ext","port_matching_type":"ANY"}}
        """;

    /// <summary>A Block to WAN networks in the External zone, in the shape Network 11.2.50 stores (Network 11.0.103+).</summary>
    private static string BlockToWans(string[] wans, string source = """{"matching_target":"ANY","zone_id":"z-int","port_matching_type":"ANY"}""",
        string protocol = "all", string ipVersion = "BOTH", int index = 10000) => $$$"""
        {"_id":"p-block-{{{index}}}","name":"VPN Only","action":"BLOCK","enabled":true,"index":{{{index}}},"predefined":false,
         "protocol":"{{{protocol}}}","ip_version":"{{{ipVersion}}}","connection_state_type":"ALL","schedule":{"mode":"ALWAYS"},
         "source":{{{source}}},
         "destination":{"matching_target":"NETWORK","matching_target_type":"SPECIFIC","match_opposite_networks":false,
           "network_ids":[{{{string.Join(",", wans.Select(w => $"\"{w}\""))}}}],"zone_id":"z-ext","port_matching_type":"ANY"}}
        """;

    private static string Route(string target = """{"type":"NETWORK","network_id":"n-lan"}""", bool killSwitch = true,
        string networkId = Vpn, string matching = "INTERNET", string ipAddresses = "[]") => $$"""
        {"_id":"r1","description":"Laptop VPN","enabled":true,"kill_switch_enabled":{{(killSwitch ? "true" : "false")}},
         "matching_target":"{{matching}}","network_id":"{{networkId}}","ip_addresses":{{ipAddresses}},
         "target_devices":[{{target}}]}
        """;

    private static List<AuditIssue> Run(string route, params string[] policies) => Run(route, policies, version: "11.2.50");

    private static List<AuditIssue> Run(string route, string[] policies, string? version, string? externalZone = External,
        Dictionary<string, (string, string?)>? clients = null, bool withDefaults = true,
        IReadOnlySet<string>? liveWanGroups = null, string? networkConfigs = null)
    {
        var parser = new FirewallRuleParser(NullLogger<FirewallRuleParser>.Instance);
        using var doc = JsonDocument.Parse($"[{string.Join(",", withDefaults ? policies.Append(DefaultAllow) : policies)}]");
        return VpnKillSwitchAnalyzer.Analyze(new VpnKillSwitchAnalyzer.Inputs
        {
            Routes = JsonSerializer.Deserialize<List<UniFiTrafficRouteResponse>>($"[{route}]"),
            NetworkConfigs = JsonSerializer.Deserialize<List<UniFiNetworkConfig>>(networkConfigs ?? NetworkConfigJson),
            Networks = InternalNetworks,
            Rules = parser.ExtractFirewallPolicies(doc.RootElement.Clone()),
            ExternalZoneId = externalZone,
            ClientsByMac = clients ?? new Dictionary<string, (string, string?)>
            {
                [LaptopMac] = (Lan, "192.0.2.50"),
            },
            ZoneNames = new Dictionary<string, string> { [Internal] = "Internal", [External] = "External" },
            NetworkApplicationVersion = version,
            LiveWanGroups = liveWanGroups,
        });
    }

    [Fact]
    public void KillSwitchRoute_WithNoBlockPolicy_IsOneIssueNamingEveryWan()
    {
        var issue = Run(Route()).Should().ContainSingle().Subject;

        issue.Type.Should().Be(IssueTypes.VpnKillSwitchLeak);
        issue.Severity.Should().Be(AuditSeverity.Recommended);
        issue.Message.Should().Contain("\"Laptop VPN\"").And.Contain("VPN").And.Contain("Fiber, Starlink").And.Contain("no Block policy");
        ((List<string>)issue.Metadata!["wans"]).Should().Equal("Fiber", "Starlink");
        issue.RecommendedAction.Should().StartWith("Add a Block policy from Source Zone Internal, Source Default,").And.Contain("Destination Network Fiber, Starlink");
    }

    [Fact]
    public void BlockNamingEveryWan_ProtectsTheRoute()
    {
        Run(Route(), BlockToWans([Fiber, Starlink])).Should().BeEmpty();
    }

    [Fact]
    public void BlockMissingAWan_FlagsOnlyThatWan()
    {
        // A WAN added after the policy was written is the hole this check finds.
        var issue = Run(Route(), BlockToWans([Fiber])).Should().ContainSingle().Subject;

        ((List<string>)issue.Metadata!["wans"]).Should().Equal("Starlink");
    }

    [Fact]
    public void BlockToEveryExternalDestination_ProtectsTheRoute()
    {
        var blockAll = BlockToWans([Fiber]).Replace("\"matching_target\":\"NETWORK\"", "\"matching_target\":\"ANY\"");

        Run(Route(), blockAll).Should().BeEmpty();
    }

    private const string SingleWanBlock = """
        {"_id":"p-5g","name":"Block Non-Permitted Networks Out WAN 5G","action":"BLOCK","enabled":true,"index":30001,"predefined":true,
         "protocol":"all","ip_version":"BOTH","connection_state_type":"ALL",
         "source":{"matching_target":"ANY","zone_id":"z-int","port_matching_type":"ANY"},
         "destination":{"matching_target":"ANY","zone_id":"z-ext","port_matching_type":"ANY"}}
        """;

    private static string Cellular(params string[] wans) => wans.Aggregate(NetworkConfigJson, (json, wan) =>
        json.Replace($"\"_id\":\"{wan}\"", $"\"_id\":\"{wan}\",\"lan_tunnel_wan_device\":\"aa:bb:cc:00:00:01\""));

    private static List<AuditIssue> RunSingleWan(string networkConfigs, params string[] policies) =>
        Run(Route(), [.. policies, SingleWanBlock.Replace("30001", "20000")], "11.2.50", networkConfigs: networkConfigs);

    [Fact]
    public void ABlockOnTheCellularWan_ProtectsThatWanOnly()
    {
        var issue = RunSingleWan(Cellular(Starlink)).Should().ContainSingle().Subject;

        ((List<string>)issue.Metadata!["wans"]).Should().Equal("Fiber");
    }

    [Fact]
    public void ABlockOnTheCellularWan_WithAPolicyForTheOthers_ProtectsTheRoute() =>
        RunSingleWan(Cellular(Starlink), BlockToWans([Fiber])).Should().BeEmpty();

    [Fact]
    public void ABlockOnTheCellularWan_BesideAFullBlock_ProtectsTheRoute() =>
        RunSingleWan(Cellular(Starlink), BlockToWans([Fiber, Starlink])).Should().BeEmpty();

    [Fact]
    public void WithTwoCellularWans_WhichOneIsBlockedIsUnknown_SoNeitherIsReported() =>
        RunSingleWan(Cellular(Fiber, Starlink)).Should().BeEmpty();

    [Fact]
    public void BlockNamingOnlyTheVpn_DoesNotProtect()
    {
        Run(Route(), BlockToWans([Vpn])).Should().ContainSingle();
    }

    [Fact]
    public void CustomAllowAboveTheBlock_IsNamedAsTheLeak()
    {
        const string ntp = """
            {"_id":"p-ntp","name":"Allow NTP","action":"ALLOW","enabled":true,"index":9000,"predefined":false,
             "protocol":"udp","ip_version":"BOTH","connection_state_type":"ALL","schedule":{"mode":"ALWAYS"},
             "source":{"matching_target":"ANY","zone_id":"z-int","port_matching_type":"ANY"},
             "destination":{"matching_target":"ANY","zone_id":"z-ext","port_matching_type":"SPECIFIC","port":"123"}}
            """;

        var issue = Run(Route(), BlockToWans([Fiber, Starlink]), ntp).Should().ContainSingle().Subject;

        issue.Message.Should().Contain("Allow policy \"Allow NTP\"");
        issue.Metadata!["allowed_by"].Should().Be("Allow NTP");
    }

    [Fact]
    public void AllowToAPrivateSubnet_IsNotNamedAsTheLeak()
    {
        // An Allow to a remote VPN subnet sits above the default but never carries internet traffic out a WAN.
        const string vpnSubnet = """
            {"_id":"p-vpc","name":"Allow VPC Access","action":"ALLOW","enabled":true,"index":9000,"predefined":false,
             "protocol":"all","ip_version":"IPV4","connection_state_type":"ALL","schedule":{"mode":"ALWAYS"},
             "source":{"matching_target":"ANY","zone_id":"z-int","port_matching_type":"ANY"},
             "destination":{"matching_target":"IP","ips":["10.110.0.0/16"],"zone_id":"z-ext","port_matching_type":"ANY"}}
            """;

        var issue = Run(Route(), vpnSubnet).Should().ContainSingle().Subject;

        issue.Message.Should().Contain("no Block policy");
        Run(Route(), BlockToWans([Fiber, Starlink]), vpnSubnet).Should().BeEmpty();
    }

    [Fact]
    public void BlockOnOneProtocol_DoesNotProtect()
    {
        Run(Route(), BlockToWans([Fiber, Starlink], protocol: "tcp")).Should().ContainSingle();
    }

    [Fact]
    public void BlockOnIpv4Only_LeaksOverIpv6OnTheWanThatHasIt()
    {
        var issue = Run(Route(), BlockToWans([Fiber, Starlink], ipVersion: "IPV4")).Should().ContainSingle().Subject;

        ((List<string>)issue.Metadata!["wans"]).Should().Equal("Fiber");
        issue.Message.Should().Contain("over IPv6");
        IpFamilyText.IsIpv6Only(issue.Metadata).Should().BeTrue();
    }

    [Fact]
    public void PausedVpnClient_IsStillChecked()
    {
        var parser = new FirewallRuleParser(NullLogger<FirewallRuleParser>.Instance);
        using var doc = JsonDocument.Parse($"[{DefaultAllow}]");
        var issues = VpnKillSwitchAnalyzer.Analyze(new VpnKillSwitchAnalyzer.Inputs
        {
            Routes = JsonSerializer.Deserialize<List<UniFiTrafficRouteResponse>>($"[{Route()}]"),
            NetworkConfigs = JsonSerializer.Deserialize<List<UniFiNetworkConfig>>(
                NetworkConfigJson.Replace("\"purpose\":\"vpn-client\"", "\"purpose\":\"vpn-client\",\"enabled\":false")),
            Networks = InternalNetworks,
            Rules = parser.ExtractFirewallPolicies(doc.RootElement.Clone()),
            ExternalZoneId = External,
        });

        issues.Should().ContainSingle();
    }

    [Fact]
    public void NetworkWithoutIpv6_IsNotFlaggedOverIpv6()
    {
        var iot = """{"type":"NETWORK","network_id":"n-iot"}""";

        Run(Route(iot), BlockToWans([Fiber, Starlink], ipVersion: "IPV4")).Should().BeEmpty();
    }

    [Fact]
    public void NoDecidingPolicy_CannotBeJudged()
    {
        Run(Route(), [], "11.2.50", withDefaults: false).Should().BeEmpty();
    }

    [Fact]
    public void IpRouteToOneHost_IsProtectedByABlockOnItsSubnet()
    {
        const string oneHost = """[{"ip_or_subnet":"203.0.113.7","ip_version":"v4","ports":[],"port_ranges":[]}]""";
        var blockSubnet = BlockToWans([Fiber]).Replace("\"matching_target\":\"NETWORK\"", "\"matching_target\":\"IP\",\"ips\":[\"203.0.113.0/24\"]");

        Run(Route(matching: "IP", ipAddresses: oneHost), blockSubnet).Should().BeEmpty();
    }

    [Fact]
    public void AllowOnOneWan_WithTheDefaultOnAnother_NamesNoAllow()
    {
        // The custom Allow lets traffic out by Fiber only; Starlink leaks by the predefined default.
        const string ntpFiber = """
            {"_id":"p-ntp","name":"Allow NTP","action":"ALLOW","enabled":true,"index":9000,"predefined":false,
             "protocol":"udp","ip_version":"BOTH","connection_state_type":"ALL","schedule":{"mode":"ALWAYS"},
             "source":{"matching_target":"ANY","zone_id":"z-int","port_matching_type":"ANY"},
             "destination":{"matching_target":"NETWORK","network_ids":["n-wan1"],"zone_id":"z-ext","port_matching_type":"SPECIFIC","port":"123"}}
            """;

        var issue = Run(Route(), BlockToWans([Fiber]), ntpFiber).Should().ContainSingle().Subject;

        ((List<string>)issue.Metadata!["wans"]).Should().Equal("Fiber", "Starlink");
        issue.Message.Should().Contain("no Block policy");
    }

    [Fact]
    public void ClientRoute_IsProtectedByABlockOnItsNetwork()
    {
        var client = $$"""{"type":"CLIENT","client_mac":"{{LaptopMac}}"}""";
        var blockLan = BlockToWans([Fiber, Starlink],
            source: """{"matching_target":"NETWORK","network_ids":["n-lan"],"zone_id":"z-int","port_matching_type":"ANY"}""");

        Run(Route(client), blockLan).Should().BeEmpty();
    }

    [Fact]
    public void WanWithNoGatewayInterface_IsNotChecked()
    {
        // UniFi Network keeps a default WAN2 profile on gateways with nothing assigned to it.
        var onlyWan1 = new HashSet<string>(["WAN"], StringComparer.OrdinalIgnoreCase);

        var issue = Run(Route(), [], "11.2.50", liveWanGroups: onlyWan1).Should().ContainSingle().Subject;

        ((List<string>)issue.Metadata!["wans"]).Should().Equal("Fiber");
        Run(Route(), [BlockToWans([Fiber])], "11.2.50", liveWanGroups: onlyWan1).Should().BeEmpty();
    }

    [Fact]
    public void KillSwitchOff_IsNotChecked()
    {
        Run(Route(killSwitch: false)).Should().BeEmpty();
    }

    [Fact]
    public void RouteToAWan_IsNotChecked()
    {
        Run(Route(networkId: Starlink)).Should().BeEmpty();
    }

    [Fact]
    public void IpRouteToPrivateAddressesOnly_IsNotChecked()
    {
        const string remoteSite = """[{"ip_or_subnet":"10.69.0.0/16","ip_version":"v4","ports":[],"port_ranges":[]}]""";

        Run(Route(matching: "IP", ipAddresses: remoteSite)).Should().BeEmpty();
    }

    [Fact]
    public void IpRouteToPublicAddresses_IsProtectedByABlockOnThoseAddresses()
    {
        const string publicHost = """[{"ip_or_subnet":"203.0.113.0/24","ip_version":"v4","ports":[],"port_ranges":[]}]""";
        var blockHost = BlockToWans([Fiber]).Replace("\"matching_target\":\"NETWORK\"", "\"matching_target\":\"IP\",\"ips\":[\"203.0.113.0/24\"]");

        Run(Route(matching: "IP", ipAddresses: publicHost)).Should().ContainSingle();
        Run(Route(matching: "IP", ipAddresses: publicHost), blockHost).Should().BeEmpty();
    }

    [Fact]
    public void IpRouteWithRanges_IsCoveredByABlockOnTheRange()
    {
        static string RouteTo(string ranges) => Route(matching: "IP").Replace("\"ip_addresses\":[]", "\"ip_addresses\":[],\"ip_ranges\":" + ranges);
        static string BlockIps(string ips) => BlockToWans([Fiber]).Replace("\"matching_target\":\"NETWORK\"", "\"matching_target\":\"IP\",\"ips\":" + ips);
        var publicRange = RouteTo("""[{"ip_start":"203.0.113.10","ip_stop":"203.0.113.50","ip_version":"v4"}]""");

        Run(publicRange).Should().ContainSingle();
        Run(publicRange, BlockToWans([Fiber, Starlink])).Should().BeEmpty();
        Run(publicRange, BlockIps("""["203.0.113.0/24"]""")).Should().BeEmpty();
        Run(publicRange, BlockIps("""["203.0.113.10-203.0.113.50"]""")).Should().BeEmpty();
        Run(publicRange, BlockIps("""["203.0.113.0/27"]""")).Should().ContainSingle("the Block stops at .31 and the range runs to .50");
        Run(RouteTo("""[{"ip_start":"10.1.0.1","ip_stop":"10.1.0.50","ip_version":"v4"}]""")).Should().BeEmpty("a private range never leaves by a WAN");
    }

    [Fact]
    public void ClientRoute_IsProtectedByABlockOnThatClient()
    {
        var client = $$"""{"type":"CLIENT","client_mac":"{{LaptopMac}}"}""";
        var blockClient = BlockToWans([Fiber, Starlink],
            source: $$"""{"matching_target":"CLIENT","client_macs":["{{LaptopMac}}"],"zone_id":"z-int","port_matching_type":"ANY"}""");

        Run(Route(client)).Should().ContainSingle();
        Run(Route(client), blockClient).Should().BeEmpty();
    }

    [Fact]
    public void ClientNeverSeen_CannotBeJudged()
    {
        var client = """{"type":"CLIENT","client_mac":"00:11:22:33:44:55"}""";

        Run(Route(client)).Should().BeEmpty();
    }

    [Fact]
    public void AllClientsRoute_NeedsABlockCoveringEveryNetwork()
    {
        var all = """{"type":"ALL_CLIENTS"}""";
        var lanOnly = BlockToWans([Fiber, Starlink],
            source: """{"matching_target":"NETWORK","network_ids":["n-lan"],"zone_id":"z-int","port_matching_type":"ANY"}""");

        Run(Route(all), lanOnly).Should().ContainSingle();
        Run(Route(all), BlockToWans([Fiber, Starlink])).Should().BeEmpty();
    }

    [Theory]
    [InlineData("11.0.94", true)]
    [InlineData("11.0.103", false)]
    [InlineData(null, false)]
    public void ConsoleBefore11_0_103_IsToldToUpdateFirst(string? version, bool update)
    {
        var issue = Run(Route(), [], version).Should().ContainSingle().Subject;

        if (update) issue.RecommendedAction.Should().StartWith("Update UniFi Network to 11.0.103 or later");
        else issue.RecommendedAction.Should().StartWith("Add a Block policy");
    }

    [Fact]
    public void LegacyFirewall_IsNotChecked()
    {
        Run(Route(), [], "11.2.50", externalZone: FirewallRuleParser.LegacyExternalZoneId).Should().BeEmpty();
    }
}
