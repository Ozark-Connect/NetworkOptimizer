using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

public class PortStatsCoalesceTests
{
    private static readonly DateTime At = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private const string Mac = "aa:bb:cc:dd:ee:ff";

    private static MonitoringInfluxClient.PortStatsPoint Snmp(string ifName, int seconds, int oper = 1, double? rate = 1000) =>
        new() { DeviceMac = Mac, IfName = ifName, PortId = "0/1", OperStatus = oper, RateInBps = rate, Time = At.AddSeconds(seconds) };

    private static MonitoringInfluxClient.PortStatsPoint Console(string ifName, int seconds, int? speed = null) =>
        new() { DeviceMac = Mac, IfName = ifName, PortId = "pt:1", LinkSpeedMbps = speed, ConsoleLinkUp = speed.HasValue, Time = At.AddSeconds(seconds) };

    [Fact]
    public void AConsoleSnapshotAlone_ListsADownPortAsDown_AndNeverAnUpOne()
    {
        var row = MonitoringInfluxClient.CoalescePortStats([Console("Port 4", -5), Console("Port 5", -5, 1000)], At).Single();

        row.IfName.Should().Be("Port 4");
        row.OperStatus.Should().Be(2);
        row.ConsoleOnly.Should().BeTrue();
    }

    [Fact]
    public void TheSnapshotNearestTheInstant_DecidesWhetherThePortWasDown()
    {
        MonitoringInfluxClient.CoalescePortStats([Console("Port 4", -60), Console("Port 4", -5, 1000)], At).Should().BeEmpty();
    }

    [Fact]
    public void TheLatestRead_AddsNoConsoleRow()
    {
        MonitoringInfluxClient.CoalescePortStats([Console("Port 4", -5)], at: null).Should().BeEmpty();
    }

    [Fact]
    public void ADownPortSnmpReports_KeepsItsRow_AsDown()
    {
        var row = MonitoringInfluxClient.CoalescePortStats([Snmp("Port 2", -4, oper: 2, rate: null), Console("Port 2", -1)], At).Single(p => !p.ConsoleOnly);

        row.OperStatus.Should().Be(2);
        row.Time.Should().Be(At.AddSeconds(-4), "the snapshot never decides a row's time");
    }

    [Fact]
    public void TheNearestSnapshotWithALinkSpeed_GivesTheRowIts()
    {
        var row = MonitoringInfluxClient.CoalescePortStats(
            [Snmp("Port 1", -3), Console("Port 1", -30, 1000), Console("Port 1", -10, 2500), Console("Port 1", -1)], At).Single(p => !p.ConsoleOnly);

        row.LinkSpeedMbps.Should().Be(2500);
        row.RateInBps.Should().Be(1000);
    }
}
