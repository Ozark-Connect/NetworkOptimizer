using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Endpoints;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

public class PortStatsConsoleOnlyTests
{
    private const string Mac = "aa:bb:cc:dd:ee:ff";

    private static MonitoringInfluxClient.PortStatsPoint Snmp(string ifName) =>
        new() { DeviceMac = Mac, IfName = ifName, OperStatus = 1, BytesIn = 1, Time = DateTime.UnixEpoch };

    private static MonitoringInfluxClient.PortStatsPoint Down(int port) =>
        new() { DeviceMac = Mac, IfName = $"Port {port}", PortId = $"pt:{port}", OperStatus = 2, ConsoleOnly = true, Time = DateTime.UnixEpoch };

    private static Dictionary<(string mac, string ifName), InterfaceNameMap> Map(params (string IfName, int Port, string Friendly)[] rows)
    {
        // The endpoint keys its map by the normalized MAC; take it from a round trip rather than assume the form.
        var norm = PortStatsEndpoints.Norm(Mac);
        return rows.ToDictionary(r => (norm, r.IfName), r => new InterfaceNameMap { DeviceMac = Mac, IfName = r.IfName, PortNumber = r.Port, FriendlyName = r.Friendly });
    }

    [Fact]
    public void ADownPortWithNoSnmpRow_IsListed_UnderItsCurrentName()
    {
        var map = Map(("Port 1", 1, "Port 1"), ("Port 4", 4, "Lab"), ("Lab", 4, "Lab"));

        var rows = PortStatsEndpoints.ResolveConsoleOnlyPorts([Snmp("Port 1"), Down(4)], map);

        rows.Select(r => (r.IfName, r.OperStatus)).Should().Equal(("Port 1", 1), ("Lab", 2));
    }

    [Fact]
    public void APortSnmpLists_UnderAnyName_IsNotListedTwice()
    {
        var map = Map(("Camera", 1, "Camera"));

        PortStatsEndpoints.ResolveConsoleOnlyPorts([Snmp("Camera"), Down(1)], map).Should().ContainSingle(r => !r.ConsoleOnly);
    }

    [Fact]
    public void ADeviceWithNoSnmpRows_ListsNothing()
    {
        PortStatsEndpoints.ResolveConsoleOnlyPorts([Down(4)], Map(("Port 4", 4, "Port 4"))).Should().BeEmpty();
    }
}
