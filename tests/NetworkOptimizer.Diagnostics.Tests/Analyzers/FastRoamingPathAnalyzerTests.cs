using FluentAssertions;
using NetworkOptimizer.Diagnostics.Analyzers;
using NetworkOptimizer.Diagnostics.Models;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.Diagnostics.Tests.Analyzers;

/// <summary>
/// The Fast Roaming check: APs on opposite sides of a UniFi gateway's CPU cannot exchange 802.11r keys.
/// </summary>
public class FastRoamingPathAnalyzerTests
{
    private const string GatewayMac = "aa:bb:cc:00:00:01";
    private const string SwitchMac = "aa:bb:cc:00:00:02";

    private static UniFiDeviceResponse Gateway(string model, int ports, string? ssid = null) => new()
    {
        Mac = GatewayMac, Name = "Gateway", Type = "udm", Model = model, State = 1,
        PortTable = Enumerable.Range(0, ports).Select(i => new SwitchPort { PortIdx = i + 1, IfName = $"eth{i}" }).ToList(),
        VapTable = ssid == null ? null : [new VapTableEntry { Essid = ssid }],
    };

    private static UniFiDeviceResponse Ap(string name, int id, string uplinkMac, int port, string ssid = "Home", int state = 1) => new()
    {
        Mac = $"aa:bb:cc:00:01:{id:x2}", Name = name, Type = "uap", Model = "U7PRO", State = state,
        Uplink = new UplinkInfo { UplinkMac = uplinkMac, UplinkRemotePort = port, Type = "wire" },
        VapTable = [new VapTableEntry { Essid = ssid }],
    };

    private static UniFiDeviceResponse Switch(int port) => new()
    {
        Mac = SwitchMac, Name = "Switch", Type = "usw", Model = "USMINI", State = 1,
        Uplink = new UplinkInfo { UplinkMac = GatewayMac.ToUpperInvariant(), UplinkRemotePort = port, Type = "wire" },
    };

    private static List<UniFiWlanConfig> Wlan(bool fast = true, bool enabled = true, string security = "wpapsk") =>
        [new() { Name = "Home", Enabled = enabled, FastRoamingEnabled = fast, Security = security }];

    /// <summary>One AP on SFP+ Port 6, one behind a switch on Port 5, and a mesh AP behind that one.</summary>
    private static List<UniFiDeviceResponse> SplitFiber(string model = "UXGA6AA") =>
    [
        Gateway(model, 7), Switch(5),
        Ap("Kitchen", 1, GatewayMac, 6), Ap("Porch", 2, SwitchMac, 3), Ap("Yard", 3, "aa:bb:cc:00:01:02", 0),
    ];

    [Fact]
    public void SplitAcrossTheCpu_IsFlagged_WithEveryApAndPort()
    {
        var issue = FastRoamingPathAnalyzer.Analyze(SplitFiber(), Wlan()).Should().ContainSingle().Subject;

        issue.Description.Should().Contain("between Porch, Yard (Port 5) and Kitchen (Port 6)")
            .And.Contain("UXG-Fiber").And.Contain("could not be read over SSH");
        issue.Severity.Should().Be(PerformanceSeverity.Recommendation);
        issue.DeviceName.Should().Be("Gateway");
    }

    [Theory]
    [InlineData("UDMPROSE", 11, 1, 11)]
    [InlineData("UDMPROMAX", 11, 8, 10)]
    [InlineData("UDMPRO", 11, 2, 11)]
    [InlineData("UDMA6A8", 7, 1, 7)]
    [InlineData("UDMA6AD", 7, 4, 5)]
    [InlineData("UCGMAX", 5, 4, 5)]
    [InlineData("UDRULT", 5, 1, 5)]
    [InlineData("UXGB", 5, 1, 5)]
    [InlineData("UDMA67A", 5, 1, 5)]
    [InlineData("UDMA6B9", 5, 1, 5)]
    [InlineData("UDW", 20, 20, 18)]
    public void EachAffectedModel_FlagsASwitchPortAgainstAnOutsidePort(string model, int ports, int switched, int outside)
    {
        var devices = new List<UniFiDeviceResponse>
            { Gateway(model, ports), Ap("A", 1, GatewayMac, switched), Ap("B", 2, GatewayMac, outside) };

        FastRoamingPathAnalyzer.Analyze(devices, Wlan()).Should().ContainSingle();
    }

