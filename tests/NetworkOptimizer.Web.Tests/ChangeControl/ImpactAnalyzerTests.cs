using System.Text.Json.Nodes;
using FluentAssertions;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.ChangeControl;
using Xunit;
using static NetworkOptimizer.Web.Tests.ChangeControl.ConfigDiffEngineTests;
using AuditSeverity = NetworkOptimizer.Audit.Models.AuditSeverity;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

public class ImpactAnalyzerTests
{
    private static ImpactResult TwoRegressions()
    {
        var result = new ImpactResult();
        result.Regressions.Add(new ImpactLine { Type = NetworkOptimizer.Audit.IssueTypes.DnsNo53Block, Title = "DNS: No Leak Prevention",
            Detail = "Networks with no DNS leak protection: Home, Gaming." });
        result.Regressions.Add(new ImpactLine { Type = "OTHER", Title = "Other", Detail = "Something else." });
        return result;
    }

    [Fact]
    public void NatRulesUnread_RegressionStays_AndSaysWhy()
    {
        var result = TwoRegressions();

        ImpactAnalyzer.NoteUnreadInputs(result, new Dictionary<string, string> { ["nat"] = "HTTP 500" });

        result.Regressions.Should().HaveCount(2, "config UniFi cannot read may not survive its next provision");
        result.Regressions[0].Detail.Should().Be("NAT rules can't be read from UniFi Network (HTTP 500). The DNS redirects may not survive the next provision.");
        result.Regressions[1].Detail.Should().Be("NAT rules can't be read from UniFi Network (HTTP 500). Something else.");
        result.UnreadInputs.Should().Equal("NAT rules can't be read from UniFi Network (HTTP 500).");
    }

    [Fact]
    public void BeforeUnread_TakesTheInputFromAfter_SoNoFalseResolved()
    {
        var after = State(("nat", """{"_id":"r1","type":"DNAT"}"""), ("wlanconf", """{"_id":"w1","name":"Home"}"""));
        var before = State(("wlanconf", """{"_id":"w1","name":"Home"}"""));
        before.Collections.Remove("nat");
        before.ReadErrors["nat"] = "HTTP 500";

        var filled = ImpactAnalyzer.WithUnreadFrom(before, after);

        filled.Get("nat").Should().ContainSingle().Which["_id"]!.ToString().Should().Be("r1");
        filled.ReadErrors.Should().NotContainKey("nat");
        before.Collections.Should().NotContainKey("nat", "the stored state is not changed");
        ImpactAnalyzer.WithUnreadFrom(after, after).Should().BeSameAs(after, "a full read is audited as read");
    }

    [Fact]
    public void AfterUnread_IsNotFilled_ItsGapStaysAFinding()
    {
        var before = State(("nat", """{"_id":"r1","type":"DNAT"}"""));
        var after = State();
        after.Collections.Remove("nat");

        ImpactAnalyzer.WithUnreadFrom(before, after).Should().BeSameAs(before);
    }

    [Fact]
    public void EveryInputRead_DetailUnchanged()
    {
        var result = TwoRegressions();

        // A read error on a collection the audit does not read changes nothing.
        ImpactAnalyzer.NoteUnreadInputs(result, new Dictionary<string, string> { ["wlangroup"] = "HTTP 500" });

        result.Regressions[0].Detail.Should().Be("Networks with no DNS leak protection: Home, Gaming.");
        result.UnreadInputs.Should().BeEmpty();
    }

