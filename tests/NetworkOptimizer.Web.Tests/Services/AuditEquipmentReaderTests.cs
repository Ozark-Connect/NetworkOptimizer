using FluentAssertions;
using NetworkOptimizer.Audit;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class AuditEquipmentReaderTests
{
    [Fact]
    public void ASetupPolledAtAnAlias_IsJudgedAtTheTargetTheFirewallSees()
    {
        var addresses = AuditEquipmentReader.Addresses(
            [new("Modem A", "10.254.0.1", 80), new("ONT", "192.168.1.254", 0)],
            [
                new MonitoringInterface { AliasIp = "10.254.0.1", TargetIp = "192.168.100.1" },
                new MonitoringInterface { TargetIp = "192.168.8.1" },
                new MonitoringInterface { TargetIp = "192.168.9.1", Disabled = true },
            ]);

        addresses.Should().Equal(
            new ModemManagementAddress("192.168.100.1", "Modem A", 80),
            new ModemManagementAddress("192.168.1.254", "ONT"),
            new ModemManagementAddress("192.168.8.1", null));
    }

    [Theory]
    [InlineData(IssueTypes.RedundantRule)]
    [InlineData(IssueTypes.IncompleteBlock)]
    [InlineData(IssueTypes.ModemManagementExposed)]
    [InlineData(IssueTypes.RuleAddressNotFixed)]
    [InlineData(IssueTypes.InternetBlockBypassed)]
    [InlineData(IssueTypes.NetworkIsolationException)]
    [InlineData(IssueTypes.MgmtMissingFirmwareDownload)]
    public void FirewallFindings_AreInTheFirewallRulesCategory(string type) =>
        AuditService.GetCategory(type).Should().Be("Firewall Rules");
}
