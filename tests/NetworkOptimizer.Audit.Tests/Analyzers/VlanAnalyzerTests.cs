using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using NetworkOptimizer.Audit;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Audit.Services;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.Audit.Tests.Analyzers;

public class VlanAnalyzerTests
{
    private readonly VlanAnalyzer _analyzer;
    private readonly FirewallRuleAnalyzer _firewallAnalyzer;
    private readonly Mock<ILogger<VlanAnalyzer>> _loggerMock;

    public VlanAnalyzerTests()
    {
        _loggerMock = new Mock<ILogger<VlanAnalyzer>>();
        _analyzer = new VlanAnalyzer(_loggerMock.Object);
        _firewallAnalyzer = new FirewallRuleAnalyzer(
            Mock.Of<ILogger<FirewallRuleAnalyzer>>(),
            new FirewallRuleParser(Mock.Of<ILogger<FirewallRuleParser>>()));
    }

    #region ExtractNetworks WAN Tests

    [Theory]
    [InlineData("\"purpose\": \"wan\"")]
    [InlineData("\"wan_networkgroup\": \"WAN3\"")]
    [InlineData("\"wan_type\": \"wireless_5g\"")]
    public void ExtractNetworks_CellularWanInNetworkTable_IsNotANetwork(string wanMarker)
    {
        var json = $$"""
        {
            "data": [
                {
                    "type": "udm",
                    "name": "Gateway",
                    "network_table": [
                        { "_id": "lan-id", "name": "Main", "vlan": 2, "purpose": "corporate", "ip_subnet": "192.0.2.1/24", "networkgroup": "LAN" },
                        { "_id": "wan-id", "name": "Cellular", {{wanMarker}} }
                    ]
                }
            ]
        }
        """;

        var networks = _analyzer.ExtractNetworks(JsonDocument.Parse(json).RootElement);

        networks.Select(n => n.Name).Should().Equal("Main");
    }

    [Fact]
    public void ExtractNetworks_NetworkListedMoreThanOnce_IsOneNetwork()
    {
        const string json = """
        {
            "data": [
                {
                    "type": "udm",
                    "name": "Gateway",
                    "network_table": [
                        { "_id": "lan-id", "name": "Main", "vlan": 2, "purpose": "corporate", "ip_subnet": "192.0.2.1/24" },
                        { "_id": "guest-id", "name": "Guest", "vlan": 3, "purpose": "corporate", "ip_subnet": "198.51.100.1/24" },
                        { "_id": "guest-id", "name": "Guest", "vlan": 3, "purpose": "corporate", "ip_subnet": "198.51.100.1/24" }
                    ]
                }
            ]
        }
        """;

        var networks = _analyzer.ExtractNetworks(JsonDocument.Parse(json).RootElement);

        networks.Select(n => n.Name).Should().Equal("Main", "Guest");
    }

    #endregion

    #region AnalyzeNetworkIsolation Tests