    [Theory]
    [InlineData("iot", 6, 6, false)]
    [InlineData("guest", 20, 6, true)]
    [InlineData("iot", 6, 20, true)]
    public void Compare_DisappearingAclGap_RequiresUnchangedAttachmentForAFix(
        string proposedNetwork, int nativeVlan, int configuredVlan, bool unverified)
    {
        const string mac = "02:00:00:00:00:01";
        const string peer = "02:00:00:00:00:02";
        var before = new AuditResult
        {
            Issues = [new AuditIssue
            {
                Type = NetworkOptimizer.Audit.IssueTypes.SwitchAclCoverageGap,
                Title = AuditService.SwitchAclCoverageGapTitle,
                DeviceMac = mac,
                Severity = AuditSeverity.Recommended,
                AclAttachments = [(mac, 3, "core", 2), (peer, 4, "iot", 6)]
            }]
        };
        var after = new AuditResult
        {
            Switches =
            [
                new SwitchReference { Mac = mac, Ports = [new PortReference { PortIndex = 3, NativeNetworkId = "core", NativeVlan = 2 }] },
                new SwitchReference { Mac = peer, Ports = [new PortReference { PortIndex = 4, NativeNetworkId = proposedNetwork, NativeVlan = nativeVlan }] }
            ]
        };
        var result = ImpactAnalyzer.Compare(before, after,
            [new NetworkOptimizer.UniFi.Models.UniFiNetworkConfig { Id = "iot", Vlan = configuredVlan }]);

        result.Regressions.Should().BeEmpty();
        if (unverified)
            result.Fixes.Should().BeEmpty();
        else
            result.Fixes.Should().ContainSingle();
    }

    [Fact]
    public void Overlay_ReplacesConfig_KeepsTelemetry()
    {
        var state = State(("device", """
            {"_id":"d1","mac":"AA:BB:CC:DD:EE:01","name":"Old name","port_overrides":[{"port_idx":1,"native_networkconf_id":"n2"}],
             "radio_table":[{"radio":"na","channel":149}]}
            """));
        var live = """
            {"meta":{"rc":"ok"},"data":[{"_id":"d1","mac":"aa:bb:cc:dd:ee:01","name":"New name","rx_bytes":42,
             "port_overrides":[],"radio_table":[{"radio":"na","channel":36,"max_txpower":26}]}]}
            """;
        var overlaid = (JsonNode.Parse(ImpactAnalyzer.OverlayDevices(state, live))!["data"] as JsonArray)![0]!;
        overlaid["name"]!.GetValue<string>().Should().Be("Old name");
        overlaid["rx_bytes"]!.GetValue<int>().Should().Be(42);
        overlaid["radio_table"]![0]!["channel"]!.GetValue<int>().Should().Be(149);
        overlaid["radio_table"]![0]!["max_txpower"]!.GetValue<int>().Should().Be(26);
        overlaid["port_overrides"]!.AsArray().Should().HaveCount(1);
    }

    [Fact]
    public void ZoneMembership_ANetworkMovedToANewZone_IsAuditedInIt()
    {
        // Set Up Zones moves IoT out of Internal into a zone the plan creates; the network's own
        // firewall_zone_id still names Internal, and the audit read its zone from that.
        var state = State(
            ("networkconf", """{"_id":"n1","name":"Default","firewall_zone_id":"z-internal"}"""),
            ("networkconf", """{"_id":"n2","name":"IoT","firewall_zone_id":"z-internal"}"""),
            ("firewall_zone", """{"_id":"z-internal","name":"Internal","network_ids":["n1"]}"""),
            ("firewall_zone", """{"_id":"@ref:firewall_zone:create:IoT","name":"IoT","network_ids":["n2"]}"""));

        var planned = ImpactAnalyzer.WithZoneMembership(state);

        planned.Get("networkconf").Single(n => n["name"]!.ToString() == "IoT")["firewall_zone_id"]!.ToString()
            .Should().Be("@ref:firewall_zone:create:IoT");
        planned.Get("networkconf").Single(n => n["name"]!.ToString() == "Default")["firewall_zone_id"]!.ToString().Should().Be("z-internal");
        // The plan's own state is left as it is: only the audit's copy moves.
        state.Get("networkconf").Single(n => n["name"]!.ToString() == "IoT")["firewall_zone_id"]!.ToString().Should().Be("z-internal");
    }

    [Fact]
    public void ZoneMembership_NothingMoved_IsTheSameState()
    {
        var state = State(
            ("networkconf", """{"_id":"n1","name":"Default","firewall_zone_id":"z-internal"}"""),
            ("firewall_zone", """{"_id":"z-internal","name":"Internal","network_ids":["n1"]}"""));

        ImpactAnalyzer.WithZoneMembership(state).Should().BeSameAs(state);
    }

