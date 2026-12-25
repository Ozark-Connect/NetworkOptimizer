using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Audit.Services;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.Audit.Tests.Analyzers;

public class FirewallRuleAnalyzerTests
{
    private readonly FirewallRuleAnalyzer _analyzer;
    private readonly Mock<ILogger<FirewallRuleAnalyzer>> _loggerMock;
    private readonly Mock<ILogger<FirewallRuleParser>> _parserLoggerMock;

    public FirewallRuleAnalyzerTests()
    {
        _loggerMock = new Mock<ILogger<FirewallRuleAnalyzer>>();
        _parserLoggerMock = new Mock<ILogger<FirewallRuleParser>>();
        var parser = new FirewallRuleParser(_parserLoggerMock.Object);
        _analyzer = new FirewallRuleAnalyzer(_loggerMock.Object, parser);
    }

    #region AnalyzeManagementNetworkFirewallAccess Tests

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_NoIsolatedMgmtNetworks_ReturnsNoIssues()
    {
        // Arrange - Management network has internet access, so no firewall holes needed
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, networkIsolationEnabled: true, internetAccessEnabled: true)
        };
        var rules = new List<FirewallRule>();

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_IsolatedMgmtWithNoRules_ReturnsAllIssues()
    {
        // Arrange - Isolated management network with no internet and no firewall rules
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>();

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert
        issues.Should().HaveCount(4);
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_UNIFI_ACCESS");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_FIRMWARE_DOWNLOAD");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_AFC_ACCESS");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_NTP_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_HasUniFiAccessRule_ReturnsMissingAfcAndNtp()
    {
        // Arrange
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow UniFi Access", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert
        issues.Should().HaveCount(3);
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_FIRMWARE_DOWNLOAD");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_AFC_ACCESS");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_NTP_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_HasAfcAccessRule_ReturnsMissingUniFiAndNtp()
    {
        // Arrange
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow AFC Traffic", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert
        issues.Should().HaveCount(3);
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_UNIFI_ACCESS");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_FIRMWARE_DOWNLOAD");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_NTP_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_HasAllThreeRules_ReturnsNoIssues()
    {
        // Arrange
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow UniFi Access", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("Allow AFC Traffic", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" }),
            CreateFirewallRule("Allow NTP", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123",
                protocol: "udp"),
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_NtpByPort123_ReturnsNoNtpIssue()
    {
        // Arrange - NTP via port 123 instead of domain
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow UniFi Access", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("Allow AFC Traffic", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" }),
            CreateFirewallRule("Allow NTP Port", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123"),
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_SeparateRules_MatchesAll()
    {
        // Arrange - Separate rules for UniFi, AFC, and NTP
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("My Custom Rule Name", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("Another Rule", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" }),
            CreateFirewallRule("NTP Rule", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123"),
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_CombinedRule_MatchesBothUniFiAndAfc()
    {
        // Arrange - Single rule combining UniFi and AFC domains, plus separate NTP port rule
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow Wi-Fi AFC Traffic", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com", "location.qcs.qualcomm.com", "api.qcs.qualcomm.com", "ui.com" }),
            CreateFirewallRule("Allow NTP", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123",
                protocol: "udp"),
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert - Combined rule satisfies UniFi and AFC, separate rule satisfies NTP
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_DisabledRule_NotCounted()
    {
        // Arrange - Disabled rules should not count
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow UniFi Access", action: "allow", enabled: false,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("Allow AFC Traffic", action: "allow", enabled: false,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" }),
            CreateFirewallRule("Allow NTP", action: "allow", enabled: false,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123"),
            CreateFirewallRule("Allow FW Download", action: "allow", enabled: false,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert - All 4 disabled rules don't count
        issues.Should().HaveCount(4);
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_BlockRule_NotCounted()
    {
        // Arrange - Block rules should not satisfy the requirement
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Block UniFi Access", action: "block",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert - Block rule doesn't satisfy, so all 3 issues present
        issues.Should().HaveCount(4);
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_NonManagementNetwork_Ignored()
    {
        // Arrange - IoT networks should not be checked for management access rules
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>();

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_No5GDevice_No5GIssue()
    {
        // Arrange - Without a 5G device, no 5G rule check should happen
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>();

        // Act - has5GDevice = false (default)
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: false);

        // Assert - Should have UniFi, FW Download, AFC, and NTP issues, but not 5G
        issues.Should().HaveCount(4);
        issues.Should().NotContain(i => i.Type == "MGMT_MISSING_5G_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_Has5GDevice_Returns5GIssue()
    {
        // Arrange - With a 5G device present, should check for 5G rule
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>();

        // Act - has5GDevice = true
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: true);

        // Assert - Should have UniFi, AFC, NTP, and 5G issues
        issues.Should().HaveCount(5);
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_5G_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_Has5GRuleByConfig_No5GIssue()
    {
        // Arrange - 5G rule detected by config (source network + carrier domains)
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("UniFi Cloud", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("AFC Traffic", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" }),
            CreateFirewallRule("NTP", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123"),
            CreateFirewallRule("Modem Registration", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "trafficmanager.net", "t-mobile.com", "gsma.com" }),
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: true);

        // Assert - All rules satisfied
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_Has5GRuleWithPartialDomains_No5GIssue()
    {
        // Arrange - 5G rule with just one of the carrier domains still satisfies the check
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("UniFi", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("AFC", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "qcs.qualcomm.com" }),
            CreateFirewallRule("NTP", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123",
                protocol: "udp"),
            CreateFirewallRule("TMobile Only", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "t-mobile.com" }),
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: true);

        // Assert - All rules satisfied (t-mobile.com alone is enough for 5G check)
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_Has5GRuleByIp_No5GIssue()
    {
        // Arrange - 5G rule targets modem by specific IP address
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("UniFi Cloud", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("AFC Traffic", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" }),
            CreateFirewallRule("NTP", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123",
                protocol: "udp"),
            // 5G modem registration rule by specific IP (modem at 192.168.99.5)
            new FirewallRule
            {
                Id = Guid.NewGuid().ToString(),
                Name = "5G Modem Registration",
                Action = "allow",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.99.5" },
                WebDomains = new List<string> { "trafficmanager.net", "t-mobile.com", "gsma.com" }
            },
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: true,
            cellularDevices: CreateCellularDevices());

        // Assert - 5G rule by IP satisfies the requirement
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_Has5GRuleByMac_No5GIssue()
    {
        // Arrange - 5G rule targets modem by specific MAC address
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("UniFi Cloud", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("AFC Traffic", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" }),
            CreateFirewallRule("NTP", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123",
                protocol: "udp"),
            // 5G modem registration rule by specific MAC
            new FirewallRule
            {
                Id = Guid.NewGuid().ToString(),
                Name = "5G Modem Registration",
                Action = "allow",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "CLIENT",
                SourceClientMacs = new List<string> { "aa:bb:cc:dd:ee:ff" },
                WebDomains = new List<string> { "t-mobile.com" }
            },
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: true,
            cellularDevices: CreateCellularDevices());

        // Assert - 5G rule by MAC satisfies the requirement
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_Has5GRuleByAnySource_No5GIssue()
    {
        // Arrange - 5G rule with ANY source (allows all devices including modem)
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("UniFi Cloud", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("AFC Traffic", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" }),
            CreateFirewallRule("NTP", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123",
                protocol: "udp"),
            // 5G modem registration rule with ANY source
            new FirewallRule
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Allow Carrier Access",
                Action = "allow",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "ANY",
                WebDomains = new List<string> { "gsma.com" }
            },
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: true);

        // Assert - 5G rule with ANY source satisfies the requirement
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_SeverityAndScoreImpact_Correct()
    {
        // Arrange
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>();

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert - These are informational issues with no score impact (too strict for most users)
        foreach (var issue in issues)
        {
            issue.Severity.Should().Be(AuditSeverity.Informational);
            issue.ScoreImpact.Should().Be(0);
        }
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_InternetBlockedViaFirewallRule_ReturnsAllIssues()
    {
        // Arrange - Management network has internet enabled in config, but blocked via firewall rule
        // This should still trigger the Info checks because the network effectively has no internet
        var externalZoneId = "external-zone-123";
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: true)
        };
        var rules = new List<FirewallRule>
        {
            // Block Internet Access firewall rule
            new FirewallRule
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Block Management Internet",
                Action = "block",
                Enabled = true,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            }
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, externalZoneId: externalZoneId);

        // Assert - Should detect that internet is blocked and fire all 3 Info checks
        issues.Should().HaveCount(4);
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_UNIFI_ACCESS");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_FIRMWARE_DOWNLOAD");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_AFC_ACCESS");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_NTP_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_InternetBlockedViaFirewallRule_WithAllowRules_ReturnsNoIssues()
    {
        // Arrange - Management network blocked via firewall rule, but has allow rules for required services
        // Real-world setup: allow rules have lower index (higher priority) than block rule
        var externalZoneId = "external-zone-123";
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: true)
        };
        var rules = new List<FirewallRule>
        {
            // Allow UniFi access - lower index, takes effect
            CreateFirewallRule("Allow UniFi Access", action: "allow", index: 100,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            // Allow AFC access - lower index, takes effect
            CreateFirewallRule("Allow AFC Access", action: "allow", index: 101,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "qcs.qualcomm.com" }),
            // Allow NTP access (UDP port 123) - lower index, takes effect
            new FirewallRule
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Allow NTP Access",
                Action = "allow",
                Enabled = true,
                Index = 102,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                DestinationPort = "123",
                Protocol = "udp"
            },
            // Block Internet Access firewall rule - higher index, catch-all for everything else
            new FirewallRule
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Block Management Internet",
                Action = "block",
                Enabled = true,
                Index = 200,  // Higher index = lower priority
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            },
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, externalZoneId: externalZoneId);

        // Assert - No issues since all required allow rules are present
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_AllowRuleEclipsesBlockRule_InternetNotActuallyBlocked()
    {
        // Arrange - An allow rule with lower index eclipses the block rule,
        // so internet is NOT actually blocked (but current code might think it is)
        var externalZoneId = "external-zone-123";
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: true)
        };
        var rules = new List<FirewallRule>
        {
            // Allow All Internet - lower index, takes precedence
            new FirewallRule
            {
                Id = "allow-all-internet",
                Name = "Allow All Internet",
                Action = "allow",
                Enabled = true,
                Index = 100,  // Lower index = higher priority
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            },
            // Block Internet Access - higher index, eclipsed by allow rule
            new FirewallRule
            {
                Id = "block-internet",
                Name = "Block Management Internet",
                Action = "block",
                Enabled = true,
                Index = 200,  // Higher index = lower priority (eclipsed)
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            }
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, externalZoneId: externalZoneId);

        // Assert - Internet is NOT blocked (allow rule takes effect), so NO issues should be raised
        // Network effectively has internet access, so we don't check for missing firewall rules
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_BlockRuleBeforeAllowRule_InternetBlocked()
    {
        // Arrange - Block rule with lower index blocks internet despite allow rule existing
        var externalZoneId = "external-zone-123";
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: true)
        };
        var rules = new List<FirewallRule>
        {
            // Block Internet Access - lower index, takes precedence
            new FirewallRule
            {
                Id = "block-internet",
                Name = "Block Management Internet",
                Action = "block",
                Enabled = true,
                Index = 100,  // Lower index = higher priority
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            },
            // Allow All Internet - higher index, eclipsed by block rule
            new FirewallRule
            {
                Id = "allow-all-internet",
                Name = "Allow All Internet",
                Action = "allow",
                Enabled = true,
                Index = 200,  // Higher index = lower priority (eclipsed)
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            }
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, externalZoneId: externalZoneId);

        // Assert - Internet IS blocked (block rule takes effect), so issues SHOULD be raised
        issues.Should().HaveCount(4);
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_UNIFI_ACCESS");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_FIRMWARE_DOWNLOAD");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_AFC_ACCESS");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_NTP_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_NtpViaPortGroup_SatisfiesRequirement()
    {
        // Arrange - NTP access via port group should satisfy the NTP requirement
        var externalZoneId = "external-zone-123";
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };

        // Set up port group with NTP port 123 (mixed with other ports)
        var portGroup = new NetworkOptimizer.UniFi.Models.UniFiFirewallGroup
        {
            Id = "common-ports-group",
            Name = "Common Ports",
            GroupType = "port-group",
            GroupMembers = new List<string> { "53", "123", "443" } // DNS, NTP, HTTPS
        };
        _analyzer.SetFirewallGroups(new[] { portGroup });

        // Parse a rule that references the port group for NTP
        var ntpRuleJson = System.Text.Json.JsonDocument.Parse(@"{
            ""_id"": ""allow-ntp-portgroup"",
            ""name"": ""Allow NTP via Port Group"",
            ""action"": ""ALLOW"",
            ""enabled"": true,
            ""protocol"": ""udp"",
            ""source"": {
                ""matching_target"": ""NETWORK"",
                ""network_ids"": [""mgmt-network-123""]
            },
            ""destination"": {
                ""matching_target"": ""ANY"",
                ""port_matching_type"": ""OBJECT"",
                ""port_group_id"": ""common-ports-group"",
                ""zone_id"": ""external-zone-123""
            }
        }").RootElement;

        var parsedRule = _analyzer.ParseFirewallPolicy(ntpRuleJson);
        parsedRule.Should().NotBeNull();
        parsedRule!.DestinationPort.Should().Be("53,123,443"); // Verify port group was resolved

        var rules = new List<FirewallRule>
        {
            // UniFi cloud access
            CreateFirewallRule("Allow UniFi Access", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            // AFC access
            CreateFirewallRule("Allow AFC Access", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "qcs.qualcomm.com" }),
            // NTP via port group
            parsedRule,
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, externalZoneId: externalZoneId);

        // Assert - All requirements satisfied (NTP via port group should be detected)
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_UniFiAccessRuleEclipsedByBlockRule_ReportsMissing()
    {
        // Arrange - UniFi access allow rule is eclipsed by a block rule with lower index
        // The allow rule exists but doesn't actually take effect due to rule ordering
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            // Block rule with lower index (higher priority) - eclipses the allow rule
            new FirewallRule
            {
                Id = "block-all-external",
                Name = "Block All External",
                Action = "DROP",
                Enabled = true,
                Index = 100,  // Lower index = higher priority
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            },
            // Allow ui.com - higher index, eclipsed by block rule above
            new FirewallRule
            {
                Id = "allow-unifi",
                Name = "Allow UniFi Access",
                Action = "ALLOW",
                Enabled = true,
                Index = 200,  // Higher index = lower priority (eclipsed)
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                WebDomains = new List<string> { "ui.com" },
                Protocol = "tcp"
            },
            // AFC and NTP rules (also eclipsed, but we're testing UniFi specifically)
            CreateFirewallRule("Allow AFC Access", action: "allow", index: 201,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "qcs.qualcomm.com" }),
            CreateFirewallRule("Allow NTP", action: "allow", index: 202,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123", protocol: "udp"),
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, externalZoneId: externalZoneId);

        // Assert - UniFi access rule exists but is eclipsed, so it should be reported as missing
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_UNIFI_ACCESS");
    }

    [Theory]
    [InlineData("CUSTOM", new[] { "INVALID" }, false)]
    [InlineData("ALL", new string[0], true)]
    [InlineData("CUSTOM", new[] { "NEW", "INVALID" }, true)]
    public void AnalyzeManagementNetworkFirewallAccess_BlockAboveUniFiAllow_EclipsesOnlyWhenItBlocksNew(
        string stateType, string[] states, bool expectMissing)
    {
        // A block on INVALID packets ahead of the UniFi allow leaves new HTTPS sessions to ui.com open
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-external",
                Name = "Block External",
                Action = "DROP",
                Enabled = true,
                Index = 100,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all",
                ConnectionStateType = stateType,
                ConnectionStates = [.. states]
            },
            new FirewallRule
            {
                Id = "allow-unifi",
                Name = "Allow UniFi Access",
                Action = "ALLOW",
                Enabled = true,
                Index = 200,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                WebDomains = new List<string> { "ui.com" },
                Protocol = "tcp"
            }
        };

        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, externalZoneId: externalZoneId);

        issues.Any(i => i.Type == "MGMT_MISSING_UNIFI_ACCESS").Should().Be(expectMissing);
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_UniFiAccessRuleNotEclipsed_NoIssue()
    {
        // Arrange - UniFi access allow rule has lower index than block rule
        // The allow rule takes effect, so access is granted
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            // Allow ui.com - lower index, takes effect
            new FirewallRule
            {
                Id = "allow-unifi",
                Name = "Allow UniFi Access",
                Action = "ALLOW",
                Enabled = true,
                Index = 100,  // Lower index = higher priority (takes effect)
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                WebDomains = new List<string> { "ui.com" },
                Protocol = "tcp"
            },
            // Block rule with higher index - eclipsed by allow rule above
            new FirewallRule
            {
                Id = "block-all-external",
                Name = "Block All External",
                Action = "DROP",
                Enabled = true,
                Index = 200,  // Higher index = lower priority (eclipsed)
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            },
            // AFC and NTP rules
            CreateFirewallRule("Allow AFC Access", action: "allow", index: 101,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "qcs.qualcomm.com" }),
            CreateFirewallRule("Allow NTP", action: "allow", index: 102,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123", protocol: "udp"),
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, externalZoneId: externalZoneId);

        // Assert - UniFi access rule takes effect, so no issue should be reported
        issues.Should().NotContain(i => i.Type == "MGMT_MISSING_UNIFI_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_AfcAccessRuleEclipsedByBlockRule_ReportsMissing()
    {
        // Arrange - AFC access allow rule is eclipsed by a block rule with lower index
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            // Block rule with lower index (higher priority) - eclipses the allow rule
            new FirewallRule
            {
                Id = "block-all-external",
                Name = "Block All External",
                Action = "DROP",
                Enabled = true,
                Index = 100,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            },
            // UniFi access (also eclipsed)
            CreateFirewallRule("Allow UniFi Access", action: "allow", index: 200,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            // Allow qcs.qualcomm.com - higher index, eclipsed by block rule
            new FirewallRule
            {
                Id = "allow-afc",
                Name = "Allow AFC Access",
                Action = "ALLOW",
                Enabled = true,
                Index = 201,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                WebDomains = new List<string> { "qcs.qualcomm.com" },
                Protocol = "tcp"
            },
            CreateFirewallRule("Allow NTP", action: "allow", index: 202,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123", protocol: "udp"),
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, externalZoneId: externalZoneId);

        // Assert - AFC access rule exists but is eclipsed, so it should be reported as missing
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_AFC_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_AfcAccessRuleNotEclipsed_NoIssue()
    {
        // Arrange - AFC access allow rule has lower index than block rule
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            // Allow qcs.qualcomm.com - lower index, takes effect
            new FirewallRule
            {
                Id = "allow-afc",
                Name = "Allow AFC Access",
                Action = "ALLOW",
                Enabled = true,
                Index = 100,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                WebDomains = new List<string> { "qcs.qualcomm.com" },
                Protocol = "tcp"
            },
            // Block rule with higher index - eclipsed
            new FirewallRule
            {
                Id = "block-all-external",
                Name = "Block All External",
                Action = "DROP",
                Enabled = true,
                Index = 200,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            },
            // UniFi and NTP rules
            CreateFirewallRule("Allow UniFi Access", action: "allow", index: 101,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("Allow NTP", action: "allow", index: 102,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123", protocol: "udp"),
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, externalZoneId: externalZoneId);

        // Assert - AFC access rule takes effect, so no issue should be reported
        issues.Should().NotContain(i => i.Type == "MGMT_MISSING_AFC_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_BlockRuleTargetsInternalZone_DoesNotEclipseExternalAccess()
    {
        // Arrange - Block rule has lower index but targets an internal zone, not external
        // It should NOT eclipse the UniFi/AFC access rules which target external destinations
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var internalZoneId = "internal-zone-456";  // Different from external
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            // Block rule with lower index but targets INTERNAL zone (not external)
            // This should NOT eclipse the external-bound UniFi access rule
            new FirewallRule
            {
                Id = "block-internal",
                Name = "Block Access to Internal VLANs",
                Action = "DROP",
                Enabled = true,
                Index = 100,  // Lower index
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = internalZoneId,  // NOT the external zone
                Protocol = "all"
            },
            // UniFi access rule with higher index - should still be effective
            // because the block rule above doesn't target external traffic
            new FirewallRule
            {
                Id = "allow-unifi",
                Name = "Allow UniFi Access",
                Action = "ALLOW",
                Enabled = true,
                Index = 200,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                WebDomains = new List<string> { "ui.com" },
                Protocol = "tcp"
            },
            // AFC access rule
            new FirewallRule
            {
                Id = "allow-afc",
                Name = "Allow AFC Access",
                Action = "ALLOW",
                Enabled = true,
                Index = 201,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                WebDomains = new List<string> { "qcs.qualcomm.com" },
                Protocol = "tcp"
            },
            new FirewallRule
            {
                Id = "allow-ntp",
                Name = "Allow NTP",
                Action = "ALLOW",
                Enabled = true,
                Index = 202,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationZoneId = externalZoneId,
                DestinationPort = "123",
                Protocol = "udp"
            },
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, externalZoneId: externalZoneId);

        // Assert - Block rule targets internal zone, so UniFi/AFC access should NOT be reported as missing
        issues.Should().NotContain(i => i.Type == "MGMT_MISSING_UNIFI_ACCESS");
        issues.Should().NotContain(i => i.Type == "MGMT_MISSING_AFC_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_DnsBlockRule_DoesNotEclipseHttpsAccess()
    {
        // Arrange - DNS block rule (port 53) has lower index but shouldn't eclipse HTTPS-based rules
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            // DNS block rule - blocks port 53 only
            new FirewallRule
            {
                Id = "block-dns",
                Name = "Block External DNS",
                Action = "DROP",
                Enabled = true,
                Index = 100,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                DestinationPort = "53",
                Protocol = "udp_tcp"
            },
            // UniFi access rule - uses HTTPS (port 443), not blocked by DNS rule
            new FirewallRule
            {
                Id = "allow-unifi",
                Name = "Allow UniFi Access",
                Action = "ALLOW",
                Enabled = true,
                Index = 200,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                WebDomains = new List<string> { "ui.com" },
                Protocol = "tcp"
            },
            // AFC access rule
            new FirewallRule
            {
                Id = "allow-afc",
                Name = "Allow AFC Access",
                Action = "ALLOW",
                Enabled = true,
                Index = 201,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                WebDomains = new List<string> { "qcs.qualcomm.com" },
                Protocol = "tcp"
            },
            new FirewallRule
            {
                Id = "allow-ntp",
                Name = "Allow NTP",
                Action = "ALLOW",
                Enabled = true,
                Index = 202,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationZoneId = externalZoneId,
                DestinationPort = "123",
                Protocol = "udp"
            },
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ubnt.com" })
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, externalZoneId: externalZoneId);

        // Assert - DNS block (port 53) doesn't affect HTTPS (port 443), so no UniFi/AFC issues
        issues.Should().NotContain(i => i.Type == "MGMT_MISSING_UNIFI_ACCESS");
        issues.Should().NotContain(i => i.Type == "MGMT_MISSING_AFC_ACCESS");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void AnalyzeManagementNetworkFirewallAccess_IpListBlockRule_EclipsesOnlyWhenInverted(bool matchOpposite, bool expectIssues)
    {
        // A block list (all protocols to listed External IPs) above the allows covers none of the
        // allowed destinations; inverted, it blocks everything outside the list and does.
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-list-outbound",
                Name = "Block List (Outbound)",
                Action = "BLOCK",
                Enabled = true,
                Index = 100,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "198.51.100.0/24", "203.0.113.7" },
                DestinationMatchOppositeIps = matchOpposite,
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            },
            CreateFirewallRule("UniFi Cloud", action: "allow", index: 200,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("AFC Traffic", action: "allow", index: 201,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" }),
            new FirewallRule
            {
                Id = "allow-ntp",
                Name = "Allow NTP",
                Action = "ALLOW",
                Enabled = true,
                Index = 202,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                DestinationZoneId = externalZoneId,
                DestinationPort = "123",
                Protocol = "udp"
            },
            CreateFirewallRule("Allow FW Download", action: "allow", index: 203,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ubnt.com" }),
            new FirewallRule
            {
                Id = "allow-5g",
                Name = "5G Modem Registration",
                Action = "ALLOW",
                Enabled = true,
                Index = 204,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId },
                WebDomains = new List<string> { "t-mobile.com" },
                Protocol = "tcp"
            }
        };

        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: true, externalZoneId: externalZoneId);

        var types = new[] { "MGMT_MISSING_UNIFI_ACCESS", "MGMT_MISSING_AFC_ACCESS", "MGMT_MISSING_NTP_ACCESS", "MGMT_MISSING_5G_ACCESS", "MGMT_MISSING_FIRMWARE_DOWNLOAD" };
        if (expectIssues)
            issues.Select(i => i.Type).Should().Contain(types);
        else
            issues.Select(i => i.Type).Should().NotContain(types);
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_CidrBlockRuleEclipsesIpAllow_Reports5GIssue()
    {
        // Arrange - 5G allow rule targets a specific IP, block rule uses CIDR covering that IP
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            // Block rule with CIDR source covering 192.168.99.0/24
            new FirewallRule
            {
                Id = "block-subnet",
                Name = "Block Subnet",
                Action = "DROP",
                Enabled = true,
                Index = 100,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.99.0/24" },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            },
            CreateFirewallRule("UniFi Cloud", action: "allow", index: 200,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("AFC Traffic", action: "allow", index: 201,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" }),
            CreateFirewallRule("NTP", action: "allow", index: 202,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123", protocol: "udp"),
            // 5G allow rule with specific IP within the blocked CIDR
            new FirewallRule
            {
                Id = "allow-5g",
                Name = "5G Modem Registration",
                Action = "ALLOW",
                Enabled = true,
                Index = 300,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.99.5" },
                WebDomains = new List<string> { "t-mobile.com" },
                Protocol = "tcp"
            },
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: true,
            externalZoneId: externalZoneId, cellularDevices: CreateCellularDevices());

        // 5G allow at 192.168.99.5 is eclipsed by block at 192.168.99.0/24
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_5G_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_CidrBlockRuleDoesNotCoverAllow_No5GIssue()
    {
        // Arrange - Block rule CIDR doesn't cover the 5G allow rule's IP
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            // Block rule targets 10.0.0.0/8 - doesn't cover 192.168.99.5
            new FirewallRule
            {
                Id = "block-other-subnet",
                Name = "Block Other Subnet",
                Action = "DROP",
                Enabled = true,
                Index = 100,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "10.0.0.0/8" },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            },
            CreateFirewallRule("UniFi Cloud", action: "allow", index: 200,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("AFC Traffic", action: "allow", index: 201,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" }),
            CreateFirewallRule("NTP", action: "allow", index: 202,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123", protocol: "udp"),
            // 5G allow rule at 192.168.99.5 - NOT in 10.0.0.0/8
            new FirewallRule
            {
                Id = "allow-5g",
                Name = "5G Modem Registration",
                Action = "ALLOW",
                Enabled = true,
                Index = 300,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.99.5" },
                WebDomains = new List<string> { "t-mobile.com" },
                Protocol = "tcp"
            },
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: true,
            externalZoneId: externalZoneId, cellularDevices: CreateCellularDevices());

        // 5G allow at 192.168.99.5 is NOT covered by block at 10.0.0.0/8
        issues.Should().NotContain(i => i.Type == "MGMT_MISSING_5G_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_CrossZoneBroadBlock_DoesNotEclipse5GAllow()
    {
        // A zone-wide ANY block in a DIFFERENT source zone must not eclipse the 5G allow:
        // ANY source is scoped to its zone, not global. A broad guest-zone -> external
        // block must never raise FW-MGMT-003 against the Management zone's 5G allow.
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId,
                networkIsolationEnabled: true, internetAccessEnabled: false, firewallZoneId: "internal-zone")
        };
        var rules = new List<FirewallRule>
        {
            // Broad block scoped to a completely different source zone
            new FirewallRule
            {
                Id = "block-guest-internet",
                Name = "Block Guest Internet",
                Action = "BLOCK",
                Enabled = true,
                Index = 100,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "guest-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            CreateFirewallRule("UniFi Cloud", action: "allow", index: 200,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("AFC Traffic", action: "allow", index: 201,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" }),
            CreateFirewallRule("NTP", action: "allow", index: 202,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123", protocol: "udp"),
            new FirewallRule
            {
                Id = "allow-5g",
                Name = "5G Modem Registration",
                Action = "ALLOW",
                Enabled = true,
                Index = 300,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.99.5" },
                SourceZoneId = "internal-zone",
                WebDomains = new List<string> { "t-mobile.com" },
                Protocol = "tcp"
            },
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: true,
            externalZoneId: externalZoneId, cellularDevices: CreateCellularDevices());

        issues.Should().NotContain(i => i.Type == "MGMT_MISSING_5G_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_SameZoneBroadBlock_StillEclipses5GAllow()
    {
        // Regression guard for the zone check: a broad ANY block in the SAME source zone
        // as the 5G allow must still eclipse it and report FW-MGMT-003
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId,
                networkIsolationEnabled: true, internetAccessEnabled: false, firewallZoneId: "internal-zone")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-internal-internet",
                Name = "Block Internal Internet",
                Action = "BLOCK",
                Enabled = true,
                Index = 100,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "internal-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            new FirewallRule
            {
                Id = "allow-5g",
                Name = "5G Modem Registration",
                Action = "ALLOW",
                Enabled = true,
                Index = 300,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.99.5" },
                SourceZoneId = "internal-zone",
                WebDomains = new List<string> { "t-mobile.com" },
                Protocol = "tcp"
            }
        };

        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: true,
            externalZoneId: externalZoneId, cellularDevices: CreateCellularDevices());

        issues.Should().Contain(i => i.Type == "MGMT_MISSING_5G_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_ZonelessLegacyRules_BroadBlockStillEclipses()
    {
        // Regression guard for legacy rules: zone IDs are a v2 concept. Legacy rules with
        // unmapped rulesets have no source zone at all, so the zone check must not apply
        // and the conservative eclipse behavior is preserved.
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId,
                networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-internet",
                Name = "Block Internet",
                Action = "BLOCK",
                Enabled = true,
                Index = 100,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            new FirewallRule
            {
                Id = "allow-5g",
                Name = "5G Modem Registration",
                Action = "ALLOW",
                Enabled = true,
                Index = 300,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.99.5" },
                WebDomains = new List<string> { "t-mobile.com" },
                Protocol = "tcp"
            }
        };

        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: true,
            externalZoneId: externalZoneId, cellularDevices: CreateCellularDevices());

        issues.Should().Contain(i => i.Type == "MGMT_MISSING_5G_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_OppositeIpsBlockRuleEclipsesAllow_Reports5GIssue()
    {
        // Arrange - Block rule uses SourceMatchOppositeIps: blocks all EXCEPT 192.168.50.0/24
        // 5G modem at 192.168.99.5 is NOT in the exception list, so it IS blocked
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            // Block everything EXCEPT 192.168.50.0/24
            new FirewallRule
            {
                Id = "block-except-lan",
                Name = "Block Except LAN",
                Action = "DROP",
                Enabled = true,
                Index = 100,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.50.0/24" },
                SourceMatchOppositeIps = true,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            },
            CreateFirewallRule("UniFi Cloud", action: "allow", index: 200,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ui.com" }),
            CreateFirewallRule("AFC Traffic", action: "allow", index: 201,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" }),
            CreateFirewallRule("NTP", action: "allow", index: 202,
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123", protocol: "udp"),
            // 5G modem at 192.168.99.5 - NOT in the exception CIDR 192.168.50.0/24
            new FirewallRule
            {
                Id = "allow-5g",
                Name = "5G Modem Registration",
                Action = "ALLOW",
                Enabled = true,
                Index = 300,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.99.5" },
                WebDomains = new List<string> { "t-mobile.com" },
                Protocol = "tcp"
            },
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> {mgmtNetworkId},
                webDomains: new List<string> { "ubnt.com" })
        };

        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: true,
            externalZoneId: externalZoneId, cellularDevices: CreateCellularDevices());

        // 192.168.99.5 is not in the exception list (192.168.50.0/24), so it's blocked
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_5G_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_BareIpBlockRuleCoversMatchingBareIpAllow_Reports5GIssue()
    {
        // Arrange - Both block and allow rules use bare IPs (no CIDR /32 notation)
        // Block at 192.168.99.5 should eclipse allow at 192.168.99.5
        var mgmtNetworkId = "mgmt-network-123";
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-specific-ip",
                Name = "Block Specific IP",
                Action = "DROP",
                Enabled = true,
                Index = 100,
                SourceMatchingTarget = "IP",
                SourceIps = ["192.168.99.5"],
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                Protocol = "all"
            },
            CreateFirewallRule("UniFi Cloud", action: "allow", index: 200,
                sourceNetworkIds: [mgmtNetworkId],
                webDomains: ["ui.com"]),
            CreateFirewallRule("AFC Traffic", action: "allow", index: 201,
                sourceNetworkIds: [mgmtNetworkId],
                webDomains: ["afcapi.qcs.qualcomm.com"]),
            CreateFirewallRule("NTP", action: "allow", index: 202,
                sourceNetworkIds: [mgmtNetworkId],
                destinationPort: "123", protocol: "udp"),
            new FirewallRule
            {
                Id = "allow-5g",
                Name = "5G Modem Registration",
                Action = "ALLOW",
                Enabled = true,
                Index = 300,
                SourceMatchingTarget = "IP",
                SourceIps = ["192.168.99.5"],
                WebDomains = ["t-mobile.com"],
                Protocol = "tcp"
            },
            CreateFirewallRule("Allow FW Download", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "ubnt.com" })
        };

        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks, has5GDevice: true, externalZoneId: externalZoneId);

        // Block at 192.168.99.5 covers allow at 192.168.99.5 (exact bare IP match)
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_5G_ACCESS");
    }

    // Firmware needs fw-download.ubnt.com AND fw-update.ubnt.com. Either both are named, or a rule
    // covers ubnt.com itself, which is an effective wildcard over both.
    private List<FirewallRule> FirmwareAccessRules(string mgmtNetworkId, params string[] ubntDomains)
        => FirmwareAccessRulesWithCloud(mgmtNetworkId, "ui.com", ubntDomains);

    private List<FirewallRule> FirmwareAccessRulesWithCloud(string mgmtNetworkId, string cloudDomain, params string[] ubntDomains)
    {
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow UniFi Access", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { cloudDomain }),
            CreateFirewallRule("Allow AFC Traffic", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                webDomains: new List<string> { "afcapi.qcs.qualcomm.com" }),
            CreateFirewallRule("Allow NTP", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetworkId },
                destinationPort: "123",
                protocol: "udp")
        };
        rules.InsertRange(1, ubntDomains.Select(d => CreateFirewallRule($"Allow {d}", action: "allow",
            sourceNetworkIds: new List<string> { mgmtNetworkId },
            webDomains: new List<string> { d })));
        return rules;
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_BothFirmwareSubdomains_SatisfiesFirmwareCheck()
    {
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = FirmwareAccessRules(mgmtNetworkId, "fw-download.ubnt.com", "fw-update.ubnt.com");

        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_BareUbntDomain_SatisfiesFirmwareCheck()
    {
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = FirmwareAccessRules(mgmtNetworkId, "ubnt.com");

        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_OnlyOneFirmwareSubdomain_FlagsFirmwareCheck()
    {
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = FirmwareAccessRules(mgmtNetworkId, "fw-download.ubnt.com");

        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        issues.Should().ContainSingle(issue => issue.Type == IssueTypes.MgmtMissingFirmwareDownload);
    }

    // The release-note download links come from dl.ui.com, which a rule for ui.com as a whole covers.
    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_UbntWithoutDlUi_FlagsFirmwareCheck()
    {
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = FirmwareAccessRulesWithCloud(mgmtNetworkId, "unifi.ui.com", "ubnt.com");

        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        issues.Should().ContainSingle(issue => issue.Type == IssueTypes.MgmtMissingFirmwareDownload);
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_UbntAndDlUi_SatisfiesFirmwareCheck()
    {
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };
        var rules = FirmwareAccessRulesWithCloud(mgmtNetworkId, "unifi.ui.com", "ubnt.com", "dl.ui.com");

        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        issues.Should().NotContain(issue => issue.Type == IssueTypes.MgmtMissingFirmwareDownload);
    }

    #endregion

    #region DetectShadowedRules Tests

    [Fact]
    public void DetectShadowedRules_EmptyRules_ReturnsNoIssues()
    {
        var rules = new List<FirewallRule>();

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectShadowedRules_SingleRule_ReturnsNoIssues()
    {
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Block All", action: "drop", index: 1)
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectShadowedRules_AllowBeforeDeny_ReturnsSubvertIssue()
    {
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow All", action: "allow", index: 1, sourceType: "any", destType: "any"),
            CreateFirewallRule("Block IoT", action: "drop", index: 2, sourceType: "any", destType: "any")
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().ContainSingle();
        issues.First().Type.Should().Be("ALLOW_SUBVERTS_DENY");
    }

    [Fact]
    public void DetectShadowedRules_DenyBeforeAllow_ReturnsShadowedIssue()
    {
        // Both rules must have same protocol scope for shadow detection
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Block All", action: "drop", index: 1, sourceType: "any", destType: "any", protocol: "all"),
            CreateFirewallRule("Allow Specific", action: "allow", index: 2, sourceType: "any", destType: "any", protocol: "all")
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().ContainSingle();
        issues.First().Type.Should().Be("DENY_SHADOWS_ALLOW");
    }

    [Fact]
    public void DetectShadowedRules_SameAction_ReturnsNoIssues()
    {
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow A", action: "allow", index: 1),
            CreateFirewallRule("Allow B", action: "allow", index: 2)
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectShadowedRules_DisabledRules_Ignored()
    {
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow All", action: "allow", index: 1, enabled: false, sourceType: "any", destType: "any"),
            CreateFirewallRule("Block IoT", action: "drop", index: 2, sourceType: "any", destType: "any")
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectShadowedRules_PredefinedRules_Ignored()
    {
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow All", action: "allow", index: 1, predefined: true, sourceType: "any", destType: "any"),
            CreateFirewallRule("Block IoT", action: "drop", index: 2, sourceType: "any", destType: "any")
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectShadowedRules_NarrowAllowBeforeBroadDeny_ReturnsExceptionPattern()
    {
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow DNS", action: "allow", index: 1, destPort: "53", sourceType: "any", destType: "any"),
            CreateFirewallRule("Block All", action: "drop", index: 2, sourceType: "any", destType: "any")
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // Narrow exception before broad deny should be info-level exception pattern
        var issue = issues.FirstOrDefault(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
        issue.Should().NotBeNull();
        issue!.Severity.Should().Be(AuditSeverity.Informational);
    }

    [Fact]
    public void DetectShadowedRules_MacScopedAllowBeforeZoneWideDeny_ReturnsExceptionPattern()
    {
        // Issue #1011: a one-MAC allow (newer "MAC"/"macs" JSON shape) preceding a zone-wide
        // ANY deny is an intentional narrow exception (FW-EXCEPTION-001), not FW-SUBVERT-001
        var allowJson = System.Text.Json.JsonDocument.Parse(@"{
            ""_id"": ""allow-failover"",
            ""name"": ""Allow Failover Device to External"",
            ""action"": ""ALLOW"",
            ""enabled"": true,
            ""index"": 10000,
            ""protocol"": ""all"",
            ""source"": {
                ""matching_target"": ""MAC"",
                ""macs"": [""aa:bb:cc:dd:ee:ff""],
                ""zone_id"": ""mgmt-zone""
            },
            ""destination"": {
                ""matching_target"": ""ANY"",
                ""zone_id"": ""external-zone""
            }
        }").RootElement;
        var denyJson = System.Text.Json.JsonDocument.Parse(@"{
            ""_id"": ""block-mgmt-external"",
            ""name"": ""Block Management to External"",
            ""action"": ""BLOCK"",
            ""enabled"": true,
            ""index"": 10008,
            ""protocol"": ""all"",
            ""source"": {
                ""matching_target"": ""ANY"",
                ""zone_id"": ""mgmt-zone""
            },
            ""destination"": {
                ""matching_target"": ""ANY"",
                ""zone_id"": ""external-zone""
            }
        }").RootElement;

        var rules = new List<FirewallRule>
        {
            _analyzer.ParseFirewallPolicy(allowJson)!,
            _analyzer.ParseFirewallPolicy(denyJson)!
        };

        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: "external-zone");

        issues.Should().NotContain(i => i.Type == "ALLOW_SUBVERTS_DENY");
        var issue = issues.FirstOrDefault(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
        issue.Should().NotBeNull();
        issue!.Severity.Should().Be(AuditSeverity.Informational);
        issue.RuleId.Should().Be("FW-EXCEPTION-001");
        issue.Description.Should().Be("External Access");
    }

    [Fact]
    public void DetectShadowedRules_MacScopedAllowWithInterleavedServiceBlocks_NoSubvertIssues()
    {
        // Full policy order from issue #1011: the MAC-scoped allow at 10000 is followed by
        // DNS, DoT/DoQ, and NTP block rules BEFORE the zone-wide deny at 10008. The allow
        // overlaps every one of those denies; none of the pairs may degrade to FW-SUBVERT-001.
        FirewallRule MakeBlock(string id, string name, int index, string? protocol, string? port) => new FirewallRule
        {
            Id = id,
            Name = name,
            Action = "BLOCK",
            Enabled = true,
            Index = index,
            Protocol = protocol,
            DestinationPort = port,
            SourceMatchingTarget = "ANY",
            SourceZoneId = "mgmt-zone",
            DestinationMatchingTarget = "ANY",
            DestinationZoneId = "external-zone"
        };

        var macAllowJson = System.Text.Json.JsonDocument.Parse(@"{
            ""_id"": ""allow-failover"",
            ""name"": ""Allow Failover Device to External"",
            ""action"": ""ALLOW"",
            ""enabled"": true,
            ""index"": 10000,
            ""protocol"": ""all"",
            ""source"": {
                ""matching_target"": ""MAC"",
                ""matching_target_type"": ""SPECIFIC"",
                ""macs"": [""aa:bb:cc:dd:ee:ff""],
                ""zone_id"": ""mgmt-zone""
            },
            ""destination"": {
                ""matching_target"": ""ANY"",
                ""zone_id"": ""external-zone""
            }
        }").RootElement;

        var rules = new List<FirewallRule>
        {
            _analyzer.ParseFirewallPolicy(macAllowJson)!,
            MakeBlock("block-dns", "Block Management DNS to External", 10002, "tcp_udp", "53"),
            MakeBlock("block-dot", "Block Management DoT/DoQ to External", 10004, "tcp_udp", "853"),
            MakeBlock("block-ntp", "Block Management NTP to External", 10006, "udp", "123"),
            MakeBlock("block-all", "Block Management to External", 10008, "all", null)
        };

        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: "external-zone");

        issues.Should().NotContain(i => i.Type == "ALLOW_SUBVERTS_DENY");
        issues.Should().NotContain(i => i.Type == "DENY_SHADOWS_ALLOW");
        issues.Should().OnlyContain(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
        issues.Should().OnlyContain(i => i.Severity == AuditSeverity.Informational);
        // The allow overlaps each of the four deny rules - all classified as exceptions
        issues.Should().HaveCount(4);
    }

    private FirewallRule ParseIpVersionPolicy(
        string id, string action, int index, string? ipVersion,
        string sourceJson, string destJson, string protocol = "all")
    {
        var ipVersionJson = ipVersion == null ? "" : $@"""ip_version"": ""{ipVersion}"",";
        return _analyzer.ParseFirewallPolicy(System.Text.Json.JsonDocument.Parse($@"{{
            ""_id"": ""{id}"",
            ""name"": ""{id}"",
            ""action"": ""{action}"",
            ""enabled"": true,
            ""index"": {index},
            {ipVersionJson}
            ""protocol"": ""{protocol}"",
            ""source"": {sourceJson},
            ""destination"": {destJson}
        }}").RootElement)!;
    }

    private const string AnyLanSource = @"{ ""matching_target"": ""ANY"", ""zone_id"": ""lan-zone"" }";
    private const string AnyExternalDest = @"{ ""matching_target"": ""ANY"", ""zone_id"": ""external-zone"" }";

    [Fact]
    public void DetectShadowedRules_DnsLockdownSplitByIpVersion_NoCrossFamilySubvert()
    {
        // Issue #1231: per-family authorized-client allows ahead of per-family "NOT authorized"
        // DoH blocks. An IPv4-only allow cannot subvert an IPv6-only block, and vice versa.
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy("allow-dns-v4", "ALLOW", 10000, "IPV4",
                @"{ ""matching_target"": ""IP"", ""ips"": [""192.0.2.10"", ""192.0.2.11""], ""zone_id"": ""lan-zone"" }",
                @"{ ""matching_target"": ""ANY"", ""port"": ""53,443,853"", ""zone_id"": ""external-zone"" }",
                protocol: "tcp_udp"),
            ParseIpVersionPolicy("allow-dns-v6", "ALLOW", 10001, "IPV6",
                @"{ ""matching_target"": ""IP"", ""ips"": [""2001:db8::10"", ""2001:db8::11""], ""zone_id"": ""lan-zone"" }",
                @"{ ""matching_target"": ""ANY"", ""port"": ""53,443,853"", ""zone_id"": ""external-zone"" }",
                protocol: "tcp_udp"),
            ParseIpVersionPolicy("block-doh-v4", "BLOCK", 10002, "IPV4",
                @"{ ""matching_target"": ""IP"", ""ips"": [""192.0.2.10"", ""192.0.2.11""], ""match_opposite_ips"": true, ""zone_id"": ""lan-zone"" }",
                @"{ ""matching_target"": ""IP"", ""ips"": [""198.51.100.1"", ""198.51.100.2""], ""port"": ""443"", ""zone_id"": ""external-zone"" }",
                protocol: "tcp"),
            ParseIpVersionPolicy("block-doh-v6", "BLOCK", 10003, "IPV6",
                @"{ ""matching_target"": ""IP"", ""ips"": [""2001:db8::10"", ""2001:db8::11""], ""match_opposite_ips"": true, ""zone_id"": ""lan-zone"" }",
                @"{ ""matching_target"": ""IP"", ""ips"": [""2001:db8:ffff::1""], ""port"": ""443"", ""zone_id"": ""external-zone"" }",
                protocol: "tcp")
        };

        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: "external-zone");

        issues.Should().NotContain(i => i.Type == IssueTypes.AllowSubvertsDeny);
        issues.Should().NotContain(i => i.Type == IssueTypes.DenyShadowsAllow);
    }

    [Fact]
    public void DetectShadowedRules_AutomaticBlockingsOwnPolicies_AreNotComparedWithEachOther()
    {
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy(ManagedFirewallPolicies.Blocklist, "BLOCK", 1, "IPV4", AnyLanSource, AnyExternalDest),
            ParseIpVersionPolicy(ManagedFirewallPolicies.Exception, "ALLOW", 2, "IPV4", AnyLanSource, AnyExternalDest),
            ParseIpVersionPolicy(ManagedFirewallPolicies.PublicListsOutbound, "BLOCK", 3, "IPV4", AnyLanSource, AnyExternalDest),
            ParseIpVersionPolicy(ManagedFirewallPolicies.BlocklistOutbound, "BLOCK", 4, "IPV4", AnyLanSource, AnyExternalDest)
        };

        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: "external-zone");

        issues.Should().BeEmpty();
    }

    [Theory]
    [InlineData("[]", false, false)]
    [InlineData(@"[""198.51.100.7""]", false, false)]
    [InlineData("[]", true, true)] // "every address but none" is every address
    public void DetectShadowedRules_AnOutboundBlockList_ShadowsNoAllow_EvenWhenEmpty(string ips, bool opposite, bool shadows)
    {
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy(ManagedFirewallPolicies.BlocklistOutbound, "BLOCK", 1, "IPV4", AnyLanSource,
                $@"{{ ""matching_target"": ""IP"", ""ips"": {ips}, ""match_opposite_ips"": {(opposite ? "true" : "false")}, ""zone_id"": ""external-zone"" }}"),
            ParseIpVersionPolicy("ntp", "ALLOW", 2, "IPV4",
                @"{ ""matching_target"": ""IP"", ""ips"": [""192.0.2.10""], ""zone_id"": ""lan-zone"" }",
                @"{ ""matching_target"": ""ANY"", ""port"": ""123"", ""zone_id"": ""external-zone"" }", protocol: "udp")
        };

        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: "external-zone");

        issues.Any(i => i.Type == IssueTypes.DenyShadowsAllow).Should().Be(shadows);
    }

    [Theory]
    [InlineData(@"""matching_target"": ""IP"", ""ips"": [""198.51.100.7""]", "ANY", false)]
    [InlineData(@"""matching_target"": ""IP"", ""ips"": []", "ANY", false)]
    [InlineData(@"""matching_target"": ""NETWORK"", ""network_ids"": [""net-1""]", "ANY", false)]
    [InlineData(@"""matching_target"": ""CLIENT"", ""client_macs"": [""aa:bb:cc:dd:ee:ff""]", "ANY", false)]
    [InlineData(@"""matching_target"": ""IP"", ""ips"": [""198.51.100.7""], ""match_opposite_ips"": true", "ANY", true)]
    [InlineData(@"""matching_target"": ""NETWORK"", ""network_ids"": [""net-1""], ""match_opposite_networks"": true", "ANY", true)]
    [InlineData(@"""matching_target"": ""ANY""", "ANY", true)]
    [InlineData(@"""matching_target"": ""IP"", ""ips"": [""198.51.100.7""]", "198.51.100.7", true)]
    public void DetectShadowedRules_DenyForListedSources_ShadowsOnlyAnAllowForThoseSources(string denySource, string allowSource, bool shadows)
    {
        var from = allowSource == "ANY" ? @"""matching_target"": ""ANY""" : $@"""matching_target"": ""IP"", ""ips"": [""{allowSource}""]";
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy("block-list", "BLOCK", 1, "IPV4", $@"{{ {denySource}, ""zone_id"": ""external-zone"" }}",
                @"{ ""matching_target"": ""ANY"", ""zone_id"": ""dmz-zone"" }"),
            ParseIpVersionPolicy("web-server", "ALLOW", 2, "IPV4", $@"{{ {from}, ""zone_id"": ""external-zone"" }}",
                @"{ ""matching_target"": ""IP"", ""ips"": [""192.0.2.10""], ""port"": ""443"", ""zone_id"": ""dmz-zone"" }", protocol: "tcp")
        };

        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: "external-zone");

        issues.Any(i => i.Type == IssueTypes.DenyShadowsAllow).Should().Be(shadows);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DetectShadowedRules_BlockThroughANetworkList_ShadowsNoAllow_FilledOrEmpty(bool filled)
    {
        // Automatic Blocking's policies as UniFi Network returns them: the addresses are in a Network List, not the policy.
        _analyzer.SetFirewallGroups([new UniFiFirewallGroup
        {
            Id = "blocklist", Name = "Blocklist", GroupType = "address-group", GroupMembers = filled ? ["198.51.100.7"] : []
        }]);
        const string list = @"""matching_target"": ""IP"", ""matching_target_type"": ""OBJECT"", ""ip_group_id"": ""blocklist""";
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy(ManagedFirewallPolicies.BlocklistOutbound, "BLOCK", 1, "IPV4", AnyLanSource,
                $@"{{ {list}, ""zone_id"": ""external-zone"" }}"),
            ParseIpVersionPolicy("ntp", "ALLOW", 2, "IPV4",
                @"{ ""matching_target"": ""IP"", ""ips"": [""192.0.2.10""], ""zone_id"": ""lan-zone"" }",
                @"{ ""matching_target"": ""ANY"", ""port"": ""123"", ""zone_id"": ""external-zone"" }", protocol: "udp"),
            ParseIpVersionPolicy(ManagedFirewallPolicies.Blocklist, "BLOCK", 3, "IPV4",
                $@"{{ {list}, ""zone_id"": ""external-zone"" }}", @"{ ""matching_target"": ""ANY"", ""zone_id"": ""dmz-zone"" }"),
            ParseIpVersionPolicy("web-server", "ALLOW", 4, "IPV4", @"{ ""matching_target"": ""ANY"", ""zone_id"": ""external-zone"" }",
                @"{ ""matching_target"": ""IP"", ""ips"": [""192.0.2.10""], ""port"": ""443"", ""zone_id"": ""dmz-zone"" }", protocol: "tcp")
        };
        (rules[0].DestinationIps?.Count ?? 0).Should().Be(filled ? 1 : 0);
        (rules[2].SourceIps?.Count ?? 0).Should().Be(filled ? 1 : 0);

        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: "external-zone");

        issues.Should().NotContain(i => i.Type == IssueTypes.DenyShadowsAllow);
    }

    [Fact]
    public void DetectShadowedRules_UserDenyBeforeAnException_IsStillReported()
    {
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy("block-all", "BLOCK", 1, "IPV4", AnyLanSource, AnyExternalDest),
            ParseIpVersionPolicy(ManagedFirewallPolicies.Exception, "ALLOW", 2, "IPV4", AnyLanSource, AnyExternalDest)
        };

        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: "external-zone");

        issues.Should().ContainSingle(i => i.Type == IssueTypes.DenyShadowsAllow);
    }

    [Theory]
    [InlineData("IPV4", "IPV4")]
    [InlineData("IPV6", "IPV6")]
    [InlineData("IPV4", "BOTH")]
    [InlineData("BOTH", "IPV6")]
    [InlineData(null, "IPV4")]
    [InlineData(null, null)]
    public void DetectShadowedRules_AllowBeforeDeny_SharedIpFamily_StillReturnsSubvertIssue(string? allowVersion, string? denyVersion)
    {
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy("allow-all", "ALLOW", 1, allowVersion, AnyLanSource, AnyExternalDest),
            ParseIpVersionPolicy("block-all", "BLOCK", 2, denyVersion, AnyLanSource, AnyExternalDest)
        };

        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: "external-zone");

        issues.Should().ContainSingle(i => i.Type == IssueTypes.AllowSubvertsDeny);
    }

    [Theory]
    [InlineData("IPV4", "IPV6")]
    [InlineData("IPV6", "IPV4")]
    public void DetectShadowedRules_AllowBeforeDeny_DisjointIpFamilies_ReturnsNoIssues(string allowVersion, string denyVersion)
    {
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy("allow-all", "ALLOW", 1, allowVersion, AnyLanSource, AnyExternalDest),
            ParseIpVersionPolicy("block-all", "BLOCK", 2, denyVersion, AnyLanSource, AnyExternalDest)
        };

        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: "external-zone");

        issues.Should().BeEmpty();
    }

    [Theory]
    [InlineData("IPV4", "IPV4", true)]
    [InlineData("BOTH", "IPV6", true)]
    [InlineData(null, "IPV4", true)]
    [InlineData("IPV6", "IPV4", false)]
    [InlineData("IPV4", "IPV6", false)]
    public void DetectShadowedRules_DenyBeforeAllow_ShadowsOnlyWithinSharedIpFamily(string? denyVersion, string? allowVersion, bool expectShadow)
    {
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy("block-all", "BLOCK", 1, denyVersion, AnyLanSource, AnyExternalDest),
            ParseIpVersionPolicy("allow-all", "ALLOW", 2, allowVersion, AnyLanSource, AnyExternalDest)
        };

        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: "external-zone");

        if (expectShadow)
            issues.Should().ContainSingle(i => i.Type == IssueTypes.DenyShadowsAllow);
        else
            issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectShadowedRules_MacScopedDenyBeforeMacScopedAllow_SameDevice_ReturnsShadowedIssue()
    {
        // Two MAC-scoped rules for the SAME device previously never overlapped
        // (CLIENT vs CLIENT fell through to no-overlap), hiding real shadowing
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "deny-device",
                Name = "Block Device",
                Action = "block",
                Enabled = true,
                Index = 1,
                Protocol = "all",
                SourceMatchingTarget = "CLIENT",
                SourceClientMacs = new List<string> { "aa:bb:cc:dd:ee:ff" },
                DestinationMatchingTarget = "ANY"
            },
            new FirewallRule
            {
                Id = "allow-device",
                Name = "Allow Device",
                Action = "allow",
                Enabled = true,
                Index = 2,
                Protocol = "all",
                SourceMatchingTarget = "CLIENT",
                SourceClientMacs = new List<string> { "aa:bb:cc:dd:ee:ff" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().ContainSingle();
        issues.First().Type.Should().Be("DENY_SHADOWS_ALLOW");
    }

    [Fact]
    public void DetectShadowedRules_MacScopedRulesForDifferentDevices_ReturnsNoIssues()
    {
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "deny-device-a",
                Name = "Block Device A",
                Action = "block",
                Enabled = true,
                Index = 1,
                Protocol = "all",
                SourceMatchingTarget = "CLIENT",
                SourceClientMacs = new List<string> { "aa:bb:cc:dd:ee:01" },
                DestinationMatchingTarget = "ANY"
            },
            new FirewallRule
            {
                Id = "allow-device-b",
                Name = "Allow Device B",
                Action = "allow",
                Enabled = true,
                Index = 2,
                Protocol = "all",
                SourceMatchingTarget = "CLIENT",
                SourceClientMacs = new List<string> { "aa:bb:cc:dd:ee:02" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().BeEmpty();
    }

    private const string AnyInternalSource = @"{ ""matching_target"": ""ANY"", ""zone_id"": ""internal-zone"" }";
    private const string AnyGatewayDest = @"{ ""matching_target"": ""ANY"", ""zone_id"": ""gateway-zone"" }";

    [Theory]
    [InlineData("icmpv6", "IPV6")]
    [InlineData("icmp", "IPV4")]
    [InlineData("icmpv6", "BOTH")]
    public void DetectShadowedRules_IcmpOnlyAllowBeforeAllProtocolDeny_IsExceptionPattern(string protocol, string ipVersion)
    {
        // An ICMP control-plane allow (ND, RA, ping) above a zone-wide block to the gateway, no ports on either
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy("allow-icmp-control", "ALLOW", 10000, ipVersion, AnyInternalSource, AnyGatewayDest, protocol),
            ParseIpVersionPolicy("block-gateway", "BLOCK", 10001, "BOTH", AnyInternalSource, AnyGatewayDest)
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().NotContain(i => i.Type == IssueTypes.AllowSubvertsDeny);
        issues.Should().ContainSingle(i => i.Type == IssueTypes.AllowExceptionPattern);
    }

    [Theory]
    [InlineData("tcp", "all")]
    [InlineData("udp", "all")]
    [InlineData("tcp_udp", "all")]
    [InlineData("icmpv6", "icmpv6")]
    public void DetectShadowedRules_PortlessAllowNotNarrowerByProtocol_IsStillReported(string allowProtocol, string denyProtocol)
    {
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy("allow-broad", "ALLOW", 10000, "BOTH", AnyInternalSource, AnyGatewayDest, allowProtocol),
            ParseIpVersionPolicy("block-gateway", "BLOCK", 10001, "BOTH", AnyInternalSource, AnyGatewayDest, denyProtocol)
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().ContainSingle(i => i.Type == IssueTypes.AllowSubvertsDeny);
    }

    private static string InternalSourceFromPort(string port, bool opposite = false) =>
        $@"{{ ""matching_target"": ""ANY"", ""port_matching_type"": ""SPECIFIC"", ""port"": ""{port}"", ""match_opposite_ports"": {(opposite ? "true" : "false")}, ""zone_id"": ""internal-zone"" }}";

    [Fact]
    public void DetectShadowedRules_SourcePortOnlyAllow_SaysTheSenderPicksThePort()
    {
        // An "Allow mDNS reply" shape: from source port 5353, any protocol, any port into the Gateway zone
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy("Allow mDNS reply", "ALLOW", 10000, "BOTH", InternalSourceFromPort("5353"), AnyGatewayDest),
            ParseIpVersionPolicy("Block Other Gateway Access", "BLOCK", 10001, "BOTH", AnyInternalSource, AnyGatewayDest)
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        var issue = issues.Should().ContainSingle(i => i.Type == IssueTypes.AllowSubvertsDeny).Subject;
        issue.Severity.Should().Be(AuditSeverity.Recommended);
        issue.ScoreImpact.Should().Be(2);
        issue.Message.Should().Be("Allow rule 'Allow mDNS reply' lets traffic from source port 5353 past deny rule 'Block Other Gateway Access', on any port and protocol");
        issue.RecommendedAction.Should().Be("A source port is chosen by the sender, so any device can use it to reach what the deny blocks. Set the allow's protocol and destination port (for mDNS replies: UDP, destination port 5353).");
    }

    [Fact]
    public void DetectShadowedRules_SourcePortOnlyAllowWithAProtocol_OmitsProtocolAndTheMdnsExample()
    {
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy("allow-from-1900", "ALLOW", 10000, "BOTH", InternalSourceFromPort("1900"), AnyGatewayDest, "udp"),
            ParseIpVersionPolicy("block-gateway", "BLOCK", 10001, "BOTH", AnyInternalSource, AnyGatewayDest)
        };

        var issue = _analyzer.DetectShadowedRules(rules).Should().ContainSingle(i => i.Type == IssueTypes.AllowSubvertsDeny).Subject;

        issue.Message.Should().Be("Allow rule 'allow-from-1900' lets traffic from source port 1900 past deny rule 'block-gateway', on any port");
        issue.RecommendedAction.Should().Be("A source port is chosen by the sender, so any device can use it to reach what the deny blocks. Set the allow's protocol and destination port to the traffic it is meant for.");
    }

    [Fact]
    public void DetectShadowedRules_SourcePortAllowWithADestinationPort_IsAnException()
    {
        // The recommended fix: UDP to destination port 5353 is a narrow exception, not a Rule Order Issue
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy("Allow mDNS reply", "ALLOW", 10000, "BOTH", InternalSourceFromPort("5353"),
                @"{ ""matching_target"": ""ANY"", ""port_matching_type"": ""SPECIFIC"", ""port"": ""5353"", ""zone_id"": ""gateway-zone"" }", "udp"),
            ParseIpVersionPolicy("Block Other Gateway Access", "BLOCK", 10001, "BOTH", AnyInternalSource, AnyGatewayDest)
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().NotContain(i => i.Type == IssueTypes.AllowSubvertsDeny);
        issues.Should().ContainSingle(i => i.Type == IssueTypes.AllowExceptionPattern);
    }

    [Fact]
    public void DetectShadowedRules_AllowWithAnUndescribableNarrowing_KeepsTheRuleOrderText()
    {
        // "Every source port but 5353" is not a source-port-only allow, and its slice cannot be named
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy("allow-broad", "ALLOW", 10000, "BOTH", InternalSourceFromPort("5353", opposite: true), AnyGatewayDest),
            ParseIpVersionPolicy("block-gateway", "BLOCK", 10001, "BOTH", AnyInternalSource, AnyGatewayDest)
        };

        var issue = _analyzer.DetectShadowedRules(rules).Should().ContainSingle(i => i.Type == IssueTypes.AllowSubvertsDeny).Subject;

        issue.ScoreImpact.Should().Be(5);
        issue.Message.Should().Be("Allow rule 'allow-broad' may subvert deny rule 'block-gateway'");
        issue.RecommendedAction.Should().Be("Review rule order - the deny rule may never match due to the earlier allow rule.");
        issue.Metadata!["subversion"].Should().Be("unknown");
        issue.Metadata.Should().NotContainKey("slice");
    }

    [Fact]
    public void DetectShadowedRules_AllowCoveringTheWholeDeny_SaysTheDenyNeverMatches()
    {
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy("allow-broad", "ALLOW", 10000, "BOTH", AnyInternalSource, AnyGatewayDest),
            ParseIpVersionPolicy("block-gateway", "BLOCK", 10001, "BOTH", AnyInternalSource, AnyGatewayDest)
        };

        var issue = _analyzer.DetectShadowedRules(rules).Should().ContainSingle(i => i.Type == IssueTypes.AllowSubvertsDeny).Subject;

        issue.Severity.Should().Be(AuditSeverity.Recommended);
        issue.ScoreImpact.Should().Be(5);
        issue.Message.Should().Be("Allow rule 'allow-broad' matches all traffic deny rule 'block-gateway' blocks, so the deny rule never matches");
        issue.RecommendedAction.Should().Be("Move the deny rule above the allow rule, or narrow the allow rule to the traffic it is meant for.");
        issue.Metadata!["subversion"].Should().Be("total");
    }

    [Fact]
    public void DetectShadowedRules_DnsPortAllowBeforeAnyDeny_NamesTheSliceTaken()
    {
        // TCP/UDP 53 from two clients to any destination, ahead of an all-protocol deny on a network to
        // specific addresses: destination scoring calls the allow broader, but it takes only port 53.
        var allow = new FirewallRule
        {
            Id = "allow-dns",
            Name = "[TEMP] DNS Bypass",
            Enabled = true,
            Index = 10000,
            Action = "ALLOW",
            Protocol = "tcp_udp",
            DestinationPort = "53",
            SourceMatchingTarget = "CLIENT",
            SourceClientMacs = ["aa:bb:cc:dd:ee:01", "aa:bb:cc:dd:ee:02"],
            DestinationMatchingTarget = "ANY",
            SourceZoneId = "internal-zone",
            DestinationZoneId = "external-zone"
        };
        var deny = new FirewallRule
        {
            Id = "block-trackers",
            Name = "Block Torrent Trackers",
            Enabled = true,
            Index = 10001,
            Action = "BLOCK",
            Protocol = "all",
            SourceMatchingTarget = "CLIENT",
            SourceClientMacs = ["aa:bb:cc:dd:ee:01", "aa:bb:cc:dd:ee:02", "aa:bb:cc:dd:ee:03"],
            DestinationMatchingTarget = "IP",
            DestinationIps = ["203.0.113.10", "203.0.113.11"],
            SourceZoneId = "internal-zone",
            DestinationZoneId = "external-zone"
        };

        var issue = _analyzer.DetectShadowedRules([allow, deny]).Should().ContainSingle(i => i.Type == IssueTypes.AllowSubvertsDeny).Subject;

        // One port is a deliberate exception: still shown for review, but it costs no points
        issue.Severity.Should().Be(AuditSeverity.Recommended);
        issue.ScoreImpact.Should().Be(0);
        issue.Message.Should().Be("Allow rule '[TEMP] DNS Bypass' takes TCP/UDP port 53 traffic from 2 clients out of deny rule 'Block Torrent Trackers'");
        issue.RecommendedAction.Should().Be("The deny rule still blocks everything else. If it should block this traffic too, move it above the allow rule.");
        issue.Metadata!["subversion"].Should().Be("partial");
        issue.Metadata["slice"].Should().Be("TCP/UDP port 53 traffic from 2 clients");
        // The pre-slice text stays the dismissal identity, so an existing Acknowledge still applies
        issue.Metadata["dismissal_scope"].Should().Be("Allow rule '[TEMP] DNS Bypass' may subvert deny rule 'Block Torrent Trackers'");
    }

    [Fact]
    public void DetectShadowedRules_PartialSliceOnManyPortsOrNoPorts_KeepsItsPoints()
    {
        var clients = new List<string> { "aa:bb:cc:dd:ee:01" };
        FirewallRule Allow(string? protocol, string? port) => new()
        {
            Id = "allow",
            Name = "allow",
            Enabled = true,
            Index = 10000,
            Action = "ALLOW",
            Protocol = protocol,
            DestinationPort = port,
            SourceMatchingTarget = "CLIENT",
            SourceClientMacs = clients,
            SourceZoneId = "internal-zone",
            DestinationZoneId = "external-zone"
        };
        var deny = new FirewallRule
        {
            Id = "deny",
            Name = "deny",
            Enabled = true,
            Index = 10001,
            Action = "BLOCK",
            Protocol = "all",
            SourceMatchingTarget = "CLIENT",
            SourceClientMacs = ["aa:bb:cc:dd:ee:01", "aa:bb:cc:dd:ee:02", "aa:bb:cc:dd:ee:03"],
            DestinationMatchingTarget = "IP",
            DestinationIps = ["203.0.113.10"],
            SourceZoneId = "internal-zone",
            DestinationZoneId = "external-zone"
        };

        foreach (var (protocol, port) in new (string?, string?)[] { ("all", null), ("tcp", "1-1024") })
        {
            var issue = _analyzer.DetectShadowedRules([Allow(protocol, port), deny])
                .Should().ContainSingle(i => i.Type == IssueTypes.AllowSubvertsDeny).Subject;
            issue.Metadata!["subversion"].Should().Be("partial");
            issue.ScoreImpact.Should().Be(5);
        }
    }

    [Fact]
    public void DetectShadowedRules_SourcePortOnlyAllow_CarriesNoDismissalOverride()
    {
        // Its message never changed, so the message itself stays the identity
        var rules = new List<FirewallRule>
        {
            ParseIpVersionPolicy("Allow mDNS reply", "ALLOW", 10000, "BOTH", InternalSourceFromPort("5353"), AnyGatewayDest),
            ParseIpVersionPolicy("Block Other Gateway Access", "BLOCK", 10001, "BOTH", AnyInternalSource, AnyGatewayDest)
        };

        var issue = _analyzer.DetectShadowedRules(rules).Should().ContainSingle(i => i.Type == IssueTypes.AllowSubvertsDeny).Subject;

        issue.Metadata.Should().NotContainKey("dismissal_scope");
    }

    [Fact]
    public void DetectShadowedRules_InvertedIcmpAllowBeforeAllProtocolDeny_IsStillReported()
    {
        // match_opposite_protocol turns "icmpv6" into everything except ICMPv6
        var allow = _analyzer.ParseFirewallPolicy(System.Text.Json.JsonDocument.Parse($@"{{
            ""_id"": ""allow-not-icmpv6"",
            ""name"": ""allow-not-icmpv6"",
            ""action"": ""ALLOW"",
            ""enabled"": true,
            ""index"": 10000,
            ""ip_version"": ""BOTH"",
            ""protocol"": ""icmpv6"",
            ""match_opposite_protocol"": true,
            ""source"": {AnyInternalSource},
            ""destination"": {AnyGatewayDest}
        }}").RootElement)!;
        var rules = new List<FirewallRule>
        {
            allow,
            ParseIpVersionPolicy("block-gateway", "BLOCK", 10001, "BOTH", AnyInternalSource, AnyGatewayDest)
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().ContainSingle(i => i.Type == IssueTypes.AllowSubvertsDeny);
    }

    private FirewallRule ParseStatefulInternalPolicy(string id, string action, int index, string stateType, params string[] states)
    {
        var statesJson = string.Join(", ", states.Select(s => $@"""{s}"""));
        var json = System.Text.Json.JsonDocument.Parse($@"{{
            ""_id"": ""{id}"",
            ""name"": ""{id}"",
            ""action"": ""{action}"",
            ""enabled"": true,
            ""index"": {index},
            ""protocol"": ""all"",
            ""connection_state_type"": ""{stateType}"",
            ""connection_states"": [{statesJson}],
            ""source"": {{ ""matching_target"": ""ANY"", ""zone_id"": ""internal-zone"" }},
            ""destination"": {{ ""matching_target"": ""ANY"", ""zone_id"": ""internal-zone"" }}
        }}").RootElement;
        return _analyzer.ParseFirewallPolicy(json)!;
    }

    [Theory]
    [InlineData("ALL")]
    [InlineData("RESPOND_ONLY", "RELATED", "ESTABLISHED")]
    public void DetectShadowedRules_InvalidOnlyDenyBeforeAllow_IsNotReported(string allowStateType, params string[] allowStates)
    {
        // A zone-wide "Block Invalid" drops only INVALID packets, so no later allow is ineffective
        var rules = new List<FirewallRule>
        {
            ParseStatefulInternalPolicy("block-invalid", "BLOCK", 10000, "CUSTOM", "INVALID"),
            ParseStatefulInternalPolicy("allow-admin", "ALLOW", 10001, allowStateType, allowStates)
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().NotContain(i => i.Type == IssueTypes.DenyShadowsAllow);
    }

    [Fact]
    public void DetectShadowedRules_ReturnTrafficAllowBeforeInvalidOnlyDeny_IsNotReported()
    {
        // Return traffic and INVALID packets never overlap, so neither rule affects the other
        var rules = new List<FirewallRule>
        {
            ParseStatefulInternalPolicy("allow-return", "ALLOW", 10000, "RESPOND_ONLY", "RELATED", "ESTABLISHED"),
            ParseStatefulInternalPolicy("block-invalid", "BLOCK", 10001, "CUSTOM", "INVALID")
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectShadowedRules_AllStateAllowBeforeInvalidOnlyDeny_IsStillReported()
    {
        // The allow admits INVALID packets of its traffic that the deny would drop
        var rules = new List<FirewallRule>
        {
            ParseStatefulInternalPolicy("allow-admin", "ALLOW", 10000, "ALL"),
            ParseStatefulInternalPolicy("block-invalid", "BLOCK", 10001, "CUSTOM", "INVALID")
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().ContainSingle(i => i.Type == IssueTypes.AllowSubvertsDeny);
    }

    [Fact]
    public void DetectShadowedRules_NewOnlyDenyBeforeReturnTrafficAllow_IsNotReported()
    {
        var rules = new List<FirewallRule>
        {
            ParseStatefulInternalPolicy("block-new", "BLOCK", 10000, "CUSTOM", "NEW"),
            ParseStatefulInternalPolicy("allow-return", "ALLOW", 10001, "RESPOND_ONLY", "RELATED", "ESTABLISHED")
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().NotContain(i => i.Type == IssueTypes.DenyShadowsAllow);
    }

    [Theory]
    [InlineData("ALL", "ALL", new string[0], new string[0])]
    [InlineData("CUSTOM", "ALL", new[] { "NEW", "ESTABLISHED", "RELATED", "INVALID" }, new string[0])]
    [InlineData("CUSTOM", "CUSTOM", new[] { "NEW", "INVALID" }, new[] { "NEW" })]
    [InlineData("ALL", "RESPOND_ONLY", new string[0], new[] { "RELATED", "ESTABLISHED" })]
    public void DetectShadowedRules_DenyCoversEveryAllowedState_IsReported(
        string denyStateType, string allowStateType, string[] denyStates, string[] allowStates)
    {
        var rules = new List<FirewallRule>
        {
            ParseStatefulInternalPolicy("block-broad", "BLOCK", 10000, denyStateType, denyStates),
            ParseStatefulInternalPolicy("allow-later", "ALLOW", 10001, allowStateType, allowStates)
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().ContainSingle(i => i.Type == IssueTypes.DenyShadowsAllow);
    }

    [Fact]
    public void DetectShadowedRules_ReturnTrafficAllowBeforeBlockAll_ReturnsExceptionPattern()
    {
        // Issue #1019: a RESPOND_ONLY return rule above a zone-wide block-all cannot admit new
        // sessions, so it is an informational return-traffic pattern, not FW-SUBVERT-001
        var allowJson = System.Text.Json.JsonDocument.Parse(@"{
            ""_id"": ""allow-iot-return"",
            ""name"": ""Allow IoT to Internal Return"",
            ""action"": ""ALLOW"",
            ""enabled"": true,
            ""index"": 10010,
            ""protocol"": ""all"",
            ""connection_state_type"": ""RESPOND_ONLY"",
            ""connection_states"": [],
            ""source"": {
                ""matching_target"": ""ANY"",
                ""zone_id"": ""iot-zone""
            },
            ""destination"": {
                ""matching_target"": ""ANY"",
                ""zone_id"": ""internal-zone""
            }
        }").RootElement;
        var denyJson = System.Text.Json.JsonDocument.Parse(@"{
            ""_id"": ""block-iot-internal"",
            ""name"": ""Block IoT to Internal"",
            ""action"": ""BLOCK"",
            ""enabled"": true,
            ""index"": 10011,
            ""protocol"": ""all"",
            ""connection_state_type"": ""ALL"",
            ""connection_states"": [],
            ""source"": {
                ""matching_target"": ""ANY"",
                ""zone_id"": ""iot-zone""
            },
            ""destination"": {
                ""matching_target"": ""ANY"",
                ""zone_id"": ""internal-zone""
            }
        }").RootElement;

        var rules = new List<FirewallRule>
        {
            _analyzer.ParseFirewallPolicy(allowJson)!,
            _analyzer.ParseFirewallPolicy(denyJson)!
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().NotContain(i => i.Type == "ALLOW_SUBVERTS_DENY");
        var issue = issues.FirstOrDefault(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
        issue.Should().NotBeNull();
        issue!.Severity.Should().Be(AuditSeverity.Informational);
        issue.RuleId.Should().Be("FW-EXCEPTION-001");
        issue.Metadata!["pattern"].Should().Be("return_traffic");
        issue.Message.Should().Contain("intentional established/related exception");
        issue.RecommendedAction!.Should().Contain("does not permit new connections");
    }

    [Fact]
    public void DetectShadowedRules_LegacyReturnTrafficAllowBeforeBlockAll_ReturnsExceptionPattern()
    {
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-iot-return",
                Name = "Allow IoT to Internal Return",
                Action = "ALLOW",
                Enabled = true,
                Index = 10010,
                Protocol = "all",
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "ESTABLISHED", "RELATED" },
                SourceMatchingTarget = "ANY",
                SourceZoneId = "iot-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            },
            new FirewallRule
            {
                Id = "block-iot-internal",
                Name = "Block IoT to Internal",
                Action = "BLOCK",
                Enabled = true,
                Index = 10011,
                Protocol = "all",
                ConnectionStateType = "ALL",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "iot-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().ContainSingle();
        issues.First().Metadata!["pattern"].Should().Be("return_traffic");
    }

    [Fact]
    public void DetectShadowedRules_InvalidStateAllowBeforeBlockAll_StillReturnsSubvertIssue()
    {
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-invalid",
                Name = "Allow Invalid Traffic",
                Action = "ALLOW",
                Enabled = true,
                Index = 10010,
                Protocol = "all",
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "INVALID" },
                SourceMatchingTarget = "ANY",
                SourceZoneId = "iot-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            },
            new FirewallRule
            {
                Id = "block-iot-internal",
                Name = "Block IoT to Internal",
                Action = "BLOCK",
                Enabled = true,
                Index = 10011,
                Protocol = "all",
                ConnectionStateType = "ALL",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "iot-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().ContainSingle();
        issues.First().Type.Should().Be("ALLOW_SUBVERTS_DENY");
    }

    [Fact]
    public void DetectShadowedRules_NarrowBlockThenReturnAllowThenBlockAll_OnlyReturnsExceptionPattern()
    {
        // Real-world ordering: a port-specific block sits ABOVE the return rule, which in turn
        // sits above the zone-wide block-all. The return rule is paired with both - the earlier
        // narrow block (reverse direction) and the later block-all - and neither may be flagged.
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-dot",
                Name = "Block IoT to Internal DoT",
                Action = "BLOCK",
                Enabled = true,
                Index = 10009,
                Protocol = "tcp",
                DestinationPort = "853",
                ConnectionStateType = "ALL",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "iot-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            },
            new FirewallRule
            {
                Id = "allow-iot-return",
                Name = "Allow IoT to Internal Return",
                Action = "ALLOW",
                Enabled = true,
                Index = 10010,
                Protocol = "all",
                ConnectionStateType = "RESPOND_ONLY",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "iot-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            },
            new FirewallRule
            {
                Id = "block-iot-internal",
                Name = "Block IoT to Internal",
                Action = "BLOCK",
                Enabled = true,
                Index = 10011,
                Protocol = "all",
                ConnectionStateType = "ALL",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "iot-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().NotContain(i => i.Type == "ALLOW_SUBVERTS_DENY");
        issues.Should().NotContain(i => i.Type == "DENY_SHADOWS_ALLOW");
        issues.Should().ContainSingle();
        issues.First().Type.Should().Be("ALLOW_EXCEPTION_PATTERN");
        issues.First().Metadata!["pattern"].Should().Be("return_traffic");
    }

    [Fact]
    public void DetectShadowedRules_NewStateAllowBeforeBlockAll_StillReturnsSubvertIssue()
    {
        // A CUSTOM allow that includes NEW does admit new sessions, so it must keep
        // reporting FW-SUBVERT-001 - only return-traffic allows are reclassified
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-new",
                Name = "Allow IoT to HA Callback",
                Action = "ALLOW",
                Enabled = true,
                Index = 10007,
                Protocol = "all",
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "NEW" },
                SourceMatchingTarget = "ANY",
                SourceZoneId = "iot-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            },
            new FirewallRule
            {
                Id = "block-iot-internal",
                Name = "Block IoT to Internal",
                Action = "BLOCK",
                Enabled = true,
                Index = 10011,
                Protocol = "all",
                ConnectionStateType = "ALL",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "iot-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().ContainSingle();
        issues.First().Type.Should().Be("ALLOW_SUBVERTS_DENY");
    }

    [Fact]
    public void DetectShadowedRules_BlockAllBeforeReturnTrafficAllow_StillReturnsShadowedIssue()
    {
        // Reverse direction is untouched: a block-all ABOVE the return rule really does
        // break return traffic, so it must still report DENY_SHADOWS_ALLOW
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-iot-internal",
                Name = "Block IoT to Internal",
                Action = "BLOCK",
                Enabled = true,
                Index = 10010,
                Protocol = "all",
                ConnectionStateType = "ALL",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "iot-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            },
            new FirewallRule
            {
                Id = "allow-iot-return",
                Name = "Allow IoT to Internal Return",
                Action = "ALLOW",
                Enabled = true,
                Index = 10011,
                Protocol = "all",
                ConnectionStateType = "RESPOND_ONLY",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "iot-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        issues.Should().ContainSingle();
        issues.First().Type.Should().Be("DENY_SHADOWS_ALLOW");
    }

    [Fact]
    public void DetectShadowedRules_ReturnTrafficAllow_DoesNotMaskLaterBroadAllow()
    {
        // The subvert branch stops scanning after the first offending allow. A return rule at a
        // lower index must not consume that slot, or a genuinely subverting allow above the same
        // deny would never be reported.
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-iot-return",
                Name = "Allow IoT to Internal Return",
                Action = "ALLOW",
                Enabled = true,
                Index = 10000,
                Protocol = "all",
                ConnectionStateType = "RESPOND_ONLY",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "iot-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            },
            new FirewallRule
            {
                Id = "allow-everything",
                Name = "Allow IoT to Internal Everything",
                Action = "ALLOW",
                Enabled = true,
                Index = 10001,
                Protocol = "all",
                ConnectionStateType = "ALL",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "iot-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            },
            new FirewallRule
            {
                Id = "block-iot-internal",
                Name = "Block IoT to Internal",
                Action = "BLOCK",
                Enabled = true,
                Index = 10002,
                Protocol = "all",
                ConnectionStateType = "ALL",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "iot-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        var subvert = issues.FirstOrDefault(i => i.Type == "ALLOW_SUBVERTS_DENY");
        subvert.Should().NotBeNull();
        subvert!.Metadata!["allow_rule"].Should().Be("Allow IoT to Internal Everything");
    }

    [Fact]
    public void DetectShadowedRules_BroadBlockToNetworkBeforeNarrowAllowToIp_ReturnsShadowedIssue()
    {
        // This tests the scenario where a broad BLOCK rule to NETWORKs eclipses
        // a narrow ALLOW rule to specific IPs. The allow rule may never match
        // because the block rule (which comes first) blocks all traffic to those networks,
        // including traffic to IPs within those networks.
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-rule",
                Name = "[CRITICAL] Block Access to Isolated VLANs",
                Action = "block",
                Enabled = true,
                Index = 10016,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "net-1", "net-2", "net-3", "net-4" }
            },
            new FirewallRule
            {
                Id = "allow-rule",
                Name = "Allow Device Screen Streaming",
                Action = "allow",
                Enabled = true,
                Index = 10017,
                Protocol = "all",
                SourceMatchingTarget = "CLIENT",
                SourceClientMacs = new List<string> { "aa:bb:cc:dd:ee:ff", "11:22:33:44:55:66" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "192.168.64.210-192.168.64.219" }
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // Should detect that the allow rule is shadowed by the earlier block rule
        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("DENY_SHADOWS_ALLOW");
        issue.Severity.Should().Be(AuditSeverity.Recommended);
        issue.Message.Should().Contain("Allow Device Screen Streaming");
        issue.Message.Should().Contain("Block Access to Isolated VLANs");
    }

    [Fact]
    public void DetectShadowedRules_ExceptionToExternalBlock_SetsExternalAccessDescription()
    {
        // Allow rule before deny rule that blocks external/WAN access
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-rule",
                Name = "Allow NAS DoH",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.10.50" },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "external-zone-1"
            },
            new FirewallRule
            {
                Id = "deny-rule",
                Name = "[Block] Management Internet Access",
                Action = "drop",
                Enabled = true,
                Index = 2,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-network-1" },
                SourceZoneId = "lan-zone-1",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "external-zone-1"
            }
        };

        // Pass the external zone ID so it can identify external access patterns
        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: "external-zone-1");

        var issue = issues.FirstOrDefault(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
        issue.Should().NotBeNull();
        issue!.Description.Should().Be("External Access");
    }

    [Fact]
    public void DetectShadowedRules_ExceptionToGatewayBlock_SetsEmptyDescription()
    {
        // Allow rule before deny rule that blocks Gateway zone access (NOT external)
        // Gateway zone blocks should NOT be categorized as "External Access"
        // Using IP/ANY sources to avoid triggering "Cross-VLAN" categorization
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-rule",
                Name = "Allow SSH to Gateway",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.10.50" },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "gateway-zone-1",
                DestinationPort = "22"
            },
            new FirewallRule
            {
                Id = "deny-rule",
                Name = "[Block] All Gateway Access",
                Action = "drop",
                Enabled = true,
                Index = 2,
                SourceMatchingTarget = "ANY",
                SourceZoneId = "lan-zone-1",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "gateway-zone-1"
            }
        };

        // Pass the external zone ID - Gateway zone is different
        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: "external-zone-1");

        var issue = issues.FirstOrDefault(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
        issue.Should().NotBeNull();
        // Gateway zone blocks should have empty description (not "External Access")
        issue!.Description.Should().BeEmpty();
    }

    [Fact]
    public void DetectShadowedRules_ExceptionToNetworkBlock_SetsEmptyDescription()
    {
        // Allow rule before deny rule that blocks network-to-network traffic
        // Both rules use network source for proper overlap detection
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-rule",
                Name = "Allow Printer Access",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-network-1" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "192.168.20.100" },
                DestinationPort = "631"
            },
            new FirewallRule
            {
                Id = "deny-rule",
                Name = "Block IoT to Home",
                Action = "drop",
                Enabled = true,
                Index = 2,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-network-1" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "home-network-1" }
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        var issue = issues.FirstOrDefault(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
        issue.Should().NotBeNull();
        // Without networks info, description is empty (no purpose can be determined)
        issue!.Description.Should().BeEmpty();
    }

    [Fact]
    public void DetectShadowedRules_ExceptionToIoTNetworkBlock_IncludesPurposeInDescription()
    {
        // Allow rule before deny rule that blocks traffic to IoT network
        var iotNetworkId = "iot-network-1";
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-rule",
                Name = "Allow Printer Access",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "home-network-1" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "192.168.20.100" }, // IP in IoT subnet (vlan 20)
                DestinationPort = "631"
            },
            new FirewallRule
            {
                Id = "deny-rule",
                Name = "Block Home to IoT",
                Action = "drop",
                Enabled = true,
                Index = 2,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "home-network-1" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { iotNetworkId }
            }
        };

        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: iotNetworkId, vlanId: 20), // subnet 192.168.20.0/24
            CreateNetwork("Home", NetworkPurpose.Home, id: "home-network-1", vlanId: 1)
        };

        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: null, networks: networks);

        var issue = issues.FirstOrDefault(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
        issue.Should().NotBeNull();
        // Should include Source -> Destination format
        issue!.Description.Should().Be("Home -> IoT");
    }

    [Fact]
    public void DetectShadowedRules_ExceptionToSecurityNetworkBlock_IncludesPurposeInDescription()
    {
        // Allow rule before deny rule that blocks traffic to Security network
        var securityNetworkId = "security-network-1";
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-rule",
                Name = "Allow Camera View",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "CLIENT",
                SourceClientMacs = new List<string> { "aa:bb:cc:dd:ee:ff" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "192.168.30.100" }, // IP in Security subnet (vlan 30)
                DestinationPort = "443"
            },
            new FirewallRule
            {
                Id = "deny-rule",
                Name = "Block All to Security",
                Action = "drop",
                Enabled = true,
                Index = 2,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { securityNetworkId }
            }
        };

        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: securityNetworkId, vlanId: 30) // subnet 192.168.30.0/24
        };

        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: null, networks: networks);

        var issue = issues.FirstOrDefault(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
        issue.Should().NotBeNull();
        // Source is CLIENT (no network), destination is Security - should use "Device(s)" for unknown source
        issue!.Description.Should().Be("Device(s) -> Security");
    }

    [Fact]
    public void DetectShadowedRules_ExceptionWithDestinationIp_LooksUpNetworkPurpose()
    {
        // Allow rule using destination IPs (not network IDs) - should still determine purpose from IP subnet
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-rule",
                Name = "Allow NAS HA - Camera",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.1.100" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "192.168.30.50" }, // IP in Security network
                DestinationPort = "443"
            },
            new FirewallRule
            {
                Id = "deny-rule",
                Name = "[CRITICAL] Block Access to Isolated VLANs",
                Action = "drop",
                Enabled = true,
                Index = 2,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "iot-net", "security-net", "mgmt-net" }
            }
        };

        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Home", NetworkPurpose.Home, id: "home-net", vlanId: 1), // subnet 192.168.1.0/24
            CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net", vlanId: 20),
            new NetworkInfo
            {
                Id = "security-net",
                Name = "Security Cameras",
                Purpose = NetworkPurpose.Security,
                VlanId = 30,
                Subnet = "192.168.30.0/24",
                Gateway = "192.168.30.1"
            },
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net", vlanId: 99)
        };

        var issues = _analyzer.DetectShadowedRules(rules, networkConfigs: null, externalZoneId: null, networks: networks);

        var issue = issues.FirstOrDefault(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
        issue.Should().NotBeNull();
        // Should determine both source (Home from IP) and destination (Security from IP) using purpose names
        issue!.Description.Should().Be("Home -> Security");
    }

    [Fact]
    public void DetectShadowedRules_ExceptionToGenericBlock_SetsFirewallExceptionDescription()
    {
        // Allow rule before deny rule with non-network, non-external pattern
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-rule",
                Name = "Allow HTTP",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.1.100" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "10.0.0.0/8" },
                DestinationPort = "80"
            },
            new FirewallRule
            {
                Id = "deny-rule",
                Name = "Block All IP Range",
                Action = "drop",
                Enabled = true,
                Index = 2,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.1.0/24" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "10.0.0.0/8" }
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        var issue = issues.FirstOrDefault(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
        issue.Should().NotBeNull();
        issue!.Description.Should().BeEmpty();
    }

    [Fact]
    public void DetectShadowedRules_UniFiDomainException_IsFiltered()
    {
        // UniFi domain exception should be filtered out (covered by MGMT_MISSING_UNIFI_ACCESS)
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-rule",
                Name = "Allow UniFi Cloud",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-network-1" },
                DestinationMatchingTarget = "ANY",
                WebDomains = new List<string> { "*.ui.com" }
            },
            new FirewallRule
            {
                Id = "deny-rule",
                Name = "Block Management Internet",
                Action = "drop",
                Enabled = true,
                Index = 2,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-network-1" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // Should NOT create an exception pattern issue for UniFi domain rules
        issues.Should().NotContain(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
    }

    [Fact]
    public void DetectShadowedRules_AfcDomainException_IsFiltered()
    {
        // AFC domain exception should be filtered out (covered by MGMT_MISSING_AFC_ACCESS)
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-rule",
                Name = "Allow AFC Traffic",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-network-1" },
                DestinationMatchingTarget = "ANY",
                WebDomains = new List<string> { "afcapi.qcs.qualcomm.com" }
            },
            new FirewallRule
            {
                Id = "deny-rule",
                Name = "Block Management Internet",
                Action = "drop",
                Enabled = true,
                Index = 2,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-network-1" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // Should NOT create an exception pattern issue for AFC domain rules
        issues.Should().NotContain(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
    }

    [Fact]
    public void DetectShadowedRules_NtpDomainException_IsFiltered()
    {
        // NTP domain exception should be filtered out (covered by MGMT_MISSING_NTP_ACCESS)
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-rule",
                Name = "Allow NTP",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-network-1" },
                DestinationMatchingTarget = "ANY",
                WebDomains = new List<string> { "pool.ntp.org" }
            },
            new FirewallRule
            {
                Id = "deny-rule",
                Name = "Block Management Internet",
                Action = "drop",
                Enabled = true,
                Index = 2,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-network-1" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // Should NOT create an exception pattern issue for NTP domain rules
        issues.Should().NotContain(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
    }

    [Fact]
    public void DetectShadowedRules_NtpPortException_IsFiltered()
    {
        // NTP port 123 exception should be filtered out (covered by MGMT_MISSING_NTP_ACCESS)
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-rule",
                Name = "Allow NTP Port",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-network-1" },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "123",
                Protocol = "udp"
            },
            new FirewallRule
            {
                Id = "deny-rule",
                Name = "Block Management Internet",
                Action = "drop",
                Enabled = true,
                Index = 2,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-network-1" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // Should NOT create an exception pattern issue for NTP port rules
        issues.Should().NotContain(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
    }

    [Fact]
    public void DetectShadowedRules_5gDomainException_IsFiltered()
    {
        // 5G modem domain exception should be filtered out (covered by MGMT_MISSING_5G_ACCESS)
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-rule",
                Name = "Allow 5G Registration",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-network-1" },
                DestinationMatchingTarget = "ANY",
                WebDomains = new List<string> { "*.trafficmanager.net", "*.t-mobile.com" }
            },
            new FirewallRule
            {
                Id = "deny-rule",
                Name = "Block Management Internet",
                Action = "drop",
                Enabled = true,
                Index = 2,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-network-1" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // Should NOT create an exception pattern issue for 5G domain rules
        issues.Should().NotContain(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
    }

    [Fact]
    public void DetectShadowedRules_NonMgmtServiceException_IsNotFiltered()
    {
        // Non-management service exceptions should still be reported
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-rule",
                Name = "Allow Custom Service",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.10.50" },
                DestinationMatchingTarget = "ANY",
                WebDomains = new List<string> { "custom-service.example.com" }
            },
            new FirewallRule
            {
                Id = "deny-rule",
                Name = "Block Management Internet",
                Action = "drop",
                Enabled = true,
                Index = 2,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-network-1" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // Should create an exception pattern issue for non-management service domains
        issues.Should().Contain(i => i.Type == "ALLOW_EXCEPTION_PATTERN");
    }

    [Fact]
    public void DetectShadowedRules_FindsAllExceptionPatterns()
    {
        // Multiple exceptions to the same deny rule should all be found
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-rule-1",
                Name = "Allow Service A",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.10.50" },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "443"
            },
            new FirewallRule
            {
                Id = "allow-rule-2",
                Name = "Allow Service B",
                Action = "allow",
                Enabled = true,
                Index = 2,
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.10.51" },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "8080"
            },
            new FirewallRule
            {
                Id = "deny-rule",
                Name = "Block Network Internet",
                Action = "drop",
                Enabled = true,
                Index = 3,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "network-1" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // Should find both exception patterns
        var exceptionIssues = issues.Where(i => i.Type == "ALLOW_EXCEPTION_PATTERN").ToList();
        exceptionIssues.Should().HaveCount(2);
        exceptionIssues.Should().Contain(i => i.Message.Contains("Allow Service A"));
        exceptionIssues.Should().Contain(i => i.Message.Contains("Allow Service B"));
    }

    [Fact]
    public void DetectShadowedRules_NarrowDenyWithDomains_DoesNotShadowBroadAllow()
    {
        // Scenario: "Block Scam Domains" (narrow) should NOT shadow "Allow NTP Access" (broad)
        // because the deny blocks only specific domains while the allow is for any destination
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "deny-scam",
                Name = "Block Scam Domains",
                Action = "DROP",
                Enabled = true,
                Index = 1,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "WEB",
                WebDomains = new List<string> { "scam-site.com", "phishing.net" }
            },
            new FirewallRule
            {
                Id = "allow-ntp",
                Name = "Allow NTP Access",
                Action = "ALLOW",
                Enabled = true,
                Index = 2,
                Protocol = "udp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-net" },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "123"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // Should NOT report that Allow NTP is ineffective due to Block Scam Domains
        issues.Should().NotContain(i =>
            i.Type == "DENY_SHADOWS_ALLOW" &&
            i.Message.Contains("Allow NTP Access") &&
            i.Message.Contains("Block Scam Domains"));
    }

    [Fact]
    public void DetectShadowedRules_NarrowDenyWithNetworks_DoesNotShadowBroadAllow()
    {
        // Scenario: "Block Access to VPN Network" should NOT shadow "Allow External Access"
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "deny-vpn",
                Name = "Block Access to VPN",
                Action = "DROP",
                Enabled = true,
                Index = 1,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "vpn-net-id" }
            },
            new FirewallRule
            {
                Id = "allow-external",
                Name = "Allow External Access",
                Action = "ALLOW",
                Enabled = true,
                Index = 2,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // Should NOT report that Allow External is ineffective due to Block VPN
        issues.Should().NotContain(i =>
            i.Type == "DENY_SHADOWS_ALLOW" &&
            i.Message.Contains("Allow External Access") &&
            i.Message.Contains("Block Access to VPN"));
    }

    [Fact]
    public void DetectShadowedRules_NarrowDenyWithIps_DoesNotShadowBroadAllow()
    {
        // Scenario: "Block Specific IPs" should NOT shadow "Allow Internet Access"
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "deny-ips",
                Name = "Block Specific IPs",
                Action = "DROP",
                Enabled = true,
                Index = 1,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "10.0.0.1", "10.0.0.2" }
            },
            new FirewallRule
            {
                Id = "allow-internet",
                Name = "Allow Internet Access",
                Action = "ALLOW",
                Enabled = true,
                Index = 2,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // Should NOT report that Allow Internet is ineffective
        issues.Should().NotContain(i =>
            i.Type == "DENY_SHADOWS_ALLOW" &&
            i.Message.Contains("Allow Internet Access") &&
            i.Message.Contains("Block Specific IPs"));
    }

    [Fact]
    public void DetectShadowedRules_NarrowDenyWithAppIds_DoesNotShadowBroadAllow()
    {
        // Scenario: "Block TikTok" (specific app ID) should NOT shadow "Allow Internet"
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "deny-tiktok",
                Name = "Block TikTok",
                Action = "DROP",
                Enabled = true,
                Index = 1,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                AppIds = new List<int> { 1234567 } // Some app ID for TikTok
            },
            new FirewallRule
            {
                Id = "allow-internet",
                Name = "Allow Internet Access",
                Action = "ALLOW",
                Enabled = true,
                Index = 2,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // Should NOT report that Allow Internet is ineffective due to Block TikTok
        issues.Should().NotContain(i =>
            i.Type == "DENY_SHADOWS_ALLOW" &&
            i.Message.Contains("Allow Internet Access") &&
            i.Message.Contains("Block TikTok"));
    }

    [Fact]
    public void DetectShadowedRules_BroadDeny_DoesShadowNarrowAllow()
    {
        // Scenario: Broad "Block All External" SHOULD shadow narrow "Allow HTTP"
        // because the deny is broader than the allow
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "deny-all",
                Name = "Block All External",
                Action = "DROP",
                Enabled = true,
                Index = 1,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net" },
                DestinationMatchingTarget = "ANY"
            },
            new FirewallRule
            {
                Id = "allow-http",
                Name = "Allow HTTP",
                Action = "ALLOW",
                Enabled = true,
                Index = 2,
                Protocol = "tcp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net" },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // SHOULD report that Allow HTTP is ineffective because the deny blocks all traffic first
        issues.Should().Contain(i =>
            i.Type == "DENY_SHADOWS_ALLOW" &&
            i.Message.Contains("Allow HTTP") &&
            i.Message.Contains("Block All External"));
    }

    [Fact]
    public void DetectShadowedRules_BroadDeny_DoesShadowAppBasedAllow()
    {
        // Scenario: Broad "Block All External" SHOULD shadow app-based "Allow HTTP Apps"
        // because the deny blocks all traffic including HTTP app traffic
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "deny-all",
                Name = "Block All External",
                Action = "DROP",
                Enabled = true,
                Index = 1,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net" },
                DestinationMatchingTarget = "ANY"
            },
            new FirewallRule
            {
                Id = "allow-http-apps",
                Name = "Allow HTTP Apps",
                Action = "ALLOW",
                Enabled = true,
                Index = 2,
                Protocol = "tcp_udp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net" },
                DestinationMatchingTarget = "APP",
                AppIds = new List<int> { 852190, 1245278 } // HTTP (852190), HTTPS (1245278)
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // SHOULD report that Allow HTTP Apps is ineffective because the deny blocks all traffic first
        issues.Should().Contain(i =>
            i.Type == "DENY_SHADOWS_ALLOW" &&
            i.Message.Contains("Allow HTTP Apps") &&
            i.Message.Contains("Block All External"));
    }

    [Fact]
    public void DetectShadowedRules_BroadDeny_DoesShadowAppCategoryAllow()
    {
        // Scenario: Broad deny SHOULD shadow app category-based allow (Web Services category)
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "deny-all",
                Name = "Block Internet",
                Action = "DROP",
                Enabled = true,
                Index = 1,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net" },
                DestinationMatchingTarget = "ANY"
            },
            new FirewallRule
            {
                Id = "allow-web-category",
                Name = "Allow Web Services",
                Action = "ALLOW",
                Enabled = true,
                Index = 2,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net" },
                DestinationMatchingTarget = "APP_CATEGORY",
                AppCategoryIds = new List<int> { 13 } // Web Services category
            }
        };

        var issues = _analyzer.DetectShadowedRules(rules);

        // SHOULD report that Allow Web Services is ineffective
        issues.Should().Contain(i =>
            i.Type == "DENY_SHADOWS_ALLOW" &&
            i.Message.Contains("Allow Web Services") &&
            i.Message.Contains("Block Internet"));
    }

    #endregion

    #region DetectPermissiveRules Tests

    [Fact]
    public void DetectPermissiveRules_EmptyRules_ReturnsNoIssues()
    {
        var rules = new List<FirewallRule>();

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectPermissiveRules_AnyAnyAnyAccept_ReturnsCriticalIssue()
    {
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow All", action: "accept", sourceType: "any", destType: "any", protocol: "all")
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("PERMISSIVE_RULE");
        issue.Severity.Should().Be(AuditSeverity.Critical);
        issue.ScoreImpact.Should().Be(15);
    }

    [Fact]
    public void DetectPermissiveRules_AnySourceAccept_ReturnsBroadRuleIssue()
    {
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow From Any", action: "accept", sourceType: "any", destType: "network", dest: "corp-net")
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("BROAD_RULE");
        issue.Severity.Should().Be(AuditSeverity.Recommended);
    }

    [Fact]
    public void DetectPermissiveRules_AnyDestAccept_ReturnsBroadRuleIssue()
    {
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow To Any", action: "accept", sourceType: "network", source: "corp-net", destType: "any")
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("BROAD_RULE");
    }

    [Fact]
    public void DetectPermissiveRules_DisabledRule_Ignored()
    {
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow All", action: "accept", enabled: false, sourceType: "any", destType: "any", protocol: "all")
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectPermissiveRules_PredefinedRule_Ignored()
    {
        // Predefined rules (UniFi built-in like "Allow All Traffic", "Allow Return Traffic")
        // should be skipped since users can't change them
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow All Traffic", action: "accept", predefined: true, sourceType: "any", destType: "any", protocol: "all"),
            CreateFirewallRule("Allow Return Traffic", action: "accept", predefined: true, sourceType: "any", destType: "any", protocol: "all")
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectPermissiveRules_DenyRule_NoIssue()
    {
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Deny All", action: "drop", sourceType: "any", destType: "any", protocol: "all")
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectPermissiveRules_SpecificSourceAndDest_NoIssue()
    {
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow Specific", action: "accept", sourceType: "network", source: "corp-net", destType: "network", dest: "iot-net")
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().BeEmpty();
    }

    #region v2 API Format Tests

    [Fact]
    public void DetectPermissiveRules_V2ApiFormat_SpecificSourceIps_NotFlaggedAtAll()
    {
        // v2 API rule with specific source IPs should NOT be flagged at all
        // Having specific source IPs makes "any destination" acceptable
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "v2-rule-1",
                Name = "Allow Phone Access to IoT (Return)",
                Action = "ALLOW", // v2 API uses uppercase
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "IP", // v2 API format
                SourceIps = new List<string> { "192.168.64.0/24", "192.168.200.0/24" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        // Not flagged because specific source IPs make the rule restrictive
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectPermissiveRules_MacScopedSourceWithAnyDestination_NotFlagged()
    {
        // A MAC-scoped source (newer "MAC"/"macs" shape) restricts the rule to specific
        // devices, so ANY destination is not broad. Parse from JSON to prove the shape
        // normalizes to CLIENT and hits the IsSourceMacBased guard.
        var json = System.Text.Json.JsonDocument.Parse(@"{
            ""_id"": ""mac-any-dest"",
            ""name"": ""Allow Failover Device to External"",
            ""action"": ""ALLOW"",
            ""enabled"": true,
            ""protocol"": ""all"",
            ""source"": {
                ""matching_target"": ""MAC"",
                ""macs"": [""aa:bb:cc:dd:ee:ff""]
            },
            ""destination"": {
                ""matching_target"": ""ANY""
            }
        }").RootElement;
        var rules = new List<FirewallRule> { _analyzer.ParseFirewallPolicy(json)! };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectPermissiveRules_V2ApiFormat_AnyDestWithSpecificPorts_NotFlaggedAsBroad()
    {
        // Rule with ANY destination but specific ports should NOT be flagged as broad
        // This matches the "Allow Select Access to Custom UniFi APIs" scenario
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "v2-rule-ports",
                Name = "Allow Select Access to Custom UniFi APIs",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.1.220", "192.168.1.10" },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "8088-8089"
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        // Not flagged because it has specific source IPs AND specific destination ports
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectPermissiveRules_AnySourceWithSpecificPorts_NotFlaggedAsBroad()
    {
        // Rule with ANY source but specific destination ports should NOT be flagged as broad
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "rule-any-src-specific-port",
                Name = "Allow SSH from Any",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "192.168.1.1" },
                DestinationPort = "22"
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        // Not flagged because specific port makes "any source" acceptable for this use case
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectPermissiveRules_V2ApiFormat_AnyAny_FlaggedAsPermissive()
    {
        // v2 API rule that IS truly any->any should be flagged
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "v2-rule-2",
                Name = "Allow All Traffic",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().ContainSingle();
        issues.First().Type.Should().Be("PERMISSIVE_RULE");
        issues.First().Severity.Should().Be(AuditSeverity.Critical);
    }

    [Fact]
    public void DetectPermissiveRules_V2ApiFormat_SpecificDestIps_NotFlaggedAsAnyAny()
    {
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "v2-rule-3",
                Name = "Allow Access to Specific IPs",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "192.168.1.100" }
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        // Specific destination IPs narrow the rule enough - should not be flagged
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectPermissiveRules_V2ApiFormat_NetworkTarget_NotFlaggedAsAnyAny()
    {
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "v2-rule-4",
                Name = "Allow Access from Network",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "network-123" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        // Source is specific network, not "any"
        issues.Should().ContainSingle();
        issues.First().Type.Should().Be("BROAD_RULE"); // any destination
    }

    [Fact]
    public void DetectPermissiveRules_V2ApiFormat_ClientMacs_NotFlaggedAsAnyAny()
    {
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "v2-rule-5",
                Name = "Allow from Specific Clients",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "CLIENT",
                SourceClientMacs = new List<string> { "aa:bb:cc:dd:ee:ff" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        // Source is specific client MACs - narrow enough, should not be flagged
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectPermissiveRules_SourceMacAnyDest_NotFlaggedAsBroad()
    {
        // Regression test: Ooma VoIP rule with source MAC + any destination
        // was incorrectly flagged as broad before the fix
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "ooma-voip",
                Name = "[VoIP] Ooma Access",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "CLIENT",
                SourceClientMacs = new List<string> { "aa:bb:cc:dd:ee:ff" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().BeEmpty("source MAC narrows the rule enough");
    }

    [Fact]
    public void DetectPermissiveRules_AnySourceSpecificDestIps_NotFlaggedAsBroad()
    {
        // Regression test: rule with any source but specific destination IPs
        // should not be flagged as broad
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "dest-ip-rule",
                Name = "Allow to Specific Servers",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "203.0.113.1", "203.0.113.2" }
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().BeEmpty("specific destination IPs narrow the rule enough");
    }

    [Fact]
    public void DetectPermissiveRules_AnySourceAnyDest_NoMacsOrIps_StillFlaggedAsBroad()
    {
        // Ensure we didn't break the base case - truly broad rules should still be flagged
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "truly-broad",
                Name = "Allow Everything From LAN",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        // This should be flagged as PERMISSIVE (any->any), not just broad
        issues.Should().ContainSingle();
    }

    [Fact]
    public void DetectPermissiveRules_V2ApiFormat_SpecificProtocol_NotFlaggedAsAnyAny()
    {
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "v2-rule-6",
                Name = "Allow TCP Only",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp", // specific protocol
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        // Protocol is specific, so not PERMISSIVE_RULE (any->any->any)
        // But still flagged as single BROAD_RULE (any source OR any dest triggers it)
        issues.Should().ContainSingle();
        issues.First().Type.Should().Be("BROAD_RULE");
    }

    [Fact]
    public void DetectPermissiveRules_AnyAnyAllWithDestPorts_NotFlaggedAsPermissive()
    {
        // A rule with source=ANY, dest=ANY, protocol=all but with specific destination ports
        // (e.g., from a port group) should NOT be flagged as PERMISSIVE_RULE.
        // It should fall through to the BROAD_RULE check, which also skips it due to specific ports.
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "rule-port-group",
                Name = "Allow IoT to External Ports",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                DestinationPort = "80,443"
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectPermissiveRules_AnyAnyAllWithSourcePort_NotFlaggedAsPermissive()
    {
        // A rule with source=ANY, dest=ANY, protocol=all but with specific source port
        // should NOT be flagged as PERMISSIVE_RULE (source port narrows the rule)
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "rule-source-port",
                Name = "Allow from Ephemeral Ports",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                SourcePort = "1024-65535"
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectPermissiveRules_AnySourceInCustomZone_NotFlaggedAsBroad()
    {
        // A rule with ANY source scoped to a custom zone (default_zone=false) should NOT be
        // flagged as broad, since custom zones are user-created and intentionally scoped
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "custom-zone-rule", Name = "Custom Zone Allow", Action = "ACCEPT",
                Enabled = true, Index = 1,
                SourceMatchingTarget = "ANY", SourceZoneId = "custom-zone-1",
                DestinationMatchingTarget = "NETWORK"
            }
        };
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Net1", NetworkPurpose.Corporate, id: "net1", firewallZoneId: "custom-zone-1"),
            CreateNetwork("Net2", NetworkPurpose.Corporate, id: "net2", firewallZoneId: "custom-zone-1"),
            CreateNetwork("Net3", NetworkPurpose.Corporate, id: "net3", firewallZoneId: "custom-zone-1"),
            CreateNetwork("Net4", NetworkPurpose.Corporate, id: "net4", firewallZoneId: "custom-zone-1"),
            CreateNetwork("Net5", NetworkPurpose.Corporate, id: "net5", firewallZoneId: "custom-zone-1"),
            CreateNetwork("Net6", NetworkPurpose.Corporate, id: "net6", firewallZoneId: "custom-zone-1")
        };
        var zoneLookup = new FirewallZoneLookup(new[]
        {
            new UniFiFirewallZone { Id = "custom-zone-1", Name = "Test", ZoneKey = "", IsDefaultZone = false }
        });

        var issues = _analyzer.DetectPermissiveRules(rules, networks, zoneLookup);

        // Even with 6 networks, custom zone suppresses BROAD_RULE
        issues.Should().BeEmpty();
    }

    private static FirewallZoneLookup LanAndExternalZones() => new(new[]
    {
        new UniFiFirewallZone { Id = "z-int", Name = "Internal", ZoneKey = "internal", IsDefaultZone = true },
        new UniFiFirewallZone { Id = "z-srv", Name = "Servers", ZoneKey = "", IsDefaultZone = false },
        new UniFiFirewallZone { Id = "z-ext", Name = "External", ZoneKey = "external", IsDefaultZone = true },
    });

    private static FirewallRule AnyAnyAllow(string src, string dst) => new()
    {
        Id = $"{src}-{dst}",
        Name = $"Allow {src} to {dst}",
        Action = "ALLOW",
        Enabled = true,
        Index = 10000,
        Protocol = "all",
        SourceMatchingTarget = "ANY",
        SourceZoneId = src,
        DestinationMatchingTarget = "ANY",
        DestinationZoneId = dst,
    };

    [Theory]
    [InlineData("z-int", "z-srv")]
    [InlineData("z-srv", "z-srv")]
    public void DetectPermissiveRules_AllowBetweenLanZones_IsTheOperatorsZoneDesign(string src, string dst)
    {
        var issues = _analyzer.DetectPermissiveRules([AnyAnyAllow(src, dst)], [], LanAndExternalZones());

        issues.Should().BeEmpty("the isolation rules judge an allow between LAN zones");
    }

    [Fact]
    public void DetectPermissiveRules_AnyAnyFromExternal_StaysCritical()
    {
        var issues = _analyzer.DetectPermissiveRules([AnyAnyAllow("z-ext", "z-int")], [], LanAndExternalZones());

        issues.Should().ContainSingle(i => i.Type == "PERMISSIVE_RULE" && i.Severity == AuditSeverity.Critical);
    }

    [Fact]
    public void DetectPermissiveRules_AnySourceInDefaultZoneWithFewNetworks_NotFlaggedAsBroad()
    {
        // A rule with ANY source scoped to a default zone with < 5 networks should NOT be
        // flagged as broad, since the zone already restricts scope sufficiently
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "small-zone-rule", Name = "Small Zone Allow", Action = "ACCEPT",
                Enabled = true, Index = 1,
                SourceMatchingTarget = "ANY", SourceZoneId = "internal-zone-1",
                DestinationMatchingTarget = "NETWORK"
            }
        };
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Net1", NetworkPurpose.Corporate, id: "net1", firewallZoneId: "internal-zone-1"),
            CreateNetwork("Net2", NetworkPurpose.Corporate, id: "net2", firewallZoneId: "internal-zone-1"),
            CreateNetwork("Net3", NetworkPurpose.Corporate, id: "net3", firewallZoneId: "internal-zone-1"),
            CreateNetwork("Net4", NetworkPurpose.Corporate, id: "net4", firewallZoneId: "internal-zone-1")
        };
        var zoneLookup = new FirewallZoneLookup(new[]
        {
            new UniFiFirewallZone { Id = "internal-zone-1", Name = "Internal", ZoneKey = "internal", IsDefaultZone = true }
        });

        var issues = _analyzer.DetectPermissiveRules(rules, networks, zoneLookup);

        // 4 networks < 5 threshold, so suppressed
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectPermissiveRules_AnySourceInDefaultZoneWithManyNetworks_FlaggedAsBroad()
    {
        // A rule with ANY source scoped to a default zone with >= 5 networks SHOULD be flagged
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "large-zone-rule", Name = "Large Zone Allow", Action = "ACCEPT",
                Enabled = true, Index = 1,
                SourceMatchingTarget = "ANY", SourceZoneId = "internal-zone-1",
                DestinationMatchingTarget = "NETWORK"
            }
        };
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Net1", NetworkPurpose.Corporate, id: "net1", firewallZoneId: "internal-zone-1"),
            CreateNetwork("Net2", NetworkPurpose.Corporate, id: "net2", firewallZoneId: "internal-zone-1"),
            CreateNetwork("Net3", NetworkPurpose.Corporate, id: "net3", firewallZoneId: "internal-zone-1"),
            CreateNetwork("Net4", NetworkPurpose.Corporate, id: "net4", firewallZoneId: "internal-zone-1"),
            CreateNetwork("Net5", NetworkPurpose.Corporate, id: "net5", firewallZoneId: "internal-zone-1")
        };
        var zoneLookup = new FirewallZoneLookup(new[]
        {
            new UniFiFirewallZone { Id = "internal-zone-1", Name = "Internal", ZoneKey = "internal", IsDefaultZone = true }
        });

        var issues = _analyzer.DetectPermissiveRules(rules, networks, zoneLookup);

        // 5 networks >= 5 threshold, so flagged
        issues.Should().ContainSingle();
        issues.First().Type.Should().Be(IssueTypes.BroadRule);
    }

    [Fact]
    public void DetectPermissiveRules_AnySourceNoZone_StillFlaggedAsBroad()
    {
        // A rule with ANY source and no zone scoping should still be flagged
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "no-zone-rule", Name = "No Zone Allow", Action = "ACCEPT",
                Enabled = true, Index = 1,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "NETWORK"
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().ContainSingle();
        issues.First().Type.Should().Be(IssueTypes.BroadRule);
    }

    [Fact]
    public void CheckInterVlanIsolation_V2ApiFormat_HasBlockRule_NoIssue()
    {
        // Test that v2 API format block rules are properly detected
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net-id", networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "v2-block-rule",
                Name = "Block IoT to Corp",
                Action = "DROP",
                Enabled = true,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "corp-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInterVlanIsolation_V2ApiFormat_ReverseDirection_StillFlagsForwardDirection()
    {
        // A block rule in reverse direction (Corp → IoT) does NOT protect Corporate from IoT.
        // We must have a rule specifically blocking IoT → Corporate.
        // This is the correct behavior because UniFi isolation is directional.
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net-id", networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "v2-block-rule",
                Name = "Block Corp to IoT",
                Action = "BLOCK",
                Enabled = true,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "iot-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should flag IoT → Corporate as missing (Corp → IoT rule does NOT protect Corporate from IoT)
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("IoT") && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void CheckInterVlanIsolation_V2ApiFormat_BothDirections_NoIssue()
    {
        // When both directions are blocked, no issues should be flagged
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net-id", networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-corp-to-iot",
                Name = "Block Corp to IoT",
                Action = "BLOCK",
                Enabled = true,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "iot-net-id" }
            },
            new FirewallRule
            {
                Id = "block-iot-to-corp",
                Name = "Block IoT to Corp",
                Action = "BLOCK",
                Enabled = true,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "corp-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInterVlanIsolation_AllowRuleBetweenIsolatedNetworks_FlaggedAsBroadRule()
    {
        // Test that ALLOW rules between networks that should be isolated are flagged
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id"),
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "security-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-iot-to-security",
                Name = "[TEST] Any <-> Any",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "security-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should flag the ALLOW rule as critical - actively bypassing isolation
        issues.Should().Contain(i => i.Type == "ISOLATION_BYPASSED" && i.Message.Contains("[TEST] Any <-> Any"));
        var allowIssue = issues.First(i => i.Type == "ISOLATION_BYPASSED");
        allowIssue.Message.Should().Contain("IoT").And.Contain("Security");
        allowIssue.Severity.Should().Be(AuditSeverity.Critical);
        allowIssue.RuleId.Should().Be("FW-ISOLATION-BYPASS");
    }

    [Fact]
    public void CheckInterVlanIsolation_AllowRuleBetweenGuestAndCorporate_FlaggedAsCritical()
    {
        // Test Guest to Corporate allow rule is flagged as critical
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Guest WiFi", NetworkPurpose.Guest, id: "guest-net-id"),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-guest-to-corp",
                Name = "Allow Guest to Corporate",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "guest-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "corp-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "ISOLATION_BYPASSED" && i.RuleId == "FW-ISOLATION-BYPASS");
        issues.First(i => i.Type == "ISOLATION_BYPASSED").Severity.Should().Be(AuditSeverity.Critical);
    }

    [Fact]
    public void CheckInterVlanIsolation_AllowRuleBetweenCorporateNetworks_NotFlagged()
    {
        // Test that ALLOW rules between two Corporate networks are NOT flagged
        // (Corporate to Corporate is fine)
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate Main", NetworkPurpose.Corporate, id: "corp-main-id"),
            CreateNetwork("Corporate Branch", NetworkPurpose.Corporate, id: "corp-branch-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-corp-to-corp",
                Name = "Allow Corp to Corp",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-main-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "corp-branch-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag allow rules between two corporate networks
        issues.Should().NotContain(i => i.RuleId == "FW-ISOLATION-BYPASS");
    }

    [Fact]
    public void CheckInterVlanIsolation_AllowRuleToExternalZone_NotFlaggedAsIsolationBypass()
    {
        // Test that ALLOW rules targeting the External zone (internet access) are NOT flagged
        // as isolation bypass - they're for outbound internet, not inter-VLAN traffic
        var externalZoneId = "external-zone-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id"),
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id"),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id")
        };
        var rules = new List<FirewallRule>
        {
            // NTP rule: Management -> External zone (should NOT be flagged)
            new FirewallRule
            {
                Id = "allow-mgmt-ntp",
                Name = "[Network] NTP Access",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "udp",
                DestinationPort = "123",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-net-id" },
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // Allow rule between IoT and Corporate (should be flagged)
            new FirewallRule
            {
                Id = "allow-iot-to-corp",
                Name = "Bad IoT to Corp Rule",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "corp-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks, externalZoneId);

        // The NTP rule targeting External zone should NOT be flagged as isolation bypass
        issues.Should().NotContain(i => i.Type == "ISOLATION_BYPASSED" && i.Message.Contains("NTP Access"));

        // But the IoT to Corp rule SHOULD be flagged
        issues.Should().Contain(i => i.Type == "ISOLATION_BYPASSED" && i.Message.Contains("Bad IoT to Corp Rule"));
    }

    [Fact]
    public void CheckInterVlanIsolation_AllowRuleWithAnyDestination_NoExternalZoneId_DirectionalCheck()
    {
        // Isolation checks are directional:
        // - IoT/Guest are "isolated" = outbound from them is blocked
        // - Management/Security are "protected" = inbound to them is blocked
        // Management → IoT (via ANY destination) should NOT be flagged because
        // management devices often need to manage IoT devices
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id"),
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-mgmt-any",
                Name = "Management to Any",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-net-id" },
                DestinationMatchingTarget = "ANY"
                // No DestinationZoneId set
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks, externalZoneId: null);

        // Management → IoT should NOT be flagged (management can manage IoT)
        // IoT → Management would be flagged, but there's no such rule
        issues.Should().NotContain(i => i.Type == "ISOLATION_BYPASSED");
    }

    [Fact]
    public void CheckInterVlanIsolation_AllowRuleEclipsedByBlockRule_NotFlaggedAsIsolationBypass()
    {
        // An allow rule that is eclipsed by a block rule with lower index should NOT be flagged
        // as ISOLATION_BYPASSED because the allow rule never actually takes effect.
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id"),
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "security-net-id")
        };
        var rules = new List<FirewallRule>
        {
            // Block rule with lower index (higher priority) - takes effect first
            new FirewallRule
            {
                Id = "block-iot-to-security",
                Name = "Block IoT to Security",
                Action = "DROP",
                Enabled = true,
                Index = 100,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "security-net-id" }
            },
            // Allow rule with higher index (lower priority) - eclipsed by block rule
            new FirewallRule
            {
                Id = "allow-iot-to-security",
                Name = "Allow IoT to Security (eclipsed)",
                Action = "ALLOW",
                Enabled = true,
                Index = 200,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "security-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag the allow rule - it's eclipsed by a block rule and never takes effect
        issues.Should().NotContain(i => i.Type == "ISOLATION_BYPASSED");
        // Should also not flag missing isolation - the block rule provides it
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("IoT") && i.Message.Contains("Security"));
    }

    [Fact]
    public void CheckInterVlanIsolation_AllowRuleBeforeBlockRule_FlaggedAsIsolationBypass()
    {
        // An allow rule with lower index that eclipses a block rule SHOULD be flagged
        // because the allow rule takes effect and bypasses the intended block.
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id"),
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "security-net-id")
        };
        var rules = new List<FirewallRule>
        {
            // Allow rule with lower index (higher priority) - takes effect first
            new FirewallRule
            {
                Id = "allow-iot-to-security",
                Name = "Allow IoT to Security (takes effect)",
                Action = "ALLOW",
                Enabled = true,
                Index = 100,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "security-net-id" }
            },
            // Block rule with higher index (lower priority) - eclipsed by allow rule
            new FirewallRule
            {
                Id = "block-iot-to-security",
                Name = "Block IoT to Security (eclipsed)",
                Action = "DROP",
                Enabled = true,
                Index = 200,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "security-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // SHOULD flag the allow rule - it takes effect and bypasses isolation
        issues.Should().Contain(i => i.Type == "ISOLATION_BYPASSED" && i.Message.Contains("Allow IoT to Security"));
    }

    [Fact]
    public void CheckInterVlanIsolation_CorporateToManagement_NoBlockRule_FlaggedAsCritical()
    {
        // Corporate to Management without block rule should be Critical
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id", networkIsolationEnabled: false)
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Severity == AuditSeverity.Critical);
        issues.First(i => i.Type == "MISSING_ISOLATION").Message.Should().Contain("Corporate").And.Contain("Management");
    }

    [Fact]
    public void CheckInterVlanIsolation_HomeToManagement_NoBlockRule_FlaggedAsCritical()
    {
        // Home to Management without block rule should be Critical
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Home", NetworkPurpose.Home, id: "home-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id", networkIsolationEnabled: false)
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Severity == AuditSeverity.Critical);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CheckInterVlanIsolation_HomeWithIsolation_ToManagement_NoIssue(bool mgmtIsolated)
    {
        // Home with isolation enabled cannot reach other VLANs, so no issue should be flagged
        // regardless of whether Management also has isolation enabled
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Home", NetworkPurpose.Home, id: "home-net-id", networkIsolationEnabled: true),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id", networkIsolationEnabled: mgmtIsolated)
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Home"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CheckInterVlanIsolation_CorporateWithIsolation_ToManagement_NoIssue(bool mgmtIsolated)
    {
        // Corporate with isolation enabled cannot reach other VLANs, so no issue should be flagged
        // regardless of whether Management also has isolation enabled
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id", networkIsolationEnabled: true),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id", networkIsolationEnabled: mgmtIsolated)
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void CheckInterVlanIsolation_SecurityToManagement_NoBlockRule_FlaggedAsCritical()
    {
        // Security to Management without block rule should be Critical
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Cameras", NetworkPurpose.Security, id: "sec-net-id", networkIsolationEnabled: false),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id", networkIsolationEnabled: false)
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Severity == AuditSeverity.Critical);
    }

    [Fact]
    public void CheckInterVlanIsolation_GuestToCorporate_NoBlockRule_FlaggedAsCritical()
    {
        // Guest to Corporate without block rule should be Critical
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Guest WiFi", NetworkPurpose.Guest, id: "guest-net-id", networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Severity == AuditSeverity.Critical);
    }

    [Fact]
    public void CheckInterVlanIsolation_IoTToCorporate_NoBlockRule_FlaggedAsRecommended()
    {
        // IoT to Corporate without block rule should be Recommended (not Critical)
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id", networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Severity == AuditSeverity.Recommended);
    }

    [Fact]
    public void CheckInterVlanIsolation_AllowRuleCorporateToManagement_FlaggedAsCritical()
    {
        // ALLOW rule from Corporate to Management should be flagged as Critical
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-corp-to-mgmt",
                Name = "Allow Corporate to Management",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "mgmt-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "ISOLATION_BYPASSED" && i.Severity == AuditSeverity.Critical);
    }

    [Fact]
    public void CheckInterVlanIsolation_ManagementWithSystemIsolation_StillChecksInbound()
    {
        // Management network WITH system isolation enabled SHOULD still be checked for INBOUND access.
        // UniFi's "Network Isolation" feature only blocks OUTBOUND traffic FROM the isolated network.
        // It does NOT block INBOUND traffic TO the isolated network from other VLANs.
        // Therefore, we must verify that other networks are blocked from reaching Management.
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id", networkIsolationEnabled: true) // System isolation ON
        };
        var rules = new List<FirewallRule>(); // No manual rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // SHOULD flag missing isolation - isolation only blocks outbound from Management,
        // not inbound from Corporate to Management
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_SecurityWithSystemIsolation_StillChecksInbound()
    {
        // Security network WITH system isolation enabled SHOULD still be checked for INBOUND access.
        // UniFi's "Network Isolation" feature only blocks OUTBOUND traffic FROM the isolated network.
        // It does NOT block INBOUND traffic TO the isolated network from other VLANs.
        // Therefore, we must verify that IoT/Guest networks are blocked from reaching Security (cameras).
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id", networkIsolationEnabled: false),
            CreateNetwork("Cameras", NetworkPurpose.Security, id: "sec-net-id", networkIsolationEnabled: true) // System isolation ON
        };
        var rules = new List<FirewallRule>(); // No manual rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // SHOULD flag missing isolation - isolation only blocks outbound from Security,
        // not inbound from IoT to Security (cameras)
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Cameras"));
    }

    [Fact]
    public void CheckInterVlanIsolation_GuestToSecurityWithIsolation_StillChecksInbound()
    {
        // Guest network trying to access Security cameras - should be flagged even if Security has isolation
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Guest WiFi", NetworkPurpose.Guest, id: "guest-net-id", networkIsolationEnabled: false),
            CreateNetwork("Cameras", NetworkPurpose.Security, id: "sec-net-id", networkIsolationEnabled: true)
        };
        var rules = new List<FirewallRule>(); // No manual rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // SHOULD flag missing isolation - guests shouldn't be able to access cameras
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Cameras"));
    }

    [Fact]
    public void CheckInterVlanIsolation_ManagementWithIsolation_HasBlockRule_NoIssue()
    {
        // Management network with isolation enabled, but there IS a block rule for inbound access - no issue
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id", networkIsolationEnabled: true)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-corp-to-mgmt",
                Name = "Block Corp to Mgmt",
                Action = "DROP",
                Enabled = true,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "mgmt-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag - there's a block rule protecting Management from Corporate
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Corporate") && i.Message.Contains("Management"));
    }

    #region VLAN Isolation Gaps - New Tests for Missing Checks

    [Fact]
    public void CheckInterVlanIsolation_ManagementToSecurity_NoBlockRule_FlagsMissing()
    {
        // Management → Security should be blocked (NVR on Management shouldn't have open access to cameras)
        // This is currently a gap in the audit
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id", networkIsolationEnabled: false),
            CreateNetwork("Cameras", NetworkPurpose.Security, id: "sec-net-id")
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should flag missing isolation - Management can reach Security cameras without explicit allow
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Management") && i.Message.Contains("Cameras"));
    }

    [Fact]
    public void CheckInterVlanIsolation_ManagementToSecurity_WithSourceIsolation_NoIssue()
    {
        // If Management has network isolation enabled, it can't initiate outbound connections
        // So Management → Security should NOT be flagged
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id", networkIsolationEnabled: true), // Isolation ON
            CreateNetwork("Cameras", NetworkPurpose.Security, id: "sec-net-id", networkIsolationEnabled: true) // Also isolated to avoid reverse direction flag
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag any issues - both networks have isolation enabled so neither can initiate connections
        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInterVlanIsolation_PrinterToSecurity_NoBlockRule_FlagsMissing()
    {
        // Printers have no legitimate need to access cameras - should be blocked
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Printers", NetworkPurpose.Printer, id: "printer-net-id", networkIsolationEnabled: false),
            CreateNetwork("Cameras", NetworkPurpose.Security, id: "sec-net-id")
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should flag missing isolation - Printers shouldn't access Security
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Printers") && i.Message.Contains("Cameras"));
    }

    [Fact]
    public void CheckInterVlanIsolation_PrinterToManagement_NoBlockRule_FlagsMissing()
    {
        // Printers have no legitimate need to access management network - should be blocked
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Printers", NetworkPurpose.Printer, id: "printer-net-id", networkIsolationEnabled: false),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id")
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should flag missing isolation - Printers shouldn't access Management
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Printers") && i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_DmzToSecurity_NoBlockRule_FlagsMissing()
    {
        // DMZ (internet-facing services) should never access security cameras
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("DMZ", NetworkPurpose.Dmz, id: "dmz-net-id", networkIsolationEnabled: false),
            CreateNetwork("Cameras", NetworkPurpose.Security, id: "sec-net-id")
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should flag missing isolation - DMZ shouldn't access Security
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("DMZ") && i.Message.Contains("Cameras"));
    }

    [Fact]
    public void CheckInterVlanIsolation_DmzToManagement_NoBlockRule_FlagsMissing()
    {
        // DMZ (internet-facing services) should never access management network
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("DMZ", NetworkPurpose.Dmz, id: "dmz-net-id", networkIsolationEnabled: false),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id")
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should flag missing isolation - DMZ shouldn't access Management
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("DMZ") && i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_UnknownToSecurity_NoBlockRule_FlagsMissing()
    {
        // Unknown/unclassified networks should be treated as untrusted
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Unclassified", NetworkPurpose.Unknown, id: "unknown-net-id", networkIsolationEnabled: false),
            CreateNetwork("Cameras", NetworkPurpose.Security, id: "sec-net-id")
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should flag missing isolation - Unknown shouldn't access Security
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Unclassified") && i.Message.Contains("Cameras"));
    }

    [Fact]
    public void CheckInterVlanIsolation_UnknownToManagement_NoBlockRule_FlagsMissing()
    {
        // Unknown/unclassified networks should be treated as untrusted
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Unclassified", NetworkPurpose.Unknown, id: "unknown-net-id", networkIsolationEnabled: false),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id")
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should flag missing isolation - Unknown shouldn't access Management
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Unclassified") && i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_DestinationIsolationDoesNotSatisfy_StillFlagsIssue()
    {
        // CRITICAL: Destination having isolation enabled does NOT protect it from inbound traffic
        // UniFi isolation only blocks OUTBOUND from isolated networks, not INBOUND to them
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id", networkIsolationEnabled: false),
            CreateNetwork("Cameras", NetworkPurpose.Security, id: "sec-net-id", networkIsolationEnabled: true) // Destination has isolation
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // MUST flag - destination isolation does NOT block inbound from Corporate
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Corporate") && i.Message.Contains("Cameras"));
    }

    [Fact]
    public void CheckInterVlanIsolation_IoTToCorporate_FlagsEvenWhenCorporateHasIsolation()
    {
        // Corporate has isolation enabled, but that only blocks Corporate → other
        // IoT can still reach Corporate - should flag missing block rule
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id", networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id", networkIsolationEnabled: true)
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // MUST flag - IoT can still reach Corporate even though Corporate has isolation
        issues.Should().Contain(i => i.RuleId == "FW-ISOLATION-IOT" &&
            i.Message.Contains("IoT") && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void CheckInterVlanIsolation_IoTToHome_FlagsEvenWhenHomeHasIsolation()
    {
        // Home has isolation enabled, but that only blocks Home → other
        // IoT can still reach Home - should flag missing block rule
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id", networkIsolationEnabled: false),
            CreateNetwork("Home Network", NetworkPurpose.Home, id: "home-net-id", networkIsolationEnabled: true)
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // MUST flag - IoT can still reach Home even though Home has isolation
        issues.Should().Contain(i => i.RuleId == "FW-ISOLATION-IOT" &&
            i.Message.Contains("IoT") && i.Message.Contains("Home"));
    }

    [Fact]
    public void CheckInterVlanIsolation_GuestToCorporate_FlagsEvenWhenCorporateHasIsolation()
    {
        // Corporate has isolation enabled, but Guest can still reach Corporate
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Guest WiFi", NetworkPurpose.Guest, id: "guest-net-id", networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id", networkIsolationEnabled: true)
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // MUST flag - Guest can still reach Corporate even though Corporate has isolation
        issues.Should().Contain(i => i.RuleId == "FW-ISOLATION-GUEST" &&
            i.Message.Contains("Guest") && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void CheckInterVlanIsolation_GuestToHome_FlagsEvenWhenHomeHasIsolation()
    {
        // Home has isolation enabled, but Guest can still reach Home
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Guest WiFi", NetworkPurpose.Guest, id: "guest-net-id", networkIsolationEnabled: false),
            CreateNetwork("Home Network", NetworkPurpose.Home, id: "home-net-id", networkIsolationEnabled: true)
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // MUST flag - Guest can still reach Home even though Home has isolation
        issues.Should().Contain(i => i.RuleId == "FW-ISOLATION-GUEST" &&
            i.Message.Contains("Guest") && i.Message.Contains("Home"));
    }

    [Fact]
    public void CheckInterVlanIsolation_IoTToCorporate_NoFlagWhenIoTHasIsolation()
    {
        // IoT has isolation enabled - can't initiate outbound, so no issue
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id", networkIsolationEnabled: true),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id", networkIsolationEnabled: false)
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag - IoT with isolation enabled can't initiate connections
        issues.Should().NotContain(i => i.RuleId == "FW-ISOLATION-IOT" &&
            i.Message.Contains("IoT") && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void CheckInterVlanIsolation_GuestToHome_NoFlagWhenGuestHasIsolation()
    {
        // Guest has isolation enabled - can't initiate outbound, so no issue
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Guest WiFi", NetworkPurpose.Guest, id: "guest-net-id", networkIsolationEnabled: true),
            CreateNetwork("Home Network", NetworkPurpose.Home, id: "home-net-id", networkIsolationEnabled: false)
        };
        var rules = new List<FirewallRule>(); // No rules

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag - Guest with isolation enabled can't initiate connections
        issues.Should().NotContain(i => i.RuleId == "FW-ISOLATION-GUEST" &&
            i.Message.Contains("Guest") && i.Message.Contains("Home"));
    }

    [Fact]
    public void CheckInterVlanIsolation_CorporateToHome_NoBlockRule_FlaggedAsRecommended()
    {
        // Corporate to Home without block rule should be Recommended (not Critical)
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Work Network", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Home Network", NetworkPurpose.Home, id: "home-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.RuleId == "FW-ISOLATION-CORP-HOME" &&
            i.Message.Contains("Work Network") && i.Message.Contains("Home Network"));
        issues.First(i => i.RuleId == "FW-ISOLATION-CORP-HOME").Severity.Should().Be(AuditSeverity.Recommended);
    }

    [Fact]
    public void CheckInterVlanIsolation_HomeToCorporate_NoBlockRule_FlaggedAsRecommended()
    {
        // Home to Corporate without block rule should be Recommended (not Critical)
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Home Network", NetworkPurpose.Home, id: "home-net-id"),
            CreateNetwork("Work Network", NetworkPurpose.Corporate, id: "corp-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.RuleId == "FW-ISOLATION-HOME-CORP" &&
            i.Message.Contains("Home Network") && i.Message.Contains("Work Network"));
        issues.First(i => i.RuleId == "FW-ISOLATION-HOME-CORP").Severity.Should().Be(AuditSeverity.Recommended);
    }

    [Fact]
    public void CheckInterVlanIsolation_CorporateToHome_WithBlockRule_NoIssue()
    {
        // Block rule between Corporate and Home should satisfy isolation
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Work Network", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Home Network", NetworkPurpose.Home, id: "home-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-corp-to-home",
                Name = "Block Corp to Home",
                Action = "DROP",
                Enabled = true,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "home-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.RuleId == "FW-ISOLATION-CORP-HOME");
    }

    [Fact]
    public void CheckInterVlanIsolation_CorporateToHome_Bidirectional_BlockOneDirection_StillFlagsOther()
    {
        // Block rule Corp→Home does NOT protect Home→Corp direction
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Work Network", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Home Network", NetworkPurpose.Home, id: "home-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-corp-to-home",
                Name = "Block Corp to Home",
                Action = "DROP",
                Enabled = true,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "home-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Corp→Home should be satisfied
        issues.Should().NotContain(i => i.RuleId == "FW-ISOLATION-CORP-HOME");
        // Home→Corp should still be flagged
        issues.Should().Contain(i => i.RuleId == "FW-ISOLATION-HOME-CORP" &&
            i.Message.Contains("Home Network") && i.Message.Contains("Work Network"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CheckInterVlanIsolation_CorporateWithIsolation_ToHome_NoIssue(bool homeIsolated)
    {
        // Corporate with isolation enabled can't initiate outbound, so no issue
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Work Network", NetworkPurpose.Corporate, id: "corp-net-id", networkIsolationEnabled: true),
            CreateNetwork("Home Network", NetworkPurpose.Home, id: "home-net-id", networkIsolationEnabled: homeIsolated)
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.RuleId == "FW-ISOLATION-CORP-HOME" &&
            i.Message.Contains("Work Network"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CheckInterVlanIsolation_HomeWithIsolation_ToCorporate_NoIssue(bool corpIsolated)
    {
        // Home with isolation enabled can't initiate outbound, so no issue
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Home Network", NetworkPurpose.Home, id: "home-net-id", networkIsolationEnabled: true),
            CreateNetwork("Work Network", NetworkPurpose.Corporate, id: "corp-net-id", networkIsolationEnabled: corpIsolated)
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.RuleId == "FW-ISOLATION-HOME-CORP" &&
            i.Message.Contains("Home Network"));
    }

    [Fact]
    public void CheckInterVlanIsolation_AllowRuleCorporateToHome_FlaggedAsIsolationBypass()
    {
        // An allow rule between Corporate and Home should be flagged
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Work Network", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Home Network", NetworkPurpose.Home, id: "home-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-corp-to-home",
                Name = "Allow Corp to Home",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "home-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "ISOLATION_BYPASSED" &&
            i.RuleId == "FW-ISOLATION-BYPASS" &&
            i.Message.Contains("Allow Corp to Home"));
    }

    [Fact]
    public void CheckInterVlanIsolation_AllowRuleHomeToCorporate_FlaggedAsIsolationBypass()
    {
        // An allow rule from Home to Corporate should also be flagged (bidirectional)
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Home Network", NetworkPurpose.Home, id: "home-net-id"),
            CreateNetwork("Work Network", NetworkPurpose.Corporate, id: "corp-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-home-to-corp",
                Name = "Allow Home to Corp",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "home-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "corp-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "ISOLATION_BYPASSED" &&
            i.RuleId == "FW-ISOLATION-BYPASS" &&
            i.Message.Contains("Allow Home to Corp"));
    }

    #endregion

    #region Server Network Isolation Tests

    [Fact]
    public void CheckInterVlanIsolation_IoTToServer_NoBlockRule_FlaggedAsMissing()
    {
        // IoT to Server without a block rule should be flagged
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id"),
            CreateNetwork("Server VLAN", NetworkPurpose.Server, id: "server-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("IoT") && i.Message.Contains("Server"));
    }

    [Fact]
    public void CheckInterVlanIsolation_GuestToServer_NoBlockRule_FlaggedAsCritical()
    {
        // Guest to Server without block rule should be Critical
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Guest WiFi", NetworkPurpose.Guest, id: "guest-net-id"),
            CreateNetwork("Server VLAN", NetworkPurpose.Server, id: "server-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Severity == AuditSeverity.Critical);
        issues.First(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Server"))
            .Message.Should().Contain("Guest");
    }

    [Fact]
    public void CheckInterVlanIsolation_CorporateToServer_NoBlockRule_NotFlagged()
    {
        // Corporate to Server should NOT be flagged - both are trusted
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Server VLAN", NetworkPurpose.Server, id: "server-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Corporate") && i.Message.Contains("Server"));
    }

    [Fact]
    public void CheckInterVlanIsolation_HomeToServer_NoBlockRule_NotFlagged()
    {
        // Home to Server should NOT be flagged - both are trusted
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Home", NetworkPurpose.Home, id: "home-net-id"),
            CreateNetwork("Server VLAN", NetworkPurpose.Server, id: "server-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Home") && i.Message.Contains("Server"));
    }

    [Fact]
    public void CheckInterVlanIsolation_ServerToManagement_NoBlockRule_FlaggedAsCritical()
    {
        // Server to Management without block rule should be Critical
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Server VLAN", NetworkPurpose.Server, id: "server-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id", networkIsolationEnabled: false)
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Severity == AuditSeverity.Critical &&
            i.Message.Contains("Server") && i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_ServerToSecurity_NoBlockRule_FlaggedAsMissing()
    {
        // Server to Security without block rule should be flagged
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Server VLAN", NetworkPurpose.Server, id: "server-net-id"),
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Server") && i.Message.Contains("Security"));
    }

    [Fact]
    public void CheckInterVlanIsolation_IoTToServer_WithBlockRule_NoIssue()
    {
        // IoT to Server with a block rule should not be flagged
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id"),
            CreateNetwork("Server VLAN", NetworkPurpose.Server, id: "server-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-iot-to-server",
                Name = "Block IoT to Server",
                Action = "DROP",
                Enabled = true,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "server-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("IoT") && i.Message.Contains("Server"));
    }

    [Fact]
    public void CheckInterVlanIsolation_IoTToServer_AllowRule_FlaggedAsBypassed()
    {
        // An allow rule from IoT to Server should be flagged as isolation bypassed
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id"),
            CreateNetwork("Server VLAN", NetworkPurpose.Server, id: "server-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-iot-to-server",
                Name = "Allow IoT to Server",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "server-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "ISOLATION_BYPASSED" &&
            i.Message.Contains("IoT") && i.Message.Contains("Server"));
    }

    [Fact]
    public void CheckInterVlanIsolation_IoTToServer_DnsOnlyUdp_NotFlaggedAsBypassed()
    {
        // A DNS-only rule (port 53 UDP) from IoT to Server should NOT be flagged
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id"),
            CreateNetwork("Server VLAN", NetworkPurpose.Server, id: "server-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "dns-iot-to-server",
                Name = "[DNS] IoT to Pi-hole",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "udp",
                DestinationPort = "53",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "server-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.Type == "ISOLATION_BYPASSED");
    }

    [Fact]
    public void CheckInterVlanIsolation_IoTToServer_DnsTcpUdp_NotFlaggedAsBypassed()
    {
        // A DNS rule with tcp_udp protocol should also be exempt
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id"),
            CreateNetwork("Server VLAN", NetworkPurpose.Server, id: "server-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "dns-iot-to-server",
                Name = "[DNS] VLANs to Pi-hole",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp_udp",
                DestinationPort = "53",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "server-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.Type == "ISOLATION_BYPASSED");
    }

    [Fact]
    public void CheckInterVlanIsolation_IoTToServer_DnsWithOtherPorts_StillFlagged()
    {
        // A rule with port 53 PLUS other ports should still be flagged (not DNS-only)
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id"),
            CreateNetwork("Server VLAN", NetworkPurpose.Server, id: "server-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-iot-to-server",
                Name = "Allow IoT to Server",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "udp",
                DestinationPort = "53,80,443",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "server-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "ISOLATION_BYPASSED");
    }

    [Fact]
    public void CheckInterVlanIsolation_IoTToServer_AllPortsTcp_StillFlagged()
    {
        // A TCP-only rule on port 53 should still be flagged (DNS is primarily UDP)
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id"),
            CreateNetwork("Server VLAN", NetworkPurpose.Server, id: "server-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-iot-to-server",
                Name = "Allow IoT to Server",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                DestinationPort = "53",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "server-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "ISOLATION_BYPASSED");
    }

    [Fact]
    public void CheckInterVlanIsolation_IoTToServer_NoPortSpecified_StillFlagged()
    {
        // A rule with no port restriction should still be flagged (allows all traffic)
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id"),
            CreateNetwork("Server VLAN", NetworkPurpose.Server, id: "server-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-iot-to-server",
                Name = "Allow IoT to Server",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "udp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "server-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "ISOLATION_BYPASSED");
    }

    #endregion

    #region Media Network Isolation Tests

    [Fact]
    public void CheckInterVlanIsolation_MediaToCorporate_NoBlockRule_FlaggedAsMissing()
    {
        // Media to Corporate without a block rule should be flagged
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Media", NetworkPurpose.Media, id: "media-net-id"),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Media") && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void CheckInterVlanIsolation_CorporateToMedia_NoBlockRule_NotFlagged()
    {
        // Corporate (trusted) → Media: trusted can reach down, no isolation required
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Media", NetworkPurpose.Media, id: "media-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag Corporate → Media (trusted can reach down)
        // Note: Media → Corporate IS expected to be flagged, so check direction via message start
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.StartsWith("No rule blocking Corporate"));
    }

    [Fact]
    public void CheckInterVlanIsolation_GuestToMedia_NoBlockRule_NotFlagged()
    {
        // Guest → Media: guests can access media/entertainment, no isolation required
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Guest WiFi", NetworkPurpose.Guest, id: "guest-net-id", networkIsolationEnabled: false),
            CreateNetwork("Media", NetworkPurpose.Media, id: "media-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag Guest → Media
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Guest") && i.Message.Contains("Media"));
    }

    [Fact]
    public void CheckInterVlanIsolation_IoTAndMedia_NoPeerIsolation()
    {
        // IoT ↔ Media are peers: no isolation required between them
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id"),
            CreateNetwork("Media", NetworkPurpose.Media, id: "media-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag IoT → Media or Media → IoT
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("IoT") && i.Message.Contains("Media"));
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Media") && i.Message.Contains("IoT"));
    }

    [Fact]
    public void CheckInterVlanIsolation_MediaToServer_NoBlockRule_FlaggedAsMissing()
    {
        // Media to Server without a block rule should be flagged
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Media", NetworkPurpose.Media, id: "media-net-id"),
            CreateNetwork("Server VLAN", NetworkPurpose.Server, id: "server-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Media") && i.Message.Contains("Server"));
    }

    [Fact]
    public void CheckInterVlanIsolation_MediaWithIsolation_ToCorporate_NoIssue()
    {
        // Media with isolation enabled can't reach other VLANs, so no issue
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Media", NetworkPurpose.Media, id: "media-net-id", networkIsolationEnabled: true),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id")
        };
        var rules = new List<FirewallRule>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Media") && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void CheckInterVlanIsolation_AllowRuleMediaToCorporate_FlaggedAsIsolationBypassed()
    {
        // Allow rule from Media to Corporate should be flagged
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Media", NetworkPurpose.Media, id: "media-net-id"),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-media-corp",
                Name = "Allow Media to Corp",
                Action = "ALLOW",
                Enabled = true,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "media-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "corp-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == "ISOLATION_BYPASSED" &&
            i.RuleId == "FW-ISOLATION-BYPASS" &&
            i.Message.Contains("Allow Media to Corp"));
    }

    #endregion

    [Fact]
    public void CheckInterVlanIsolation_BlockRuleWithConnectionStateAll_NoIssue()
    {
        // Block rule with ConnectionStateType = "ALL" blocks all traffic including NEW connections - valid isolation
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-corp-to-mgmt",
                Name = "Block Corp to Mgmt",
                Action = "DROP",
                Enabled = true,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "mgmt-net-id" },
                ConnectionStateType = "ALL"  // Blocks all connection states including NEW
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag - rule with ConnectionStateType=ALL blocks NEW connections
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Corporate") && i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_BlockRuleWithOnlyInvalidState_StillFlagsIssue()
    {
        // Block rule that only blocks INVALID connections does NOT provide inter-VLAN isolation
        // INVALID = malformed packets, not legitimate connection attempts
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-invalid-traffic",
                Name = "Block Invalid Traffic",
                Action = "DROP",
                Enabled = true,
                Predefined = true,  // This is a predefined UniFi rule
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "INVALID" }  // Only blocks INVALID, not NEW
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // SHOULD flag - rule only blocks INVALID connections, not NEW connections
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Corporate") && i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_BlockRuleWithNewState_NoIssue()
    {
        // Block rule with CUSTOM connection states including NEW does block inter-VLAN traffic
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-corp-to-mgmt",
                Name = "Block Corp to Mgmt",
                Action = "DROP",
                Enabled = true,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "mgmt-net-id" },
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "NEW", "ESTABLISHED", "RELATED", "INVALID" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag - rule blocks NEW connections
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Corporate") && i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_BlockRuleWithNoConnectionStateType_NoIssue()
    {
        // Block rule without ConnectionStateType specified - defaults to blocking all traffic (legacy behavior)
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-corp-to-mgmt",
                Name = "Block Corp to Mgmt",
                Action = "DROP",
                Enabled = true,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "mgmt-net-id" }
                // No ConnectionStateType - defaults to blocking all (including NEW)
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag - no connection state type means block all
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Corporate") && i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_BlockRuleWithNewOnlyState_NoIssue()
    {
        // Block rule that only specifies NEW - valid for blocking new connection attempts
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-new-connections",
                Name = "Block New Connections to Mgmt",
                Action = "DROP",
                Enabled = true,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "mgmt-net-id" },
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "NEW" }  // Only NEW, but that's what we care about
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag - rule blocks NEW connections
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Corporate") && i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_AllowRuleBeforeBlockRule_FlagsIssue()
    {
        // Allow rule with lower index eclipses block rule with higher index
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-all-traffic",
                Name = "Allow All Traffic",
                Action = "ACCEPT",
                Enabled = true,
                Index = 100,  // Lower index = higher priority
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY"
            },
            new FirewallRule
            {
                Id = "block-corp-to-mgmt",
                Name = "Block All Traffic",
                Action = "DROP",
                Enabled = true,
                Index = 200,  // Higher index = lower priority (eclipsed by allow rule)
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // SHOULD flag as ISOLATION_BYPASSED - the allow rule is the problem, more specific than "MISSING_ISOLATION"
        issues.Should().Contain(i => i.Type == "ISOLATION_BYPASSED" && i.Message.Contains("Corporate") && i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_AllowRuleWithNoBlockRule_BypassedNotMissing()
    {
        // When an allow rule exists for a network pair that should be isolated,
        // we should report "ISOLATION_BYPASSED" (naming the specific rule) but NOT "MISSING_ISOLATION"
        // (which would be redundant and less actionable)
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Home", NetworkPurpose.Home, id: "home-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id")
        };
        var rules = new List<FirewallRule>
        {
            // Allow rule without any block rule
            new FirewallRule
            {
                Id = "allow-home-to-mgmt",
                Name = "Test Allow Home to Mgmt",
                Action = "ALLOW",
                Enabled = true,
                Index = 100,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "home-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "mgmt-net-id" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should report ISOLATION_BYPASSED for the allow rule
        issues.Should().Contain(i =>
            i.Type == "ISOLATION_BYPASSED" &&
            i.Message.Contains("Test Allow Home to Mgmt") &&
            i.Message.Contains("Home") &&
            i.Message.Contains("Management"));

        // Should NOT also report MISSING_ISOLATION for the same network pair (redundant)
        issues.Should().NotContain(i =>
            i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Home") &&
            i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_BlockRuleBeforeAllowRule_NoIssue()
    {
        // Block rule with lower index takes precedence over allow rule with higher index
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-corp-to-mgmt",
                Name = "Block Corp to Mgmt",
                Action = "DROP",
                Enabled = true,
                Index = 100,  // Lower index = higher priority
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "mgmt-net-id" }
            },
            new FirewallRule
            {
                Id = "allow-all-traffic",
                Name = "Allow All Traffic",
                Action = "ACCEPT",
                Enabled = true,
                Index = 200,  // Higher index = lower priority
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag - block rule comes before allow rule
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Corporate") && i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_SpecificBlockRuleBeforeGenericAllowRule_NoIssue()
    {
        // Specific block rule (network-targeted) with lower index beats generic allow rule
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-corp-to-mgmt",
                Name = "Block Corp to Mgmt",
                Action = "DROP",
                Enabled = true,
                Index = 50,  // Lower index = higher priority
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net-id" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "mgmt-net-id" }
            },
            new FirewallRule
            {
                Id = "allow-all-traffic",
                Name = "Allow All Traffic",
                Action = "ACCEPT",
                Enabled = true,
                Index = 30000,  // High index (UniFi default rules have high indices)
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // Should NOT flag - specific block rule has lower index
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Corporate") && i.Message.Contains("Management"));
    }

    #endregion

    #endregion

    #region DetectOrphanedRules Tests

    [Fact]
    public void DetectOrphanedRules_EmptyRules_ReturnsNoIssues()
    {
        var rules = new List<FirewallRule>();
        var networks = new List<NetworkInfo> { CreateNetwork("Corporate", NetworkPurpose.Corporate) };

        var issues = _analyzer.DetectOrphanedRules(rules, networks);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectOrphanedRules_ValidNetworkReference_NoIssue()
    {
        var network = CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-123");
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow Corp", sourceType: "network", source: "corp-net-123")
        };
        var networks = new List<NetworkInfo> { network };

        var issues = _analyzer.DetectOrphanedRules(rules, networks);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectOrphanedRules_InvalidSourceNetwork_ReturnsOrphanedIssue()
    {
        var network = CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-123");
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow Deleted", sourceType: "network", source: "deleted-net-456")
        };
        var networks = new List<NetworkInfo> { network };

        var issues = _analyzer.DetectOrphanedRules(rules, networks);

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("ORPHANED_RULE");
        issue.Severity.Should().Be(AuditSeverity.Informational);
    }

    [Fact]
    public void DetectOrphanedRules_ZoneBasedPolicy_FlagsANetworkTheSiteNoLongerHas()
    {
        var networks = new List<NetworkInfo> { CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-123") };
        var configs = new List<UniFiNetworkConfig> { new() { Id = "corp-net-123" }, new() { Id = "wan-1" } };
        FirewallRule Policy(bool predefined, params string[] ids) => new()
        {
            Id = "p1",
            Name = "Policy",
            Enabled = true,
            Predefined = predefined,
            DestinationMatchingTarget = "NETWORK",
            DestinationNetworkIds = [.. ids],
        };

        _analyzer.DetectOrphanedRules([Policy(false, "wan-1", "deleted-net-456")], networks, configs)
            .Should().ContainSingle().Which.Metadata!["missing_network_id"].Should().Be("deleted-net-456");
        _analyzer.DetectOrphanedRules([Policy(false, "corp-net-123", "wan-1")], networks, configs).Should().BeEmpty();
        _analyzer.DetectOrphanedRules([Policy(true, "deleted-net-456")], networks, configs).Should().BeEmpty();
        _analyzer.DetectOrphanedRules([Policy(false, "wan-1")], networks).Should().BeEmpty("without the network configs a WAN looks deleted");
    }

    [Fact]
    public void DetectOrphanedRules_InvalidDestNetwork_ReturnsOrphanedIssue()
    {
        var network = CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-123");
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow To Deleted", destType: "network", dest: "deleted-net-456")
        };
        var networks = new List<NetworkInfo> { network };

        var issues = _analyzer.DetectOrphanedRules(rules, networks);

        issues.Should().ContainSingle();
        issues.First().Type.Should().Be("ORPHANED_RULE");
    }

    [Fact]
    public void DetectOrphanedRules_DisabledRule_Ignored()
    {
        var network = CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-123");
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow Deleted", enabled: false, sourceType: "network", source: "deleted-net-456")
        };
        var networks = new List<NetworkInfo> { network };

        var issues = _analyzer.DetectOrphanedRules(rules, networks);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectOrphanedRules_AnySourceType_NotOrphaned()
    {
        var network = CreateNetwork("Corporate", NetworkPurpose.Corporate);
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow Any", sourceType: "any")
        };
        var networks = new List<NetworkInfo> { network };

        var issues = _analyzer.DetectOrphanedRules(rules, networks);

        issues.Should().BeEmpty();
    }

    #endregion

    #region CheckInterVlanIsolation Tests

    [Fact]
    public void CheckInterVlanIsolation_EmptyNetworks_ReturnsNoIssues()
    {
        var rules = new List<FirewallRule>();
        var networks = new List<NetworkInfo>();

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInterVlanIsolation_IsolatedNetworkEnabled_NoIssue()
    {
        var rules = new List<FirewallRule>();
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, networkIsolationEnabled: true),
            CreateNetwork("Corporate", NetworkPurpose.Corporate)
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // IoT has isolation enabled via system, so no need for manual firewall rule
        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInterVlanIsolation_NonIsolatedIoT_MissingRule_ReturnsIssue()
    {
        var rules = new List<FirewallRule>();
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net", networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net")
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("MISSING_ISOLATION");
        issue.Severity.Should().Be(AuditSeverity.Recommended);
    }

    [Fact]
    public void CheckInterVlanIsolation_NonIsolatedIoT_HasDropRule_NoIssue()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net", networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net")
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Block IoT to Corp", action: "drop", source: "iot-net", dest: "corp-net")
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInterVlanIsolation_Rfc1918BlockRule_NoIssue()
    {
        // RFC1918-to-RFC1918 block rule should satisfy inter-VLAN isolation for all network pairs
        // This is a common pattern: a single rule at the bottom of the firewall that blocks
        // all private-to-private traffic, effectively isolating all VLANs from each other
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net", vlanId: 20, networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net", vlanId: 10),
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", vlanId: 30),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net", vlanId: 99),
            CreateNetwork("Home", NetworkPurpose.Home, id: "home-net", vlanId: 40),
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "rfc1918-block",
                Name = "Block RFC1918 to RFC1918",
                Action = "DROP",
                Enabled = true,
                Index = 20000,
                Protocol = "all",
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // The RFC1918 block rule covers all network pairs - no isolation issues
        issues.Where(i => i.Type == "MISSING_ISOLATION").Should().BeEmpty(
            "RFC1918-to-RFC1918 block rule should satisfy inter-VLAN isolation for all network pairs");
    }

    [Fact]
    public void CheckInterVlanIsolation_LegacyEstablishedRelatedAboveRfc1918Block_NoIssue()
    {
        // Simulates a typical legacy firewall setup (issue #251):
        // 1. Allow Established/Related (index 2000) - matches ALL source/dest but only ESTABLISHED/RELATED states
        // 2. RFC1918-to-RFC1918 block (index 4000) - blocks all new inter-VLAN traffic
        // The Allow Established/Related rule should NOT eclipse the block rule because
        // it doesn't allow NEW connections (ConnectionStateType = CUSTOM without NEW).
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net", vlanId: 20, networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net", vlanId: 10),
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", vlanId: 30),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net", vlanId: 50),
            CreateNetwork("Home", NetworkPurpose.Home, id: "home-net", vlanId: 40),
        };
        var rules = new List<FirewallRule>
        {
            // Allow Established/Related - higher priority (lower index)
            // This is how the legacy parser now maps it: ANY/ANY but CUSTOM with ESTABLISHED+RELATED only
            new FirewallRule
            {
                Id = "allow-established",
                Name = "Allow Established/Related",
                Action = "accept",
                Enabled = true,
                Index = 2000,
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId,
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "ESTABLISHED", "RELATED" }
            },
            // RFC1918-to-RFC1918 block rule - lower priority (higher index)
            new FirewallRule
            {
                Id = "rfc1918-block",
                Name = "Block RFC1918 to RFC1918",
                Action = "DROP",
                Enabled = true,
                Index = 4000,
                Protocol = "all",
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Where(i => i.Type == "MISSING_ISOLATION").Should().BeEmpty(
            "RFC1918 block rule should be found as effective isolation rule because " +
            "Allow Established/Related doesn't allow NEW connections");
    }

    [Fact]
    public void CheckInterVlanIsolation_NonIsolatedGuest_MissingRule_ReturnsIssue()
    {
        var rules = new List<FirewallRule>();
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Guest", NetworkPurpose.Guest, id: "guest-net", networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net")
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().ContainSingle();
        issues.First().Type.Should().Be("MISSING_ISOLATION");
    }

    [Fact]
    public void CheckInterVlanIsolation_DisabledDropRule_StillMissing()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net", networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net")
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Block IoT to Corp", action: "drop", enabled: false, source: "iot-net", dest: "corp-net")
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().ContainSingle();
    }

    #endregion

    #region CheckInternetDisabledBroadAllow Tests

    [Fact]
    public void CheckInternetDisabledBroadAllow_InternetEnabled_NoIssue()
    {
        // Network with internet enabled should not trigger the check
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net", internetAccessEnabled: true)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-external",
                Name = "Allow External Access",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-net" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_InternetDisabled_BroadAllowRule_ReturnsIssue()
    {
        // Network with internet disabled AND a broad allow rule should trigger
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-all-external",
                Name = "Allow All External",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("INTERNET_BLOCK_BYPASSED");
        issue.Severity.Should().Be(AuditSeverity.Recommended);
        issue.Message.Should().Contain("Security Cameras");
        issue.Message.Should().Contain("Allow All External");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_HttpPort_ReturnsIssue()
    {
        // Allow rule for HTTP (port 80) on internet-disabled network should trigger
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-http",
                Name = "Allow HTTP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-net" },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("INTERNET_BLOCK_BYPASSED");
        issue.Message.Should().Contain("HTTP access");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_HttpsPort_ReturnsIssue()
    {
        // Allow rule for HTTPS (port 443) on internet-disabled network should trigger
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-https",
                Name = "Allow HTTPS",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "443"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("INTERNET_BLOCK_BYPASSED");
        issue.Message.Should().Contain("HTTPS access");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_Port80_Udp_NoIssue()
    {
        // Port 80 with UDP only is NOT HTTP - HTTP requires TCP
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-80-udp",
                Name = "Allow Port 80 UDP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "udp", // UDP only - not HTTP
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        // UDP port 80 is NOT HTTP - should not be flagged
        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_Port80_Tcp_ReturnsIssue()
    {
        // Port 80 with TCP is HTTP - should be flagged
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-80-tcp",
                Name = "Allow Port 80 TCP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().ContainSingle();
        issues.First().Message.Should().Contain("HTTP");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_Port80_TcpUdp_ReturnsIssue()
    {
        // Port 80 with TCP/UDP includes TCP, so it's HTTP
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-80-tcpudp",
                Name = "Allow Port 80 TCP/UDP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp_udp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().ContainSingle();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_Port443_Udp_ReturnsIssue()
    {
        // Port 443 with UDP is QUIC (HTTP/3) - should be flagged
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-443-udp",
                Name = "Allow Port 443 UDP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "udp", // UDP port 443 = QUIC
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "443"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().ContainSingle();
        issues.First().Message.Should().Contain("HTTPS"); // QUIC is still web access
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_Port443_Tcp_ReturnsIssue()
    {
        // Port 443 with TCP is HTTPS - should be flagged
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-443-tcp",
                Name = "Allow Port 443 TCP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "443"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().ContainSingle();
        issues.First().Message.Should().Contain("HTTPS");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_ExternalZone_AllProtocols_ReturnsIssue()
    {
        // Allow rule targeting external zone with ALL protocols on internet-disabled network should trigger
        var externalZoneId = "external-zone-1";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-external",
                Name = "Allow All External",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all", // All protocols = broad access
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" },
                DestinationZoneId = externalZoneId,
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("INTERNET_BLOCK_BYPASSED");
        issue.Message.Should().Contain("external/internet access");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_ExternalZone_SpecificProtocol_NoIssue()
    {
        // Allow rule targeting external zone with specific protocol (not HTTP ports) should NOT trigger
        var externalZoneId = "external-zone-1";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-external-tcp",
                Name = "Allow TCP External",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp", // Specific protocol without HTTP ports = narrow
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" },
                DestinationZoneId = externalZoneId,
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        // Not flagged because it's a specific protocol without HTTP/HTTPS ports
        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_DisabledRule_NoIssue()
    {
        // Disabled allow rules should not trigger
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-external-disabled",
                Name = "Allow External (Disabled)",
                Action = "ALLOW",
                Enabled = false, // Disabled
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" },
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_NarrowRule_NoIssue()
    {
        // Narrow allow rules (specific IPs, not HTTP/HTTPS) should not trigger
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-ntp",
                Name = "Allow NTP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "udp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "192.0.2.1" },
                DestinationPort = "123"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_PortRange_ReturnsIssue()
    {
        // Port range including HTTP should trigger
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-web-range",
                Name = "Allow Web Ports",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" },
                DestinationMatchingTarget = "ANY",
                DestinationPort = "80-443"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Message.Should().Contain("HTTP/HTTPS access");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_HttpAppId_ReturnsIssue()
    {
        // Allow rule with HTTP App ID (852190) should trigger
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-http-app",
                Name = "Allow HTTP App",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp_udp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" },
                DestinationMatchingTarget = "ANY",
                AppIds = new List<int> { 852190 } // HTTP app ID
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("INTERNET_BLOCK_BYPASSED");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_WebServicesCategory_ReturnsIssue()
    {
        // Allow rule with Web Services category (13) should trigger
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-web-category",
                Name = "Allow Web Services",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" },
                DestinationMatchingTarget = "APP_CATEGORY",
                AppCategoryIds = new List<int> { 13 } // Web Services category
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("INTERNET_BLOCK_BYPASSED");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_PredefinedRule_NoIssue()
    {
        // Predefined/system rules (like "Allow Return Traffic") should be excluded
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-return",
                Name = "Allow Return Traffic",
                Action = "ALLOW",
                Enabled = true,
                Predefined = true, // System-created rule
                Protocol = "all",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_ReturnOnlyHttpsRule_NoIssue()
    {
        // Parse the live zone-policy shape end to end. User-created return rules
        // cannot create new connections, so they cannot bypass an internet restriction.
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net",
                internetAccessEnabled: false, firewallZoneId: "management-zone")
        };
        var ruleJson = JsonDocument.Parse(@"{
            ""_id"": ""allow-management-return"",
            ""name"": ""Allow Management to Internal Return"",
            ""action"": ""ALLOW"",
            ""enabled"": true,
            ""protocol"": ""all"",
            ""connection_state_type"": ""RESPOND_ONLY"",
            ""connection_states"": [],
            ""source"": {
                ""matching_target"": ""ANY"",
                ""zone_id"": ""management-zone""
            },
            ""destination"": {
                ""matching_target"": ""ANY"",
                ""zone_id"": ""internal-zone""
            }
        }").RootElement;
        var rule = _analyzer.ParseFirewallPolicy(ruleJson)!;

        var issues = _analyzer.CheckInternetDisabledBroadAllow(new List<FirewallRule> { rule }, networks, "external-zone");

        rule.AllowsNewConnections().Should().BeFalse();
        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_LegacyReturnOnlyHttpsRule_NoIssue()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net",
                internetAccessEnabled: false)
        };
        var ruleJson = JsonDocument.Parse(@"{
            ""_id"": ""allow-management-return"",
            ""name"": ""Allow Management HTTPS Return"",
            ""action"": ""accept"",
            ""enabled"": true,
            ""protocol"": ""tcp"",
            ""ruleset"": ""LAN_IN"",
            ""src_network_id"": ""mgmt-net"",
            ""dst_port"": ""443"",
            ""state_new"": false,
            ""state_established"": true,
            ""state_related"": true,
            ""state_invalid"": false
        }").RootElement;
        var rule = new FirewallRuleParser(_parserLoggerMock.Object).ParseFirewallRule(ruleJson)!;

        var issues = _analyzer.CheckInternetDisabledBroadAllow(new List<FirewallRule> { rule }, networks, null);

        rule.AllowsNewConnections().Should().BeFalse();
        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_InternalZoneHttpsAllow_NoIssue()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net",
                internetAccessEnabled: false, firewallZoneId: "management-zone")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-management-internal-https",
                Name = "Allow Management to Internal HTTPS",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                DestinationPort = "443",
                ConnectionStateType = "ALL",
                SourceMatchingTarget = "ANY",
                SourceZoneId = "management-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "internal-zone"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, "external-zone");

        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_ExternalZoneCustomWithNew_ReturnsIssue()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net",
                internetAccessEnabled: false, firewallZoneId: "management-zone")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-management-external-https",
                Name = "Allow Management to External HTTPS",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                DestinationPort = "443",
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "NEW", "ESTABLISHED" },
                SourceMatchingTarget = "ANY",
                SourceZoneId = "management-zone",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "external-zone"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, "external-zone");

        issues.Should().ContainSingle(issue => issue.Type == IssueTypes.InternetBlockBypassed);
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_SpecificDomains_NoIssue()
    {
        // Rules with specific WebDomains (like UniFi cloud access) should NOT trigger
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-unifi",
                Name = "Allow UniFi Access",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-net" },
                DestinationMatchingTarget = "WEB",
                WebDomains = new List<string> { "ui.com", "unifi.ui.com" }
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_DomainGroupBackedManagementHttps_NoIssue()
    {
        const string managementZoneId = "management-zone";
        const string externalZoneId = "external-zone";
        var domainGroup = new UniFiFirewallGroup
        {
            Id = "group-unifi-cloud",
            Name = "UniFi Cloud and AFC Domains",
            GroupType = "domain-group",
            GroupMembers = new List<string> { "ui.com", "afcapi.qcs.qualcomm.com" }
        };
        _analyzer.SetFirewallGroups(new[] { domainGroup });
        var policies = JsonDocument.Parse(@"[{
            ""_id"": ""allow-management-ui"",
            ""name"": ""Allow Management to External UI/AFC HTTPS"",
            ""enabled"": true,
            ""action"": ""ALLOW"",
            ""protocol"": ""tcp"",
            ""source"": {
                ""zone_id"": ""management-zone"",
                ""matching_target"": ""ANY""
            },
            ""destination"": {
                ""web_matching_type"": ""CUSTOM"",
                ""web_domains"": [],
                ""web_group_id"": ""group-unifi-cloud"",
                ""zone_id"": ""external-zone"",
                ""matching_target"": ""WEB"",
                ""matching_target_type"": ""OBJECT"",
                ""port_matching_type"": ""SPECIFIC"",
                ""port"": ""443""
            }
        }]").RootElement;
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net",
                internetAccessEnabled: false, firewallZoneId: managementZoneId)
        };

        var rules = _analyzer.ExtractFirewallPolicies(policies);
        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        rules.Should().ContainSingle().Which.WebDomains.Should().BeEquivalentTo(domainGroup.GroupMembers);
        issues.Should().NotContain(issue => issue.Type == "INTERNET_BLOCK_BYPASSED");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_UnresolvedDomainGroup_NoIssue()
    {
        const string externalZoneId = "external-zone";
        var policies = JsonDocument.Parse(@"[{
            ""_id"": ""allow-unresolved-web-object"",
            ""name"": ""Allow unresolved domain object"",
            ""enabled"": true,
            ""action"": ""ALLOW"",
            ""protocol"": ""tcp"",
            ""source"": {
                ""matching_target"": ""NETWORK"",
                ""network_ids"": [""mgmt-net""]
            },
            ""destination"": {
                ""web_domains"": [],
                ""web_group_id"": ""missing-domain-group"",
                ""zone_id"": ""external-zone"",
                ""matching_target"": ""WEB"",
                ""matching_target_type"": ""OBJECT"",
                ""port"": ""443""
            }
        }]").RootElement;
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net", internetAccessEnabled: false)
        };

        var rules = _analyzer.ExtractFirewallPolicies(policies);
        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        rules.Should().ContainSingle().Which.Should().Match<FirewallRule>(rule =>
            rule.DestinationMatchingTarget == "WEB" &&
            rule.HasUnresolvedDestinationDomainGroup);
        issues.Should().NotContain(issue => issue.Type == "INTERNET_BLOCK_BYPASSED");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_EmptyWebTargetWithoutObject_ReturnsIssue()
    {
        const string externalZoneId = "external-zone";
        var policies = JsonDocument.Parse(@"[{
            ""_id"": ""allow-empty-web-target"",
            ""name"": ""Allow empty web target"",
            ""enabled"": true,
            ""action"": ""ALLOW"",
            ""protocol"": ""tcp"",
            ""source"": {
                ""matching_target"": ""NETWORK"",
                ""network_ids"": [""mgmt-net""]
            },
            ""destination"": {
                ""web_domains"": [],
                ""zone_id"": ""external-zone"",
                ""matching_target"": ""WEB"",
                ""port"": ""443""
            }
        }]").RootElement;
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net", internetAccessEnabled: false)
        };

        var rules = _analyzer.ExtractFirewallPolicies(policies);
        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        rules.Should().ContainSingle().Which.HasUnresolvedDestinationDomainGroup.Should().BeFalse();
        issues.Should().ContainSingle(issue => issue.Type == "INTERNET_BLOCK_BYPASSED");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_NtpPort_NoIssue()
    {
        // Rules with NTP port (123) should NOT trigger - it's narrow access
        var externalZoneId = "external-zone-1";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-ntp",
                Name = "NTP Access",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "udp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "mgmt-net" },
                DestinationZoneId = externalZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationPort = "123"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_MatchOppositeNetworks_ExcludesNetwork()
    {
        // Rule with SourceMatchOppositeNetworks=true excludes the listed network
        // If network IS in the list with match_opposite=true, rule does NOT apply to it
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-match-opposite",
                Name = "Allow HTTP Match Opposite",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "sec-net" }, // Security is in the list
                SourceMatchOppositeNetworks = true, // But match opposite means "everyone EXCEPT Security"
                DestinationMatchingTarget = "ANY",
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        // Security should NOT be flagged because the rule excludes it (match opposite)
        // Management SHOULD be flagged because the rule applies to it (not in the exclusion list)
        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Metadata!["network_name"].Should().Be("Management");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_MatchOppositeNetworks_IncludesOtherNetworks()
    {
        // Rule with SourceMatchOppositeNetworks=true applies to networks NOT in the list
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net", internetAccessEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-except-corp",
                Name = "Allow All Except Corp",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net" }, // Corp is excluded
                SourceMatchOppositeNetworks = true, // Match opposite = everyone except corp
                DestinationMatchingTarget = "ANY"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        // Management should be flagged because it's NOT in the exclusion list
        issues.Should().ContainSingle();
        issues.First().Message.Should().Contain("Management");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_PortGroupWithHttp_ReturnsIssue()
    {
        // Test that port groups containing HTTP ports are detected
        // This verifies the full flow: port group -> parsing -> detection
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };

        // Set up port group with HTTP port 80
        var portGroup = new NetworkOptimizer.UniFi.Models.UniFiFirewallGroup
        {
            Id = "http-ports-group",
            Name = "HTTP Ports",
            GroupType = "port-group",
            GroupMembers = new List<string> { "80", "443" }
        };
        _analyzer.SetFirewallGroups(new[] { portGroup });

        // Parse a rule that references the port group
        var ruleJson = System.Text.Json.JsonDocument.Parse(@"{
            ""_id"": ""allow-http-portgroup"",
            ""name"": ""[TEST] Allow HTTP via Port Group"",
            ""action"": ""ALLOW"",
            ""enabled"": true,
            ""protocol"": ""tcp"",
            ""source"": {
                ""matching_target"": ""NETWORK"",
                ""network_ids"": [""sec-net""]
            },
            ""destination"": {
                ""matching_target"": ""ANY"",
                ""port_matching_type"": ""OBJECT"",
                ""port_group_id"": ""http-ports-group"",
                ""zone_id"": ""external-zone""
            }
        }").RootElement;

        var parsedRule = _analyzer.ParseFirewallPolicy(ruleJson);
        parsedRule.Should().NotBeNull();
        parsedRule!.DestinationPort.Should().Be("80,443"); // Verify port group was resolved

        var rules = new List<FirewallRule> { parsedRule };
        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, "external-zone");

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("INTERNET_BLOCK_BYPASSED");
        issue.Message.Should().Contain("HTTP");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_PortGroupNotResolved_StillDetectsExternalZone()
    {
        // Test behavior when port group is NOT resolved (group not loaded)
        // Should still detect broad access via external zone with all protocols
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net", internetAccessEnabled: false)
        };

        // Don't set firewall groups - port group won't be resolved
        _analyzer.SetFirewallGroups(null);

        // Parse a rule that references a non-existent port group
        var ruleJson = System.Text.Json.JsonDocument.Parse(@"{
            ""_id"": ""allow-portgroup-unresolved"",
            ""name"": ""[TEST] Allow via Unresolved Port Group"",
            ""action"": ""ALLOW"",
            ""enabled"": true,
            ""protocol"": ""all"",
            ""source"": {
                ""matching_target"": ""NETWORK"",
                ""network_ids"": [""sec-net""]
            },
            ""destination"": {
                ""matching_target"": ""ANY"",
                ""port_matching_type"": ""OBJECT"",
                ""port_group_id"": ""nonexistent-group"",
                ""zone_id"": ""external-zone""
            }
        }").RootElement;

        var parsedRule = _analyzer.ParseFirewallPolicy(ruleJson);
        parsedRule.Should().NotBeNull();
        parsedRule!.DestinationPort.Should().BeNull(); // Port group not resolved

        var rules = new List<FirewallRule> { parsedRule };

        // With protocol=all and external zone, should still be detected as broad access
        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, "external-zone");

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("INTERNET_BLOCK_BYPASSED");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_SourceCidrCoversNetwork_ReturnsIssue()
    {
        // Rule with IP-based source CIDR that covers the network's subnet should trigger
        var networks = new List<NetworkInfo>
        {
            new NetworkInfo
            {
                Id = "sec-net",
                Name = "Security Cameras",
                Purpose = NetworkPurpose.Security,
                VlanId = 99,
                Subnet = "192.168.99.0/24",
                InternetAccessEnabled = false
            }
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-http-cidr",
                Name = "Allow HTTP from CIDR",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.99.0/24" }, // Covers the Security subnet
                DestinationMatchingTarget = "ANY",
                DestinationPort = "80,443"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        issues.Should().ContainSingle();
        var issue = issues.First();
        issue.Type.Should().Be("INTERNET_BLOCK_BYPASSED");
        issue.Message.Should().Contain("Security Cameras");
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_SourceCidrDoesNotCoverNetwork_NoIssue()
    {
        // Rule with IP-based source CIDR that does NOT cover the network's subnet should NOT trigger
        var networks = new List<NetworkInfo>
        {
            new NetworkInfo
            {
                Id = "sec-net",
                Name = "Security Cameras",
                Purpose = NetworkPurpose.Security,
                VlanId = 99,
                Subnet = "192.168.99.0/24",
                InternetAccessEnabled = false
            }
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-http-cidr",
                Name = "Allow HTTP from Different CIDR",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "192.168.50.0/24" }, // Different subnet
                DestinationMatchingTarget = "ANY",
                DestinationPort = "80,443"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, null);

        // Should NOT be flagged because the CIDR doesn't cover the Security network
        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_InternetBlockedViaFirewall_BroadAllowRule_ReturnsIssue()
    {
        // Network has internetAccessEnabled=true but internet is blocked via firewall rule.
        // A narrow allow rule (port 80) bypasses the firewall-based internet block.
        var externalZoneId = "external-zone";
        var networkZoneId = "internal-zone";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net",
                internetAccessEnabled: true, firewallZoneId: networkZoneId)
        };
        var rules = new List<FirewallRule>
        {
            // Block rule: blocks all internet access for this network's zone
            new FirewallRule
            {
                Id = "block-internet",
                Name = "Block IoT Internet",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 1000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // Allow rule: allows HTTP (port 80) through, bypassing the block
            new FirewallRule
            {
                Id = "allow-http",
                Name = "Allow IoT HTTP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp_udp",
                Index = 999,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        issues.Should().ContainSingle();
        issues.First().Type.Should().Be(IssueTypes.InternetBlockBypassed);
        issues.First().Metadata!["network_name"].Should().Be("Security Cameras");
    }

    // --- Eclipse logic tests ---
    // Setup pattern: a network with internetAccessEnabled=true and firewallZoneId="internal-zone",
    // plus a "block all internet" rule (index=2000) that makes HasEffectiveInternetAccess return false.
    // An allow rule (index=1000) has lower index than the internet block so it isn't eclipsed by it.
    // A "test" block rule (index < allow) tests whether specific block types eclipse the allow.
    // Index ordering: test block (998) < allow (1000) < internet block (2000).

    [Fact]
    public void CheckInternetDisabledBroadAllow_WebBlockRule_DoesNotEclipsePortAllow_ReturnsIssue()
    {
        // A WEB-target block rule (like "Block Scam Domains") should NOT eclipse
        // a port-based allow rule, because WEB blocks target specific domain categories,
        // not arbitrary port/protocol traffic.
        var externalZoneId = "external-zone";
        var networkZoneId = "internal-zone";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net",
                internetAccessEnabled: true, firewallZoneId: networkZoneId)
        };
        var rules = new List<FirewallRule>
        {
            // Internet block (makes HasEffectiveInternetAccess return false)
            new FirewallRule
            {
                Id = "block-internet",
                Name = "Block IoT Internet",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 2000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // WEB domain block (like "Block Scam Domains") - should NOT eclipse port-based allow
            new FirewallRule
            {
                Id = "block-scam-domains",
                Name = "Block Scam Domains",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 998,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "WEB",
                DestinationZoneId = externalZoneId
            },
            // Allow rule: port 80 to external zone
            new FirewallRule
            {
                Id = "allow-http",
                Name = "Allow HTTP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp_udp",
                Index = 1000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        // WEB block doesn't eclipse port-based allow, so the allow rule should be flagged
        issues.Should().ContainSingle();
        issues.First().Type.Should().Be(IssueTypes.InternetBlockBypassed);
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_PortSpecificBlock_DoesNotEclipse_ReturnsIssue()
    {
        // A block rule for port 53 (DNS) should NOT eclipse an allow rule for port 80 (HTTP).
        // Port-specific blocks only cover their own ports.
        var externalZoneId = "external-zone";
        var networkZoneId = "internal-zone";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net",
                internetAccessEnabled: true, firewallZoneId: networkZoneId)
        };
        var rules = new List<FirewallRule>
        {
            // Internet block
            new FirewallRule
            {
                Id = "block-internet",
                Name = "Block IoT Internet",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 2000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // DNS block (port 53) - should NOT eclipse HTTP allow (port 80)
            new FirewallRule
            {
                Id = "block-dns",
                Name = "Block DNS",
                Action = "DROP",
                Enabled = true,
                Protocol = "tcp_udp",
                Index = 998,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                DestinationPort = "53"
            },
            // Allow rule: port 80 to external zone
            new FirewallRule
            {
                Id = "allow-http",
                Name = "Allow HTTP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp_udp",
                Index = 1000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        // Port 53 block doesn't eclipse port 80 allow
        issues.Should().ContainSingle();
        issues.First().Type.Should().Be(IssueTypes.InternetBlockBypassed);
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_IpSpecificBlock_DoesNotEclipse_ReturnsIssue()
    {
        // A block rule targeting specific IPs (destTarget=IP) should NOT eclipse
        // a broad allow rule (destTarget=ANY), because it only blocks specific destinations.
        var externalZoneId = "external-zone";
        var networkZoneId = "internal-zone";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net",
                internetAccessEnabled: true, firewallZoneId: networkZoneId)
        };
        var rules = new List<FirewallRule>
        {
            // Internet block
            new FirewallRule
            {
                Id = "block-internet",
                Name = "Block IoT Internet",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 2000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // IP-specific block - should NOT eclipse broad allow
            new FirewallRule
            {
                Id = "block-specific-ip",
                Name = "Block Specific IPs",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 998,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "IP",
                DestinationZoneId = externalZoneId,
                DestinationIps = new List<string> { "10.0.0.0/8" }
            },
            // Allow rule: port 80 to external zone
            new FirewallRule
            {
                Id = "allow-http",
                Name = "Allow HTTP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp_udp",
                Index = 1000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        // IP-specific block doesn't eclipse broad allow
        issues.Should().ContainSingle();
        issues.First().Type.Should().Be(IssueTypes.InternetBlockBypassed);
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_FullInternetBlock_Eclipses_NoIssue()
    {
        // A full internet block (protocol=all, no port, destTarget=ANY, destZone=external)
        // with lower index than the allow rule DOES eclipse it.
        var externalZoneId = "external-zone";
        var networkZoneId = "internal-zone";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net",
                internetAccessEnabled: true, firewallZoneId: networkZoneId)
        };
        var rules = new List<FirewallRule>
        {
            // Internet block (makes HasEffectiveInternetAccess return false)
            new FirewallRule
            {
                Id = "block-internet",
                Name = "Block IoT Internet",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 2000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // Another full internet block with lower index than the allow - DOES eclipse
            new FirewallRule
            {
                Id = "block-internet-2",
                Name = "Block All Internet 2",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 998,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // Allow rule: port 80 to external zone
            new FirewallRule
            {
                Id = "allow-http",
                Name = "Allow HTTP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp_udp",
                Index = 1000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        // The full block at index 998 eclipses the allow at index 1000, so no issue
        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_TcpBlockDoesNotEclipseTcpUdpAllow_ReturnsIssue()
    {
        // A TCP-only block should NOT eclipse a tcp_udp allow, because the block
        // doesn't cover the UDP portion of the allow rule.
        var externalZoneId = "external-zone";
        var networkZoneId = "internal-zone";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net",
                internetAccessEnabled: true, firewallZoneId: networkZoneId)
        };
        var rules = new List<FirewallRule>
        {
            // Internet block
            new FirewallRule
            {
                Id = "block-internet",
                Name = "Block IoT Internet",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 2000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // TCP-only block - doesn't cover UDP portion
            new FirewallRule
            {
                Id = "block-tcp",
                Name = "Block TCP",
                Action = "DROP",
                Enabled = true,
                Protocol = "tcp",
                Index = 998,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // Allow rule: tcp_udp port 80 to external zone
            new FirewallRule
            {
                Id = "allow-http",
                Name = "Allow HTTP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp_udp",
                Index = 1000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        // TCP block doesn't cover UDP portion of tcp_udp allow
        issues.Should().ContainSingle();
        issues.First().Type.Should().Be(IssueTypes.InternetBlockBypassed);
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_TcpUdpBlockEclipsesTcpAllow_NoIssue()
    {
        // A tcp_udp block covers TCP, so it eclipses a TCP-only allow rule.
        var externalZoneId = "external-zone";
        var networkZoneId = "internal-zone";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net",
                internetAccessEnabled: true, firewallZoneId: networkZoneId)
        };
        var rules = new List<FirewallRule>
        {
            // Internet block
            new FirewallRule
            {
                Id = "block-internet",
                Name = "Block IoT Internet",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 2000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // tcp_udp block - covers both TCP and UDP
            new FirewallRule
            {
                Id = "block-tcpudp",
                Name = "Block TCP/UDP",
                Action = "DROP",
                Enabled = true,
                Protocol = "tcp_udp",
                Index = 998,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // Allow rule: TCP-only port 80 to external zone
            new FirewallRule
            {
                Id = "allow-http-tcp",
                Name = "Allow HTTP TCP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                Index = 1000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        // tcp_udp block covers TCP, so the TCP allow is eclipsed
        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_AllProtocolBlockEclipsesTcpAllow_NoIssue()
    {
        // A protocol=all block covers everything, so it eclipses a TCP-only allow rule.
        var externalZoneId = "external-zone";
        var networkZoneId = "internal-zone";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net",
                internetAccessEnabled: true, firewallZoneId: networkZoneId)
        };
        var rules = new List<FirewallRule>
        {
            // Internet block
            new FirewallRule
            {
                Id = "block-internet",
                Name = "Block IoT Internet",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 2000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // all-protocol block
            new FirewallRule
            {
                Id = "block-all-proto",
                Name = "Block All Protocols",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 998,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // Allow rule: TCP port 80 to external zone
            new FirewallRule
            {
                Id = "allow-http-tcp",
                Name = "Allow HTTP TCP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                Index = 1000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        // protocol=all covers tcp, so the TCP allow is eclipsed
        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_BlockInternalZone_DoesNotEclipseExternalAllow_ReturnsIssue()
    {
        // A block rule targeting the internal zone should NOT eclipse an allow rule
        // targeting the external zone, since they affect different zones.
        var externalZoneId = "external-zone";
        var networkZoneId = "internal-zone";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net",
                internetAccessEnabled: true, firewallZoneId: networkZoneId)
        };
        var rules = new List<FirewallRule>
        {
            // Internet block
            new FirewallRule
            {
                Id = "block-internet",
                Name = "Block IoT Internet",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 2000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // Block targeting internal zone (NOT external) - should NOT eclipse external allow
            new FirewallRule
            {
                Id = "block-internal",
                Name = "Block Internal Zone",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 998,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = networkZoneId // Internal zone, NOT external
            },
            // Allow rule: port 80 to EXTERNAL zone
            new FirewallRule
            {
                Id = "allow-http",
                Name = "Allow HTTP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp_udp",
                Index = 1000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        // Internal-zone block doesn't eclipse external-zone allow
        issues.Should().ContainSingle();
        issues.First().Type.Should().Be(IssueTypes.InternetBlockBypassed);
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_BlockNoZone_Eclipses_NoIssue()
    {
        // A block rule with no zone (null DestinationZoneId) applies everywhere,
        // so it DOES eclipse the allow rule.
        var externalZoneId = "external-zone";
        var networkZoneId = "internal-zone";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net",
                internetAccessEnabled: true, firewallZoneId: networkZoneId)
        };
        var rules = new List<FirewallRule>
        {
            // Internet block
            new FirewallRule
            {
                Id = "block-internet",
                Name = "Block IoT Internet",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 2000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // Block with no zone - applies everywhere
            new FirewallRule
            {
                Id = "block-no-zone",
                Name = "Block All No Zone",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 998,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY"
                // No DestinationZoneId - applies everywhere
            },
            // Allow rule: port 80 to external zone
            new FirewallRule
            {
                Id = "allow-http",
                Name = "Allow HTTP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp_udp",
                Index = 1000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        // No-zone block applies everywhere, so it eclipses the allow rule
        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInternetDisabledBroadAllow_MatchOppositeProtocol_TcpExcluded_DoesNotEclipseTcpAllow_ReturnsIssue()
    {
        // A block rule with protocol=tcp and MatchOppositeProtocol=true blocks everything
        // EXCEPT TCP. So a TCP allow rule is NOT eclipsed by it.
        var externalZoneId = "external-zone";
        var networkZoneId = "internal-zone";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Security Cameras", NetworkPurpose.Security, id: "sec-net",
                internetAccessEnabled: true, firewallZoneId: networkZoneId)
        };
        var rules = new List<FirewallRule>
        {
            // Internet block
            new FirewallRule
            {
                Id = "block-internet",
                Name = "Block IoT Internet",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                Index = 2000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // Block with MatchOppositeProtocol: protocol=tcp + match_opposite = blocks everything EXCEPT TCP
            new FirewallRule
            {
                Id = "block-except-tcp",
                Name = "Block Except TCP",
                Action = "DROP",
                Enabled = true,
                Protocol = "tcp",
                MatchOppositeProtocol = true, // Blocks everything EXCEPT TCP
                Index = 998,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId
            },
            // Allow rule: TCP port 80 to external zone
            new FirewallRule
            {
                Id = "allow-http-tcp",
                Name = "Allow HTTP TCP",
                Action = "ALLOW",
                Enabled = true,
                Protocol = "tcp",
                Index = 1000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = networkZoneId,
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = externalZoneId,
                DestinationPort = "80"
            }
        };

        var issues = _analyzer.CheckInternetDisabledBroadAllow(rules, networks, externalZoneId);

        // The block excludes TCP, so the TCP allow is NOT eclipsed
        issues.Should().ContainSingle();
        issues.First().Type.Should().Be(IssueTypes.InternetBlockBypassed);
    }

    #endregion

    #region AnalyzeFirewallRules Tests

    [Fact]
    public void AnalyzeFirewallRules_EmptyInput_ReturnsNoIssues()
    {
        var rules = new List<FirewallRule>();
        var networks = new List<NetworkInfo>();

        var issues = _analyzer.AnalyzeFirewallRules(rules, networks);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeFirewallRules_CombinesAllChecks()
    {
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net"),
            CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net", networkIsolationEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            // This should trigger PERMISSIVE_RULE
            CreateFirewallRule("Allow All", action: "accept", sourceType: "any", destType: "any", protocol: "all"),
            // This should trigger ORPHANED_RULE
            CreateFirewallRule("Allow Deleted", sourceType: "network", source: "deleted-net")
        };

        var issues = _analyzer.AnalyzeFirewallRules(rules, networks);

        // Should have PERMISSIVE_RULE, ORPHANED_RULE, and MISSING_ISOLATION
        issues.Should().Contain(i => i.Type == "PERMISSIVE_RULE");
        issues.Should().Contain(i => i.Type == "ORPHANED_RULE");
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION");
    }

    #endregion

    #region Source Network Match Opposite Tests

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_MatchOppositeNetworks_ExcludesSpecifiedNetwork()
    {
        // Arrange - Rule applies to all networks EXCEPT the one specified
        var mgmtNetworkId = "mgmt-network-123";
        var otherNetworkId = "other-network-456";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false),
            CreateNetwork("Other", NetworkPurpose.Corporate, id: otherNetworkId)
        };

        // Rule with Match Opposite: applies to all networks EXCEPT "other-network-456"
        // This means it SHOULD apply to mgmtNetworkId
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "rule-1",
                Name = "Allow UniFi Access (Match Opposite)",
                Action = "allow",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { otherNetworkId }, // Excludes other, so applies to mgmt
                SourceMatchOppositeNetworks = true,
                WebDomains = new List<string> { "ui.com" }
            },
            new FirewallRule
            {
                Id = "rule-2",
                Name = "Allow AFC (Match Opposite)",
                Action = "allow",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { otherNetworkId },
                SourceMatchOppositeNetworks = true,
                WebDomains = new List<string> { "qcs.qualcomm.com" }
            },
            new FirewallRule
            {
                Id = "rule-3",
                Name = "Allow NTP (Match Opposite)",
                Action = "allow",
                Enabled = true,
                Protocol = "udp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { otherNetworkId },
                SourceMatchOppositeNetworks = true,
                DestinationPort = "123"
            },
            new FirewallRule
            {
                Id = "rule-4",
                Name = "Allow FW Download (Match Opposite)",
                Action = "allow",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { otherNetworkId },
                SourceMatchOppositeNetworks = true,
                WebDomains = new List<string> { "ubnt.com" }
            }
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert - All rules should match management network via Match Opposite
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_MatchOppositeNetworks_ExcludesMgmtNetwork_NoMatch()
    {
        // Arrange - Rule applies to all networks EXCEPT the management network
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };

        // Rule with Match Opposite: excludes mgmt network, so it does NOT apply to mgmt
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "rule-1",
                Name = "Allow UniFi Access (Excludes Mgmt)",
                Action = "allow",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetworkId }, // Excludes mgmt, so does NOT apply to mgmt
                SourceMatchOppositeNetworks = true,
                WebDomains = new List<string> { "ui.com" }
            }
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert - Rule excludes mgmt network, so all 4 issues should be present
        issues.Should().HaveCount(4);
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_UNIFI_ACCESS");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_FIRMWARE_DOWNLOAD");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_AFC_ACCESS");
        issues.Should().Contain(i => i.Type == "MGMT_MISSING_NTP_ACCESS");
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_NormalNetworkMatch_OnlyAppliesToSpecified()
    {
        // Arrange - Rule applies ONLY to specified networks (normal mode, not match opposite)
        var mgmtNetworkId = "mgmt-network-123";
        var otherNetworkId = "other-network-456";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false),
            CreateNetwork("Other", NetworkPurpose.Corporate, id: otherNetworkId)
        };

        // Rule with normal matching: applies ONLY to "other-network-456", NOT to mgmt
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "rule-1",
                Name = "Allow UniFi Access (Other Only)",
                Action = "allow",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { otherNetworkId }, // Only applies to other, not mgmt
                SourceMatchOppositeNetworks = false, // Normal mode
                WebDomains = new List<string> { "ui.com" }
            }
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert - Rule doesn't apply to mgmt, so all 4 issues should be present
        issues.Should().HaveCount(4);
    }

    [Fact]
    public void CheckInterVlanIsolation_MatchOppositeSource_BlocksAllExceptSpecified()
    {
        // Arrange - Block rule with Match Opposite source
        var iotNetworkId = "iot-net-id";
        var corpNetworkId = "corp-net-id";
        var guestNetworkId = "guest-net-id";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: iotNetworkId, networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: corpNetworkId),
            CreateNetwork("Guest", NetworkPurpose.Guest, id: guestNetworkId, networkIsolationEnabled: false)
        };

        // Block rule: from all networks EXCEPT guest, to corporate
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-to-corp",
                Name = "Block to Corp (except Guest)",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { guestNetworkId }, // Excludes guest
                SourceMatchOppositeNetworks = true,
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { corpNetworkId }
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // IoT to Corporate should be covered (Match Opposite excludes Guest, so includes IoT)
        // Guest to Corporate should NOT be covered (Guest is excluded from the rule)
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("Guest"));
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("IoT") && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void CheckInterVlanIsolation_MatchOppositeDestination_BlocksToAllExceptSpecified()
    {
        // Arrange - Block rule with Match Opposite destination
        var iotNetworkId = "iot-net-id";
        var corpNetworkId = "corp-net-id";
        var mgmtNetworkId = "mgmt-net-id";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: iotNetworkId, networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: corpNetworkId),
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: false)
        };

        // Block rule: from IoT to all networks EXCEPT corporate
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-from-iot",
                Name = "Block from IoT (except to Corp)",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { iotNetworkId },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { corpNetworkId }, // Excludes corp
                DestinationMatchOppositeNetworks = true
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // IoT to Management should be covered (Match Opposite excludes Corp, so includes Mgmt)
        // IoT to Corporate should NOT be covered (Corp is excluded from the block rule)
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("IoT") && i.Message.Contains("Corporate"));
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("IoT") && i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_BothMatchOpposite_ComplexScenario()
    {
        // Arrange - Block rule with both source and destination Match Opposite
        var iotNetworkId = "iot-net-id";
        var corpNetworkId = "corp-net-id";
        var guestNetworkId = "guest-net-id";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: iotNetworkId, networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: corpNetworkId),
            CreateNetwork("Guest", NetworkPurpose.Guest, id: guestNetworkId, networkIsolationEnabled: false)
        };

        // Block rule: from all EXCEPT IoT, to all EXCEPT Guest
        // This blocks: Corp→Corp, Corp→IoT, Guest→Corp, Guest→IoT
        // This does NOT block: IoT→Corp, IoT→Guest (IoT excluded from source)
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "complex-block",
                Name = "Complex Block Rule",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { iotNetworkId }, // Excludes IoT
                SourceMatchOppositeNetworks = true,
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { guestNetworkId }, // Excludes Guest
                DestinationMatchOppositeNetworks = true
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // IoT → Corporate should be flagged (IoT is excluded from the rule's source)
        // Note: Each direction must be explicitly blocked; a reverse rule is not sufficient
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("IoT") && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void CheckInterVlanIsolation_MatchOpposite_ExcludesBothDirections_FlagsMissing()
    {
        // Arrange - Rule that excludes IoT from BOTH source AND destination
        // This means no traffic involving IoT is blocked at all
        var iotNetworkId = "iot-net-id";
        var corpNetworkId = "corp-net-id";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: iotNetworkId, networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: corpNetworkId)
        };

        // Rule excludes IoT from both source and destination
        // So neither IoT->Corp nor Corp->IoT is blocked
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-except-iot",
                Name = "Block (except IoT)",
                Action = "DROP",
                Enabled = true,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { iotNetworkId }, // Excludes IoT from source
                SourceMatchOppositeNetworks = true,
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { iotNetworkId }, // Excludes IoT from destination
                DestinationMatchOppositeNetworks = true
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // IoT<->Corporate has NEITHER direction blocked (IoT excluded from both source and dest)
        issues.Should().Contain(i => i.Type == "MISSING_ISOLATION" && i.Message.Contains("IoT") && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_AnySourceMatchingTarget_AppliesToAllNetworks()
    {
        // Arrange - Rule with ANY source should apply to all networks
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };

        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "rule-1",
                Name = "Allow UniFi Access (Any Source)",
                Action = "allow",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "ANY", // Matches all sources
                WebDomains = new List<string> { "ui.com" }
            },
            new FirewallRule
            {
                Id = "rule-2",
                Name = "Allow AFC (Any Source)",
                Action = "allow",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "ANY",
                WebDomains = new List<string> { "qcs.qualcomm.com" }
            },
            new FirewallRule
            {
                Id = "rule-3",
                Name = "Allow NTP (Any Source)",
                Action = "allow",
                Enabled = true,
                Protocol = "udp",
                SourceMatchingTarget = "ANY",
                DestinationPort = "123"
            },
            new FirewallRule
            {
                Id = "rule-4",
                Name = "Allow FW Download (Any Source)",
                Action = "allow",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "ANY",
                WebDomains = new List<string> { "ubnt.com" }
            }
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert - ANY source should match management network
        issues.Should().BeEmpty();
    }

    [Fact]
    public void AnalyzeManagementNetworkFirewallAccess_IpSourceMatchingTarget_DoesNotMatchByNetworkId()
    {
        // Arrange - Rule with IP source should NOT match by network ID
        var mgmtNetworkId = "mgmt-network-123";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Management", NetworkPurpose.Management, id: mgmtNetworkId, networkIsolationEnabled: true, internetAccessEnabled: false)
        };

        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "rule-1",
                Name = "Allow UniFi Access (IP Source)",
                Action = "allow",
                Enabled = true,
                Protocol = "tcp",
                SourceMatchingTarget = "IP", // IP type, not NETWORK
                SourceIps = new List<string> { "192.168.1.0/24" },
                WebDomains = new List<string> { "ui.com" }
            }
        };

        // Act
        var issues = _analyzer.AnalyzeManagementNetworkFirewallAccess(rules, networks);

        // Assert - IP source type should not match by network ID
        issues.Should().HaveCount(4);
    }

    #endregion

    #region DetectNetworkIsolationExceptions Tests

    [Fact]
    public void DetectNetworkIsolationExceptions_NoIsolatedNetworks_ReturnsNoIssues()
    {
        // Arrange - No networks have isolation enabled
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, networkIsolationEnabled: false),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, networkIsolationEnabled: false)
        };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow IoT to Corp", action: "allow",
                sourceNetworkIds: new List<string> { networks[0].Id })
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_NoPredefinedIsolatedNetworksRule_ReturnsNoIssues()
    {
        // Arrange - Network has isolation enabled but no predefined rule exists
        var iotNetwork = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-123", networkIsolationEnabled: true);
        var networks = new List<NetworkInfo> { iotNetwork };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow IoT Access", action: "allow",
                sourceNetworkIds: new List<string> { iotNetwork.Id })
            // No predefined "Isolated Networks" rule
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_UserAllowRuleFromIsolatedNetwork_ReturnsIssue()
    {
        // Arrange - IoT network has isolation enabled, user created an allow rule FROM it
        var iotNetwork = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-123", networkIsolationEnabled: true);
        var networks = new List<NetworkInfo> { iotNetwork };
        var rules = new List<FirewallRule>
        {
            // User-created allow rule from isolated network
            CreateFirewallRule("Allow IoT to Printer", action: "allow",
                sourceNetworkIds: new List<string> { iotNetwork.Id }),
            // Predefined "Isolated Networks" rule
            CreatePredefinedIsolatedNetworksRule(iotNetwork.Id)
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks);

        // Assert
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be(IssueTypes.NetworkIsolationException);
        issues[0].Severity.Should().Be(AuditSeverity.Informational);
        issues[0].Description.Should().Be("IoT ->");
        issues[0].Message.Should().Contain("Allow IoT to Printer");
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_UserAllowRuleToIsolatedNetwork_ReturnsNoIssue()
    {
        // Arrange - Security network has isolation enabled, user created an allow rule TO it
        // Traffic TO isolated networks is implicitly allowed (predefined rules only block FROM isolated networks)
        var securityNetwork = CreateNetwork("Security", NetworkPurpose.Security, id: "sec-123", networkIsolationEnabled: true);
        var corpNetwork = CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-123", networkIsolationEnabled: false);
        var networks = new List<NetworkInfo> { securityNetwork, corpNetwork };
        var rules = new List<FirewallRule>
        {
            // User-created allow rule to isolated network (source is NOT isolated)
            CreateFirewallRuleWithDestination("Allow to Cameras", action: "allow",
                sourceNetworkIds: new List<string> { corpNetwork.Id },
                destNetworkIds: new List<string> { securityNetwork.Id }),
            // Predefined "Isolated Networks" rule
            CreatePredefinedIsolatedNetworksRule(securityNetwork.Id)
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks);

        // Assert - No issue because source (Corporate) is not isolated
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_UserAllowRuleBetweenIsolatedNetworks_ReturnsIssue()
    {
        // Arrange - Both IoT and Security have isolation, allow rule between them
        // Only the SOURCE network (IoT) matters for isolation exceptions
        var iotNetwork = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-123", networkIsolationEnabled: true);
        var securityNetwork = CreateNetwork("Security", NetworkPurpose.Security, id: "sec-123", networkIsolationEnabled: true);
        var networks = new List<NetworkInfo> { iotNetwork, securityNetwork };
        var rules = new List<FirewallRule>
        {
            // User-created allow rule between isolated networks
            CreateFirewallRuleWithDestination("Allow IoT to Cameras", action: "allow",
                sourceNetworkIds: new List<string> { iotNetwork.Id },
                destNetworkIds: new List<string> { securityNetwork.Id }),
            // Predefined rules for both networks
            CreatePredefinedIsolatedNetworksRule(iotNetwork.Id),
            CreatePredefinedIsolatedNetworksRule(securityNetwork.Id)
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks);

        // Assert - Only source (IoT) is flagged, not destination
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be(IssueTypes.NetworkIsolationException);
        issues[0].Description.Should().Be("IoT -> Security");
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_PredefinedAllowRule_IsIgnored()
    {
        // Arrange - Predefined allow rule should not be flagged
        var iotNetwork = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-123", networkIsolationEnabled: true);
        var networks = new List<NetworkInfo> { iotNetwork };
        var rules = new List<FirewallRule>
        {
            // Predefined allow rule (system-generated) - should be ignored
            CreateFirewallRule("Allow Return Traffic", action: "allow",
                sourceNetworkIds: new List<string> { iotNetwork.Id },
                predefined: true),
            // Predefined "Isolated Networks" rule
            CreatePredefinedIsolatedNetworksRule(iotNetwork.Id)
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_DisabledUserAllowRule_IsIgnored()
    {
        // Arrange - Disabled allow rule should not be flagged
        var iotNetwork = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-123", networkIsolationEnabled: true);
        var networks = new List<NetworkInfo> { iotNetwork };
        var rules = new List<FirewallRule>
        {
            // Disabled allow rule
            CreateFirewallRule("Allow IoT Access", action: "allow",
                sourceNetworkIds: new List<string> { iotNetwork.Id },
                enabled: false),
            // Predefined "Isolated Networks" rule
            CreatePredefinedIsolatedNetworksRule(iotNetwork.Id)
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_ManagementNetwork_HasCorrectPurposeSuffix()
    {
        // Arrange - Management network exception should have (Management) suffix
        var mgmtNetwork = CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-123", networkIsolationEnabled: true);
        var networks = new List<NetworkInfo> { mgmtNetwork };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow SSH to MGMT", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetwork.Id }),
            CreatePredefinedIsolatedNetworksRule(mgmtNetwork.Id)
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks);

        // Assert
        issues.Should().HaveCount(1);
        issues[0].Description.Should().Be("Management ->");
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_ManagementNtpRule_IsExcluded()
    {
        // Arrange - NTP access rule from management network should NOT be flagged
        var mgmtNetwork = CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-123", networkIsolationEnabled: true);
        var networks = new List<NetworkInfo> { mgmtNetwork };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRuleWithPort("Allow NTP", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetwork.Id },
                destPort: "123", protocol: "udp"),
            CreatePredefinedIsolatedNetworksRule(mgmtNetwork.Id)
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks);

        // Assert - NTP rule should be excluded
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_ManagementUniFiRule_IsExcluded()
    {
        // Arrange - UniFi access rule from management network should NOT be flagged
        var mgmtNetwork = CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-123", networkIsolationEnabled: true);
        var networks = new List<NetworkInfo> { mgmtNetwork };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow UniFi", action: "allow",
                sourceNetworkIds: new List<string> { mgmtNetwork.Id },
                webDomains: new List<string> { "ui.com" }),
            CreatePredefinedIsolatedNetworksRule(mgmtNetwork.Id)
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks);

        // Assert - UniFi rule should be excluded
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_MultipleAllowRules_ReturnsMultipleIssues()
    {
        // Arrange - Multiple allow rules creating exceptions
        var iotNetwork = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-123", networkIsolationEnabled: true);
        var networks = new List<NetworkInfo> { iotNetwork };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Allow IoT to Printer", action: "allow",
                sourceNetworkIds: new List<string> { iotNetwork.Id }, index: 1),
            CreateFirewallRule("Allow IoT HTTP", action: "allow",
                sourceNetworkIds: new List<string> { iotNetwork.Id }, index: 2),
            CreatePredefinedIsolatedNetworksRule(iotNetwork.Id)
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks);

        // Assert
        issues.Should().HaveCount(2);
        issues.Should().AllSatisfy(i => i.Type.Should().Be(IssueTypes.NetworkIsolationException));
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_BlockRule_IsIgnored()
    {
        // Arrange - Block rules should not be flagged as exceptions
        var iotNetwork = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-123", networkIsolationEnabled: true);
        var networks = new List<NetworkInfo> { iotNetwork };
        var rules = new List<FirewallRule>
        {
            CreateFirewallRule("Block IoT External", action: "block",
                sourceNetworkIds: new List<string> { iotNetwork.Id }),
            CreatePredefinedIsolatedNetworksRule(iotNetwork.Id)
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_SourceCidrCoversIsolatedNetwork_ReturnsIssue()
    {
        // Arrange - Rule uses CIDR source that covers an isolated network's subnet
        var iotNetwork = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-123", vlanId: 99, networkIsolationEnabled: true);
        // Network has subnet 192.168.99.0/24 (from CreateNetwork helper)
        var networks = new List<NetworkInfo> { iotNetwork };
        var rules = new List<FirewallRule>
        {
            // Rule with IP-based source that matches the IoT subnet
            CreateFirewallRuleWithSourceCidr("Allow IoT Subnet", action: "allow",
                sourceCidrs: new List<string> { "192.168.99.0/24" }),
            CreatePredefinedIsolatedNetworksRule(iotNetwork.Id)
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks);

        // Assert
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be(IssueTypes.NetworkIsolationException);
        issues[0].Description.Should().Be("IoT ->");
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_SourceCidrDoesNotCoverIsolatedNetwork_ReturnsNoIssue()
    {
        // Arrange - Rule uses CIDR source that does NOT cover the isolated network's subnet
        var iotNetwork = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-123", vlanId: 99, networkIsolationEnabled: true);
        // Network has subnet 192.168.99.0/24, rule covers different subnet
        var networks = new List<NetworkInfo> { iotNetwork };
        var rules = new List<FirewallRule>
        {
            // Rule with IP-based source for different subnet
            CreateFirewallRuleWithSourceCidr("Allow Other Subnet", action: "allow",
                sourceCidrs: new List<string> { "192.168.50.0/24" }),
            CreatePredefinedIsolatedNetworksRule(iotNetwork.Id)
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks);

        // Assert
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_ExternalDestinationRule_ReturnsNoIssue()
    {
        // Arrange - rule allows traffic from isolated network to EXTERNAL zone (internet)
        // This is NOT an isolation exception because "Isolated Networks" rules block inter-VLAN traffic, not internet
        var mgmtNetwork = new NetworkInfo
        {
            Id = "mgmt-1",
            Name = "Management",
            VlanId = 99,
            Subnet = "192.168.99.0/24",
            NetworkIsolationEnabled = true,
            Purpose = NetworkPurpose.Management
        };
        var networks = new List<NetworkInfo> { mgmtNetwork };

        var externalZoneId = "external-zone-1";
        var rules = new List<FirewallRule>
        {
            // Rule allowing Management network to access internet (HTTP/HTTPS)
            new FirewallRule
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Allow Management HTTP",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetwork.Id },
                DestinationZoneId = externalZoneId, // Targets external/internet zone
                DestinationMatchingTarget = "ANY"
            },
            CreatePredefinedIsolatedNetworksRule(mgmtNetwork.Id)
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks, externalZoneId);

        // Assert - no issue because it's external access, not inter-VLAN
        issues.Should().BeEmpty();
    }

    [Fact]
    public void DetectNetworkIsolationExceptions_InternalDestinationRule_ReturnsIssue()
    {
        // Arrange - rule allows traffic from isolated network to INTERNAL network (another VLAN)
        // This IS an isolation exception
        var mgmtNetwork = new NetworkInfo
        {
            Id = "mgmt-1",
            Name = "Management",
            VlanId = 99,
            Subnet = "192.168.99.0/24",
            NetworkIsolationEnabled = true,
            Purpose = NetworkPurpose.Management
        };
        var homeNetwork = new NetworkInfo
        {
            Id = "home-1",
            Name = "Home",
            VlanId = 1,
            Subnet = "192.168.1.0/24",
            NetworkIsolationEnabled = false,
            Purpose = NetworkPurpose.Home
        };
        var networks = new List<NetworkInfo> { mgmtNetwork, homeNetwork };

        var externalZoneId = "external-zone-1";
        var internalZoneId = "internal-zone-1";
        var rules = new List<FirewallRule>
        {
            // Rule allowing Management network to access Home network (inter-VLAN)
            new FirewallRule
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Allow Management to Home",
                Action = "allow",
                Enabled = true,
                Index = 1,
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { mgmtNetwork.Id },
                DestinationZoneId = internalZoneId, // Internal zone, not external
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { homeNetwork.Id }
            },
            CreatePredefinedIsolatedNetworksRule(mgmtNetwork.Id)
        };

        // Act
        var issues = _analyzer.DetectNetworkIsolationExceptions(rules, networks, externalZoneId);

        // Assert - issue because it's inter-VLAN access
        issues.Should().HaveCount(1);
        issues[0].Type.Should().Be(IssueTypes.NetworkIsolationException);
    }

    private static FirewallRule CreateFirewallRuleWithSourceCidr(
        string name,
        string action = "allow",
        List<string>? sourceCidrs = null,
        bool enabled = true)
    {
        return new FirewallRule
        {
            Id = Guid.NewGuid().ToString(),
            Name = name,
            Action = action,
            Enabled = enabled,
            Index = 1,
            SourceMatchingTarget = "IP",
            SourceIps = sourceCidrs
        };
    }

    private static FirewallRule CreateFirewallRuleWithPort(
        string name,
        string action = "allow",
        List<string>? sourceNetworkIds = null,
        string? destPort = null,
        string? protocol = null,
        bool enabled = true)
    {
        return new FirewallRule
        {
            Id = Guid.NewGuid().ToString(),
            Name = name,
            Action = action,
            Enabled = enabled,
            Index = 1,
            SourceNetworkIds = sourceNetworkIds,
            SourceMatchingTarget = sourceNetworkIds?.Any() == true ? "NETWORK" : null,
            DestinationPort = destPort,
            Protocol = protocol
        };
    }

    private static FirewallRule CreatePredefinedIsolatedNetworksRule(string originNetworkId)
    {
        return new FirewallRule
        {
            Id = $"isolated-{originNetworkId}",
            Name = "Isolated Networks",
            Action = "block",
            Enabled = true,
            Predefined = true,
            Index = 30000 // High index like real UniFi rules
        };
    }

    private static FirewallRule CreateFirewallRuleWithDestination(
        string name,
        string action = "allow",
        List<string>? sourceNetworkIds = null,
        List<string>? destNetworkIds = null,
        bool enabled = true,
        bool predefined = false)
    {
        return new FirewallRule
        {
            Id = Guid.NewGuid().ToString(),
            Name = name,
            Action = action,
            Enabled = enabled,
            Predefined = predefined,
            Index = 1,
            SourceNetworkIds = sourceNetworkIds,
            SourceMatchingTarget = sourceNetworkIds?.Any() == true ? "NETWORK" : null,
            DestinationNetworkIds = destNetworkIds,
            DestinationMatchingTarget = destNetworkIds?.Any() == true ? "NETWORK" : null
        };
    }

    #endregion

    #region AppliesToSourceNetwork Zone Tests

    [Fact]
    public void AppliesToSourceNetwork_MatchingZones_NetworkSource_ReturnsTrue()
    {
        var networkId = "security-net-001";
        var zoneId = "custom-zone-001";
        var network = CreateNetwork("Security", NetworkPurpose.Security, id: networkId,
            vlanId: 42, firewallZoneId: zoneId);
        var rule = new FirewallRule
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Block Security Internet",
            SourceMatchingTarget = "NETWORK",
            SourceNetworkIds = new List<string> { networkId },
            SourceZoneId = zoneId
        };

        var result = rule.AppliesToSourceNetwork(network);

        result.Should().BeTrue();
    }

    [Fact]
    public void AppliesToSourceNetwork_MismatchedZones_NetworkSource_ReturnsFalse()
    {
        var networkId = "security-net-001";
        var network = CreateNetwork("Security", NetworkPurpose.Security, id: networkId,
            vlanId: 42, firewallZoneId: "internal-zone");
        var rule = new FirewallRule
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Block Custom Zone Internet",
            SourceMatchingTarget = "NETWORK",
            SourceNetworkIds = new List<string> { networkId },
            SourceZoneId = "custom-zone-001"
        };

        var result = rule.AppliesToSourceNetwork(network);

        result.Should().BeFalse();
    }

    [Fact]
    public void AppliesToSourceNetwork_MatchingZones_AnySource_ReturnsTrue()
    {
        var zoneId = "custom-zone-001";
        var network = CreateNetwork("Security", NetworkPurpose.Security,
            vlanId: 42, firewallZoneId: zoneId);
        var rule = new FirewallRule
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Block All in Zone",
            SourceMatchingTarget = "ANY",
            SourceZoneId = zoneId
        };

        var result = rule.AppliesToSourceNetwork(network);

        result.Should().BeTrue();
    }

    [Fact]
    public void AppliesToSourceNetwork_MismatchedZones_AnySource_ReturnsFalse()
    {
        // Rule scoped to custom zone with Source=ANY should NOT match networks in other zones
        var network = CreateNetwork("Security", NetworkPurpose.Security,
            vlanId: 42, firewallZoneId: "internal-zone");
        var rule = new FirewallRule
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Block All in Custom Zone",
            SourceMatchingTarget = "ANY",
            SourceZoneId = "custom-zone-001"
        };

        var result = rule.AppliesToSourceNetwork(network);

        result.Should().BeFalse();
    }

    [Fact]
    public void AppliesToSourceNetwork_MatchingZones_IpCidrSource_ReturnsTrue()
    {
        var zoneId = "custom-zone-001";
        var network = CreateNetwork("Security", NetworkPurpose.Security,
            vlanId: 42, firewallZoneId: zoneId);
        var rule = new FirewallRule
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Block CIDR in Zone",
            SourceMatchingTarget = "IP",
            SourceIps = new List<string> { "192.168.42.0/24" },
            SourceZoneId = zoneId
        };

        var result = rule.AppliesToSourceNetwork(network);

        result.Should().BeTrue();
    }

    [Fact]
    public void AppliesToSourceNetwork_MismatchedZones_IpCidrSource_ReturnsFalse()
    {
        // Even though CIDR covers the subnet, zone mismatch means rule doesn't apply
        var network = CreateNetwork("Security", NetworkPurpose.Security,
            vlanId: 42, firewallZoneId: "internal-zone");
        var rule = new FirewallRule
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Block CIDR in Custom Zone",
            SourceMatchingTarget = "IP",
            SourceIps = new List<string> { "192.168.42.0/24" },
            SourceZoneId = "custom-zone-001"
        };

        var result = rule.AppliesToSourceNetwork(network);

        result.Should().BeFalse();
    }

    [Fact]
    public void AppliesToSourceNetwork_RuleHasNoZone_StillMatchesBySource()
    {
        // Rules without a zone (legacy or zone-less) should still match by source
        var networkId = "security-net-001";
        var network = CreateNetwork("Security", NetworkPurpose.Security, id: networkId,
            vlanId: 42, firewallZoneId: "internal-zone");
        var rule = new FirewallRule
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Block Without Zone",
            SourceMatchingTarget = "NETWORK",
            SourceNetworkIds = new List<string> { networkId },
            SourceZoneId = null
        };

        var result = rule.AppliesToSourceNetwork(network);

        result.Should().BeTrue();
    }

    [Fact]
    public void AppliesToSourceNetwork_NetworkHasNoZone_StillMatchesBySource()
    {
        // Networks without a zone ID (missing data) should still match by source
        var networkId = "security-net-001";
        var network = CreateNetwork("Security", NetworkPurpose.Security, id: networkId,
            vlanId: 42, firewallZoneId: null);
        var rule = new FirewallRule
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Block in Custom Zone",
            SourceMatchingTarget = "NETWORK",
            SourceNetworkIds = new List<string> { networkId },
            SourceZoneId = "custom-zone-001"
        };

        var result = rule.AppliesToSourceNetwork(network);

        result.Should().BeTrue();
    }

    #endregion

    #region CheckInterVlanIsolation Zone Tests

    [Fact]
    public void CheckInterVlanIsolation_BlockRuleZonesMatchNetworks_NoIssue()
    {
        // Block rule with matching source/dest zones should satisfy isolation
        var zoneId = "internal-zone-001";
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net",
                networkIsolationEnabled: false, firewallZoneId: zoneId),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net",
                firewallZoneId: zoneId)
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Block IoT to Corp",
                Enabled = true,
                Action = "DROP",
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net" },
                SourceZoneId = zoneId,
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "corp-net" },
                DestinationZoneId = zoneId
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().BeEmpty();
    }

    [Fact]
    public void CheckInterVlanIsolation_BlockRuleSourceZoneMismatch_ReturnsIssue()
    {
        // Block rule with wrong source zone should NOT satisfy isolation
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net",
                networkIsolationEnabled: false, firewallZoneId: "internal-zone"),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net",
                firewallZoneId: "internal-zone")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Block IoT to Corp (wrong zone)",
                Enabled = true,
                Action = "DROP",
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net" },
                SourceZoneId = "custom-zone-other",
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "corp-net" },
                DestinationZoneId = "internal-zone"
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().ContainSingle();
        issues.First().Type.Should().Be("MISSING_ISOLATION");
    }

    [Fact]
    public void CheckInterVlanIsolation_CorporateAndHome_DifferentZones_PredefinedBlockAll_NoIssue()
    {
        // Corporate and Home in different zones - predefined "Block All Traffic" inter-zone rule satisfies isolation
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Work Network", NetworkPurpose.Corporate, id: "corp-net-id", firewallZoneId: "zone-corporate"),
            CreateNetwork("Home Network", NetworkPurpose.Home, id: "home-net-id", firewallZoneId: "zone-home")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "predefined-block-all",
                Name = "Block All Traffic",
                Action = "DROP",
                Enabled = true,
                Predefined = true,
                Protocol = "all",
                Index = 30000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = "zone-corporate",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "zone-home"
            },
            new FirewallRule
            {
                Id = "predefined-block-all-reverse",
                Name = "Block All Traffic",
                Action = "DROP",
                Enabled = true,
                Predefined = true,
                Protocol = "all",
                Index = 30001,
                SourceMatchingTarget = "ANY",
                SourceZoneId = "zone-home",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "zone-corporate"
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.RuleId == "FW-ISOLATION-CORP-HOME");
        issues.Should().NotContain(i => i.RuleId == "FW-ISOLATION-HOME-CORP");
    }

    [Fact]
    public void CheckInterVlanIsolation_IoTAndCorporate_DifferentZones_PredefinedBlockAll_NoIssue()
    {
        // IoT and Corporate in different zones - predefined inter-zone block rule satisfies isolation
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id",
                networkIsolationEnabled: false, firewallZoneId: "zone-iot"),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id", firewallZoneId: "zone-internal")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "predefined-block-iot-to-internal",
                Name = "Block All Traffic",
                Action = "DROP",
                Enabled = true,
                Predefined = true,
                Protocol = "all",
                Index = 30000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = "zone-iot",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "zone-internal"
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.RuleId == "FW-ISOLATION-IOT" &&
            i.Message.Contains("IoT") && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void CheckInterVlanIsolation_GuestAndCorporate_DifferentZones_PredefinedBlockAll_NoIssue()
    {
        // Guest and Corporate in different zones - predefined inter-zone block satisfies isolation
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Guest WiFi", NetworkPurpose.Guest, id: "guest-net-id",
                networkIsolationEnabled: false, firewallZoneId: "zone-guest"),
            CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net-id", firewallZoneId: "zone-internal")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "predefined-block-guest-to-internal",
                Name = "Block All Traffic",
                Action = "DROP",
                Enabled = true,
                Predefined = true,
                Protocol = "all",
                Index = 30000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = "zone-guest",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "zone-internal"
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.RuleId == "FW-ISOLATION-GUEST" &&
            i.Message.Contains("Guest") && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void CheckInterVlanIsolation_HomeAndManagement_DifferentZones_PredefinedBlockAll_NoIssue()
    {
        // Home and Management in different zones - predefined inter-zone block satisfies isolation
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("Home Network", NetworkPurpose.Home, id: "home-net-id", firewallZoneId: "zone-home"),
            CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net-id",
                networkIsolationEnabled: false, firewallZoneId: "zone-mgmt")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "predefined-block-home-to-mgmt",
                Name = "Block All Traffic",
                Action = "DROP",
                Enabled = true,
                Predefined = true,
                Protocol = "all",
                Index = 30000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = "zone-home",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "zone-mgmt"
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Home") && i.Message.Contains("Management"));
    }

    [Fact]
    public void CheckInterVlanIsolation_IoTAndSecurity_DifferentZones_PredefinedBlockAll_NoIssue()
    {
        // IoT and Security in different zones - predefined inter-zone block satisfies isolation
        var networks = new List<NetworkInfo>
        {
            CreateNetwork("IoT Devices", NetworkPurpose.IoT, id: "iot-net-id",
                networkIsolationEnabled: false, firewallZoneId: "zone-iot"),
            CreateNetwork("Cameras", NetworkPurpose.Security, id: "sec-net-id", firewallZoneId: "zone-security")
        };
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "predefined-block-iot-to-security",
                Name = "Block All Traffic",
                Action = "DROP",
                Enabled = true,
                Predefined = true,
                Protocol = "all",
                Index = 30000,
                SourceMatchingTarget = "ANY",
                SourceZoneId = "zone-iot",
                DestinationMatchingTarget = "ANY",
                DestinationZoneId = "zone-security"
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("IoT") && i.Message.Contains("Cameras"));
    }

    #endregion

    #region Legacy Firewall Rules with Connection State Tests

    [Fact]
    public void CheckInterVlanIsolation_LegacyEstRelAllowPlusRfc1918Block_FindsBlockRule()
    {
        // Simulates legacy setup: "Allow Established/Related" at low index with null matching
        // targets (invisible to evaluator) + RFC1918 block at high index provides isolation.
        // The EST/REL rule should NOT eclipse the RFC1918 block.
        var iotNet = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net",
            vlanId: 40, networkIsolationEnabled: false,
            firewallZoneId: FirewallRuleParser.LegacyInternalZoneId);
        var corpNet = CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net",
            vlanId: 10, firewallZoneId: FirewallRuleParser.LegacyInternalZoneId);
        var networks = new List<NetworkInfo> { iotNet, corpNet };

        var rules = new List<FirewallRule>
        {
            // "Allow Established/Related" - infrastructure rule with null matching targets
            new FirewallRule
            {
                Id = "est-rel-rule",
                Name = "Allow Established/Related",
                Action = "accept",
                Enabled = true,
                Index = 20000,
                Protocol = "all",
                Ruleset = "LAN_IN",
                SourceMatchingTarget = null,
                DestinationMatchingTarget = null,
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "ESTABLISHED", "RELATED" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            },
            // "Block Inter-Network Routing" - RFC1918 block via IP matching
            new FirewallRule
            {
                Id = "rfc1918-block",
                Name = "Block Inter-Network Routing",
                Action = "drop",
                Enabled = true,
                Index = 20023,
                Protocol = "all",
                Ruleset = "LAN_IN",
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // RFC1918 block should satisfy isolation - no missing isolation issues
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION");
    }

    [Fact]
    public void CheckInterVlanIsolation_LegacyDropInvalidPlusRfc1918Block_FindsBlockRule()
    {
        // "Drop Invalid State" at low index with null matching targets should NOT eclipse
        // the RFC1918 block at higher index.
        var iotNet = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net",
            vlanId: 40, networkIsolationEnabled: false,
            firewallZoneId: FirewallRuleParser.LegacyInternalZoneId);
        var corpNet = CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net",
            vlanId: 10, firewallZoneId: FirewallRuleParser.LegacyInternalZoneId);
        var networks = new List<NetworkInfo> { iotNet, corpNet };

        var rules = new List<FirewallRule>
        {
            // "Drop Invalid State" - infrastructure rule with null matching targets
            new FirewallRule
            {
                Id = "drop-invalid",
                Name = "Drop Invalid State",
                Action = "drop",
                Enabled = true,
                Index = 20001,
                Protocol = "all",
                Ruleset = "LAN_IN",
                SourceMatchingTarget = null,
                DestinationMatchingTarget = null,
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "INVALID" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            },
            // "Block Inter-Network Routing" - RFC1918 block
            new FirewallRule
            {
                Id = "rfc1918-block",
                Name = "Block Inter-Network Routing",
                Action = "drop",
                Enabled = true,
                Index = 20023,
                Protocol = "all",
                Ruleset = "LAN_IN",
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION");
    }

    [Fact]
    public void CheckInterVlanIsolation_LegacyBlockAllToGroup_AnySourceMatchesAllNetworks()
    {
        // "Block All to VPN" with empty source (ANY matching target) should match all source networks.
        var iotNet = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net",
            vlanId: 40, networkIsolationEnabled: false,
            firewallZoneId: FirewallRuleParser.LegacyInternalZoneId);
        var vpnNet = CreateNetwork("VPN", NetworkPurpose.Corporate, id: "vpn-net",
            vlanId: 50, firewallZoneId: FirewallRuleParser.LegacyInternalZoneId);
        var networks = new List<NetworkInfo> { iotNet, vpnNet };

        var rules = new List<FirewallRule>
        {
            // "Block All to VPN" - stateless, empty source = ANY
            new FirewallRule
            {
                Id = "block-to-vpn",
                Name = "Block All to VPN",
                Action = "drop",
                Enabled = true,
                Index = 20004,
                Protocol = "all",
                Ruleset = "LAN_IN",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "192.168.50.0/24" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // The ANY source block rule should prevent IoT->VPN from being flagged
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("IoT") && i.Message.Contains("VPN"));
    }

    [Fact]
    public void DetectPermissiveRules_LegacyEstRelAllow_NotFlaggedAsPermissive()
    {
        // "Allow Established/Related" should NOT be flagged as permissive ANY->ANY
        // even if it has null matching targets (which makes IsAnySource/IsAnyDest return true
        // via legacy fallback), because it doesn't allow NEW connections.
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "est-rel-rule",
                Name = "Allow Established/Related",
                Action = "accept",
                Enabled = true,
                Index = 20000,
                Protocol = "all",
                Ruleset = "LAN_IN",
                SourceMatchingTarget = null,
                DestinationMatchingTarget = null,
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "ESTABLISHED", "RELATED" }
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        issues.Should().NotContain(i => i.Type == IssueTypes.PermissiveRule);
        issues.Should().NotContain(i => i.Type == IssueTypes.BroadRule);
    }

    [Fact]
    public void CheckInterVlanIsolation_FullLegacyRuleChain_OnlyLegitimateIssues()
    {
        // Full chain: EST/REL allow + Drop Invalid + specific allows + RFC1918 block
        // This simulates a realistic legacy firewall setup with infrastructure rules.
        var iotNet = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net",
            vlanId: 40, networkIsolationEnabled: false,
            firewallZoneId: FirewallRuleParser.LegacyInternalZoneId);
        var corpNet = CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net",
            vlanId: 10, firewallZoneId: FirewallRuleParser.LegacyInternalZoneId);
        var guestNet = CreateNetwork("Guest", NetworkPurpose.Guest, id: "guest-net",
            vlanId: 20, firewallZoneId: FirewallRuleParser.LegacyInternalZoneId);
        var networks = new List<NetworkInfo> { iotNet, corpNet, guestNet };

        var rules = new List<FirewallRule>
        {
            // Infrastructure: Allow Established/Related (invisible)
            new FirewallRule
            {
                Id = "est-rel",
                Name = "Allow Established/Related",
                Action = "accept",
                Enabled = true,
                Index = 20000,
                Protocol = "all",
                SourceMatchingTarget = null,
                DestinationMatchingTarget = null,
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "ESTABLISHED", "RELATED" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            },
            // Infrastructure: Drop Invalid State (invisible)
            new FirewallRule
            {
                Id = "drop-inv",
                Name = "Drop Invalid State",
                Action = "drop",
                Enabled = true,
                Index = 20001,
                Protocol = "all",
                SourceMatchingTarget = null,
                DestinationMatchingTarget = null,
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "INVALID" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            },
            // Specific allow: IoT can reach Corporate (this SHOULD be flagged as IsolationBypassed)
            // The analyzer checks IoT->Trusted direction for problematic allow rules
            new FirewallRule
            {
                Id = "allow-iot-corp",
                Name = "Allow IoT to Corporate",
                Action = "accept",
                Enabled = true,
                Index = 20010,
                Protocol = "all",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "corp-net" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            },
            // Block: RFC1918 inter-network routing block
            new FirewallRule
            {
                Id = "rfc1918-block",
                Name = "Block Inter-Network Routing",
                Action = "drop",
                Enabled = true,
                Index = 20023,
                Protocol = "all",
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // The specific allow (IoT->Corporate) should be flagged as IsolationBypassed
        issues.Should().Contain(i => i.Type == IssueTypes.IsolationBypassed &&
            i.Message.Contains("IoT") && i.Message.Contains("Corporate"));

        // But general isolation should be satisfied by the RFC1918 block -
        // no MissingIsolation for pairs not covered by specific allows
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("Guest") && i.Message.Contains("Corporate"));
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION" &&
            i.Message.Contains("IoT") && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void Evaluator_ForNewConnections_SkipsDropInvalidBlockRule()
    {
        // When forNewConnections=true, a "Drop Invalid" block rule should be skipped
        // because it doesn't block NEW connections.
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "drop-invalid",
                Name = "Drop Invalid State",
                Action = "drop",
                Enabled = true,
                Index = 20001,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "INVALID" }
            },
            new FirewallRule
            {
                Id = "rfc1918-block",
                Name = "Block Inter-Network Routing",
                Action = "drop",
                Enabled = true,
                Index = 20023,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY"
            }
        };

        var result = FirewallRuleEvaluator.Evaluate(
            rules, _ => true, forNewConnections: true);

        // Should skip "Drop Invalid" (doesn't block NEW) and find "Block Inter-Network Routing"
        result.EffectiveRule.Should().NotBeNull();
        result.EffectiveRule!.Name.Should().Be("Block Inter-Network Routing");
        result.IsBlocked.Should().BeTrue();
    }

    [Fact]
    public void Evaluator_ForNewConnections_SkipsEstRelAllowRule()
    {
        // When forNewConnections=true, an "Allow Established/Related" rule should be skipped
        // because it doesn't allow NEW connections.
        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "est-rel",
                Name = "Allow Established/Related",
                Action = "accept",
                Enabled = true,
                Index = 20000,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY",
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "ESTABLISHED", "RELATED" }
            },
            new FirewallRule
            {
                Id = "rfc1918-block",
                Name = "Block Inter-Network Routing",
                Action = "drop",
                Enabled = true,
                Index = 20023,
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "ANY"
            }
        };

        var result = FirewallRuleEvaluator.Evaluate(
            rules, _ => true, forNewConnections: true);

        // Should skip "Allow EST/REL" and find the RFC1918 block
        result.EffectiveRule.Should().NotBeNull();
        result.EffectiveRule!.Name.Should().Be("Block Inter-Network Routing");
        result.IsBlocked.Should().BeTrue();
    }

    [Fact]
    public void CheckInterVlanIsolation_MultiNetworkLegacyRfc1918Posture_NoSpuriousIssues()
    {
        // Comprehensive rule engine test simulating a realistic legacy firewall setup:
        // - 5 networks (Corporate, IoT, Guest, Management, Security)
        // - Infrastructure rules: Allow Established/Related, Drop Invalid State
        // - Multiple specific allow rules between network pairs
        // - RFC1918 block at high index providing blanket inter-VLAN isolation
        //
        // This test verifies the FULL rule engine correctly handles this posture
        // without generating spurious MissingIsolation issues. The regression from
        // PR #407 caused infrastructure rules to match as ANY->ANY, which eclipsed
        // the RFC1918 block and generated dozens of false positive isolation issues.

        var corpNet = CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net",
            vlanId: 10, firewallZoneId: FirewallRuleParser.LegacyInternalZoneId);
        var iotNet = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net",
            vlanId: 20, networkIsolationEnabled: false,
            firewallZoneId: FirewallRuleParser.LegacyInternalZoneId);
        var guestNet = CreateNetwork("Guest", NetworkPurpose.Guest, id: "guest-net",
            vlanId: 30, networkIsolationEnabled: false,
            firewallZoneId: FirewallRuleParser.LegacyInternalZoneId);
        var mgmtNet = CreateNetwork("Management", NetworkPurpose.Management, id: "mgmt-net",
            vlanId: 40, networkIsolationEnabled: false, internetAccessEnabled: false,
            firewallZoneId: FirewallRuleParser.LegacyInternalZoneId);
        var secNet = CreateNetwork("Security", NetworkPurpose.Security, id: "sec-net",
            vlanId: 50, firewallZoneId: FirewallRuleParser.LegacyInternalZoneId);

        var networks = new List<NetworkInfo> { corpNet, iotNet, guestNet, mgmtNet, secNet };

        var rules = new List<FirewallRule>
        {
            // Index 20000: Allow Established/Related (infrastructure, invisible to evaluator)
            new FirewallRule
            {
                Id = "r1", Name = "Allow Established/Related", Action = "accept", Enabled = true,
                Index = 20000, Protocol = "all", Ruleset = "LAN_IN",
                SourceMatchingTarget = null, DestinationMatchingTarget = null,
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "ESTABLISHED", "RELATED" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            },
            // Index 20001: Drop Invalid State (infrastructure, invisible to evaluator)
            new FirewallRule
            {
                Id = "r2", Name = "Drop Invalid State", Action = "drop", Enabled = true,
                Index = 20001, Protocol = "all", Ruleset = "LAN_IN",
                SourceMatchingTarget = null, DestinationMatchingTarget = null,
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "INVALID" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            },
            // Index 20002: Block all traffic to Security via address group
            new FirewallRule
            {
                Id = "r3", Name = "Block All to Security", Action = "drop", Enabled = true,
                Index = 20002, Protocol = "all", Ruleset = "LAN_IN",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "192.168.50.0/24" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            },
            // Index 20003: Allow Corporate to Management (admin access)
            new FirewallRule
            {
                Id = "r4", Name = "Allow Admin to Management", Action = "accept", Enabled = true,
                Index = 20003, Protocol = "all", Ruleset = "LAN_IN",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "corp-net" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            },
            // Index 20004: Block all traffic to Management VPN
            new FirewallRule
            {
                Id = "r5", Name = "Block All to VPN", Action = "drop", Enabled = true,
                Index = 20004, Protocol = "all", Ruleset = "LAN_IN",
                SourceMatchingTarget = "ANY",
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "192.168.40.0/24" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            },
            // Index 20010: Allow Guest to IoT (media casting)
            new FirewallRule
            {
                Id = "r6", Name = "Allow Guest to IoT", Action = "accept", Enabled = true,
                Index = 20010, Protocol = "all", Ruleset = "LAN_IN",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "guest-net" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "iot-net" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            },
            // Index 20023: Block Inter-Network Routing (RFC1918 blanket block)
            new FirewallRule
            {
                Id = "r7", Name = "Block Inter-Network Routing", Action = "drop", Enabled = true,
                Index = 20023, Protocol = "all", Ruleset = "LAN_IN",
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                SourceZoneId = FirewallRuleParser.LegacyInternalZoneId,
                DestinationZoneId = FirewallRuleParser.LegacyInternalZoneId
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        // The RFC1918 block should satisfy isolation for ALL network pairs.
        // No MissingIsolation issues should appear for any pair.
        issues.Should().NotContain(i => i.Type == "MISSING_ISOLATION",
            "RFC1918 block rule at index 20023 should satisfy inter-VLAN isolation for all pairs");

        // Infrastructure rules (EST/REL, Drop Invalid) should be invisible -
        // they should NOT cause the evaluator to skip over the real block rules.
        // This was the core regression: infrastructure rules matched as ANY->ANY
        // and eclipsed the RFC1918 block.

        // Specific allow rules SHOULD generate IsolationBypassed where applicable.
        // "Allow Guest to IoT" creates a legitimate bypass - Guest->IoT is opened.
        // "Allow Admin to Management" creates a legitimate bypass - Corporate->Management RFC1918 is opened.
        // These are expected and correct.
        var bypassIssues = issues.Where(i => i.Type == IssueTypes.IsolationBypassed).ToList();
        bypassIssues.Should().NotBeEmpty("specific allow rules should create legitimate IsolationBypassed issues");
    }

    [Fact]
    public void DetectPermissiveRules_MultiNetworkLegacyPosture_NoFalsePositives()
    {
        // Infrastructure rules with null matching targets should NOT be flagged as
        // permissive/broad even when multiple are present. This was a secondary regression
        // where "Allow Established/Related" was flagged as ANY->ANY permissive rule.
        var rules = new List<FirewallRule>
        {
            // Allow Established/Related - null matching targets, EST+REL state
            new FirewallRule
            {
                Id = "r1", Name = "Allow Established/Related", Action = "accept", Enabled = true,
                Index = 20000, Protocol = "all", Ruleset = "LAN_IN",
                SourceMatchingTarget = null, DestinationMatchingTarget = null,
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "ESTABLISHED", "RELATED" }
            },
            // Drop Invalid State - null matching targets, INVALID state
            new FirewallRule
            {
                Id = "r2", Name = "Drop Invalid State", Action = "drop", Enabled = true,
                Index = 20001, Protocol = "all", Ruleset = "LAN_IN",
                SourceMatchingTarget = null, DestinationMatchingTarget = null,
                ConnectionStateType = "CUSTOM",
                ConnectionStates = new List<string> { "INVALID" }
            },
            // Stateless allow with specific networks (should not be flagged either)
            new FirewallRule
            {
                Id = "r3", Name = "Allow IoT to Corporate", Action = "accept", Enabled = true,
                Index = 20010, Protocol = "all", Ruleset = "LAN_IN",
                SourceMatchingTarget = "NETWORK",
                SourceNetworkIds = new List<string> { "iot-net" },
                DestinationMatchingTarget = "NETWORK",
                DestinationNetworkIds = new List<string> { "corp-net" }
            },
            // RFC1918 block
            new FirewallRule
            {
                Id = "r4", Name = "Block Inter-Network Routing", Action = "drop", Enabled = true,
                Index = 20023, Protocol = "all", Ruleset = "LAN_IN",
                SourceMatchingTarget = "IP",
                SourceIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" },
                DestinationMatchingTarget = "IP",
                DestinationIps = new List<string> { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" }
            }
        };

        var issues = _analyzer.DetectPermissiveRules(rules);

        // Infrastructure rules should NOT be flagged as permissive
        issues.Should().NotContain(i => i.Type == IssueTypes.PermissiveRule &&
            i.Message.Contains("Established"));
        issues.Should().NotContain(i => i.Type == IssueTypes.BroadRule &&
            i.Message.Contains("Established"));
        issues.Should().NotContain(i => i.Type == IssueTypes.PermissiveRule &&
            i.Message.Contains("Invalid"));
    }

    // Issue #1010: a narrow port-specific block preceding a broad all-traffic block for the
    // same zone pair must not cause a Missing Isolation false positive. The narrow block only
    // removes a slice of traffic; the remainder falls through to the broad block.
    [Fact]
    public void CheckInterVlanIsolation_NarrowBlockBeforeBroadBlock_NoMissingIsolation()
    {
        var iotNet = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net",
            vlanId: 40, firewallZoneId: "zone-iot");
        var corpNet = CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net",
            vlanId: 10, firewallZoneId: "zone-internal");
        var networks = new List<NetworkInfo> { iotNet, corpNet };

        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-dot", Name = "Block IoT zone to Internal zone DoT",
                Action = "drop", Enabled = true, Index = 40000,
                Protocol = "tcp", DestinationPort = "853",
                SourceMatchingTarget = "ANY", DestinationMatchingTarget = "ANY",
                SourceZoneId = "zone-iot", DestinationZoneId = "zone-internal"
            },
            new FirewallRule
            {
                Id = "block-all", Name = "Block IoT zone to Internal zone",
                Action = "drop", Enabled = true, Index = 40001,
                Protocol = "all",
                SourceMatchingTarget = "ANY", DestinationMatchingTarget = "ANY",
                SourceZoneId = "zone-iot", DestinationZoneId = "zone-internal"
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().NotContain(i => i.Type == IssueTypes.MissingIsolation &&
            i.Message.Contains("IoT") && i.Message.Contains("Corporate"));
        issues.Should().NotContain(i => i.Type == IssueTypes.IsolationBypassed);
    }

    [Fact]
    public void CheckInterVlanIsolation_NarrowBlockOnly_ReportsMissingIsolation()
    {
        // A port-specific block alone does NOT provide isolation - all other traffic passes.
        var iotNet = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net",
            vlanId: 40, firewallZoneId: "zone-iot");
        var corpNet = CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net",
            vlanId: 10, firewallZoneId: "zone-internal");
        var networks = new List<NetworkInfo> { iotNet, corpNet };

        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-dot", Name = "Block IoT zone to Internal zone DoT",
                Action = "drop", Enabled = true, Index = 40000,
                Protocol = "tcp", DestinationPort = "853",
                SourceMatchingTarget = "ANY", DestinationMatchingTarget = "ANY",
                SourceZoneId = "zone-iot", DestinationZoneId = "zone-internal"
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == IssueTypes.MissingIsolation &&
            i.Message.Contains("IoT") && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void CheckInterVlanIsolation_NarrowBlockBeforeBroadAllow_FlagsIsolationBypassed()
    {
        // A narrow block in front of a broad allow must not mask the allow - everything
        // outside the narrow block's scope is still permitted.
        var iotNet = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net",
            vlanId: 40, firewallZoneId: "zone-iot");
        var corpNet = CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net",
            vlanId: 10, firewallZoneId: "zone-internal");
        var networks = new List<NetworkInfo> { iotNet, corpNet };

        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "block-dot", Name = "Block IoT zone to Internal zone DoT",
                Action = "drop", Enabled = true, Index = 40000,
                Protocol = "tcp", DestinationPort = "853",
                SourceMatchingTarget = "ANY", DestinationMatchingTarget = "ANY",
                SourceZoneId = "zone-iot", DestinationZoneId = "zone-internal"
            },
            new FirewallRule
            {
                Id = "allow-all", Name = "Allow IoT zone to Internal zone",
                Action = "accept", Enabled = true, Index = 40001,
                Protocol = "all",
                SourceMatchingTarget = "ANY", DestinationMatchingTarget = "ANY",
                SourceZoneId = "zone-iot", DestinationZoneId = "zone-internal"
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == IssueTypes.IsolationBypassed &&
            i.Message.Contains("IoT") && i.Message.Contains("Corporate"));
    }

    [Fact]
    public void CheckInterVlanIsolation_AllowBeforeBroadBlock_StillFlagsIsolationBypassed()
    {
        // An allow rule ahead of the broad block genuinely bypasses isolation and must
        // still be detected - skipping narrow blocks must not skip allow rules.
        var iotNet = CreateNetwork("IoT", NetworkPurpose.IoT, id: "iot-net",
            vlanId: 40, firewallZoneId: "zone-iot");
        var corpNet = CreateNetwork("Corporate", NetworkPurpose.Corporate, id: "corp-net",
            vlanId: 10, firewallZoneId: "zone-internal");
        var networks = new List<NetworkInfo> { iotNet, corpNet };

        var rules = new List<FirewallRule>
        {
            new FirewallRule
            {
                Id = "allow-ssh", Name = "Allow IoT SSH to Internal",
                Action = "accept", Enabled = true, Index = 40000,
                Protocol = "tcp", DestinationPort = "22",
                SourceMatchingTarget = "ANY", DestinationMatchingTarget = "ANY",
                SourceZoneId = "zone-iot", DestinationZoneId = "zone-internal"
            },
            new FirewallRule
            {
                Id = "block-all", Name = "Block IoT zone to Internal zone",
                Action = "drop", Enabled = true, Index = 40001,
                Protocol = "all",
                SourceMatchingTarget = "ANY", DestinationMatchingTarget = "ANY",
                SourceZoneId = "zone-iot", DestinationZoneId = "zone-internal"
            }
        };

        var issues = _analyzer.CheckInterVlanIsolation(rules, networks);

        issues.Should().Contain(i => i.Type == IssueTypes.IsolationBypassed &&
            i.Message.Contains("IoT") && i.Message.Contains("Corporate"));
        issues.Should().NotContain(i => i.Type == IssueTypes.MissingIsolation &&
            i.Message.Contains("IoT") && i.Message.Contains("Corporate"));
    }

    #endregion

    #region Helper Methods

    private static List<CellularModemIdentity> CreateCellularDevices() =>
        [new("192.168.99.5", "aa:bb:cc:dd:ee:ff")];

    private static NetworkInfo CreateNetwork(
        string name,
        NetworkPurpose purpose,
        string? id = null,
        int vlanId = 99,
        bool networkIsolationEnabled = false,
        bool internetAccessEnabled = true,
        string? firewallZoneId = null)
    {
        return new NetworkInfo
        {
            Id = id ?? Guid.NewGuid().ToString(),
            Name = name,
            VlanId = vlanId,
            Purpose = purpose,
            Subnet = $"192.168.{vlanId}.0/24",
            Gateway = $"192.168.{vlanId}.1",
            DhcpEnabled = false,
            NetworkIsolationEnabled = networkIsolationEnabled,
            InternetAccessEnabled = internetAccessEnabled,
            FirewallZoneId = firewallZoneId
        };
    }

    private static FirewallRule CreateFirewallRule(
        string name,
        string action = "allow",
        bool enabled = true,
        List<string>? sourceNetworkIds = null,
        List<string>? webDomains = null,
        string? destinationPort = null,
        int index = 1,
        string? sourceType = null,
        string? destType = null,
        string? source = null,
        string? dest = null,
        string? protocol = null,
        string? destPort = null,
        bool predefined = false)
    {
        return new FirewallRule
        {
            Id = Guid.NewGuid().ToString(),
            Name = name,
            Action = action,
            Enabled = enabled,
            Index = index,
            SourceNetworkIds = sourceNetworkIds,
            SourceMatchingTarget = sourceNetworkIds?.Any() == true ? "NETWORK" : null,
            WebDomains = webDomains,
            DestinationPort = destinationPort ?? destPort,
            SourceType = sourceType,
            DestinationType = destType,
            Source = source,
            Destination = dest,
            Protocol = protocol,
            Predefined = predefined
        };
    }

    #endregion

    #region Internet block helpers

    private const string InternetExternalZone = "zone-external";

    private static NetworkInfo InternetNet(bool internetAccess = true) => new()
    {
        Id = "net-mgmt",
        Name = "Management",
        VlanId = 99,
        Subnet = "203.0.113.0/24",
        Gateway = "203.0.113.1",
        FirewallZoneId = "zone-mgmt",
        InternetAccessEnabled = internetAccess
    };

    private static FirewallRule ToExternal(string id, string action, int index, string protocol = "all", string? port = null) => new()
    {
        Id = id,
        Name = id,
        Enabled = true,
        Action = action,
        Protocol = protocol,
        Index = index,
        SourceZoneId = "zone-mgmt",
        SourceMatchingTarget = "ANY",
        DestinationZoneId = InternetExternalZone,
        DestinationMatchingTarget = "ANY",
        DestinationPort = port
    };

    [Fact]
    public void InternetHelpers_InternetAccessOff_BlocksEverything_EvenWithoutRules()
    {
        FirewallRuleAnalyzer.IsInternetBlocked(InternetNet(false), null, null).Should().BeTrue();
        FirewallRuleAnalyzer.IsInternetTrafficBlocked(InternetNet(false), [], InternetExternalZone, "53", "udp").Should().BeTrue();
    }

    [Fact]
    public void InternetHelpers_NoRulesOrNoExternalZone_AreNotBlocked()
    {
        FirewallRuleAnalyzer.IsInternetBlocked(InternetNet(), [], InternetExternalZone).Should().BeFalse();
        FirewallRuleAnalyzer.IsInternetBlocked(InternetNet(), [ToExternal("block", "drop", 1)], null).Should().BeFalse();
        FirewallRuleAnalyzer.IsInternetTrafficBlocked(InternetNet(), [ToExternal("block", "drop", 1)], "", "53", "udp").Should().BeFalse();
    }

    [Fact]
    public void InternetHelpers_BroadDeny_IsAnInternetBlock_AndBlocksEachPort()
    {
        var rules = new List<FirewallRule> { ToExternal("block", "drop", 1) };

        FirewallRuleAnalyzer.IsInternetBlocked(InternetNet(), rules, InternetExternalZone).Should().BeTrue();
        FirewallRuleAnalyzer.IsInternetTrafficBlocked(InternetNet(), rules, InternetExternalZone, "853", "tcp").Should().BeTrue();
    }

    [Fact]
    public void InternetHelpers_PortDeny_BlocksThatPortOnly_AndIsNoInternetBlock()
    {
        var rules = new List<FirewallRule> { ToExternal("block-dns", "drop", 1, "udp", "53") };

        FirewallRuleAnalyzer.IsInternetBlocked(InternetNet(), rules, InternetExternalZone).Should().BeFalse();
        FirewallRuleAnalyzer.IsInternetTrafficBlocked(InternetNet(), rules, InternetExternalZone, "53", "udp").Should().BeTrue();
        FirewallRuleAnalyzer.IsInternetTrafficBlocked(InternetNet(), rules, InternetExternalZone, "53", "tcp").Should().BeFalse();
        FirewallRuleAnalyzer.IsInternetTrafficBlocked(InternetNet(), rules, InternetExternalZone, "853", "udp").Should().BeFalse();
    }

    [Fact]
    public void InternetHelpers_EarlierPortAllow_OpensThatPortThroughABroadDeny()
    {
        var rules = new List<FirewallRule> { ToExternal("block", "drop", 2), ToExternal("allow-dns", "accept", 1, "udp", "53") };

        FirewallRuleAnalyzer.IsInternetBlocked(InternetNet(), rules, InternetExternalZone).Should().BeTrue("the broad deny wins for all traffic");
        FirewallRuleAnalyzer.IsInternetTrafficBlocked(InternetNet(), rules, InternetExternalZone, "53", "udp").Should().BeFalse();
        FirewallRuleAnalyzer.IsInternetTrafficBlocked(InternetNet(), rules, InternetExternalZone, "853", "tcp").Should().BeTrue();
    }

    [Fact]
    public void InternetHelpers_EarlierAllowWithUnknownPorts_MayOpenAnyPort()
    {
        var allow = new FirewallRule
        {
            Id = "allow-group",
            Name = "allow-group",
            Enabled = true,
            Action = "accept",
            Protocol = "udp",
            Index = 1,
            SourceZoneId = "zone-mgmt",
            SourceMatchingTarget = "ANY",
            DestinationZoneId = InternetExternalZone,
            DestinationMatchingTarget = "ANY",
            HasUnresolvedDestinationPortGroup = true,
        };
        var rules = new List<FirewallRule> { allow, ToExternal("block", "drop", 2) };

        FirewallRuleAnalyzer.IsInternetTrafficBlocked(InternetNet(), rules, InternetExternalZone, "53", "udp").Should().BeFalse("its ports are unknown");
        FirewallRuleAnalyzer.IsInternetTrafficBlocked(InternetNet(), rules, InternetExternalZone, "853", "tcp").Should().BeTrue("a UDP allow cannot open TCP");
    }

    [Fact]
    public void InternetHelpers_BlockWithUnknownPorts_IsNotCredited()
    {
        var block = new FirewallRule
        {
            Id = "block-group",
            Name = "block-group",
            Enabled = true,
            Action = "drop",
            Protocol = "udp",
            Index = 1,
            SourceZoneId = "zone-mgmt",
            SourceMatchingTarget = "ANY",
            DestinationZoneId = InternetExternalZone,
            DestinationMatchingTarget = "ANY",
            HasUnresolvedDestinationPortGroup = true,
        };

        FirewallRuleAnalyzer.IsInternetTrafficBlocked(InternetNet(), [block], InternetExternalZone, "53", "udp").Should().BeFalse();
    }

    [Fact]
    public void InternetHelpers_EarlierBroadAllow_OverridesALaterDeny()
    {
        var rules = new List<FirewallRule> { ToExternal("allow", "accept", 1), ToExternal("block", "drop", 2) };

        FirewallRuleAnalyzer.IsInternetBlocked(InternetNet(), rules, InternetExternalZone).Should().BeFalse();
        FirewallRuleAnalyzer.IsInternetTrafficBlocked(InternetNet(), rules, InternetExternalZone, "53", "udp").Should().BeFalse();
    }

    #endregion
}
