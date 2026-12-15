using System.Text.Json;
using FluentAssertions;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.Audit.Tests.Analyzers;

/// <summary>
/// CyberSecure Intrusion Prevention: the ips setting (shapes from captured rest/setting responses) and the gateway's
/// Suricata state (shapes from the gateway IPS section read on four gateways).
/// </summary>
public class IntrusionPreventionAnalyzerTests
{
    private const string Home = "net-home";
    private const string Iot = "net-iot";
    private const string Guest = "net-guest";
    private const string Mgmt = "net-mgmt";
    private const string Cameras = "net-cameras";
    private const string Servers = "net-servers";

    private static readonly IntrusionPreventionGateway CapableGateway = new("Gateway", "UXGA6AA", ReportsSuricata: true, MemoryBytes: null);

    #region Setting

    [Fact]
    public void ReadSetting_TurnedOff_ModeDisabledAndNoNetworks()
    {
        var setting = IntrusionPreventionAnalyzer.ReadSetting(Settings("""{"key":"ips","ips_mode":"disabled","advanced_filtering_preference":"disabled","enabled_categories":[]}"""));

        setting.Should().NotBeNull();
        setting!.IsOff.Should().BeTrue();
        setting.EnabledNetworks.Should().BeEmpty();
    }

    [Fact]
    public void ReadSetting_NoIpsKey_Null()
    {
        IntrusionPreventionAnalyzer.ReadSetting(Settings("""{"key":"mgmt","direct_connect_enabled":false}""")).Should().BeNull();
    }

    [Fact]
    public void ReadSetting_NoMode_Null()
    {
        IntrusionPreventionAnalyzer.ReadSetting(Settings("""{"key":"ips","enabled_categories":[]}""")).Should().BeNull();
    }

    [Fact]
    public void NoSetting_NoFinding()
    {
        IntrusionPreventionAnalyzer.Analyze(null, CapableGateway, Networks(), Configs(), null).Should().BeEmpty();
    }

    [Fact]
    public void NoGateway_NoFinding()
    {
        IntrusionPreventionAnalyzer.Analyze(Setting("disabled"), null, Networks(), Configs(), null).Should().BeEmpty();
    }

    [Fact]
    public void Off_OnCapableGateway_RecommendedOffFinding()
    {
        var issue = Analyze(Setting("disabled")).Should().ContainSingle().Subject;

        issue.Type.Should().Be(IssueTypes.IpsOff);
        issue.Severity.Should().Be(AuditSeverity.Recommended);
        issue.ScoreImpact.Should().Be(7);
        issue.Message.Should().Be("Intrusion Prevention is off, so the gateway does not inspect traffic for known attacks, malware, or command-and-control connections.");
        issue.RecommendedAction.Should().StartWith("Turn on Intrusion Prevention in Settings - CyberSecure, with Detection Mode set to Notify and Block.");
    }

    [Fact]
    public void Off_GatewayReportsNoSuricata_NoFinding()
    {
        // Firmware before 5.1.21, and UniFi Express, which has no Intrusion Prevention.
        var gateway = CapableGateway with { ReportsSuricata = false };

        IntrusionPreventionAnalyzer.Analyze(Setting("disabled"), gateway, Networks(), Configs(), null).Should().BeEmpty();
    }

    [Fact]
    public void OnWithNoNetworks_ReadsAsOff()
    {
        Analyze(Setting("ips")).Should().ContainSingle().Which.Type.Should().Be(IssueTypes.IpsOff);
    }

    [Fact]
    public void UnknownMode_NoFinding()
    {
        Analyze(Setting("someFutureMode", Home, Iot)).Should().BeEmpty();
    }

    [Fact]
    public void NotifyAndBlock_AllUserNetworksSelected_NoFinding()
    {
        Analyze(Setting("ips", Home, Iot, Guest, Servers)).Should().BeEmpty();
    }

    [Fact]
    public void IpsInline_TreatedAsNotifyAndBlock()
    {
        Analyze(Setting("ipsInline", Home, Iot, Guest, Servers)).Should().BeEmpty();
    }

    [Fact]
    public void Notify_InformationalNotifyOnlyFinding()
    {
        var issue = Analyze(Setting("ids", Home, Iot, Guest, Servers)).Should().ContainSingle().Subject;

        issue.Type.Should().Be(IssueTypes.IpsNotifyOnly);
        issue.Severity.Should().Be(AuditSeverity.Informational);
        issue.ScoreImpact.Should().Be(2);
        issue.Message.Should().Be("Detection Mode is set to Notify, so the gateway detects known attacks but does not block them.");
    }