    [Fact]
    public void Overlay_PortTableTakesTheStatesOverrides()
    {
        // The state's port 4 is on a profile; live has since been set to explicit settings.
        var state = State(("device", """
            {"_id":"d1","mac":"aa:bb:cc:dd:ee:01","port_overrides":[{"port_idx":4,"portconf_id":"p-disabled"}]}
            """));
        var live = """
            {"meta":{"rc":"ok"},"data":[{"_id":"d1","mac":"aa:bb:cc:dd:ee:01",
             "port_overrides":[{"port_idx":4,"forward":"all","native_networkconf_id":"n1","tagged_vlan_mgmt":"auto"}],
             "port_table":[{"port_idx":4,"forward":"all","native_networkconf_id":"n1","tagged_vlan_mgmt":"auto","up":true,"poe_mode":"auto"},
                           {"port_idx":5,"forward":"native","up":false}]}]}
            """;
        var ports = (JsonNode.Parse(ImpactAnalyzer.OverlayDevices(state, live))!["data"] as JsonArray)![0]!["port_table"]!.AsArray();
        ports[0]!["portconf_id"]!.GetValue<string>().Should().Be("p-disabled");
        ports[0]!.AsObject().ContainsKey("forward").Should().BeFalse();
        ports[0]!.AsObject().ContainsKey("native_networkconf_id").Should().BeFalse();
        ports[0]!["up"]!.GetValue<bool>().Should().BeTrue();
        ports[0]!["poe_mode"]!.GetValue<string>().Should().Be("auto");
        ports[1]!["forward"]!.GetValue<string>().Should().Be("native");
    }

    [Fact]
    public void Overlay_NetworkTableTakesTheStatesNetworkconf()
    {
        // A re-addressed state: the gateway's network_table still shows the live subnet and DHCP DNS.
        var state = State(
            ("device", """{"_id":"d1","mac":"aa:bb:cc:dd:ee:01","name":"Gateway"}"""),
            ("networkconf", """
                {"_id":"n1","name":"IoT","ip_subnet":"203.0.113.1/24","dhcpd_dns_enabled":true,"dhcpd_dns_1":"203.0.113.53"}
                """),
            ("networkconf", """{"_id":"n2","name":"Default"}"""));
        var live = """
            {"meta":{"rc":"ok"},"data":[{"_id":"d1","mac":"aa:bb:cc:dd:ee:01","type":"udm",
             "network_table":[{"_id":"n1","name":"IoT","ip_subnet":"192.0.2.1/24","dhcpd_dns_enabled":true,"dhcpd_dns_1":"192.0.2.53","num_sta":7},
                              {"_id":"n2","name":"Default","ip_subnet":"198.51.100.1/24"}]}]}
            """;
        var table = (JsonNode.Parse(ImpactAnalyzer.OverlayDevices(state, live))!["data"] as JsonArray)![0]!["network_table"]!.AsArray();
        table[0]!["ip_subnet"]!.GetValue<string>().Should().Be("203.0.113.1/24");
        table[0]!["dhcpd_dns_1"]!.GetValue<string>().Should().Be("203.0.113.53");
        table[0]!["num_sta"]!.GetValue<int>().Should().Be(7);
        table[1]!["ip_subnet"]!.GetValue<string>().Should().Be("198.51.100.1/24");
    }