    [Fact]
    public void AnalyzeNetworkIsolation_SecurityNetworkNotIsolated_ReturnsCriticalIssue()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Devices", NetworkPurpose.Security, vlanId: 42, networkIsolationEnabled: false)
        };

        // Act
        var issues = _analyzer.AnalyzeNetworkIsolation(networks);

        // Assert
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be("SECURITY_NETWORK_NOT_ISOLATED");
        issues[0].Severity.Should().Be(AuditSeverity.Critical);
        issues[0].ScoreImpact.Should().Be(15);
    }

    [Fact]
    public void AnalyzeNetworkIsolation_SecurityNetworkIsolated_ReturnsNoIssues()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Devices", NetworkPurpose.Security, vlanId: 42, networkIsolationEnabled: true)
        };

        // Act
        var issues = _analyzer.AnalyzeNetworkIsolation(networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeNetworkIsolation_ManagementNetworkNotIsolated_ReturnsCriticalIssue()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, networkIsolationEnabled: false)
        };

        // Act
        var issues = _analyzer.AnalyzeNetworkIsolation(networks);

        // Assert
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be("MGMT_NETWORK_NOT_ISOLATED");
        issues[0].Severity.Should().Be(AuditSeverity.Critical);
        issues[0].ScoreImpact.Should().Be(15);
    }

    [Fact]
    public void AnalyzeNetworkIsolation_ManagementNetworkIsolated_ReturnsNoIssues()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, networkIsolationEnabled: true)
        };

        // Act
        var issues = _analyzer.AnalyzeNetworkIsolation(networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeNetworkIsolation_IoTNetworkNotIsolated_ReturnsRecommendedIssue()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, vlanId: 64, networkIsolationEnabled: false)
        };

        // Act
        var issues = _analyzer.AnalyzeNetworkIsolation(networks);

        // Assert
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be("IOT_NETWORK_NOT_ISOLATED");
        issues[0].Severity.Should().Be(AuditSeverity.Recommended);
        issues[0].ScoreImpact.Should().Be(10);
    }

    [Fact]
    public void AnalyzeNetworkIsolation_IoTNetworkIsolated_ReturnsNoIssues()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, vlanId: 64, networkIsolationEnabled: true)
        };

        // Act
        var issues = _analyzer.AnalyzeNetworkIsolation(networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeNetworkIsolation_MediaNetworkNotIsolated_ReturnsRecommendedIssue()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Media", NetworkPurpose.Media, vlanId: 70, networkIsolationEnabled: false)
        };

        // Act
        var issues = _analyzer.AnalyzeNetworkIsolation(networks);

        // Assert
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be("MEDIA_NOT_ISOLATED");
        issues[0].Severity.Should().Be(AuditSeverity.Recommended);
        issues[0].ScoreImpact.Should().Be(10);
        issues[0].RuleId.Should().Be("NET-ISO-006");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_MediaNetworkIsolated_ReturnsNoIssues()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Media", NetworkPurpose.Media, vlanId: 70, networkIsolationEnabled: true)
        };

        // Act
        var issues = _analyzer.AnalyzeNetworkIsolation(networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeNetworkIsolation_NativeVlan_SkipsCheck()
    {
        // Arrange - Native VLAN (ID 1) should be skipped for non-Management purposes
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Main Home Network", NetworkPurpose.Home, vlanId: 1, networkIsolationEnabled: false)
        };

        // Act
        var issues = _analyzer.AnalyzeNetworkIsolation(networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeNetworkIsolation_NativeVlanManagement_ReturnsIssue()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Default", NetworkPurpose.Management, vlanId: 1, networkIsolationEnabled: false)
        };

        var issues = _analyzer.AnalyzeNetworkIsolation(networks);

        issues.Should().NotBeEmpty();
        issues.First().Type.Should().Be(IssueTypes.MgmtNetworkNotIsolated);
    }

    [Fact]
    public void AnalyzeNetworkIsolation_NativeVlanWithPurposeOverride_ReturnsIssue()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Default", NetworkPurpose.Security, vlanId: 1, networkIsolationEnabled: false, hasPurposeOverride: true)
        };

        var issues = _analyzer.AnalyzeNetworkIsolation(networks);

        issues.Should().NotBeEmpty();
        issues.First().Type.Should().Be(IssueTypes.SecurityNetworkNotIsolated);
    }

    [Fact]
    public void AnalyzeNetworkIsolation_MultipleNetworks_ReturnsAllIssues()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Devices", NetworkPurpose.Security, vlanId: 42, networkIsolationEnabled: false),
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, networkIsolationEnabled: false),
            CreateNetwork("IoT", NetworkPurpose.IoT, vlanId: 64, networkIsolationEnabled: false)
        };

        // Act
        var issues = _analyzer.AnalyzeNetworkIsolation(networks);

        // Assert
        issues.Should().HaveCount(3);
        issues.Should().Contain(i => i.Type == "SECURITY_NETWORK_NOT_ISOLATED");
        issues.Should().Contain(i => i.Type == "MGMT_NETWORK_NOT_ISOLATED");
        issues.Should().Contain(i => i.Type == "IOT_NETWORK_NOT_ISOLATED");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_FirewallRuleBlocksToAny_NoIssue()
    {
        // Network without isolation setting, but has firewall rule blocking to ANY destination
        var networkId = "mgmt-net-id";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, networkIsolationEnabled: false, id: networkId)
        };
        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-mgmt-outbound",
                Name = "Block Management Outbound",
                Enabled = true,
                Action = "drop",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { networkId },
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            }
        };

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeNetworkIsolation_FirewallRuleBlocksToOtherNetworks_NoIssue()
    {
        // Network without isolation setting, but has firewall rule blocking to all other networks via Match Opposite
        var networkId = "security-net-id";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, vlanId: 42, networkIsolationEnabled: false, id: networkId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1, id: "home-net-id"),
            CreateNetwork("IoT", NetworkPurpose.IoT, vlanId: 64, id: "iot-net-id")
        };
        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-security-to-others",
                Name = "Block Security to Other Networks",
                Enabled = true,
                Action = "drop",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { networkId },
                DestinationMatchingTarget = "NETWORK",
                DestinationMatchOppositeNetworks = true,
                DestinationNetworkIds = new List<string> { networkId }, // Block to all EXCEPT self
                Protocol = "all"
            }
        };

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules);

        // Should not flag Security as not isolated (has firewall rule)
        issues.Should().NotContain(i => i.Type == "SECURITY_NETWORK_NOT_ISOLATED");
        // IoT should still be flagged (no isolation setting or rule)
        issues.Should().Contain(i => i.Type == "IOT_NETWORK_NOT_ISOLATED");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_BlockAheadOfAllow_NoIssue()
    {
        // The block is evaluated first, so the network really is isolated.
        var networkId = "security-net-id";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, vlanId: 42, networkIsolationEnabled: false, id: networkId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1, id: "home-net-id")
        };
        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-security-outbound",
                Name = "Block Security Outbound",
                Index = 1,
                Enabled = true,
                Action = "drop",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { networkId },
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            },
            new()
            {
                Id = "allow-security-anything",
                Name = "Allow Security Anywhere",
                Index = 5000,
                Enabled = true,
                Action = "accept",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { networkId },
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            }
        };

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules);

        issues.Should().NotContain(i => i.Type == "SECURITY_NETWORK_NOT_ISOLATED");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_AllowAheadOfBlock_ReturnsCriticalIssue()
    {
        // First-match wins on the console, so the allow at index 1 defeats the block at 5000
        // and the network is not isolated at all.
        var networkId = "security-net-id";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, vlanId: 42, networkIsolationEnabled: false, id: networkId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1, id: "home-net-id")
        };
        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "allow-security-anything",
                Name = "Allow Security Anywhere",
                Index = 1,
                Enabled = true,
                Action = "accept",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { networkId },
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            },
            new()
            {
                Id = "block-security-outbound",
                Name = "Block Security Outbound",
                Index = 5000,
                Enabled = true,
                Action = "drop",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { networkId },
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            }
        };

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules);

        issues.Should().Contain(i => i.Type == "SECURITY_NETWORK_NOT_ISOLATED");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_RespondOnlyAllowAheadOfBlock_NoIssue()
    {
        // A RESPOND_ONLY allow passes return traffic only, so it does not open the network
        // and the block behind it still isolates.
        var networkId = "security-net-id";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, vlanId: 42, networkIsolationEnabled: false, id: networkId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1, id: "home-net-id")
        };
        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "allow-security-return",
                Name = "Allow Security Return Traffic",
                Index = 1,
                Enabled = true,
                Action = "accept",
                ConnectionStateType = "RESPOND_ONLY",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { networkId },
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            },
            new()
            {
                Id = "block-security-outbound",
                Name = "Block Security Outbound",
                Index = 5000,
                Enabled = true,
                Action = "drop",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { networkId },
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            }
        };

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules);

        issues.Should().NotContain(i => i.Type == "SECURITY_NETWORK_NOT_ISOLATED");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_PortSpecificBlockOnly_ReturnsCriticalIssue()
    {
        // A block on one port is not isolation, whatever its position.
        var networkId = "security-net-id";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, vlanId: 42, networkIsolationEnabled: false, id: networkId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1, id: "home-net-id")
        };
        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-security-ssh",
                Name = "Block Security SSH",
                Index = 1,
                Enabled = true,
                Action = "drop",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { networkId },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "22",
                Protocol = "tcp"
            }
        };

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules);

        issues.Should().Contain(i => i.Type == "SECURITY_NETWORK_NOT_ISOLATED");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_FirewallRuleDisabled_StillFlagsIssue()
    {
        // Disabled firewall rule should not count as isolation
        var networkId = "mgmt-net-id";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, networkIsolationEnabled: false, id: networkId)
        };
        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-mgmt-outbound",
                Name = "Block Management Outbound",
                Enabled = false, // Disabled!
                Action = "drop",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { networkId },
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            }
        };

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules);

        issues.Should().ContainSingle(i => i.Type == "MGMT_NETWORK_NOT_ISOLATED");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_FirewallRuleAllowAction_StillFlagsIssue()
    {
        // Allow rule should not count as isolation
        var networkId = "mgmt-net-id";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, networkIsolationEnabled: false, id: networkId)
        };
        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "allow-mgmt-outbound",
                Name = "Allow Management Outbound",
                Enabled = true,
                Action = "accept", // Allow, not block!
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { networkId },
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            }
        };

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules);

        issues.Should().ContainSingle(i => i.Type == "MGMT_NETWORK_NOT_ISOLATED");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_Rfc1918BlockRule_NoIssue()
    {
        // RFC1918-to-RFC1918 block rule with IP-based source and destination should
        // count as isolation, since it blocks all private-to-private traffic
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, vlanId: 30, networkIsolationEnabled: false, id: "sec-net"),
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, networkIsolationEnabled: false, id: "mgmt-net"),
            CreateNetwork("IoT", NetworkPurpose.IoT, vlanId: 20, networkIsolationEnabled: false, id: "iot-net"),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1, id: "home-net"),
        };
        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "rfc1918-block",
                Name = "Block RFC1918 to RFC1918",
                Enabled = true,
                Action = "drop",
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                Protocol = "all"
            }
        };

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules);

        // None of the networks should be flagged as not isolated
        issues.Should().NotContain(i => i.Type == "SECURITY_NETWORK_NOT_ISOLATED",
            "RFC1918 block rule isolates Security network");
        issues.Should().NotContain(i => i.Type == "MGMT_NETWORK_NOT_ISOLATED",
            "RFC1918 block rule isolates Management network");
        issues.Should().NotContain(i => i.Type == "IOT_NETWORK_NOT_ISOLATED",
            "RFC1918 block rule isolates IoT network");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_FirewallRuleSpecificPort_StillFlagsIssue()
    {
        // Rule blocking only specific port should not count as full isolation
        var networkId = "mgmt-net-id";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, networkIsolationEnabled: false, id: networkId)
        };
        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-mgmt-ssh",
                Name = "Block Management SSH",
                Enabled = true,
                Action = "drop",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { networkId },
                DestinationMatchingTarget = "ANY",
                Protocol = "tcp",
                DestinationPort = "22" // Only blocks SSH, not all traffic
            }
        };

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules);

        issues.Should().ContainSingle(i => i.Type == "MGMT_NETWORK_NOT_ISOLATED");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_CustomZoneBlockToInternalZone_NoIssue()
    {
        // Management network in a custom zone with a block rule to the Internal zone.
        // All other networks are in the Internal zone, so the block covers everything.
        var internalZoneId = "zone-internal-001";
        var mgmtZoneId = "zone-mgmt-custom";

        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99,
                networkIsolationEnabled: false, id: "mgmt-net", firewallZoneId: mgmtZoneId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1,
                id: "home-net", firewallZoneId: internalZoneId),
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, vlanId: 64,
                id: "iot-net", firewallZoneId: internalZoneId)
        };

        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-mgmt-to-internal",
                Name = "Block Management to Internal",
                Enabled = true,
                Action = "drop",
                SourceZoneId = mgmtZoneId,
                DestinationZoneId = internalZoneId,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            }
        };

        var zones = new List<UniFiFirewallZone>
        {
            new() { Id = internalZoneId, ZoneKey = "internal", Name = "Internal" },
            new() { Id = mgmtZoneId, ZoneKey = "mgmt", Name = "Management" }
        };
        var zoneLookup = new FirewallZoneLookup(zones);

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules, zoneLookup);

        issues.Should().NotContain(i => i.Type == "MGMT_NETWORK_NOT_ISOLATED",
            "management network is isolated via custom zone block rule to Internal zone");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_CustomZoneMultipleBlockRulesToAllZones_NoIssue()
    {
        // Management network in a custom zone with separate block rules to Internal and IoT zones.
        // All other networks are covered by the combination of rules.
        var internalZoneId = "zone-internal-001";
        var iotZoneId = "zone-iot-002";
        var mgmtZoneId = "zone-mgmt-custom";

        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99,
                networkIsolationEnabled: false, id: "mgmt-net", firewallZoneId: mgmtZoneId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1,
                id: "home-net", firewallZoneId: internalZoneId),
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, vlanId: 64,
                id: "iot-net", firewallZoneId: iotZoneId)
        };

        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-mgmt-to-internal",
                Name = "Block Management to Internal",
                Enabled = true,
                Action = "drop",
                SourceZoneId = mgmtZoneId,
                DestinationZoneId = internalZoneId,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            },
            new()
            {
                Id = "block-mgmt-to-iot",
                Name = "Block Management to IoT",
                Enabled = true,
                Action = "drop",
                SourceZoneId = mgmtZoneId,
                DestinationZoneId = iotZoneId,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            }
        };

        var zones = new List<UniFiFirewallZone>
        {
            new() { Id = internalZoneId, ZoneKey = "internal", Name = "Internal" },
            new() { Id = iotZoneId, ZoneKey = "iot", Name = "IoT" },
            new() { Id = mgmtZoneId, ZoneKey = "mgmt", Name = "Management" }
        };
        var zoneLookup = new FirewallZoneLookup(zones);

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules, zoneLookup);

        issues.Should().NotContain(i => i.Type == "MGMT_NETWORK_NOT_ISOLATED",
            "management network is isolated via block rules to all other zones");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_CustomZonePartialBlockRules_StillFlagsIssue()
    {
        // Management network in custom zone, but only blocks to Internal zone.
        // IoT network is in a separate zone with no block rule - not fully isolated.
        var internalZoneId = "zone-internal-001";
        var iotZoneId = "zone-iot-002";
        var mgmtZoneId = "zone-mgmt-custom";

        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99,
                networkIsolationEnabled: false, id: "mgmt-net", firewallZoneId: mgmtZoneId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1,
                id: "home-net", firewallZoneId: internalZoneId),
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, vlanId: 64,
                id: "iot-net", firewallZoneId: iotZoneId)
        };

        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-mgmt-to-internal",
                Name = "Block Management to Internal",
                Enabled = true,
                Action = "drop",
                SourceZoneId = mgmtZoneId,
                DestinationZoneId = internalZoneId,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            }
            // No rule blocking to IoT zone!
        };

        var zones = new List<UniFiFirewallZone>
        {
            new() { Id = internalZoneId, ZoneKey = "internal", Name = "Internal" },
            new() { Id = iotZoneId, ZoneKey = "iot", Name = "IoT" },
            new() { Id = mgmtZoneId, ZoneKey = "mgmt", Name = "Management" }
        };
        var zoneLookup = new FirewallZoneLookup(zones);

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules, zoneLookup);

        issues.Should().ContainSingle(i => i.Type == "MGMT_NETWORK_NOT_ISOLATED",
            "management network is not fully isolated - IoT zone is not blocked");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_CustomZoneNoBlockRules_StillFlagsIssue()
    {
        // Management network in a custom zone with no block rules at all.
        var internalZoneId = "zone-internal-001";
        var mgmtZoneId = "zone-mgmt-custom";

        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99,
                networkIsolationEnabled: false, id: "mgmt-net", firewallZoneId: mgmtZoneId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1,
                id: "home-net", firewallZoneId: internalZoneId)
        };

        var firewallRules = new List<FirewallRule>();

        var zones = new List<UniFiFirewallZone>
        {
            new() { Id = internalZoneId, ZoneKey = "internal", Name = "Internal" },
            new() { Id = mgmtZoneId, ZoneKey = "mgmt", Name = "Management" }
        };
        var zoneLookup = new FirewallZoneLookup(zones);

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules, zoneLookup);

        issues.Should().ContainSingle(i => i.Type == "MGMT_NETWORK_NOT_ISOLATED",
            "management network has no block rules and is not isolated");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_BlockToExternalZoneDoesNotCountAsIsolation()
    {
        // A rule blocking mgmt → External (WAN) zone does NOT isolate from internal networks.
        var internalZoneId = "zone-internal-001";
        var externalZoneId = "zone-external-002";
        var mgmtZoneId = "zone-mgmt-custom";

        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99,
                networkIsolationEnabled: false, id: "mgmt-net", firewallZoneId: mgmtZoneId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1,
                id: "home-net", firewallZoneId: internalZoneId)
        };

        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-mgmt-to-wan",
                Name = "Block Management Internet",
                Enabled = true,
                Action = "drop",
                SourceZoneId = mgmtZoneId,
                DestinationZoneId = externalZoneId,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            }
        };

        var zones = new List<UniFiFirewallZone>
        {
            new() { Id = internalZoneId, ZoneKey = "internal", Name = "Internal" },
            new() { Id = externalZoneId, ZoneKey = "external", Name = "External" },
            new() { Id = mgmtZoneId, ZoneKey = "mgmt", Name = "Management" }
        };
        var zoneLookup = new FirewallZoneLookup(zones);

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules, zoneLookup);

        issues.Should().ContainSingle(i => i.Type == "MGMT_NETWORK_NOT_ISOLATED",
            "blocking to WAN/External zone does not isolate from internal networks");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_MatchOppositeWithMultipleExclusions_StillFlagsIssue()
    {
        // Match Opposite with the source network AND another network in the exclusion list.
        // The other network should NOT be blocked, so isolation is incomplete.
        var networkId = "mgmt-net";
        var friendNetId = "friend-net";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99,
                networkIsolationEnabled: false, id: networkId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1, id: "home-net"),
            CreateNetwork("Friend Network", NetworkPurpose.Home, vlanId: 50, id: friendNetId)
        };

        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-mgmt-except-self-and-friend",
                Name = "Block Management (except self and friend)",
                Enabled = true,
                Action = "drop",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { networkId },
                DestinationMatchingTarget = "NETWORK",
                DestinationMatchOppositeNetworks = true,
                DestinationNetworkIds = new List<string> { networkId, friendNetId },
                Protocol = "all"
            }
        };

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules);

        issues.Should().ContainSingle(i => i.Type == "MGMT_NETWORK_NOT_ISOLATED",
            "Match Opposite excludes friend network from the block, so management is not fully isolated");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_SecurityNetworkInCustomZone_NoIssue()
    {
        // Security network in custom zone should also be recognized as isolated via zone rules.
        var internalZoneId = "zone-internal-001";
        var securityZoneId = "zone-security-custom";

        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                networkIsolationEnabled: false, id: "security-net", firewallZoneId: securityZoneId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1,
                id: "home-net", firewallZoneId: internalZoneId)
        };

        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-security-to-internal",
                Name = "Block Security to Internal",
                Enabled = true,
                Action = "drop",
                SourceZoneId = securityZoneId,
                DestinationZoneId = internalZoneId,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            }
        };

        var zones = new List<UniFiFirewallZone>
        {
            new() { Id = internalZoneId, ZoneKey = "internal", Name = "Internal" },
            new() { Id = securityZoneId, ZoneKey = "security", Name = "Security" }
        };
        var zoneLookup = new FirewallZoneLookup(zones);

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules, zoneLookup);

        issues.Should().NotContain(i => i.Type == "SECURITY_NETWORK_NOT_ISOLATED",
            "security network is isolated via custom zone block rule");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_IoTNetworkInCustomZone_NoIssue()
    {
        // IoT network in custom zone should also be recognized as isolated via zone rules.
        var internalZoneId = "zone-internal-001";
        var iotZoneId = "zone-iot-custom";

        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, vlanId: 64,
                networkIsolationEnabled: false, id: "iot-net", firewallZoneId: iotZoneId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1,
                id: "home-net", firewallZoneId: internalZoneId)
        };

        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-iot-to-internal",
                Name = "Block IoT to Internal",
                Enabled = true,
                Action = "drop",
                SourceZoneId = iotZoneId,
                DestinationZoneId = internalZoneId,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            }
        };

        var zones = new List<UniFiFirewallZone>
        {
            new() { Id = internalZoneId, ZoneKey = "internal", Name = "Internal" },
            new() { Id = iotZoneId, ZoneKey = "iot", Name = "IoT" }
        };
        var zoneLookup = new FirewallZoneLookup(zones);

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules, zoneLookup);

        issues.Should().NotContain(i => i.Type == "IOT_NETWORK_NOT_ISOLATED",
            "IoT network is isolated via custom zone block rule");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_InternalToInternalZoneRule_NoIssue()
    {
        // Regression: a block rule with both source and destination zone = Internal should still work.
        var internalZoneId = "zone-internal-001";

        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99,
                networkIsolationEnabled: false, id: "mgmt-net", firewallZoneId: internalZoneId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1,
                id: "home-net", firewallZoneId: internalZoneId)
        };

        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-mgmt-internal",
                Name = "Block Management to Other Internal Networks",
                Enabled = true,
                Action = "drop",
                SourceZoneId = internalZoneId,
                DestinationZoneId = internalZoneId,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-net" },
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            }
        };

        var zones = new List<UniFiFirewallZone>
        {
            new() { Id = internalZoneId, ZoneKey = "internal", Name = "Internal" }
        };
        var zoneLookup = new FirewallZoneLookup(zones);

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules, zoneLookup);

        issues.Should().NotContain(i => i.Type == "MGMT_NETWORK_NOT_ISOLATED",
            "Internal-to-Internal zone rule should still work for isolation");
    }

    [Fact]
    public void AnalyzeNetworkIsolation_DisabledCustomZoneRule_StillFlagsIssue()
    {
        // Regression: disabled zone-based rule should not count as isolation.
        var internalZoneId = "zone-internal-001";
        var mgmtZoneId = "zone-mgmt-custom";

        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99,
                networkIsolationEnabled: false, id: "mgmt-net", firewallZoneId: mgmtZoneId),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1,
                id: "home-net", firewallZoneId: internalZoneId)
        };

        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-mgmt-to-internal",
                Name = "Block Management to Internal",
                Enabled = false, // Disabled!
                Action = "drop",
                SourceZoneId = mgmtZoneId,
                DestinationZoneId = internalZoneId,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                Protocol = "all"
            }
        };

        var zones = new List<UniFiFirewallZone>
        {
            new() { Id = internalZoneId, ZoneKey = "internal", Name = "Internal" },
            new() { Id = mgmtZoneId, ZoneKey = "mgmt", Name = "Management" }
        };
        var zoneLookup = new FirewallZoneLookup(zones);

        var issues = _analyzer.AnalyzeNetworkIsolation(networks, "Gateway", firewallRules, zoneLookup);

        issues.Should().ContainSingle(i => i.Type == "MGMT_NETWORK_NOT_ISOLATED",
            "disabled zone rule should not count as isolation");
    }

    #endregion

    #region ClassifyNetwork Tests

    [Theory]
    [InlineData("IoT Devices", NetworkPurpose.IoT)]
    [InlineData("Smart Home", NetworkPurpose.IoT)]
    [InlineData("Home Automation", NetworkPurpose.IoT)]
    [InlineData("Zero Trust", NetworkPurpose.IoT)]
    public void ClassifyNetwork_IoTPatterns_ReturnsIoT(string networkName, NetworkPurpose expected)
    {
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Entertainment", NetworkPurpose.Media)]
    [InlineData("Entertainment VLAN", NetworkPurpose.Media)]
    [InlineData("Streaming Devices", NetworkPurpose.Media)]
    [InlineData("Home Theater", NetworkPurpose.Media)]
    [InlineData("Theatre Room", NetworkPurpose.Media)]
    [InlineData("Recreation Room", NetworkPurpose.Media)]
    [InlineData("Living Room", NetworkPurpose.Media)]
    public void ClassifyNetwork_MediaPatterns_ReturnsMedia(string networkName, NetworkPurpose expected)
    {
        // Entertainment/media networks should classify as Media
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Media Room")]        // Word boundary match for "media"
    [InlineData("Media Devices")]     // Word boundary match for "media"
    [InlineData("AV Equipment")]      // Word boundary match for "av"
    [InlineData("A/V Room")]          // Explicit "a/v" pattern match
    [InlineData("TV Network")]        // Word boundary match for "tv"
    [InlineData("Smart TV")]          // Word boundary match for "tv"
    public void ClassifyNetwork_MediaWordBoundary_ReturnsMedia(string networkName)
    {
        // Media patterns with word boundary should match Media
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(NetworkPurpose.Media);
    }

    [Theory]
    [InlineData("Dave's Network")]    // "Dave" contains "av" but shouldn't match due to word boundary
    [InlineData("AVLAN")]             // "AVLAN" contains "av" but not as a word
    [InlineData("SocialMedia")]       // "SocialMedia" contains "media" but not as a word
    public void ClassifyNetwork_FalsePositivePatterns_DoesNotMatchMedia(string networkName)
    {
        // These patterns should NOT match Media due to word boundary requirements
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().NotBe(NetworkPurpose.Media);
    }

    [Theory]
    [InlineData("Cameras", NetworkPurpose.Security)]
    [InlineData("Security", NetworkPurpose.Security)]
    [InlineData("NVR Network", NetworkPurpose.Security)]
    [InlineData("Surveillance", NetworkPurpose.Security)]
    [InlineData("Protect", NetworkPurpose.Security)]
    [InlineData("NoT", NetworkPurpose.Security)]  // Network of Things
    [InlineData("NoT Network", NetworkPurpose.Security)]
    [InlineData("My-NoT-VLAN", NetworkPurpose.Security)]
    public void ClassifyNetwork_SecurityPatterns_ReturnsSecurity(string networkName, NetworkPurpose expected)
    {
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(expected);
    }

    [Fact]
    public void ClassifyNetwork_HotspotDoesNotMatchNoT_ReturnsGuest()
    {
        // "Hotspot" contains "not" but should NOT match as Security due to word boundary check
        // Instead it should match as Guest due to "hotspot" pattern
        var result = _analyzer.ClassifyNetwork("Hotspot");
        result.Should().Be(NetworkPurpose.Guest);
    }

    [Theory]
    [InlineData("Management", NetworkPurpose.Management)]
    [InlineData("MGMT", NetworkPurpose.Management)]
    [InlineData("Admin Network", NetworkPurpose.Management)]
    [InlineData("Infrastructure", NetworkPurpose.Management)]
    [InlineData("Infra", NetworkPurpose.Management)]
    [InlineData("NET-INFRA", NetworkPurpose.Management)]
    [InlineData("Network Devices", NetworkPurpose.Management)]
    [InlineData("network-devices", NetworkPurpose.Management)]
    [InlineData("Network_Device", NetworkPurpose.Management)]
    [InlineData("Network Equipment", NetworkPurpose.Management)]
    [InlineData("Network Gear", NetworkPurpose.Management)]
    [InlineData("Guest Network Devices", NetworkPurpose.Guest)] // a name that says more wins
    [InlineData("Home Network Devices", NetworkPurpose.Home)]
    [InlineData("IoT Network Devices", NetworkPurpose.IoT)]
    [InlineData("Work Network Devices", NetworkPurpose.Corporate)]
    [InlineData("Security Network Equipment", NetworkPurpose.Security)]
    [InlineData("Network", NetworkPurpose.Unknown)]
    [InlineData("Devices", NetworkPurpose.Unknown)]
    public void ClassifyNetwork_ManagementPatterns_ReturnsManagement(string networkName, NetworkPurpose expected)
    {
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Guest", NetworkPurpose.Guest)]
    [InlineData("Visitors", NetworkPurpose.Guest)]
    [InlineData("Hotspot", NetworkPurpose.Guest)]
    [InlineData("WiFi Hotspot", NetworkPurpose.Guest)]
    public void ClassifyNetwork_GuestPatterns_ReturnsGuest(string networkName, NetworkPurpose expected)
    {
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Corporate", NetworkPurpose.Corporate)]
    [InlineData("Office", NetworkPurpose.Corporate)]
    [InlineData("Business", NetworkPurpose.Corporate)]
    public void ClassifyNetwork_CorporatePatterns_ReturnsCorporate(string networkName, NetworkPurpose expected)
    {
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Work Devices")]
    [InlineData("Work")]
    [InlineData("Work VLAN")]
    [InlineData("Remote Work")]
    [InlineData("Biz")]
    [InlineData("Biz Network")]
    [InlineData("Small Biz")]
    [InlineData("Biz-Network")]    // Hyphen is a word boundary
    [InlineData("Work-From-Home")] // Hyphen is a word boundary
    [InlineData("Branch Office")]
    [InlineData("Branch")]
    [InlineData("Shop Network")]
    [InlineData("Coffee Shop")]
    [InlineData("Staff Devices")]
    [InlineData("Staff")]
    [InlineData("Employee Network")]
    [InlineData("HQ")]
    [InlineData("HQ Network")]
    [InlineData("Store Network")]
    [InlineData("Store-WiFi")]
    [InlineData("Warehouse")]      // Substring pattern (not word boundary)
    public void ClassifyNetwork_CorporateWordBoundaryPatterns_ReturnsCorporate(string networkName)
    {
        // Word boundary patterns should match Corporate (e.g., "Work Devices" but not "Network")
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(NetworkPurpose.Corporate);
    }

    [Theory]
    [InlineData("Network")]
    [InlineData("My Network")]
    [InlineData("Home Network")]
    [InlineData("Guest Network")]
    [InlineData("IoT Network")]
    [InlineData("Homework")]
    [InlineData("Artwork Storage")]
    public void ClassifyNetwork_NetworkNames_DoNotMatchCorporate(string networkName)
    {
        // Names containing "network" or "work" as substring should NOT match Corporate
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().NotBe(NetworkPurpose.Corporate);
    }

    [Theory]
    [InlineData("Home", NetworkPurpose.Home)]
    [InlineData("Main", NetworkPurpose.Home)]
    [InlineData("Primary", NetworkPurpose.Home)]
    [InlineData("Family", NetworkPurpose.Home)]
    public void ClassifyNetwork_HomePatterns_ReturnsHome(string networkName, NetworkPurpose expected)
    {
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Gaming", NetworkPurpose.Gaming)]
    [InlineData("Gaming VLAN", NetworkPurpose.Gaming)]
    [InlineData("Gamers Network", NetworkPurpose.Gaming)]
    [InlineData("Xbox Network", NetworkPurpose.Gaming)]
    [InlineData("PlayStation VLAN", NetworkPurpose.Gaming)]
    [InlineData("Nintendo Devices", NetworkPurpose.Gaming)]
    [InlineData("Console Network", NetworkPurpose.Gaming)]
    [InlineData("LAN Party", NetworkPurpose.Gaming)]
    public void ClassifyNetwork_GamingPatterns_ReturnsGaming(string networkName, NetworkPurpose expected)
    {
        // Gaming networks should classify as Gaming - same trust level as Home
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Game Room")]      // Word boundary match for "game"
    [InlineData("Games")]          // Explicit "games" pattern match
    [InlineData("Game Network")]   // Word boundary match for "game"
    public void ClassifyNetwork_GameWordBoundary_ReturnsGaming(string networkName)
    {
        // "Game" with word boundary should match Gaming
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(NetworkPurpose.Gaming);
    }

    [Fact]
    public void ClassifyNetwork_GameChangerCompany_DoesNotMatchHome()
    {
        // "GameChanger" should NOT match "game" due to word boundary requirement
        // It should fall through to Unknown since there's no other pattern match
        var result = _analyzer.ClassifyNetwork("GameChanger Corp");
        result.Should().Be(NetworkPurpose.Unknown);
    }

    [Theory]
    [InlineData("Server VLAN", NetworkPurpose.Server)]
    [InlineData("Servers", NetworkPurpose.Server)]
    [InlineData("Data Center", NetworkPurpose.Server)]
    [InlineData("Datacenter", NetworkPurpose.Server)]
    [InlineData("Hypervisor Network", NetworkPurpose.Server)]
    [InlineData("Hosting", NetworkPurpose.Server)]
    public void ClassifyNetwork_ServerPatterns_ReturnsServer(string networkName, NetworkPurpose expected)
    {
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Compute VLAN")]
    [InlineData("Data VLAN")]
    [InlineData("Domain Controllers")]
    [InlineData("VM Network")]
    [InlineData("Lab")]
    [InlineData("Lab Network")]
    [InlineData("Services VLAN")]
    [InlineData("Rack 1")]
    [InlineData("Cluster")]
    [InlineData("Backend")]
    [InlineData("Virtual Machines")]
    public void ClassifyNetwork_ServerWordBoundaryPatterns_ReturnsServer(string networkName)
    {
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(NetworkPurpose.Server);
    }

    [Theory]
    [InlineData("ViewModel App")]      // "vm" embedded in "ViewModel"
    [InlineData("Collaborative")]      // "lab" embedded in "Collaborative"
    [InlineData("DataService")]        // "data" embedded without boundary
    public void ClassifyNetwork_ServerWordBoundary_EmbeddedPatterns_DoNotMatch(string networkName)
    {
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().NotBe(NetworkPurpose.Server);
    }

    [Fact]
    public void ClassifyNetwork_ExplicitGuestPurpose_ReturnsGuest()
    {
        var result = _analyzer.ClassifyNetwork("Any Name", purpose: "guest");
        result.Should().Be(NetworkPurpose.Guest);
    }

    [Fact]
    public void ClassifyNetwork_Vlan1WithUnknownName_ReturnsManagement()
    {
        // VLAN 1 with unknown name defaults to Management (enterprise native VLAN convention)
        var result = _analyzer.ClassifyNetwork("MyVlan", vlanId: 1, dhcpEnabled: true);
        result.Should().Be(NetworkPurpose.Management);
    }

    [Fact]
    public void ClassifyNetwork_Vlan1WithHomeName_ReturnsHome()
    {
        // VLAN 1 with home-like name returns Home (residential setup)
        var result = _analyzer.ClassifyNetwork("Home Network", vlanId: 1, dhcpEnabled: true);
        result.Should().Be(NetworkPurpose.Home);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("Default")]
    [InlineData("Default Network")]
    public void ClassifyNetwork_DefaultName_ReturnsHome(string networkName)
    {
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(NetworkPurpose.Home);
    }

    [Fact]
    public void ClassifyNetwork_LanName_ReturnsHome()
    {
        var result = _analyzer.ClassifyNetwork("LAN");
        result.Should().Be(NetworkPurpose.Home);
    }

    [Theory]
    [InlineData("Main")]
    [InlineData("main")]
    [InlineData("Main Network")]
    public void ClassifyNetwork_MainName_ReturnsHome(string networkName)
    {
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(NetworkPurpose.Home);
    }

    [Fact]
    public void ClassifyNetwork_UnknownName_ReturnsUnknown()
    {
        // Use a name that doesn't match any patterns (avoid "work", "home", "guest", etc.)
        var result = _analyzer.ClassifyNetwork("MyCustomVlan");
        result.Should().Be(NetworkPurpose.Unknown);
    }

    #endregion

    #region Word Boundary Edge Cases

    // Tests verifying word boundary matching works with various delimiters

    [Theory]
    [InlineData("work-devices", NetworkPurpose.Corporate)]     // Hyphen before
    [InlineData("my-work-vlan", NetworkPurpose.Corporate)]     // Hyphen both sides
    [InlineData("remote-work", NetworkPurpose.Corporate)]      // Hyphen after
    [InlineData("biz-lan", NetworkPurpose.Corporate)]          // Hyphen after
    [InlineData("my-biz-network", NetworkPurpose.Corporate)]   // Hyphen both sides
    public void ClassifyNetwork_WordBoundary_HyphenDelimiter_Matches(string networkName, NetworkPurpose expected)
    {
        // Hyphens should act as word boundaries
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("work_devices", NetworkPurpose.Corporate)]     // Underscore before
    [InlineData("my_work_vlan", NetworkPurpose.Corporate)]     // Underscore both sides
    [InlineData("biz_lan", NetworkPurpose.Corporate)]          // Underscore after
    public void ClassifyNetwork_WordBoundary_UnderscoreDelimiter_Matches(string networkName, NetworkPurpose expected)
    {
        // Underscores should act as word boundaries
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("work123", NetworkPurpose.Corporate)]          // Number after
    [InlineData("123work", NetworkPurpose.Corporate)]          // Number before
    [InlineData("vlan10work", NetworkPurpose.Corporate)]       // Number before
    [InlineData("biz2024", NetworkPurpose.Corporate)]          // Number after
    public void ClassifyNetwork_WordBoundary_NumberDelimiter_Matches(string networkName, NetworkPurpose expected)
    {
        // Numbers are not letters, so they should act as word boundaries
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("media-room", NetworkPurpose.Media)]            // Hyphen delimiter
    [InlineData("av-equipment", NetworkPurpose.Media)]         // Hyphen delimiter
    [InlineData("tv-network", NetworkPurpose.Media)]           // Hyphen delimiter
    [InlineData("game-room", NetworkPurpose.Gaming)]           // Hyphen delimiter
    [InlineData("not-vlan", NetworkPurpose.Security)]          // Hyphen delimiter for "NoT"
    public void ClassifyNetwork_WordBoundary_HyphenDelimiter_OtherPatterns(string networkName, NetworkPurpose expected)
    {
        // Verify hyphen word boundaries work for all word boundary pattern types
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("rework")]           // "work" embedded in word
    [InlineData("coworking")]        // "work" embedded in word
    [InlineData("networkadmin")]     // "work" embedded in "network"
    [InlineData("bizarro")]          // "biz" embedded in word
    [InlineData("workshop")]         // "shop" embedded in word
    [InlineData("shopify")]          // "shop" embedded in word
    [InlineData("stafford")]         // "staff" embedded in word
    [InlineData("restore")]          // "store" embedded in word
    [InlineData("datastore")]        // "store" embedded in word
    [InlineData("branching")]        // "branch" embedded in word
    public void ClassifyNetwork_WordBoundary_EmbeddedPatterns_DoNotMatch(string networkName)
    {
        // Patterns embedded within words (no boundary) should NOT match
        var result = _analyzer.ClassifyNetwork(networkName);
        result.Should().NotBe(NetworkPurpose.Corporate);
    }

    [Theory]
    [InlineData("multimedia")]       // "media" embedded in word
    [InlineData("activision")]       // "tv" embedded in word (a-tv-ision)
    [InlineData("pregame")]          // "game" embedded in word
    public void ClassifyNetwork_WordBoundary_EmbeddedPatterns_DoNotMatchOther(string networkName)
    {
        // Verify embedded patterns don't match for other word boundary patterns
        var result = _analyzer.ClassifyNetwork(networkName);
        // These should all be Unknown since none of the patterns match
        result.Should().Be(NetworkPurpose.Unknown);
    }

    #endregion

    #region Flag-Based Classification Adjustment Tests

    // Home/Corporate networks with no internet should be reclassified

    [Fact]
    public void ClassifyNetwork_HomeNameNoInternetAndIsolated_ReturnsSecurity()
    {
        // A network named "Home" but with no internet and isolated is probably a misnamed security VLAN
        var result = _analyzer.ClassifyNetwork("Home Network",
            networkIsolationEnabled: true, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Security);
    }

    [Fact]
    public void ClassifyNetwork_HomeNameNoInternetNotIsolated_ReturnsUnknown()
    {
        // A network named "Home" but with no internet and not isolated - unusual, can't determine
        var result = _analyzer.ClassifyNetwork("Home Network",
            networkIsolationEnabled: false, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Unknown);
    }

    [Fact]
    public void ClassifyNetwork_CorporateNameNoInternetAndIsolated_ReturnsSecurity()
    {
        // A network named "Corporate" but with no internet and isolated is probably a misnamed security VLAN
        var result = _analyzer.ClassifyNetwork("Corporate LAN",
            networkIsolationEnabled: true, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Security);
    }

    [Fact]
    public void ClassifyNetwork_CorporateNameNoInternetNotIsolated_ReturnsUnknown()
    {
        // A network named "Corporate" but with no internet and not isolated - unusual
        var result = _analyzer.ClassifyNetwork("Corporate LAN",
            networkIsolationEnabled: false, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Unknown);
    }

    [Fact]
    public void ClassifyNetwork_PrivateCamerasNoInternetIsolated_ReturnsSecurity()
    {
        // "Private" matches Home pattern, but no internet + isolated = Security
        // This is a common naming pattern for camera VLANs
        var result = _analyzer.ClassifyNetwork("Private Cameras",
            networkIsolationEnabled: true, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Security);
    }

    [Fact]
    public void ClassifyNetwork_TrustedDevicesNoInternetIsolated_ReturnsSecurity()
    {
        // "Trusted" matches Home pattern, but no internet + isolated = Security
        var result = _analyzer.ClassifyNetwork("Trusted Devices",
            networkIsolationEnabled: true, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Security);
    }

    // Home/Corporate with internet should remain unchanged

    [Fact]
    public void ClassifyNetwork_HomeNameWithInternet_ReturnsHome()
    {
        // Home network with internet enabled should stay Home
        var result = _analyzer.ClassifyNetwork("Home Network",
            networkIsolationEnabled: false, internetAccessEnabled: true);
        result.Should().Be(NetworkPurpose.Home);
    }

    [Fact]
    public void ClassifyNetwork_CorporateNameWithInternet_ReturnsCorporate()
    {
        // Corporate network with internet enabled should stay Corporate
        var result = _analyzer.ClassifyNetwork("Corporate LAN",
            networkIsolationEnabled: false, internetAccessEnabled: true);
        result.Should().Be(NetworkPurpose.Corporate);
    }

    // Unknown networks with isolation flags should be inferred

    [Fact]
    public void ClassifyNetwork_UnknownNameIsolatedNoInternet_ReturnsSecurity()
    {
        // Unknown name + isolated + no internet = likely security/camera VLAN
        var result = _analyzer.ClassifyNetwork("VLAN42",
            networkIsolationEnabled: true, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Security);
    }

    [Fact]
    public void ClassifyNetwork_UnknownNameIsolatedWithInternet_ReturnsIoT()
    {
        // Unknown name + isolated + internet = likely IoT (needs internet for updates/cloud)
        var result = _analyzer.ClassifyNetwork("VLAN42",
            networkIsolationEnabled: true, internetAccessEnabled: true);
        result.Should().Be(NetworkPurpose.IoT);
    }

    [Fact]
    public void ClassifyNetwork_UnknownNameNotIsolated_ReturnsUnknown()
    {
        // Unknown name + not isolated = still unknown
        var result = _analyzer.ClassifyNetwork("VLAN42",
            networkIsolationEnabled: false, internetAccessEnabled: true);
        result.Should().Be(NetworkPurpose.Unknown);
    }

    // Name patterns should still take precedence when flags match expected behavior

    [Fact]
    public void ClassifyNetwork_SecurityNameIsolatedNoInternet_ReturnsSecurity()
    {
        // Security name + isolated + no internet = Security (flags confirm)
        var result = _analyzer.ClassifyNetwork("Security Cameras",
            networkIsolationEnabled: true, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Security);
    }

    [Fact]
    public void ClassifyNetwork_IoTNameIsolatedWithInternet_ReturnsIoT()
    {
        // IoT name + isolated + internet = IoT (flags confirm)
        var result = _analyzer.ClassifyNetwork("IoT Devices",
            networkIsolationEnabled: true, internetAccessEnabled: true);
        result.Should().Be(NetworkPurpose.IoT);
    }

    [Fact]
    public void ClassifyNetwork_ManagementNameIsolated_ReturnsManagement()
    {
        // Management name + isolated = Management (flags confirm)
        var result = _analyzer.ClassifyNetwork("Management",
            networkIsolationEnabled: true, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Management);
    }

    // Null flags should not affect classification

    [Fact]
    public void ClassifyNetwork_HomeNameNullFlags_ReturnsHome()
    {
        // When flags are null, classification should be based on name only
        var result = _analyzer.ClassifyNetwork("Home Network",
            networkIsolationEnabled: null, internetAccessEnabled: null);
        result.Should().Be(NetworkPurpose.Home);
    }

    [Fact]
    public void ClassifyNetwork_UnknownNameNullFlags_ReturnsUnknown()
    {
        // Unknown name with null flags stays Unknown
        var result = _analyzer.ClassifyNetwork("VLAN42",
            networkIsolationEnabled: null, internetAccessEnabled: null);
        result.Should().Be(NetworkPurpose.Unknown);
    }

    [Fact]
    public void ClassifyNetwork_HomeNameInternetNullIsolationTrue_ReturnsHome()
    {
        // Internet flag is null but isolation is true - no reclassification without internet flag
        var result = _analyzer.ClassifyNetwork("Home Network",
            networkIsolationEnabled: true, internetAccessEnabled: null);
        result.Should().Be(NetworkPurpose.Home);
    }

    // Guest networks should not be affected by flags

    [Fact]
    public void ClassifyNetwork_GuestNameNoInternet_ReturnsGuest()
    {
        // Guest networks are identified by name, flags don't override
        var result = _analyzer.ClassifyNetwork("Guest WiFi",
            networkIsolationEnabled: true, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Guest);
    }

    [Fact]
    public void ClassifyNetwork_ExplicitGuestPurposeNoInternet_ReturnsGuest()
    {
        // UniFi explicit guest purpose takes highest priority
        var result = _analyzer.ClassifyNetwork("Any Network", purpose: "guest",
            networkIsolationEnabled: true, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Guest);
    }

    // Edge case: Name strongly suggests one type but flags contradict

    [Fact]
    public void ClassifyNetwork_SecurityNameNotIsolatedWithInternet_ReturnsSecurity()
    {
        // Security name should still classify as Security even with "wrong" flags
        // (the audit rules will flag this as a configuration issue)
        var result = _analyzer.ClassifyNetwork("Security Cameras",
            networkIsolationEnabled: false, internetAccessEnabled: true);
        result.Should().Be(NetworkPurpose.Security);
    }

    [Fact]
    public void ClassifyNetwork_IoTNameNotIsolatedNoInternet_ReturnsIoT()
    {
        // IoT name should still classify as IoT even with unusual flags
        var result = _analyzer.ClassifyNetwork("Smart Home Devices",
            networkIsolationEnabled: false, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.IoT);
    }

    // VLAN 1 special handling with flags - VLAN 1 is always Management (enterprise convention)

    [Fact]
    public void ClassifyNetwork_Vlan1DefaultNameNoInternetIsolated_ReturnsManagement()
    {
        // VLAN 1 with no internet + isolated still becomes Management (enterprise native VLAN)
        var result = _analyzer.ClassifyNetwork("Default",
            vlanId: 1, networkIsolationEnabled: true, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Management);
    }

    [Fact]
    public void ClassifyNetwork_Vlan1HomeNameNoInternetIsolated_ReturnsManagement()
    {
        // VLAN 1 with Home-like name but unusual flags still becomes Management
        var result = _analyzer.ClassifyNetwork("Home Network",
            vlanId: 1, networkIsolationEnabled: true, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Management);
    }

    [Fact]
    public void ClassifyNetwork_NonVlan1DefaultNameNoInternetIsolated_ReturnsSecurity()
    {
        // Non-VLAN-1 "Default" with no internet + isolated = Security (misnamed camera VLAN)
        var result = _analyzer.ClassifyNetwork("Default",
            vlanId: 50, networkIsolationEnabled: true, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Security);
    }

    [Fact]
    public void ClassifyNetwork_DefaultNameWithInternet_ReturnsHome()
    {
        // "Default" on VLAN 1 with internet stays Home
        var result = _analyzer.ClassifyNetwork("Default",
            vlanId: 1, networkIsolationEnabled: false, internetAccessEnabled: true);
        result.Should().Be(NetworkPurpose.Home);
    }

    [Fact]
    public void ClassifyNetwork_Vlan1NoPatternMatchNoInternetIsolated_ReturnsManagement()
    {
        // VLAN 1 with no pattern match becomes Management regardless of flags
        var result = _analyzer.ClassifyNetwork("MyNetwork",
            vlanId: 1, networkIsolationEnabled: true, internetAccessEnabled: false);
        result.Should().Be(NetworkPurpose.Management);
    }

    #endregion

    #region Network Type Check Tests

    [Theory]
    [InlineData("IoT Devices", true)]
    [InlineData("Smart Home", true)]
    [InlineData("Entertainment", false)]      // Entertainment patterns classify as Media, not IoT
    [InlineData("Streaming Devices", false)]  // Streaming patterns classify as Media, not IoT
    [InlineData("Media Room", false)]         // Media word boundary → Media, not IoT
    [InlineData("TV Network", false)]         // TV word boundary → Media, not IoT
    [InlineData("Corporate", false)]
    [InlineData("Gaming", false)]             // Gaming is Gaming, not IoT
    [InlineData(null, false)]
    [InlineData("", false)]
    public void IsIoTNetwork_VariousInputs_ReturnsExpected(string? networkName, bool expected)
    {
        var result = _analyzer.IsIoTNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Entertainment", true)]
    [InlineData("Streaming Devices", true)]
    [InlineData("Media Room", true)]
    [InlineData("TV Network", true)]
    [InlineData("AV Equipment", true)]
    [InlineData("A/V Room", true)]
    [InlineData("Home Theater", true)]
    [InlineData("IoT Devices", false)]
    [InlineData("Corporate", false)]
    [InlineData("Dave's Network", false)]     // Word boundary prevents match
    [InlineData("SocialMedia", false)]        // Word boundary prevents match
    [InlineData(null, false)]
    [InlineData("", false)]
    public void IsMediaNetwork_VariousInputs_ReturnsExpected(string? networkName, bool expected)
    {
        var result = _analyzer.IsMediaNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Home", true)]
    [InlineData("Main Network", true)]
    [InlineData("Gaming", false)]             // Gaming is now its own type
    [InlineData("Game Room", false)]          // Game word boundary → Gaming, not Home
    [InlineData("Xbox Network", false)]       // Xbox is Gaming, not Home
    [InlineData("PlayStation", false)]        // PlayStation is Gaming, not Home
    [InlineData("Console VLAN", false)]       // Console is Gaming, not Home
    [InlineData("Corporate", false)]
    [InlineData("IoT", false)]
    [InlineData("Entertainment", false)]      // Entertainment is Media, not Home
    [InlineData(null, false)]
    [InlineData("", false)]
    public void IsHomeNetwork_VariousInputs_ReturnsExpected(string? networkName, bool expected)
    {
        var result = _analyzer.IsHomeNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Gaming", true)]
    [InlineData("Game Room", true)]
    [InlineData("Xbox Network", true)]
    [InlineData("PlayStation", true)]
    [InlineData("Console VLAN", true)]
    [InlineData("LAN Party", true)]
    [InlineData("Home", false)]
    [InlineData("Corporate", false)]
    [InlineData("IoT", false)]
    [InlineData("GameChanger", false)]        // Word boundary prevents match
    [InlineData(null, false)]
    [InlineData("", false)]
    public void IsGamingNetwork_VariousInputs_ReturnsExpected(string? networkName, bool expected)
    {
        var result = _analyzer.IsGamingNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Cameras", true)]
    [InlineData("Security", true)]
    [InlineData("NVR", true)]
    [InlineData("NoT", true)]  // Network of Things
    [InlineData("NoT Network", true)]
    [InlineData("Hotspot", false)]  // Contains "not" but word boundary prevents match
    [InlineData("Corporate", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void IsSecurityNetwork_VariousInputs_ReturnsExpected(string? networkName, bool expected)
    {
        var result = _analyzer.IsSecurityNetwork(networkName);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Management", true)]
    [InlineData("MGMT", true)]
    [InlineData("Admin", true)]
    [InlineData("Infra", true)]
    [InlineData("Network-Devices", true)]
    [InlineData("Network Gear", true)]
    [InlineData("Example House", false)]
    [InlineData("Corporate", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void IsManagementNetwork_VariousInputs_ReturnsExpected(string? networkName, bool expected)
    {
        var result = VlanAnalyzer.IsManagementNetwork(networkName);
        result.Should().Be(expected);
    }

    #endregion

    #region Find Network Tests

    [Fact]
    public void FindIoTNetwork_WithIoTNetwork_ReturnsNetwork()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate),
            CreateNetwork("IoT", NetworkPurpose.IoT, vlanId: 20),
            CreateNetwork("Guest", NetworkPurpose.Guest, vlanId: 30)
        };

        var result = _analyzer.FindIoTNetwork(networks);

        result.Should().NotBeNull();
        result!.Name.Should().Be("IoT");
    }

    [Fact]
    public void FindIoTNetwork_WithoutIoTNetwork_ReturnsNull()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate),
            CreateNetwork("Guest", NetworkPurpose.Guest, vlanId: 30)
        };

        var result = _analyzer.FindIoTNetwork(networks);

        result.Should().BeNull();
    }

    [Fact]
    public void FindSecurityNetwork_WithSecurityNetwork_ReturnsNetwork()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate),
            CreateNetwork("Cameras", NetworkPurpose.Security, vlanId: 20),
            CreateNetwork("Guest", NetworkPurpose.Guest, vlanId: 30)
        };

        var result = _analyzer.FindSecurityNetwork(networks);

        result.Should().NotBeNull();
        result!.Name.Should().Be("Cameras");
    }

    [Fact]
    public void FindSecurityNetwork_WithoutSecurityNetwork_ReturnsNull()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate),
            CreateNetwork("Guest", NetworkPurpose.Guest, vlanId: 30)
        };

        var result = _analyzer.FindSecurityNetwork(networks);

        result.Should().BeNull();
    }

    #endregion

    #region GetNetworkDisplay Tests

    [Fact]
    public void GetNetworkDisplay_RegularVlan_ReturnsNameAndVlan()
    {
        var network = CreateNetwork("Corporate", NetworkPurpose.Corporate, vlanId: 10);

        var result = _analyzer.GetNetworkDisplay(network);

        result.Should().Be("Corporate (10)");
    }

    [Fact]
    public void GetNetworkDisplay_NativeVlan_ReturnsNameVlanAndNative()
    {
        var network = CreateNetwork("Default", NetworkPurpose.Home, vlanId: 1);

        var result = _analyzer.GetNetworkDisplay(network);

        result.Should().Be("Default (1 (native))");
    }

    #endregion

    #region AnalyzeDnsConfiguration Tests

    [Fact]
    public void AnalyzeDnsConfiguration_SharedDns_ReturnsIssue()
    {
        var networks = new List<NetworkInfo>
        {
            new() { Id = "1", Name = "Corporate", VlanId = 10, Purpose = NetworkPurpose.Corporate, DnsServers = new List<string> { "192.168.1.1" } },
            new() { Id = "2", Name = "IoT", VlanId = 20, Purpose = NetworkPurpose.IoT, DnsServers = new List<string> { "192.168.1.1" } }
        };

        var result = _analyzer.AnalyzeDnsConfiguration(networks);

        result.Should().NotBeEmpty();
        result.First().Type.Should().Be("DNS_SHARED_SERVERS");
    }

    [Fact]
    public void AnalyzeDnsConfiguration_SharedIpv6Dns_ReturnsIssueOverIpv6()
    {
        var networks = new List<NetworkInfo>
        {
            new() { Id = "1", Name = "Corporate", VlanId = 10, Purpose = NetworkPurpose.Corporate, HasIpv6 = true, Ipv6DnsServers = ["fd00:10::53"] },
            new() { Id = "2", Name = "IoT", VlanId = 20, Purpose = NetworkPurpose.IoT, HasIpv6 = true, Ipv6DnsServers = ["fd00:10:0:0::53"] }
        };

        var issue = _analyzer.AnalyzeDnsConfiguration(networks).Should().ContainSingle().Subject;

        issue.Type.Should().Be("DNS_SHARED_SERVERS");
        issue.Message.Should().Be("Network 'IoT' shares DNS servers with corporate network over IPv6");
        IpFamilyText.IsIpv6Only(issue.Metadata).Should().BeTrue();
    }

    [Fact]
    public void AnalyzeDnsConfiguration_SharedIpv4DnsOnly_ReturnsOnlyTheIpv4Issue()
    {
        var networks = new List<NetworkInfo>
        {
            new() { Id = "1", Name = "Corporate", VlanId = 10, Purpose = NetworkPurpose.Corporate, DnsServers = ["192.168.1.1"], HasIpv6 = true, Ipv6DnsServers = ["fd00:10::53"] },
            new() { Id = "2", Name = "IoT", VlanId = 20, Purpose = NetworkPurpose.IoT, DnsServers = ["192.168.1.1"], HasIpv6 = true, Ipv6DnsServers = ["fd00:20::53"] }
        };

        var issue = _analyzer.AnalyzeDnsConfiguration(networks).Should().ContainSingle().Subject;

        issue.Message.Should().Be("Network 'IoT' shares DNS servers with corporate network");
        IpFamilyText.IsIpv6Only(issue.Metadata).Should().BeFalse();
    }

    [Fact]
    public void AnalyzeDnsConfiguration_DifferentDns_ReturnsNoIssues()
    {
        var networks = new List<NetworkInfo>
        {
            new() { Id = "1", Name = "Corporate", VlanId = 10, Purpose = NetworkPurpose.Corporate, DnsServers = new List<string> { "192.168.1.1" } },
            new() { Id = "2", Name = "IoT", VlanId = 20, Purpose = NetworkPurpose.IoT, DnsServers = new List<string> { "8.8.8.8" } }
        };

        var result = _analyzer.AnalyzeDnsConfiguration(networks);

        result.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeDnsConfiguration_NoDnsServers_ReturnsNoIssues()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate),
            CreateNetwork("IoT", NetworkPurpose.IoT, vlanId: 20)
        };

        var result = _analyzer.AnalyzeDnsConfiguration(networks);

        result.Should().BeEmpty();
    }

    #endregion

    #region AnalyzeManagementVlanDhcp Tests

    [Fact]
    public void AnalyzeManagementVlanDhcp_ClientsWithoutFixedIps_ReturnsIssue()
    {
        var networkId = "net-mgmt-1";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, dhcpEnabled: true, id: networkId)
        };
        var clients = new List<UniFiClientResponse>
        {
            new() { Name = "Switch1", NetworkId = networkId, UseFixedIp = false },
            new() { Name = "AP-Office", NetworkId = networkId, UseFixedIp = true, FixedIp = "192.168.99.10" }
        };

        var result = _analyzer.AnalyzeManagementVlanDhcp(networks, clients);

        result.Should().ContainSingle();
        result.First().Type.Should().Be(IssueTypes.MgmtNoFixedIps);
        result.First().Severity.Should().Be(AuditSeverity.Recommended);
        result.First().Message.Should().Contain("Switch1");
        result.First().Message.Should().Contain("1 of 2");
    }

    [Fact]
    public void AnalyzeManagementVlanDhcp_AllClientsHaveFixedIps_ReturnsNoIssues()
    {
        var networkId = "net-mgmt-1";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, dhcpEnabled: true, id: networkId)
        };
        var clients = new List<UniFiClientResponse>
        {
            new() { Name = "Switch1", NetworkId = networkId, UseFixedIp = true, FixedIp = "192.168.99.5" },
            new() { Name = "AP-Office", NetworkId = networkId, UseFixedIp = true, FixedIp = "192.168.99.10" }
        };

        var result = _analyzer.AnalyzeManagementVlanDhcp(networks, clients);

        result.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementVlanDhcp_NoClientsOnNetwork_ReturnsNoIssues()
    {
        var networkId = "net-mgmt-1";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, dhcpEnabled: true, id: networkId)
        };
        var clients = new List<UniFiClientResponse>
        {
            new() { Name = "Device1", NetworkId = "other-network", UseFixedIp = false }
        };

        var result = _analyzer.AnalyzeManagementVlanDhcp(networks, clients);

        result.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementVlanDhcp_DhcpDisabled_ReturnsNoIssues()
    {
        var networkId = "net-mgmt-1";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, dhcpEnabled: false, id: networkId)
        };
        var clients = new List<UniFiClientResponse>
        {
            new() { Name = "Switch1", NetworkId = networkId, UseFixedIp = false }
        };

        var result = _analyzer.AnalyzeManagementVlanDhcp(networks, clients);

        result.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementVlanDhcp_NativeVlan_ClientsWithoutFixedIps_StillFlagged()
    {
        var networkId = "net-mgmt-native";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 1, dhcpEnabled: true, id: networkId)
        };
        var clients = new List<UniFiClientResponse>
        {
            new() { Hostname = "device1", NetworkId = networkId, UseFixedIp = false }
        };

        var result = _analyzer.AnalyzeManagementVlanDhcp(networks, clients);

        result.Should().ContainSingle();
        result.First().Type.Should().Be(IssueTypes.MgmtNoFixedIps);
    }

    [Fact]
    public void AnalyzeManagementVlanDhcp_NullClients_ReturnsNoIssues()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, dhcpEnabled: true)
        };

        var result = _analyzer.AnalyzeManagementVlanDhcp(networks, null);

        result.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementVlanDhcp_DeviceNameFallback_UsesHostnameThenMac()
    {
        var networkId = "net-mgmt-1";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, dhcpEnabled: true, id: networkId)
        };
        var clients = new List<UniFiClientResponse>
        {
            new() { Name = "", Hostname = "host1", Mac = "aa:bb:cc:dd:ee:01", NetworkId = networkId, UseFixedIp = false },
            new() { Name = "", Hostname = "", Mac = "aa:bb:cc:dd:ee:02", NetworkId = networkId, UseFixedIp = false }
        };

        var result = _analyzer.AnalyzeManagementVlanDhcp(networks, clients);

        result.Should().ContainSingle();
        result.First().Message.Should().Contain("host1");
        result.First().Message.Should().Contain("aa:bb:cc:dd:ee:02");
    }

    #endregion

    #region AnalyzeGatewayConfiguration Tests

    [Fact]
    public void AnalyzeGatewayConfiguration_IoTWithRouting_ReturnsIssue()
    {
        var networks = new List<NetworkInfo>
        {
            new() { Id = "1", Name = "IoT", VlanId = 40, Purpose = NetworkPurpose.IoT, AllowsRouting = true }
        };

        var result = _analyzer.AnalyzeGatewayConfiguration(networks);

        result.Should().NotBeEmpty();
        result.First().Type.Should().Be("ROUTING_ENABLED");
    }

    [Fact]
    public void AnalyzeGatewayConfiguration_GuestWithRouting_ReturnsIssue()
    {
        var networks = new List<NetworkInfo>
        {
            new() { Id = "1", Name = "Guest", VlanId = 50, Purpose = NetworkPurpose.Guest, AllowsRouting = true }
        };

        var result = _analyzer.AnalyzeGatewayConfiguration(networks);

        result.Should().NotBeEmpty();
        result.First().Type.Should().Be("ROUTING_ENABLED");
    }

    [Fact]
    public void AnalyzeGatewayConfiguration_NoRouting_ReturnsNoIssues()
    {
        var networks = new List<NetworkInfo>
        {
            new() { Id = "1", Name = "IoT", VlanId = 40, Purpose = NetworkPurpose.IoT, AllowsRouting = false },
            new() { Id = "2", Name = "Guest", VlanId = 50, Purpose = NetworkPurpose.Guest, AllowsRouting = false }
        };

        var result = _analyzer.AnalyzeGatewayConfiguration(networks);

        result.Should().BeEmpty();
    }

    #endregion

    #region AnalyzeInternetAccess Tests

    [Fact]
    public void AnalyzeInternetAccess_SecurityNetworkHasInternet_ReturnsCriticalIssue()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Devices", NetworkPurpose.Security, vlanId: 42, internetAccessEnabled: true)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks);

        // Assert
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be("SECURITY_NETWORK_HAS_INTERNET");
        issues[0].Severity.Should().Be(AuditSeverity.Critical);
        issues[0].ScoreImpact.Should().Be(15);
    }

    [Fact]
    public void AnalyzeInternetAccess_SecurityNetworkNoInternet_ReturnsNoIssues()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Devices", NetworkPurpose.Security, vlanId: 42, internetAccessEnabled: false)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_ManagementNetworkHasInternet_ReturnsRecommendedIssue()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, internetAccessEnabled: true)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks);

        // Assert
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be("MGMT_NETWORK_HAS_INTERNET");
        issues[0].Severity.Should().Be(AuditSeverity.Recommended);
        issues[0].ScoreImpact.Should().Be(5);
    }

    [Fact]
    public void AnalyzeInternetAccess_ManagementNetworkNoInternet_ReturnsNoIssues()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99, internetAccessEnabled: false)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_IoTNetworkHasInternet_ReturnsNoIssues()
    {
        // Arrange - IoT networks are allowed to have internet access
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, vlanId: 64, internetAccessEnabled: true)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_NativeVlan_SkipsCheck()
    {
        // Arrange - Native VLAN should be skipped for non-Management purposes without override
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Main Home Network", NetworkPurpose.Security, vlanId: 1, internetAccessEnabled: true)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_NativeVlanManagement_ReturnsIssue()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Default", NetworkPurpose.Management, vlanId: 1, internetAccessEnabled: true)
        };

        var issues = _analyzer.AnalyzeInternetAccess(networks);

        issues.Should().NotBeEmpty();
        issues.First().Type.Should().Be(IssueTypes.MgmtNetworkHasInternet);
    }

    [Fact]
    public void AnalyzeInternetAccess_NativeVlanWithPurposeOverride_ReturnsIssue()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Default", NetworkPurpose.Security, vlanId: 1, internetAccessEnabled: true, hasPurposeOverride: true)
        };

        var issues = _analyzer.AnalyzeInternetAccess(networks);

        issues.Should().NotBeEmpty();
        issues.First().Type.Should().Be(IssueTypes.SecurityNetworkHasInternet);
    }

    [Fact]
    public void AnalyzeInternetAccess_HomeNetworkHasInternet_ReturnsNoIssues()
    {
        // Arrange - Home networks are expected to have internet
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Main Home Network", NetworkPurpose.Home, vlanId: 10, internetAccessEnabled: true)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks);

        // Assert
        issues.Should().BeEmpty();
    }

    #endregion

    #region AnalyzeInternetAccess Firewall Rule Tests

    private const string LanZoneId = "lan-zone-001";
    private const string WanZoneId = "wan-zone-002";

    [Fact]
    public void AnalyzeInternetAccess_SecurityNetwork_InternetBlockedViaFirewallRule_ReturnsNoIssues()
    {
        // Arrange - Security network has internet_access_enabled=true but firewall blocks it
        var networkId = "security-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId),
            // WAN network to detect WAN zone ID
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRule(networkId, LanZoneId, WanZoneId)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - No issues because firewall effectively blocks internet
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_ManagementNetwork_InternetBlockedViaFirewallRule_ReturnsNoIssues()
    {
        // Arrange - Management network has internet_access_enabled=true but firewall blocks it
        var networkId = "mgmt-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId),
            // WAN network to detect WAN zone ID
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRule(networkId, LanZoneId, WanZoneId)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - No issues because firewall effectively blocks internet
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_SecurityNetwork_DisabledFirewallRule_ReturnsIssue()
    {
        // Arrange - Firewall rule exists but is disabled
        var networkId = "security-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRule(networkId, LanZoneId, WanZoneId, enabled: false)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - Issue returned because disabled rule doesn't block
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be("SECURITY_NETWORK_HAS_INTERNET");
    }

    [Fact]
    public void AnalyzeInternetAccess_SecurityNetwork_AllowRuleNotBlock_ReturnsIssue()
    {
        // Arrange - Firewall rule is ALLOW, not BLOCK
        var networkId = "security-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRule(networkId, LanZoneId, WanZoneId, action: "ALLOW")
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - Issue returned because ALLOW rule doesn't block internet
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be("SECURITY_NETWORK_HAS_INTERNET");
    }

    [Fact]
    public void AnalyzeInternetAccess_SecurityNetwork_PartialProtocolBlock_ReturnsIssue()
    {
        // Arrange - Firewall blocks only TCP, not all protocols
        var networkId = "security-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRule(networkId, LanZoneId, WanZoneId, protocol: "tcp")
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - Issue returned because only TCP is blocked, not all traffic
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be("SECURITY_NETWORK_HAS_INTERNET");
    }

    [Fact]
    public void AnalyzeInternetAccess_FirewallRuleBlocksMultipleNetworks_BothTreatedAsBlocked()
    {
        // Arrange - Single firewall rule blocks internet for multiple networks
        var securityNetworkId = "security-network-001";
        var mgmtNetworkId = "mgmt-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: securityNetworkId),
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: mgmtNetworkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        // Single rule blocks both networks
        var firewallRules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Block Multiple Networks Internet",
                Enabled = true,
                Action = "BLOCK",
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { securityNetworkId, mgmtNetworkId },
                SourceZoneId = LanZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = WanZoneId
            }
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - No issues because both networks have internet blocked via firewall
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_FirewallRuleBlocksOneOfTwoNetworks_OneIssueReturned()
    {
        // Arrange - Firewall rule only blocks one of two security networks
        var blockedNetworkId = "security-network-001";
        var unblockedNetworkId = "security-network-002";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras 1", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: blockedNetworkId),
            CreateNetwork("Security Cameras 2", NetworkPurpose.Security, vlanId: 43,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: unblockedNetworkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        // Rule only blocks the first network
        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRule(blockedNetworkId, LanZoneId, WanZoneId)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - Only one issue for the unblocked network
        issues.Should().HaveCount(1);
        issues[0].CurrentNetwork.Should().Be("Security Cameras 2");
    }

    [Fact]
    public void AnalyzeInternetAccess_NoExternalZoneId_FallsBackToConfigSetting()
    {
        // Arrange - No external zone ID provided (simulates when zone can't be determined from API)
        var networkId = "security-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId)
        };

        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRule(networkId, LanZoneId, WanZoneId)
        };

        // Act - Pass null for externalZoneId to simulate when it can't be determined
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, externalZoneId: null);

        // Assert - Issue returned because without external zone ID, firewall rules can't be validated
        // so it falls back to the config setting (internet_access_enabled=true)
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be("SECURITY_NETWORK_HAS_INTERNET");
    }

    [Fact]
    public void AnalyzeInternetAccess_NoFirewallRulesProvided_UsesConfigSettingOnly()
    {
        // Arrange - internet_access_enabled=false without firewall rules
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: false,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN")
        };

        // Act - No firewall rules passed
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", null);

        // Assert - No issues because internet_access_enabled=false
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_BothMethodsBlockInternet_ReturnsNoIssues()
    {
        // Arrange - Both internet_access_enabled=false AND firewall rule exists
        var networkId = "security-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: false,  // Config says disabled
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        // Firewall also blocks
        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRule(networkId, LanZoneId, WanZoneId)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - No issues, internet blocked via both methods
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_RuleTargetsWrongZone_ReturnsIssue()
    {
        // Arrange - Firewall rule targets internal zone, not WAN zone
        var networkId = "security-network-001";
        var otherLanZoneId = "other-lan-zone";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        // Rule targets a different LAN zone, not WAN
        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRule(networkId, LanZoneId, otherLanZoneId)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - Issue returned because rule doesn't target WAN zone
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be("SECURITY_NETWORK_HAS_INTERNET");
    }

    [Fact]
    public void AnalyzeInternetAccess_DropAndRejectActionsAlsoCount_ReturnsNoIssues()
    {
        // Arrange - Test that DROP and REJECT actions are also recognized as blocking
        var networkId = "security-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        // Test with DROP action
        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRule(networkId, LanZoneId, WanZoneId, action: "DROP")
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - No issues because DROP also blocks internet
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_IpSourceExactCidrCoversSubnet_ReturnsNoIssues()
    {
        // Arrange - IP/CIDR source exactly matches the network's subnet
        var networkId = "security-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRuleWithIpSource(
                new List<string> { "192.168.42.0/24" }, LanZoneId, WanZoneId)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - No issues because CIDR exactly covers the network subnet
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_IpSourceBroaderCidrCoversSubnet_ReturnsNoIssues()
    {
        // Arrange - Broader CIDR (supernet) covers the network's subnet
        var networkId = "security-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRuleWithIpSource(
                new List<string> { "192.168.0.0/16" }, LanZoneId, WanZoneId)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - No issues because /16 supernet covers the /24 subnet
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_IpSourceMultipleCidrsOneCovering_ReturnsNoIssues()
    {
        // Arrange - Multiple CIDRs in source, one covers the network
        var networkId = "security-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRuleWithIpSource(
                new List<string> { "10.0.0.0/8", "192.168.42.0/24", "172.16.0.0/12" },
                LanZoneId, WanZoneId)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - No issues because one of the CIDRs covers the subnet
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_IpSourceBroadCidrCoversTwoNetworks_ReturnsNoIssues()
    {
        // Arrange - Single broad CIDR covers both Security and Management networks
        var securityNetworkId = "security-network-001";
        var mgmtNetworkId = "mgmt-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: securityNetworkId),
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: mgmtNetworkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRuleWithIpSource(
                new List<string> { "192.168.0.0/16" }, LanZoneId, WanZoneId)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - No issues because /16 covers both 192.168.42.0/24 and 192.168.99.0/24
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_IpSourceCidrsCoversThreeNetworks_ReturnsNoIssues()
    {
        // Arrange - Broad CIDR covers 2 Security + 1 Management network
        var security1Id = "security-network-001";
        var security2Id = "security-network-002";
        var mgmtId = "mgmt-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras 1", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: security1Id),
            CreateNetwork("Security Cameras 2", NetworkPurpose.Security, vlanId: 43,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: security2Id),
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: mgmtId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRuleWithIpSource(
                new List<string> { "192.168.0.0/16" }, LanZoneId, WanZoneId)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - No issues because /16 covers all three network subnets
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_IpSourceCidrCoversOnlyOneOfTwo_OneIssueReturned()
    {
        // Arrange - CIDR covers only one of two security networks
        var coveredNetworkId = "security-network-001";
        var uncoveredNetworkId = "security-network-002";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras 1", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: coveredNetworkId),
            CreateNetwork("Security Cameras 2", NetworkPurpose.Security, vlanId: 43,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: uncoveredNetworkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        // CIDR only covers vlan 42 (192.168.42.0/24), not vlan 43 (192.168.43.0/24)
        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRuleWithIpSource(
                new List<string> { "192.168.42.0/24" }, LanZoneId, WanZoneId)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - One issue for the uncovered network
        issues.Should().HaveCount(1);
        issues[0].CurrentNetwork.Should().Be("Security Cameras 2");
    }

    [Fact]
    public void AnalyzeInternetAccess_IpSourceCidrDoesNotCoverSubnet_ReturnsIssue()
    {
        // Arrange - CIDR is in a completely different range than the network
        var networkId = "security-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        // 10.0.0.0/8 does NOT cover 192.168.42.0/24
        var firewallRules = new List<FirewallRule>
        {
            CreateInternetBlockRuleWithIpSource(
                new List<string> { "10.0.0.0/8" }, LanZoneId, WanZoneId)
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - Issue returned because CIDR doesn't cover the network subnet
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be("SECURITY_NETWORK_HAS_INTERNET");
    }

    [Fact]
    public void AnalyzeInternetAccess_CustomZoneRuleBlocksNetworkInSameZone_ReturnsNoIssues()
    {
        // Arrange - Rule on a custom zone blocks internet for a network in that same zone
        var customZoneId = "custom-security-zone";
        var networkId = "security-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: customZoneId,
                networkGroup: "LAN",
                id: networkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        var firewallRules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Block Custom Zone Internet",
                Enabled = true,
                Action = "BLOCK",
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                SourceZoneId = customZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = WanZoneId
            }
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - No issues because rule's zone matches the network's zone
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInternetAccess_CustomZoneRuleDoesNotApplyToNetworkInDifferentZone_ReturnsIssue()
    {
        // Arrange - Rule on a custom zone should NOT block internet for a network in Internal zone
        var networkId = "security-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, vlanId: 42,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId),
            CreateNetwork("WAN", NetworkPurpose.Unknown, vlanId: 0,
                firewallZoneId: WanZoneId,
                networkGroup: "WAN")
        };

        var firewallRules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Block Custom Zone Internet",
                Enabled = true,
                Action = "BLOCK",
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "custom-other-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = WanZoneId
            }
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - Issue returned because rule's zone doesn't match the network's zone
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be("SECURITY_NETWORK_HAS_INTERNET");
    }

    [Fact]
    public void AnalyzeInternetAccess_InvalidStateOnlyBlockRule_DoesNotCountAsInternetBlock()
    {
        // Arrange - "Block Invalid Traffic" rule blocks only INVALID state connections,
        // not NEW connections, so it should NOT count as blocking internet access
        var networkId = "mgmt-network-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99,
                internetAccessEnabled: true,
                firewallZoneId: LanZoneId,
                networkGroup: "LAN",
                id: networkId)
        };

        var firewallRules = new List<FirewallRule>
        {
            new()
            {
                Id = "block-invalid",
                Name = "Block Invalid Traffic",
                Enabled = true,
                Action = "BLOCK",
                Protocol = "all",
                Index = 30000,
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "INVALID" },
                SourceMatchingTarget = "ANY",
                SourceZoneId = LanZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = WanZoneId
            }
        };

        // Act
        var issues = _analyzer.AnalyzeInternetAccess(networks, "Gateway", firewallRules, WanZoneId, _firewallAnalyzer);

        // Assert - Issue returned because INVALID-only rule doesn't block new connections
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be("MGMT_NETWORK_HAS_INTERNET");
    }

    #endregion

    #region ExtractNetworks Tests

    [Fact]
    public void ExtractNetworks_RedesignatesVlan1AsManagement_PreservesFirewallZoneId()
    {
        // Arrange - Create device data with a VLAN 1 network that has a firewall zone ID
        // but isn't classified as Management initially (e.g., it has internet_access_enabled=false
        // which causes it to be classified as Unknown)
        var json = """
        {
            "data": [
                {
                    "type": "udm",
                    "name": "Gateway",
                    "network_table": [
                        {
                            "_id": "default-network-id",
                            "name": "Default",
                            "vlan": 1,
                            "purpose": "corporate",
                            "ip_subnet": "192.168.1.1/24",
                            "dhcpd_enabled": true,
                            "network_isolation_enabled": false,
                            "internet_access_enabled": false,
                            "firewall_zone_id": "zone-12345",
                            "networkgroup": "LAN"
                        }
                    ]
                }
            ]
        }
        """;
        var deviceData = System.Text.Json.JsonDocument.Parse(json).RootElement;

        // Act
        var networks = _analyzer.ExtractNetworks(deviceData);

        // Assert - The network should be re-designated as Management and preserve FirewallZoneId
        networks.Should().HaveCount(1);
        var network = networks[0];
        network.Name.Should().Be("Default");
        network.VlanId.Should().Be(1);
        network.Purpose.Should().Be(NetworkPurpose.Management);
        network.FirewallZoneId.Should().Be("zone-12345", "FirewallZoneId must be preserved when re-designating network as Management");
        network.NetworkGroup.Should().Be("LAN", "NetworkGroup must be preserved when re-designating network as Management");
    }

    #endregion

    #region ApplyPurposeOverrides Tests

    [Fact]
    public void ApplyPurposeOverrides_ChangesPurpose()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Default", NetworkPurpose.Corporate, vlanId: 1, id: "net-1"),
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, vlanId: 20, id: "net-2")
        };

        _analyzer.ApplyPurposeOverrides(networks, new Dictionary<string, string>
        {
            { "net-1", "Management" }
        });

        networks[0].Purpose.Should().Be(NetworkPurpose.Management);
        networks[0].HasPurposeOverride.Should().BeTrue();
        // Untouched network stays the same
        networks[1].Purpose.Should().Be(NetworkPurpose.IoT);
        networks[1].HasPurposeOverride.Should().BeFalse();
    }

    [Fact]
    public void ApplyPurposeOverrides_ManagementAccess_SetsPurpose()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Workstations", NetworkPurpose.Corporate, vlanId: 5, id: "net-1")
        };

        _analyzer.ApplyPurposeOverrides(networks, new Dictionary<string, string>
        {
            { "net-1", "ManagementAccess" }
        });

        networks[0].Purpose.Should().Be(NetworkPurpose.ManagementAccess);
        networks[0].HasPurposeOverride.Should().BeTrue();
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Admin Network")]
    [InlineData("Management Access")]
    public void ClassifyNetwork_Name_NeverClassifiesAsManagementAccess(string name)
    {
        // Management Access is override-only: names alone cannot tell it from the device fabric
        _analyzer.ClassifyNetwork(name).Should().NotBe(NetworkPurpose.ManagementAccess);
    }

    [Fact]
    public void ManagementAccess_DisplayString()
    {
        NetworkPurpose.ManagementAccess.ToDisplayString().Should().Be("Management Access");
    }

    [Fact]
    public void ApplyPurposeOverrides_SamePurpose_StillSetsOverrideFlag()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Default", NetworkPurpose.Management, vlanId: 1, id: "net-1")
        };

        _analyzer.ApplyPurposeOverrides(networks, new Dictionary<string, string>
        {
            { "net-1", "Management" }
        });

        networks[0].Purpose.Should().Be(NetworkPurpose.Management);
        networks[0].HasPurposeOverride.Should().BeTrue();
    }

    [Fact]
    public void ApplyPurposeOverrides_InvalidEnumValue_Skipped()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Default", NetworkPurpose.Corporate, vlanId: 1, id: "net-1")
        };

        _analyzer.ApplyPurposeOverrides(networks, new Dictionary<string, string>
        {
            { "net-1", "NotARealPurpose" }
        });

        networks[0].Purpose.Should().Be(NetworkPurpose.Corporate);
        networks[0].HasPurposeOverride.Should().BeFalse();
    }

    [Fact]
    public void ApplyPurposeOverrides_NetworkIdNotFound_Skipped()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Default", NetworkPurpose.Corporate, vlanId: 1, id: "net-1")
        };

        _analyzer.ApplyPurposeOverrides(networks, new Dictionary<string, string>
        {
            { "nonexistent-id", "IoT" }
        });

        networks[0].Purpose.Should().Be(NetworkPurpose.Corporate);
        networks[0].HasPurposeOverride.Should().BeFalse();
    }

    [Fact]
    public void ApplyPurposeOverrides_NullOrEmpty_NoOp()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Default", NetworkPurpose.Corporate, vlanId: 1, id: "net-1")
        };

        _analyzer.ApplyPurposeOverrides(networks, null);
        networks[0].Purpose.Should().Be(NetworkPurpose.Corporate);

        _analyzer.ApplyPurposeOverrides(networks, new Dictionary<string, string>());
        networks[0].Purpose.Should().Be(NetworkPurpose.Corporate);
    }

    [Fact]
    public void ApplyPurposeOverrides_CaseInsensitive()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Default", NetworkPurpose.Corporate, vlanId: 1, id: "net-1")
        };

        _analyzer.ApplyPurposeOverrides(networks, new Dictionary<string, string>
        {
            { "net-1", "iot" }
        });

        networks[0].Purpose.Should().Be(NetworkPurpose.IoT);
    }

    [Fact]
    public void ApplyPurposeOverrides_PreservesAllProperties()
    {
        var networks = new List<NetworkInfo>
        {
            new()
            {
                Id = "net-1",
                Name = "Test Network",
                VlanId = 42,
                Purpose = NetworkPurpose.Corporate,
                Subnet = "10.0.42.0/24",
                Gateway = "10.0.42.1",
                DnsServers = new List<string> { "1.1.1.1" },
                AllowsRouting = true,
                DhcpEnabled = true,
                NetworkIsolationEnabled = true,
                InternetAccessEnabled = false,
                IsUniFiGuestNetwork = true,
                FirewallZoneId = "zone-123",
                NetworkGroup = "LAN",
                UpnpLanEnabled = true,
                Enabled = false
            }
        };

        _analyzer.ApplyPurposeOverrides(networks, new Dictionary<string, string>
        {
            { "net-1", "IoT" }
        });

        var n = networks[0];
        n.Purpose.Should().Be(NetworkPurpose.IoT);
        n.HasPurposeOverride.Should().BeTrue();
        // All other properties preserved
        n.Name.Should().Be("Test Network");
        n.VlanId.Should().Be(42);
        n.Subnet.Should().Be("10.0.42.0/24");
        n.Gateway.Should().Be("10.0.42.1");
        n.DnsServers.Should().ContainSingle("1.1.1.1");
        n.AllowsRouting.Should().BeTrue();
        n.DhcpEnabled.Should().BeTrue();
        n.NetworkIsolationEnabled.Should().BeTrue();
        n.InternetAccessEnabled.Should().BeFalse();
        n.IsUniFiGuestNetwork.Should().BeTrue();
        n.FirewallZoneId.Should().Be("zone-123");
        n.NetworkGroup.Should().Be("LAN");
        n.UpnpLanEnabled.Should().BeTrue();
        n.Enabled.Should().BeFalse();
    }

    [Fact]
    public void ApplyPurposeOverrides_MultipleOverrides()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Network A", NetworkPurpose.Corporate, vlanId: 1, id: "net-1"),
            CreateNetwork("Network B", NetworkPurpose.Home, vlanId: 10, id: "net-2"),
            CreateNetwork("Network C", NetworkPurpose.Unknown, vlanId: 20, id: "net-3")
        };

        _analyzer.ApplyPurposeOverrides(networks, new Dictionary<string, string>
        {
            { "net-1", "Management" },
            { "net-3", "Security" }
        });

        networks[0].Purpose.Should().Be(NetworkPurpose.Management);
        networks[0].HasPurposeOverride.Should().BeTrue();
        networks[1].Purpose.Should().Be(NetworkPurpose.Home);
        networks[1].HasPurposeOverride.Should().BeFalse();
        networks[2].Purpose.Should().Be(NetworkPurpose.Security);
        networks[2].HasPurposeOverride.Should().BeTrue();
    }

    #endregion

    #region Helper Methods

    private static NetworkInfo CreateNetwork(
        string name,
        NetworkPurpose purpose,
        int vlanId = 10,
        bool networkIsolationEnabled = false,
        bool internetAccessEnabled = true,
        bool dhcpEnabled = true,
        string? firewallZoneId = null,
        string? networkGroup = null,
        string? id = null,
        bool hasPurposeOverride = false)
    {
        return new NetworkInfo
        {
            Id = id ?? Guid.NewGuid().ToString(),
            Name = name,
            VlanId = vlanId,
            Purpose = purpose,
            Subnet = $"192.168.{vlanId}.0/24",
            Gateway = $"192.168.{vlanId}.1",
            DhcpEnabled = dhcpEnabled,
            NetworkIsolationEnabled = networkIsolationEnabled,
            InternetAccessEnabled = internetAccessEnabled,
            FirewallZoneId = firewallZoneId,
            NetworkGroup = networkGroup,
            HasPurposeOverride = hasPurposeOverride
        };
    }

    private static FirewallRule CreateInternetBlockRule(
        string networkId,
        string sourceZoneId,
        string destinationZoneId,
        bool enabled = true,
        string action = "BLOCK",
        string protocol = "all")
    {
        return new FirewallRule
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Block Internet Access",
            Enabled = enabled,
            Action = action,
            Protocol = protocol,
            SourceMatchingTarget = "NETWORK",
            SourceNetworkIds = new List<string> { networkId },
            SourceZoneId = sourceZoneId,
            DestinationMatchingTarget = "ANY",
            DestinationZoneId = destinationZoneId
        };
    }

    private static FirewallRule CreateInternetBlockRuleWithIpSource(
        List<string> sourceIps,
        string sourceZoneId,
        string destinationZoneId,
        bool enabled = true,
        string action = "BLOCK",
        string protocol = "all")
    {
        return new FirewallRule
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Block Internet Access (IP Source)",
            Enabled = enabled,
            Action = action,
            Protocol = protocol,
            SourceMatchingTarget = "IP",
            SourceIps = sourceIps,
            SourceZoneId = sourceZoneId,
            DestinationMatchingTarget = "ANY",
            DestinationZoneId = destinationZoneId
        };
    }

    #endregion

    #region AnalyzeMissingManagementNetwork Tests

    private const string GatewayDevice = """{ "type": "udm", "model": "UDR7", "name": "Gateway", "ip": "192.0.2.1" }""";
    private const string SwitchDevice = """{ "type": "usw", "name": "Switch", "ip": "192.0.2.2" }""";
    private const string ApDevice = """{ "type": "uap", "name": "AP", "ip": "192.0.2.3" }""";

    private List<AuditIssue> MissingManagement(string devices, params NetworkInfo[] networks) =>
        _analyzer.AnalyzeMissingManagementNetwork(System.Text.Json.JsonDocument.Parse($"[{devices}]").RootElement, [.. networks]);

    private static NetworkInfo Lan(string name, NetworkPurpose purpose, int vlanId = 1, bool isOverride = false) =>
        new() { Id = name, Name = name, VlanId = vlanId, Purpose = purpose, HasPurposeOverride = isOverride, Subnet = vlanId == 1 ? "192.0.2.0/24" : "198.51.100.0/24" };

    [Theory]
    [InlineData(SwitchDevice)]
    [InlineData(ApDevice)] // a gateway with one separate AP
    public void MissingManagement_SwitchOrApOnTheLan_IsRecommended(string device)
    {
        var issue = MissingManagement($"{GatewayDevice}, {device}", Lan("Home", NetworkPurpose.Home), Lan("IoT", NetworkPurpose.IoT, 20))
            .Should().ContainSingle().Subject;

        issue.Type.Should().Be(IssueTypes.NoMgmtNetwork);
        issue.Severity.Should().Be(AuditSeverity.Recommended);
        issue.ScoreImpact.Should().Be(5);
        issue.CurrentNetwork.Should().Be("Home");
    }

    [Fact]
    public void MissingManagement_GatewayOnly_NoIssue() =>
        MissingManagement(GatewayDevice, Lan("Home", NetworkPurpose.Home), Lan("IoT", NetworkPurpose.IoT, 20)).Should().BeEmpty();

    [Theory]
    [InlineData("Example House", 1, false, false)] // Management because the switches and APs are there
    [InlineData("Example House", 1, true, false)] // set in Network Reference
    [InlineData("Mgmt", 1, false, false)]
    [InlineData("Mgmt", 99, false, false)]
    public void MissingManagement_CountsOnlyARealManagementNetwork(string name, int vlanId, bool isOverride, bool expected) =>
        MissingManagement($"{GatewayDevice}, {SwitchDevice}", Lan("Home", NetworkPurpose.Home), Lan(name, NetworkPurpose.Management, vlanId, isOverride))
            .Any().Should().Be(expected);

    [Theory]
    [InlineData("Example House", false, true)]
    [InlineData("Example House", true, false)] // set in Network Reference
    [InlineData("Mgmt", false, false)]
    public void MissingManagement_OnlyNetwork_NeedsANameOrASetPurpose(string name, bool isOverride, bool expected) =>
        MissingManagement($"{GatewayDevice}, {SwitchDevice}", Lan(name, NetworkPurpose.Management, 1, isOverride))
            .Any().Should().Be(expected);

    #endregion

    #region AssignManagementByDeviceLocation Tests

    private const string Vlan99Switch = """{ "type": "usw", "name": "Switch 99", "ip": "198.51.100.2" }""";
    private const string Vlan99Ap = """{ "type": "uap", "name": "AP 99", "ip": "198.51.100.3" }""";

    private List<NetworkPurpose> Assigned(string devices, params NetworkInfo[] networks)
    {
        List<NetworkInfo> list = [.. networks];
        _analyzer.AssignManagementByDeviceLocation(list, System.Text.Json.JsonDocument.Parse($"[{devices}]").RootElement);
        return list.Select(n => n.Purpose).ToList();
    }

    [Theory]
    [InlineData(NetworkPurpose.Unknown)]
    [InlineData(NetworkPurpose.Security)] // inferred: isolated, no internet
    [InlineData(NetworkPurpose.IoT)]      // inferred: isolated, with internet
    public void AssignManagement_DevicesOnAnUnfamiliarVlan_MovesManagementOffVlan1(NetworkPurpose inferred) =>
        Assigned($"{GatewayDevice}, {Vlan99Switch}, {Vlan99Ap}, {SwitchDevice}",
                Lan("Example House", NetworkPurpose.Management), Lan("Example Annex", inferred, 99))
            .Should().Equal(NetworkPurpose.Unknown, NetworkPurpose.Management);

    [Theory]
    [InlineData(GatewayDevice)]                                     // no switch or AP: no location known
    [InlineData(GatewayDevice + ", " + SwitchDevice)]
    [InlineData(GatewayDevice + ", " + SwitchDevice + ", " + Vlan99Switch)] // a tie
    public void AssignManagement_Vlan1KeepsManagement(string devices) =>
        Assigned(devices, Lan("Example House", NetworkPurpose.Management), Lan("Example Annex", NetworkPurpose.Unknown, 99))
            .Should().Equal(NetworkPurpose.Management, NetworkPurpose.Unknown);

    [Fact]
    public void AssignManagement_FamiliarNameWithTheDevices_StaysAndNothingIsManagement() =>
        Assigned($"{GatewayDevice}, {Vlan99Switch}", Lan("Example House", NetworkPurpose.Management), Lan("Home", NetworkPurpose.Home, 99))
            .Should().Equal(NetworkPurpose.Unknown, NetworkPurpose.Home);

    [Fact]
    public void AssignManagement_KnownManagementNetwork_ChangesNothing() =>
        Assigned($"{GatewayDevice}, {Vlan99Switch}", Lan("Mgmt", NetworkPurpose.Management), Lan("Example Annex", NetworkPurpose.Unknown, 99))
            .Should().Equal(NetworkPurpose.Management, NetworkPurpose.Unknown);

    [Theory]
    [InlineData(NetworkPurpose.Management, NetworkPurpose.Unknown)] // VLAN 1 set to Management
    [InlineData(NetworkPurpose.Home, NetworkPurpose.Management)]    // VLAN 1 set to Home
    public void AssignManagement_SetPurposeWins(NetworkPurpose set, NetworkPurpose other) =>
        Assigned($"{GatewayDevice}, {Vlan99Switch}", Lan("Example House", set, isOverride: true), Lan("Example Annex", NetworkPurpose.Unknown, 99))
            .Should().Equal(set, other);

    [Fact]
    public void ResolvePurposes_TakesASetPurposeFirst_ThenLooksAtTheDevices()
    {
        List<NetworkInfo> Resolve(Dictionary<string, string>? set)
        {
            List<NetworkInfo> list = [Lan("Example House", NetworkPurpose.Management), Lan("Example Annex", NetworkPurpose.Unknown, 99)];
            _analyzer.ResolvePurposes(list, set, System.Text.Json.JsonDocument.Parse($"[{Vlan99Switch}]").RootElement);
            return list;
        }

        Resolve(null).Select(n => n.Purpose).Should().Equal(NetworkPurpose.Unknown, NetworkPurpose.Management);
        Resolve(new() { ["Example House"] = "Management" }).Select(n => n.Purpose).Should().Equal(NetworkPurpose.Management, NetworkPurpose.Unknown);
        Resolve(new() { ["Example Annex"] = "Home" }).Select(n => n.Purpose).Should().Equal(NetworkPurpose.Unknown, NetworkPurpose.Home);
    }

    [Theory]
    [InlineData("Example House", 1, false, true)]
    [InlineData("Example Annex", 99, false, true)]
    [InlineData("Default", 1, false, true)]
    [InlineData("Example House", 1, true, false)] // set in Network Reference
    [InlineData("Mgmt", 99, false, false)]
    public void ManagementAdvice_WarnsOffTheMainNetwork_OnlyWhenInferred(string name, int vlanId, bool isOverride, bool warns)
    {
        List<NetworkInfo> networks =
        [
            new() { Id = name, Name = name, VlanId = vlanId, Purpose = NetworkPurpose.Management, HasPurposeOverride = isOverride,
                Subnet = "192.0.2.0/24", InternetAccessEnabled = true },
        ];
        var issues = new[]
        {
            _analyzer.AnalyzeNetworkIsolation(networks).Single(i => i.Type == IssueTypes.MgmtNetworkNotIsolated),
            _analyzer.AnalyzeInternetAccess(networks).Single(i => i.Type == IssueTypes.MgmtNetworkHasInternet),
        };

        foreach (var issue in issues)
        {
            issue.RecommendedAction!.StartsWith($"If your personal devices use {name} too, don't isolate it or turn off its internet. "
                + "Create a Management network for your switches and APs instead. Otherwise, ").Should().Be(warns);
            issue.Metadata!.ContainsKey(VlanAnalyzer.InferredPurposeKey).Should().Be(warns);
            if (warns) issue.RecommendedAction.Should().EndWith("If incorrect, set a different Purpose for the network in Network Reference below.");
        }
    }

    [Theory]
    [InlineData("Example House", false, "true", true)]
    [InlineData("Example House", true, "true", false)]   // isolated
    [InlineData("Example House", false, "false", false)] // internet off
    [InlineData("Example House", true, "false", false)]
    [InlineData("Example House", false, null, true)]     // internet not reported: not the same as off
    [InlineData("Network Devices", false, "true", false)]
    public void IsInferredManagement_FromTheGatewaysNetworkTable(string name, bool isolated, string? internet, bool expected)
    {
        var networkTable = new System.Text.Json.Nodes.JsonObject
        {
            ["_id"] = "n1", ["name"] = name, ["vlan"] = 99, ["purpose"] = "corporate", ["ip_subnet"] = "198.51.100.1/24",
            ["network_isolation_enabled"] = isolated
        };
        if (internet != null) networkTable["internet_access_enabled"] = internet == "true";
        var gateway = new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "udm", ["name"] = "Gateway", ["ip"] = "203.0.113.1",
            ["network_table"] = new System.Text.Json.Nodes.JsonArray(networkTable)
        };
        var devices = System.Text.Json.JsonDocument.Parse($"[{gateway.ToJsonString()}, {Vlan99Switch}]").RootElement;
        var networks = _analyzer.ExtractNetworks(devices);
        _analyzer.ResolvePurposes(networks, null, devices);

        var network = networks.Should().ContainSingle().Subject;
        network.Purpose.Should().Be(NetworkPurpose.Management);
        VlanAnalyzer.IsInferredManagement(network).Should().Be(expected);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void IsInferredManagement_FromTheNetworkConfig(bool internet, bool turnedOff)
    {
        var network = _analyzer.NetworkInfoFromConfig(new NetworkOptimizer.UniFi.Models.UniFiNetworkConfig
        {
            Id = "n1", Name = "Example House", Purpose = "corporate", Vlan = 1, InternetAccessEnabled = internet
        });

        network.InternetAccessTurnedOff.Should().Be(turnedOff);
        VlanAnalyzer.IsInferredManagement(network.WithPurpose(NetworkPurpose.Management, false)).Should().Be(!turnedOff);
    }

    [Fact]
    public void ManagementAdvice_IsolatedOrWithoutInternet_DropsTheMainNetworkWarning()
    {
        NetworkInfo Net(bool isolated) => new()
        {
            Id = "n1", Name = "Example House", VlanId = 99, Purpose = NetworkPurpose.Management, Subnet = "192.0.2.0/24",
            NetworkIsolationEnabled = isolated, InternetAccessEnabled = isolated, InternetAccessTurnedOff = !isolated
        };

        var hasInternet = _analyzer.AnalyzeInternetAccess([Net(isolated: true)]).Single(i => i.Type == IssueTypes.MgmtNetworkHasInternet);
        var notIsolated = _analyzer.AnalyzeNetworkIsolation([Net(isolated: false)]).Single(i => i.Type == IssueTypes.MgmtNetworkNotIsolated);

        foreach (var issue in new[] { hasInternet, notIsolated })
        {
            issue.RecommendedAction.Should().NotContain("If your personal devices use");
            issue.Metadata!.ContainsKey(VlanAnalyzer.InferredPurposeKey).Should().BeFalse();
        }
    }

    [Fact]
    public void WithPurpose_KeepsEveryOtherField()
    {
        var network = new NetworkInfo { Id = "n1", Name = "Example House", VlanId = 1 };
        foreach (var p in typeof(NetworkInfo).GetProperties().Where(p => p.CanWrite))
            p.SetValue(network, p.PropertyType == typeof(bool) ? !(bool)p.GetValue(network)!
                : p.PropertyType == typeof(int) ? 7
                : p.PropertyType == typeof(string) ? p.Name
                : p.PropertyType == typeof(List<string>) ? new List<string> { p.Name }
                : p.GetValue(network));

        network.WithPurpose(network.Purpose, network.HasPurposeOverride).Should().BeEquivalentTo(network);
    }

    [Fact]
    public void AssignManagement_DevicesOnAGuestNetwork_StaysGuest() =>
        Assigned($"{GatewayDevice}, {Vlan99Switch}", Lan("Home", NetworkPurpose.Home), Lan("Example Annex", NetworkPurpose.Guest, 99))
            .Should().Equal(NetworkPurpose.Home, NetworkPurpose.Guest);

    #endregion

    #region AnalyzeInfrastructureVlanPlacement Tests

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_IdealNetwork_SwitchOnManagement_NoIssues()
    {
        // Arrange - Ideal sequential VLAN setup
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 1),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 2),
            CreateNetwork("Guest", NetworkPurpose.Guest, vlanId: 3),
            CreateNetwork("Security", NetworkPurpose.Security, vlanId: 4),
            CreateNetwork("IoT", NetworkPurpose.IoT, vlanId: 5)
        };

        // Switch on Management VLAN (192.168.1.x)
        var deviceJson = CreateDeviceJson("usw", "Core Switch", "192.168.1.10");

        // Act
        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_IdealNetwork_SwitchOnHomeVlan_FlagsCritical()
    {
        // Arrange - Ideal sequential VLAN setup
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 1),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 2),
            CreateNetwork("Guest", NetworkPurpose.Guest, vlanId: 3),
            CreateNetwork("Security", NetworkPurpose.Security, vlanId: 4),
            CreateNetwork("IoT", NetworkPurpose.IoT, vlanId: 5)
        };

        // Switch on Home VLAN (192.168.2.x) - wrong!
        var deviceJson = CreateDeviceJson("usw", "Desk Switch", "192.168.2.15");

        // Act
        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        // Assert
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be(IssueTypes.InfraNotOnMgmt);
        issues[0].Severity.Should().Be(AuditSeverity.Critical);
        issues[0].Message.Should().Contain("Switch");
        issues[0].Message.Should().Contain("Home");
        issues[0].RecommendedNetwork.Should().Be("Management");
    }

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_PowerDeviceOnHomeVlan_NoIssues()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 1),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 2)
        };
        var deviceJson = System.Text.Json.JsonDocument.Parse("""
        {
            "data": [
                {
                    "type": "usw",
                    "model": "USWDA25",
                    "shortname": "UPS25",
                    "name": "UPS-2U",
                    "ip": "192.168.2.20",
                    "mac": "aa:bb:cc:dd:ee:ff"
                }
            ]
        }
        """).RootElement;

        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_NonIdealVlans_APOnIoTVlan_FlagsCritical()
    {
        // Arrange - Non-sequential VLANs like real-world setups (99, 1, 42, 64)
        var networks = new List<NetworkInfo>
        {
            new() { Id = "mgmt", Name = "Management", VlanId = 99, Purpose = NetworkPurpose.Management, Subnet = "192.168.99.0/24", Gateway = "192.168.99.1" },
            new() { Id = "home", Name = "Main Network", VlanId = 1, Purpose = NetworkPurpose.Home, Subnet = "192.168.1.0/24", Gateway = "192.168.1.1" },
            new() { Id = "sec", Name = "Cameras", VlanId = 42, Purpose = NetworkPurpose.Security, Subnet = "192.168.42.0/24", Gateway = "192.168.42.1" },
            new() { Id = "iot", Name = "Smart Devices", VlanId = 64, Purpose = NetworkPurpose.IoT, Subnet = "192.168.64.0/24", Gateway = "192.168.64.1" }
        };

        // AP on IoT VLAN (192.168.64.x) - wrong!
        var deviceJson = CreateDeviceJson("uap", "Living Room AP", "192.168.64.20");

        // Act
        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        // Assert
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be(IssueTypes.InfraNotOnMgmt);
        issues[0].Message.Should().Contain("Access Point");
        issues[0].Message.Should().Contain("Smart Devices");
        issues[0].CurrentNetwork.Should().Be("Smart Devices");
        issues[0].CurrentVlan.Should().Be(64);
        issues[0].RecommendedNetwork.Should().Be("Management");
        issues[0].RecommendedVlan.Should().Be(99);
    }

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_GatewayOnAnyVlan_NoIssues()
    {
        // Arrange - Gateway devices are skipped
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 1),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 2)
        };

        // Gateway on Home VLAN - still OK because gateways are exempt
        var deviceJson = CreateDeviceJson("udm", "Dream Machine", "192.168.2.1");

        // Act
        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_ExpressInApModeOnHomeVlan_Flagged()
    {
        // An Express adopted as an AP is infrastructure like any AP, not an exempt gateway.
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 1),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 2)
        };
        var deviceJson = System.Text.Json.JsonDocument.Parse("""
        {
            "data": [
                { "type": "udm", "model": "UX", "name": "Express", "ip": "192.168.2.20",
                  "mac": "aa:bb:cc:dd:ee:01", "device_mode_override": "mesh" }
            ]
        }
        """).RootElement;

        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        issues.Should().NotBeEmpty();
    }

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_MultipleDevicesWrongVlan_FlagsAll()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 1),
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 2),
            CreateNetwork("IoT", NetworkPurpose.IoT, vlanId: 3)
        };

        // Multiple devices on wrong VLANs
        var deviceJson = CreateMultipleDevicesJson(
            ("usw", "Switch A", "192.168.2.10"),  // Home VLAN - wrong
            ("uap", "AP A", "192.168.3.10"),      // IoT VLAN - wrong
            ("usw", "Switch B", "192.168.1.20")   // Management - OK
        );

        // Act
        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        // Assert
        issues.Should().HaveCount(2);
        issues.Should().Contain(i => i.Message.Contains("Switch A"));
        issues.Should().Contain(i => i.Message.Contains("AP A"));
    }

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_NoManagementNetwork_NoIssues()
    {
        // Arrange - No Management network defined
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Home", NetworkPurpose.Home, vlanId: 1),
            CreateNetwork("IoT", NetworkPurpose.IoT, vlanId: 2)
        };

        var deviceJson = CreateDeviceJson("usw", "Switch", "192.168.2.10");

        // Act
        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        // Assert - Can't flag if no Management network exists
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_CellularModemOnGuestVlan_FlagsCritical()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 1),
            CreateNetwork("Guest", NetworkPurpose.Guest, vlanId: 50)
        };

        // Cellular modem on Guest VLAN - wrong!
        var deviceJson = CreateDeviceJson("umbb", "LTE Backup", "192.168.50.5");

        // Act
        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        // Assert
        issues.Should().HaveCount(1);
        issues[0].Message.Should().Contain("Cellular Modem");
    }

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_Vlan1AsDefault_SwitchOnVlan1_NoIssues()
    {
        // Arrange - VLAN 1 named "Default" but classified as Management (common UniFi setup)
        var networks = new List<NetworkInfo>
        {
            new() { Id = "default", Name = "Default", VlanId = 1, Purpose = NetworkPurpose.Management, Subnet = "192.168.1.0/24", Gateway = "192.168.1.1" },
            new() { Id = "home", Name = "Home Network", VlanId = 10, Purpose = NetworkPurpose.Home, Subnet = "192.168.10.0/24", Gateway = "192.168.10.1" },
            new() { Id = "iot", Name = "IoT", VlanId = 20, Purpose = NetworkPurpose.IoT, Subnet = "192.168.20.0/24", Gateway = "192.168.20.1" }
        };

        // Switch on VLAN 1 (Default/Management) - should be OK
        var deviceJson = CreateDeviceJson("usw", "Core Switch", "192.168.1.50");

        // Act
        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_Vlan1AsLan_SwitchOnVlan1_NoIssues()
    {
        // Arrange - VLAN 1 named "LAN" but classified as Management
        var networks = new List<NetworkInfo>
        {
            new() { Id = "lan", Name = "LAN", VlanId = 1, Purpose = NetworkPurpose.Management, Subnet = "192.168.1.0/24", Gateway = "192.168.1.1" },
            new() { Id = "guest", Name = "Guest", VlanId = 30, Purpose = NetworkPurpose.Guest, Subnet = "192.168.30.0/24", Gateway = "192.168.30.1" }
        };

        // AP on VLAN 1 (LAN/Management) - should be OK
        var deviceJson = CreateDeviceJson("uap", "Office AP", "192.168.1.100");

        // Act
        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_Vlan1AsDefault_SwitchOnHomeVlan_FlagsCritical()
    {
        // Arrange - VLAN 1 is "Default" (Management), but switch is on Home VLAN
        var networks = new List<NetworkInfo>
        {
            new() { Id = "default", Name = "Default", VlanId = 1, Purpose = NetworkPurpose.Management, Subnet = "192.168.1.0/24", Gateway = "192.168.1.1" },
            new() { Id = "home", Name = "Home Network", VlanId = 10, Purpose = NetworkPurpose.Home, Subnet = "192.168.10.0/24", Gateway = "192.168.10.1" }
        };

        // Switch on Home VLAN - wrong!
        var deviceJson = CreateDeviceJson("usw", "Desk Switch", "192.168.10.25");

        // Act
        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        // Assert
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be(IssueTypes.InfraNotOnMgmt);
        issues[0].CurrentNetwork.Should().Be("Home Network");
        issues[0].RecommendedNetwork.Should().Be("Default");
        issues[0].RecommendedVlan.Should().Be(1);
    }

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_Vlan1NotManagement_UsesExplicitMgmtVlan()
    {
        // Arrange - VLAN 1 is Home, VLAN 99 is explicit Management (user's setup style)
        var networks = new List<NetworkInfo>
        {
            new() { Id = "home", Name = "Main Network", VlanId = 1, Purpose = NetworkPurpose.Home, Subnet = "192.168.1.0/24", Gateway = "192.168.1.1" },
            new() { Id = "mgmt", Name = "Management", VlanId = 99, Purpose = NetworkPurpose.Management, Subnet = "192.168.99.0/24", Gateway = "192.168.99.1" },
            new() { Id = "iot", Name = "IoT", VlanId = 64, Purpose = NetworkPurpose.IoT, Subnet = "192.168.64.0/24", Gateway = "192.168.64.1" }
        };

        // Switch on VLAN 1 (Home, not Management) - should be flagged
        var deviceJson = CreateDeviceJson("usw", "Living Room Switch", "192.168.1.30");

        // Act
        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        // Assert
        issues.Should().HaveCount(1);
        issues[0].CurrentNetwork.Should().Be("Main Network");
        issues[0].CurrentVlan.Should().Be(1);
        issues[0].RecommendedNetwork.Should().Be("Management");
        issues[0].RecommendedVlan.Should().Be(99);
    }

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_Vlan1NotManagement_SwitchOnMgmtVlan99_NoIssues()
    {
        // Arrange - VLAN 1 is Home, VLAN 99 is Management
        var networks = new List<NetworkInfo>
        {
            new() { Id = "home", Name = "Main Network", VlanId = 1, Purpose = NetworkPurpose.Home, Subnet = "192.168.1.0/24", Gateway = "192.168.1.1" },
            new() { Id = "mgmt", Name = "Management", VlanId = 99, Purpose = NetworkPurpose.Management, Subnet = "192.168.99.0/24", Gateway = "192.168.99.1" }
        };

        // Switch correctly on Management VLAN 99
        var deviceJson = CreateDeviceJson("usw", "Core Switch", "192.168.99.10");

        // Act
        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeInfrastructureVlanPlacement_RecommendedAction_NoReclassifyHint()
    {
        // Infrastructure devices are detected via UniFi device API, not fingerprints.
        // The "change its Device Icon / Fingerprint" hint is wrong - use Network Reference hint instead.
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, vlanId: 99),
            CreateNetwork("Main Network", NetworkPurpose.Home, vlanId: 1)
        };

        var deviceJson = CreateDeviceJson("udb", "UDB Backyard", "192.168.1.50");

        var issues = _analyzer.AnalyzeInfrastructureVlanPlacement(deviceJson, networks);

        issues.Should().HaveCount(1);
        issues[0].RecommendedAction.Should().Contain("Move to Management (99)");
        issues[0].RecommendedAction.Should().Contain("Network Reference");
        issues[0].RecommendedAction.Should().NotContain("Fingerprint");
        issues[0].RecommendedAction.Should().NotContain("misclassified");
    }

    private static System.Text.Json.JsonElement CreateDeviceJson(string type, string name, string ip)
    {
        var json = $$"""
        {
            "data": [
                {
                    "type": "{{type}}",
                    "name": "{{name}}",
                    "ip": "{{ip}}",
                    "mac": "aa:bb:cc:dd:ee:ff"
                }
            ]
        }
        """;
        return System.Text.Json.JsonDocument.Parse(json).RootElement;
    }

    private static System.Text.Json.JsonElement CreateMultipleDevicesJson(params (string type, string name, string ip)[] devices)
    {
        var deviceJsons = devices.Select(d => $$"""
                {
                    "type": "{{d.type}}",
                    "name": "{{d.name}}",
                    "ip": "{{d.ip}}",
                    "mac": "{{Guid.NewGuid():N}}"
                }
        """);

        var json = $$"""
        {
            "data": [
                {{string.Join(",\n", deviceJsons)}}
            ]
        }
        """;
        return System.Text.Json.JsonDocument.Parse(json).RootElement;
    }

    #endregion

    #region L3 Switch-Routed Network Tests

    [Fact]
    public void ExtractNetworks_SkipsRouteSystemNetwork()
    {
        var json = """
        {
            "data": [{
                "type": "ugw",
                "network_table": [
                    { "_id": "net-home", "name": "Home", "vlan": 1, "purpose": "corporate", "dhcpd_enabled": true, "ip_subnet": "192.168.1.1/24", "network_isolation_enabled": false, "internet_access_enabled": true },
                    { "_id": "net-route", "name": "Inter-VLAN routing", "vlan": 4040, "purpose": "corporate", "dhcpd_enabled": false, "ip_subnet": "10.255.253.1/24", "network_isolation_enabled": false, "internet_access_enabled": false, "attr_hidden_id": "ROUTE" },
                    { "_id": "net-iot", "name": "IoT", "vlan": 64, "purpose": "corporate", "dhcpd_enabled": true, "ip_subnet": "192.168.64.1/24", "network_isolation_enabled": true, "internet_access_enabled": true }
                ]
            }]
        }
        """;
        var deviceData = System.Text.Json.JsonDocument.Parse(json).RootElement;

        var networks = _analyzer.ExtractNetworks(deviceData);

        networks.Should().HaveCount(2);
        networks.Should().Contain(n => n.Name == "Home");
        networks.Should().Contain(n => n.Name == "IoT");
        networks.Should().NotContain(n => n.Name == "Inter-VLAN routing");
    }

    [Fact]
    public void NetworkInfoFromConfig_BuildsCorrectNetworkInfo()
    {
        var config = new UniFiNetworkConfig
        {
            Id = "sec-net",
            Name = "Security Devices",
            Purpose = "corporate",
            Vlan = 42,
            IpSubnet = "192.168.42.1/24",
            DhcpdEnabled = true,
            DhcpdDnsEnabled = true,
            DhcpdDns1 = "192.168.53.220",
            DhcpdDns2 = "192.168.1.1",
            NetworkIsolationEnabled = true,
            InternetAccessEnabled = false,
            Networkgroup = "LAN",
            Enabled = true
        };

        var result = _analyzer.NetworkInfoFromConfig(config);

        result.Id.Should().Be("sec-net");
        result.Name.Should().Be("Security Devices");
        result.VlanId.Should().Be(42);
        result.Subnet.Should().Be("192.168.42.0/24");
        result.Gateway.Should().Be("192.168.42.1");
        result.DnsServers.Should().BeEquivalentTo(new[] { "192.168.53.220", "192.168.1.1" });
        result.Purpose.Should().Be(NetworkPurpose.Security);
        result.NetworkIsolationEnabled.Should().BeTrue();
        result.InternetAccessEnabled.Should().BeFalse();
        result.DhcpEnabled.Should().BeTrue();
    }

    [Fact]
    public void NetworkInfoFromConfig_NoDnsWhenDisabled()
    {
        var config = new UniFiNetworkConfig
        {
            Id = "guest-net",
            Name = "Guest",
            Purpose = "guest",
            Vlan = 210,
            IpSubnet = "192.168.210.1/24",
            DhcpdEnabled = true,
            DhcpdDnsEnabled = false,
            DhcpdDns1 = "8.8.8.8",
            Networkgroup = "LAN",
            Enabled = true
        };

        var result = _analyzer.NetworkInfoFromConfig(config);

        result.DnsServers.Should().BeNull();
    }

    [Fact]
    public void IsSystemNetwork_TrueForRouteNetwork()
    {
        var config = new UniFiNetworkConfig
        {
            Id = "route-net",
            Name = "Inter-VLAN routing",
            AttrHiddenId = "ROUTE",
            AttrNoDelete = true
        };

        config.IsSystemNetwork.Should().BeTrue();
    }

    [Fact]
    public void IsSystemNetwork_FalseForRegularNetwork()
    {
        var config = new UniFiNetworkConfig
        {
            Id = "sec-net",
            Name = "Security Devices",
            AttrHiddenId = null
        };

        config.IsSystemNetwork.Should().BeFalse();
    }

    [Fact]
    public void IsSystemNetwork_FalseForLanHiddenId()
    {
        var config = new UniFiNetworkConfig
        {
            Id = "home-net",
            Name = "Main Home Network",
            AttrHiddenId = "LAN",
            AttrNoDelete = true
        };

        config.IsSystemNetwork.Should().BeFalse();
    }

    #endregion
}