    #endregion

    #region Network Excluded

    [Fact]
    public void ExcludedUserAndIotNetworks_OneFindingEach()
    {
        var issues = Analyze(Setting("ips", Home, Servers));

        issues.Should().HaveCount(2).And.OnlyContain(i => i.Type == IssueTypes.IpsNetworkExcluded);
        issues.Select(i => i.CurrentNetwork).Should().BeEquivalentTo("IoT", "Guest");
        var iot = issues.Single(i => i.CurrentNetwork == "IoT");
        iot.Severity.Should().Be(AuditSeverity.Recommended);
        iot.ScoreImpact.Should().Be(4);
        iot.Message.Should().Be("IoT is not in Intrusion Prevention's Selected Networks, so the gateway does not inspect its traffic for known attacks.");
        iot.RecommendedAction.Should().Be("Add IoT to Selected Networks in Settings - CyberSecure. If it is left out on purpose, such as a honeypot or test network, Acknowledge this finding.");
        iot.Metadata![IntrusionPreventionAnalyzer.NetworkIdKey].Should().Be(Iot);
    }

    [Fact]
    public void ExcludedServerNetwork_Flagged()
    {
        Analyze(Setting("ips", Home, Iot, Guest)).Should().ContainSingle().Which.CurrentNetwork.Should().Be("Servers");
    }

    [Theory]
    [InlineData(NetworkPurpose.Gaming)]
    [InlineData(NetworkPurpose.Media)]
    [InlineData(NetworkPurpose.Printer)]
    [InlineData(NetworkPurpose.Dmz)]
    [InlineData(NetworkPurpose.Unknown)]
    [InlineData(NetworkPurpose.ManagementAccess)]
    public void ExcludedClientAndServerPurposes_Flagged(NetworkPurpose purpose)
    {
        var networks = new List<NetworkInfo> { Network(Home, "Home", 1, NetworkPurpose.Home), Network("net-x", "Extra", 70, purpose) };
        var configs = new List<UniFiNetworkConfig> { Config(Home, null), Config("net-x", 70) };

        IntrusionPreventionAnalyzer.Analyze(Setting("ips", Home), CapableGateway, networks, configs, null)
            .Should().ContainSingle().Which.CurrentNetwork.Should().Be("Extra");
    }
    [Fact]
    public void ExcludedManagementAndSecurityNetworks_NotFlagged()
    {
        // Management is held to UniFi's services by the firewall findings; Security seldom reaches the internet.
        Analyze(Setting("ips", Home, Iot, Guest, Servers)).Should().BeEmpty();
    }

    [Fact]
    public void Notify_ReportsExcludedNetworksToo()
    {
        Analyze(Setting("ids", Home)).Select(i => i.Type).Should().BeEquivalentTo(
            [IssueTypes.IpsNotifyOnly, IssueTypes.IpsNetworkExcluded, IssueTypes.IpsNetworkExcluded, IssueTypes.IpsNetworkExcluded]);
    }

    [Fact]
    public void AtModelCap_NoExcludedFinding()
    {
        // A UDR7 caps Selected Networks at 5 with a subscription; the UI lets no sixth be added.
        var gateway = CapableGateway with { Model = "UDMA67A" };
        var setting = Setting("ips", Home, Servers, Mgmt, Cameras, "net-other");

        IntrusionPreventionAnalyzer.Analyze(setting, gateway, Networks(), Configs(), null).Should().BeEmpty();
    }

    [Fact]
    public void BelowModelCap_ExcludedFindings()
    {
        var gateway = CapableGateway with { Model = "UDMENT" };

        IntrusionPreventionAnalyzer.Analyze(Setting("ips", Home, Servers, Mgmt, Cameras, "net-other"), gateway, Networks(), Configs(), null)
            .Should().HaveCount(2);
    }

    [Theory]
    [InlineData("UXGA6AA", null, 5)]
    [InlineData("UDMA67A", null, 5)]
    [InlineData("UDMENT", null, 25)]
    [InlineData("UDMENT", 68_719_476_736L, 64)]
    [InlineData("UXGENT", null, 25)]
    [InlineData("UDMEA4B", null, 64)]
    [InlineData(null, null, 5)]
    public void HardCap_MatchesUniFiDeviceDatabase(string? model, long? memory, int cap)
    {
        IpsNetworkLimits.HardCap(model, memory).Should().Be(cap);
    }