    [Theory]
    [InlineData("UDR", 5, 1, 5)]
    [InlineData("UXG", 2, 1, 2)]
    [InlineData("UXGPRO", 4, 1, 4)]
    [InlineData("UDMENT", 12, 1, 12)]
    [InlineData("UDMEA4C", 14, 1, 14)]
    public void ModelWithoutTheRule_IsNeverFlagged(string model, int ports, int a, int b)
    {
        var devices = new List<UniFiDeviceResponse>
            { Gateway(model, ports, "Home"), Ap("A", 1, GatewayMac, a), Ap("B", 2, GatewayMac, b) };

        FastRoamingPathAnalyzer.Analyze(devices, Wlan()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(6, 7)]
    public void SameSideOfTheCpu_IsClean(int a, int b)
    {
        var devices = new List<UniFiDeviceResponse>
            { Gateway("UDMA6A8", 7), Ap("A", 1, GatewayMac, a), Ap("B", 2, GatewayMac, b) };

        FastRoamingPathAnalyzer.Analyze(devices, Wlan()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("UDM", false)]
    [InlineData("UDMA67A", true)]
    public void BuiltInWiFi_CountsAsAnOutsideAp(string model, bool offersAPort)
    {
        var devices = new List<UniFiDeviceResponse> { Gateway(model, 5, "Home"), Ap("A", 1, GatewayMac, 1) };

        var issue = FastRoamingPathAnalyzer.Analyze(devices, Wlan()).Should().ContainSingle().Subject;

        issue.Description.Should().Contain("Gateway (built-in Wi-Fi)");
        issue.Recommendation.Contains("Connect the wired APs").Should().Be(offersAPort);
    }

    [Fact]
    public void Ports_AreNamedForTheModel_WhateverTheirAssignment()
    {
        var devices = SplitFiber();
        devices[0].PortTable![0].NetworkName = "wan2";
        devices[0].PortTable![1].Up = false;
        devices[0].PortTable![6].NetworkName = "wan";

        var issue = FastRoamingPathAnalyzer.Analyze(devices, Wlan()).Single();

        issue.Description.Should().Contain("between Ports 1-5 and Ports 6-7,");
        issue.Recommendation.Should().Contain("connect them all to Ports 1-5 on the gateway");
    }

    [Fact]
    public void UdmSe_Rj45ApsAgainstApsBehindAnSfpSwitch_IsFlagged()
    {
        var devices = new List<UniFiDeviceResponse>
        {
            Gateway("UDMPROSE", 11), Switch(10),
            Ap("Living Room", 1, GatewayMac, 1), Ap("Office", 2, GatewayMac, 2),
            Ap("Bedroom", 3, SwitchMac, 4), Ap("Garage", 4, SwitchMac, 8),
        };

        var issue = FastRoamingPathAnalyzer.Analyze(devices, Wlan(security: "wpapsk")).Should().ContainSingle().Subject;

        issue.Description.Should().Contain("Living Room (Port 1), Office (Port 2) and Bedroom, Garage (Port 10)")
            .And.Contain("The UDM-SE drops").And.Contain("between Ports 1-8 and Ports 9-11,");
        issue.Recommendation.Should().Contain("Ports 1-8 on the gateway");
    }

    [Fact]
    public void Udr5GMax_BuiltInWiFiAgainstWiredAps_IsFlagged()
    {
        var devices = new List<UniFiDeviceResponse>
            { Gateway("UDMA6B9", 5, "Home"), Switch(3), Ap("Den", 1, SwitchMac, 1), Ap("Loft", 2, SwitchMac, 2) };

        var issue = FastRoamingPathAnalyzer.Analyze(devices, Wlan()).Should().ContainSingle().Subject;

        issue.Description.Should().Contain("between Den, Loft (Port 3) and Gateway (built-in Wi-Fi)")
            .And.Contain("The UDR-5G-Max drops").And.Contain("between Ports 1-4 and Port 5 or its built-in Wi-Fi,");
        issue.Recommendation.Should().Contain("Connect the wired APs through Port 5 on the gateway");
    }

    [Fact]
    public void FastRoamingNotInUse_IsClean()
    {
        FastRoamingPathAnalyzer.Analyze(SplitFiber(), Wlan(fast: false)).Should().BeEmpty();
        FastRoamingPathAnalyzer.Analyze(SplitFiber(), Wlan(enabled: false)).Should().BeEmpty();
        FastRoamingPathAnalyzer.Analyze(SplitFiber(), Wlan(security: "open")).Should().BeEmpty();
        FastRoamingPathAnalyzer.Analyze(SplitFiber(), null).Should().BeEmpty();
    }

    [Fact]
    public void ApsThatDoNotShareTheSsid_OrAreOffline_AreClean()
    {
        var gateway = Gateway("UXGA6AA", 7);
        var kitchen = Ap("Kitchen", 1, GatewayMac, 6);

        FastRoamingPathAnalyzer.Analyze([gateway, kitchen, Ap("B", 2, GatewayMac, 5, ssid: "Guest")], Wlan()).Should().BeEmpty();
        FastRoamingPathAnalyzer.Analyze([gateway, kitchen, Ap("B", 2, GatewayMac, 5, state: 0)], Wlan()).Should().BeEmpty();
    }

    [Fact]
    public void BrokenOrLoopedUplinkPath_IsSkipped()
    {
        var gateway = Gateway("UXGA6AA", 7);
        var kitchen = Ap("Kitchen", 1, GatewayMac, 6);

        FastRoamingPathAnalyzer.Analyze([gateway, kitchen, Ap("B", 2, "aa:bb:cc:ff:ff:ff", 5)], Wlan()).Should().BeEmpty();
        FastRoamingPathAnalyzer.Analyze(
            [gateway, kitchen, Ap("B", 2, "aa:bb:cc:00:01:03", 1), Ap("C", 3, "aa:bb:cc:00:01:02", 1)], Wlan()).Should().BeEmpty();
    }

    [Fact]
    public void GatewayReadout_ConfirmsClearsOrHonorsAForwardingFilter()
    {
        var present = new FastRoamingGatewayState { RulePresent = true };
        var forwarded = new FastRoamingGatewayState
            { RulePresent = true, ForwardedPairs = new HashSet<(string, string)> { ("eth4", "eth5") } };
        var otherPair = new FastRoamingGatewayState
            { RulePresent = true, ForwardedPairs = new HashSet<(string, string)> { ("eth3", "eth5") } };

        FastRoamingPathAnalyzer.Analyze(SplitFiber(), Wlan(), present)
            .Should().ContainSingle().Which.Description.Should().Contain("Confirmed").And.NotContain("could not be read");
        FastRoamingPathAnalyzer.Analyze(SplitFiber(), Wlan(), new FastRoamingGatewayState()).Should().BeEmpty();
        FastRoamingPathAnalyzer.Analyze(SplitFiber(), Wlan(), forwarded).Should().BeEmpty();
        FastRoamingPathAnalyzer.Analyze(SplitFiber(), Wlan(), otherPair).Should().ContainSingle();
    }

    [Fact]
    public void Recommendation_NeverCarriesNetworkNames()
    {
        // The page renders the recommendation as markup.
        var devices = SplitFiber();
        devices[2].Name = "<b>Kitchen</b>";

        FastRoamingPathAnalyzer.Analyze(devices, Wlan()).Single().Recommendation.Should().NotContain("<").And.NotContain("Home");
    }

    [Fact]
    public void InterfacesToRead_IsEmptyUnlessTheWiringIsAffected()
    {
        FastRoamingPathAnalyzer.InterfacesToRead(SplitFiber(), Wlan()).Should().Equal("eth4");
        FastRoamingPathAnalyzer.InterfacesToRead(SplitFiber("UXGPRO"), Wlan()).Should().BeEmpty();
    }
}