    [Fact]
    public void Overlay_NetworkTableDropsANetworkTheStateDeleted()
    {
        // The gateway still lists a network the state deleted until it reprovisions.
        var state = State(
            ("device", """{"_id":"d1","mac":"aa:bb:cc:dd:ee:01","name":"Gateway"}"""),
            ("networkconf", """{"_id":"n1","name":"IoT","ip_subnet":"192.0.2.1/24"}"""));
        var live = """
            {"meta":{"rc":"ok"},"data":[{"_id":"d1","mac":"aa:bb:cc:dd:ee:01","type":"udm",
             "network_table":[{"_id":"n1","name":"IoT","ip_subnet":"192.0.2.1/24"},
                              {"_id":"n9","name":"Test","ip_subnet":"198.51.100.1/24","dhcpd_enabled":true}]}]}
            """;
        var table = (JsonNode.Parse(ImpactAnalyzer.OverlayDevices(state, live))!["data"] as JsonArray)![0]!["network_table"]!.AsArray();
        table.Select(e => e!["name"]!.GetValue<string>()).Should().Equal("IoT");
    }

    [Fact]
    public void Moves_AuditGeneratedObjectsClientsAndDevicesAtTheNewAddresses()
    {
        var before = State(("networkconf", """{"_id":"n1","name":"IoT","ip_subnet":"192.0.2.1/24"}"""));
        var after = State(
            ("networkconf", """{"_id":"n1","name":"IoT","ip_subnet":"203.0.113.1/24"}"""),
            ("firewall_policy", """
                {"_id":"p1","name":"Block 192.0.2.0/24 Internet Access","origin_type":"network","source":{"ips":["192.0.2.0/24"]}}
                """),
            ("device", """{"_id":"d1","mac":"aa:bb:cc:dd:ee:01"}"""));
        var live = """{"meta":{"rc":"ok"},"data":[{"_id":"d1","mac":"aa:bb:cc:dd:ee:01","ip":"192.0.2.20"}]}""";

        var moves = ImpactAnalyzer.SubnetMoves(before, after);
        moves.Should().ContainSingle();
        var inputs = ImpactAnalyzer.BuildInputs(after, live, moves: moves);

        inputs.FirewallPoliciesData!.Value[0].GetProperty("source").GetProperty("ips")[0].GetString().Should().Be("203.0.113.0/24");
        (JsonNode.Parse(inputs.DeviceDataJson)!["data"] as JsonArray)![0]!["ip"]!.GetValue<string>().Should().Be("203.0.113.20");
        inputs.MapClientIp!("192.0.2.31").Should().Be("203.0.113.31");
        inputs.MapClientIp!("198.51.100.7").Should().BeNull();
        ImpactAnalyzer.BuildInputs(before, live).MapClientIp.Should().BeNull();
    }

    [Fact]
    public async Task SetUpZonesInput_KeepsTheDeviceAddresses_SoTheAuditFindsTheManagementNetwork()
    {
        var state = State(
            ("device", """{"_id":"d2","mac":"aa:bb:cc:dd:ee:02","name":"Switch"}"""),
            ("networkconf", """{"_id":"n1","name":"Example House","purpose":"corporate","vlan":1,"internet_access_enabled":true,"ip_subnet":"192.0.2.1/24"}"""),
            ("networkconf", """{"_id":"n99","name":"Example Annex","purpose":"corporate","vlan":99,"internet_access_enabled":true,"ip_subnet":"198.51.100.1/24"}"""));
        var live = """
            {"meta":{"rc":"ok"},"data":[
             {"_id":"d1","mac":"aa:bb:cc:dd:ee:01","type":"udm","name":"Gateway","ip":"192.0.2.1","network_table":[{"_id":"n1","name":"Example House","vlan":1},{"_id":"n99","name":"Example Annex","vlan":99}]},
             {"_id":"d2","mac":"aa:bb:cc:dd:ee:02","type":"usw","name":"Switch","ip":"198.51.100.2"}]}
            """;
        var engine = new NetworkOptimizer.Audit.ConfigAuditEngine(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<NetworkOptimizer.Audit.ConfigAuditEngine>.Instance,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);

        var result = await engine.RunAuditAsync(new() { DeviceDataJson = ImpactAnalyzer.BuildInputs(state, live).DeviceDataJson });

        result.Networks.ToDictionary(n => n.Name, n => n.Purpose).Should().BeEquivalentTo(new Dictionary<string, NetworkOptimizer.Audit.Models.NetworkPurpose>
        {
            ["Example House"] = NetworkOptimizer.Audit.Models.NetworkPurpose.Unknown,
            ["Example Annex"] = NetworkOptimizer.Audit.Models.NetworkPurpose.Management,
        });
    }