    [Fact]
    public void SwitchRoutedVlanOnlyDisabledAndInterVlanNetworks_NeverFlagged()
    {
        var networks = new List<NetworkInfo>
        {
            Network(Home, "Home", 1, NetworkPurpose.Home),
            Network("net-l3", "L3 IoT", 50, NetworkPurpose.IoT),
            Network("net-vlanonly", "Tagged", 60, NetworkPurpose.Corporate),
            Network("net-off", "Old", 70, NetworkPurpose.Corporate),
            Network("net-ivr", "Inter-VLAN", 4040, NetworkPurpose.Corporate),
            Network("net-sdwan", "Underlay", 80, NetworkPurpose.Corporate),
        };
        var configs = new List<UniFiNetworkConfig>
        {
            Config(Home, null),
            Config("net-l3", 50, gatewayType: "switch"),
            Config("net-vlanonly", 60, purpose: "vlan-only"),
            Config("net-off", 70, enabled: false),
            Config("net-ivr", 4040),
            Config("net-sdwan", 80, sdwan: true),
        };

        IntrusionPreventionAnalyzer.Analyze(Setting("ips", Home), CapableGateway, networks, configs, null).Should().BeEmpty();
    }

    #endregion

    #region Gateway

    [Fact]
    public void Gateway_RunningAndInspectingSelected_NoFinding()
    {
        Analyze(Setting("ips", Home, Iot, Guest, Servers), State()).Should().BeEmpty();
    }

    [Fact]
    public void Gateway_ProcessListNotRead_NoGatewayFinding()
    {
        Analyze(Setting("ips", Home, Iot, Guest, Servers), State() with { ProcessListRead = false, SuricataPids = [] }).Should().BeEmpty();
    }

    [Fact]
    public void Gateway_NoSuricata_NotRunningOnly()
    {
        var issue = Analyze(Setting("ips", Home, Iot, Guest, Servers), State() with { SuricataPids = [] }).Should().ContainSingle().Subject;

        issue.Type.Should().Be(IssueTypes.IpsNotRunning);
        issue.ScoreImpact.Should().Be(7);
        issue.Message.Should().Be("Intrusion Prevention is on in Settings - CyberSecure, but not running on Gateway, so no traffic is inspected.");
        issue.DeviceName.Should().Be("Gateway");
    }

    [Fact]
    public void Gateway_Off_NoNotRunningFinding()
    {
        Analyze(Setting("disabled"), State() with { SuricataPids = [] }).Should().ContainSingle().Which.Type.Should().Be(IssueTypes.IpsOff);
    }

    [Fact]
    public void Gateway_SelectedBridgeMissingFromIfaceYaml_NotInspected()
    {
        var state = State() with { InspectedInterfaces = ["br0", "br20", "br40", "br60"] };

        var issue = Analyze(Setting("ips", Home, Iot, Guest, Servers), state).Should().ContainSingle().Subject;

        issue.Type.Should().Be(IssueTypes.IpsNetworkNotInspected);
        issue.CurrentNetwork.Should().Be("Guest");
        issue.ScoreImpact.Should().Be(4);
        issue.Message.Should().Be("Guest is in Intrusion Prevention's Selected Networks, but Gateway does not inspect its traffic.");
    }

    [Fact]
    public void Gateway_SelectedManagementNotInspected_StillReported()
    {
        // Not Inspected reports UniFi not honoring the user's own choice, whatever the network's purpose.
        var state = State() with { InspectedInterfaces = ["br0", "br20", "br30", "br60"] };

        Analyze(Setting("ips", Home, Iot, Guest, Servers, Mgmt), state).Should().ContainSingle()
            .Which.CurrentNetwork.Should().Be("Management");
    }

    [Fact]
    public void Gateway_BridgeAbsent_NoNotInspectedFinding()
    {
        // No br30 on the gateway: the network-to-bridge mapping is unknown there, not a fault.
        var state = State() with { InspectedInterfaces = ["br0", "br20", "br40"], Bridges = ["br0", "br20", "br40"] };

        Analyze(Setting("ips", Home, Iot, Guest, Servers), state).Should().BeEmpty();
    }

    [Fact]
    public void Gateway_IfaceYamlAbsent_NoNotInspectedFinding()
    {
        Analyze(Setting("ips", Home, Iot, Guest, Servers), State() with { InspectedInterfaces = null }).Should().BeEmpty();
    }

    [Fact]
    public void Gateway_NotifyAndBlockBlockingNothing_NotBlocking()
    {
        var state = State() with { ConfigJson = """{"alert":{"category":["MALWARE"],"signature_id":[]},"drop":{"category":[],"signature_id":[]},"whitelist":[]}""" };

        var issue = Analyze(Setting("ips", Home, Iot, Guest, Servers), state).Should().ContainSingle().Subject;

        issue.Type.Should().Be(IssueTypes.IpsNotBlocking);
        issue.Message.Should().Be("Detection Mode is Notify and Block, but Gateway is set to block no threat categories, so it only notifies.");
    }

    [Fact]
    public void Gateway_NotifyBlockingNothing_IsExpected()
    {
        var state = State() with { ConfigJson = """{"alert":{"category":["MALWARE"]},"drop":{"category":[]}}""" };

        Analyze(Setting("ids", Home, Iot, Guest, Servers), state).Should().ContainSingle().Which.Type.Should().Be(IssueTypes.IpsNotifyOnly);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"alert":{"category":[]}}""")]
    [InlineData("""{"drop":{"signature_id":[]}}""")]
    public void Gateway_ConfigUnreadable_NoNotBlockingFinding(string? config)
    {
        Analyze(Setting("ips", Home, Iot, Guest, Servers), State() with { ConfigJson = config }).Should().BeEmpty();
    }

    #endregion

    #region Helpers

    private static List<AuditIssue> Analyze(IntrusionPreventionSetting setting, GatewayIpsState? state = null) =>
        IntrusionPreventionAnalyzer.Analyze(setting, CapableGateway, Networks(), Configs(), state);

    private static IntrusionPreventionSetting Setting(string mode, params string[] networks) => new(mode, networks);

    private static JsonElement Settings(string ips) =>
        JsonDocument.Parse($$"""{"meta":{"rc":"ok"},"data":[{"key":"mgmt"},{{ips}}]}""").RootElement;

    /// <summary>Home untagged; IoT, Guest, Cameras, Management, Servers on VLANs 20-60.</summary>
    private static List<NetworkInfo> Networks() =>
    [
        Network(Home, "Home", 1, NetworkPurpose.Home),
        Network(Iot, "IoT", 20, NetworkPurpose.IoT),
        Network(Guest, "Guest", 30, NetworkPurpose.Guest),
        Network(Cameras, "Cameras", 50, NetworkPurpose.Security),
        Network(Mgmt, "Management", 40, NetworkPurpose.Management),
        Network(Servers, "Servers", 60, NetworkPurpose.Server),
    ];

    private static List<UniFiNetworkConfig> Configs() =>
    [
        Config(Home, null),
        Config(Iot, 20),
        Config(Guest, 30, purpose: "guest"),
        Config(Cameras, 50),
        Config(Mgmt, 40),
        Config(Servers, 60),
        new() { Id = "net-wan", Name = "Internet", Purpose = "wan" },
        new() { Id = "net-vpn", Name = "VPN Server", Purpose = "remote-user-vpn" },
    ];

    /// <summary>Running, capturing every bridge, blocking 32 categories.</summary>
    private static GatewayIpsState State() => new()
    {
        ProcessListRead = true,
        SuricataPids = [4242],
        InspectedInterfaces = ["br0", "br20", "br30", "br40", "br50", "br60"],
        Bridges = ["br0", "br20", "br30", "br40", "br50", "br60"],
        ConfigJson = """{"alert":{"category":[],"signature_id":[]},"drop":{"category":["MALWARE","BOTCC"],"signature_id":[]},"whitelist":[]}""",
    };

    private static NetworkInfo Network(string id, string name, int vlan, NetworkPurpose purpose) =>
        new() { Id = id, Name = name, VlanId = vlan, Purpose = purpose };

    private static UniFiNetworkConfig Config(string id, int? vlan, string purpose = "corporate", bool enabled = true,
        string? gatewayType = null, bool sdwan = false) => new()
    {
        Id = id,
        Name = id,
        Purpose = purpose,
        Enabled = enabled,
        Vlan = vlan,
        VlanEnabled = vlan is > 0,
        GatewayType = gatewayType,
        SdwanUnderlay = sdwan,
    };

    #endregion
}