    [Fact]
    public void WifiNetworks_ReachTheAudit_AndTriggerIt()
    {
        var state = State(("wlanconf", """{"_id":"w1","name":"Visitors","enabled":true,"is_guest":true,"security":"open","wpa3_support":true}"""));

        var wlan = ImpactAnalyzer.BuildInputs(state, """{"meta":{"rc":"ok"},"data":[]}""").Wlans.Should().ContainSingle().Subject;

        wlan.Wpa3Support.Should().BeTrue();
        ImpactAnalyzer.Triggers(["wlanconf"]).Should().BeTrue();
    }

    [Fact]
    public void ASecondOpenGuestWifi_OnTheSameNetwork_IsARegression()
    {
        static AuditIssue Open(string id) => new()
        {
            Type = NetworkOptimizer.Audit.IssueTypes.GuestWifiNotEncrypted, Title = "Wi-Fi: Guest Network Not Encrypted",
            Severity = AuditSeverity.Critical, CurrentNetwork = "Guest", DismissalScope = id,
        };

        var result = ImpactAnalyzer.Compare(new AuditResult { Issues = [Open("w1")] }, new AuditResult { Issues = [Open("w1"), Open("w2")] });

        result.Regressions.Should().ContainSingle();
        result.Fixes.Should().BeEmpty();
    }

    [Fact]
    public void DynamicNetworkList_TakesLiveMembers_WhileItsUrlIsUnchanged()
    {
        const string url = "https://example.com/doh.txt";
        var state = State(
            ("firewallgroup", $$"""{"_id":"g1","name":"DoH","group_type":"address-group","source":"dynamic","url":"{{url}}"}"""),
            ("firewallgroup", """{"_id":"g2","name":"Moved","group_type":"address-group","source":"dynamic","url":"https://example.com/new.txt"}"""));
        var live = new List<NetworkOptimizer.UniFi.Models.UniFiFirewallGroup>
        {
            new() { Id = "g1", Name = "DoH", GroupType = "address-group", Source = "dynamic", Url = url, GroupMembers = ["192.0.2.1", "192.0.2.2"] },
            new() { Id = "g2", Name = "Moved", GroupType = "address-group", Source = "dynamic", Url = "https://example.com/old.txt", GroupMembers = ["192.0.2.9"] },
        };

        var groups = ImpactAnalyzer.BuildInputs(state, """{"meta":{"rc":"ok"},"data":[]}""", live).FirewallGroups!;

        groups.Single(g => g.Id == "g1").GroupMembers.Should().Equal("192.0.2.1", "192.0.2.2");
        groups.Single(g => g.Id == "g2").GroupMembers.Should().BeEmpty("a plan that changes the URL would block other addresses");
    }

    private static AuditIssue Issue(string title, AuditSeverity severity, string? network = null) => new()
    {
        Title = title, Severity = severity, Category = "Firewall", Description = "d", CurrentNetwork = network,
    };

    [Fact]
    public void Compare_WirelessClientIssue_SurvivesItsApBeingRenamed()
    {
        static AuditIssue OnAp(string ap, string mac) => new()
        {
            Title = "IoT Device on Wrong VLAN (Home)", Severity = AuditSeverity.Recommended, Category = "Wireless",
            Description = "d", CurrentNetwork = "Home", ClientMac = mac, IsWireless = true,
            DeviceName = $"Plug on {ap} (5 GHz)",
        };
        var before = new AuditResult { Issues = [OnAp("[AP] Old", "aa:bb:cc:dd:ee:01")] };
        var after = new AuditResult { Issues = [OnAp("[AP] New", "aa:bb:cc:dd:ee:01")] };

        var result = ImpactAnalyzer.Compare(before, after);

        result.Regressions.Should().BeEmpty();
        result.Fixes.Should().BeEmpty();
        ImpactAnalyzer.Compare(before, new AuditResult { Issues = [OnAp("[AP] New", "aa:bb:cc:dd:ee:02")] })
            .Regressions.Should().ContainSingle("another client's issue is still new");
    }

    [Fact]
    public void Compare_AddedIsRegression_RemovedIsFix_WorstSeverityWins()
    {
        var before = new AuditResult { Issues = [Issue("Old", AuditSeverity.Recommended)] };
        var after = new AuditResult
        {
            Issues = [Issue("IoT Network Not Isolated", AuditSeverity.Recommended, "IoT"), Issue("Mgmt Open", AuditSeverity.Critical)],
        };
        var result = ImpactAnalyzer.Compare(before, after);
        result.Regressions.Should().HaveCount(2);
        result.Fixes.Should().ContainSingle(f => f.Title == "Old");
        result.WorstRegression.Should().Be(AuditSeverity.Critical);
        result.Regressions.Should().Contain(r => r.Title == "IoT Network Not Isolated" || r.Title == "IoT Network Not Isolated (IoT)");
    }

    [Fact]
    public void Compare_RenamingANetworkIsNeitherAFixNorARegression()
    {
        static AuditIssue OnNetwork(string net, string mac) => new()
        {
            Title = $"IoT Device on Wrong VLAN ({net})", Severity = AuditSeverity.Recommended, Category = "VLAN",
            Description = $"Smart Lighting on {net} VLAN", CurrentNetwork = net, ClientMac = mac,
        };
        var before = new AuditResult
        {
            Networks = [new NetworkReference { Id = "net1", Name = "Home" }],
            Issues = [OnNetwork("Home", "aa:bb:cc:dd:ee:01"), OnNetwork("Home", "aa:bb:cc:dd:ee:02")],
        };
        var after = new AuditResult
        {
            Networks = [new NetworkReference { Id = "net1", Name = "Home 2" }],
            Issues = [OnNetwork("Home 2", "aa:bb:cc:dd:ee:01"), OnNetwork("Home 2", "aa:bb:cc:dd:ee:02")],
        };

        var result = ImpactAnalyzer.Compare(before, after);

        result.Regressions.Should().BeEmpty();
        result.Fixes.Should().BeEmpty();
    }

    [Fact]
    public void Compare_AnIssueMovedToAnotherNetworkStillCounts()
    {
        static AuditIssue OnNetwork(string net) => new()
        {
            Title = "IoT Device on Wrong VLAN", Severity = AuditSeverity.Recommended, Category = "VLAN",
            Description = "d", CurrentNetwork = net, ClientMac = "aa:bb:cc:dd:ee:01",
        };
        var networks = new List<NetworkReference> { new() { Id = "net1", Name = "Home" }, new() { Id = "net2", Name = "Guest" } };
        var before = new AuditResult { Networks = networks, Issues = [OnNetwork("Home")] };
        var after = new AuditResult { Networks = networks, Issues = [OnNetwork("Guest")] };

        var result = ImpactAnalyzer.Compare(before, after);

        result.Regressions.Should().ContainSingle();
        result.Fixes.Should().ContainSingle();
    }

    [Fact]
    public void Compare_InformationalIsNotAnIssue()
    {
        var before = new AuditResult { Issues = [Issue("Note A", AuditSeverity.Informational)] };
        var after = new AuditResult { Issues = [Issue("Note B", AuditSeverity.Informational), Issue("Mgmt Open", AuditSeverity.Critical)] };
        var result = ImpactAnalyzer.Compare(before, after);
        result.AfterIssueCount.Should().Be(1);
        result.Regressions.Should().ContainSingle(r => r.Title == "Mgmt Open");
        result.Fixes.Should().BeEmpty();
    }

    [Fact]
    public void TriggerList_DerivesFromAuditInputs()
    {
        AuditConfigInputs.TriggerCollections.Should().Contain(["networkconf", "firewall_policy", "firewallgroup", "portconf", "setting", "nat", "device", "portforward", "firewall_zone"]);
        ImpactAnalyzer.Triggers(["static_dns"]).Should().BeFalse();
    }
}
