using FluentAssertions;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>
/// A relayed site hands the mesh and bridge recorders one cached device list per SNMP batch, one batch per
/// device per cycle: each list is written once per console read, not once per batch.
/// </summary>
public class OncePerDeviceListTests
{
    private static List<UniFiDeviceResponse> Devices() =>
        [new UniFiDeviceResponse { Mac = "aa:bb:cc:00:00:02", Uplink = new UplinkInfo { Type = "wireless", UplinkMac = "aa:bb:cc:00:00:01", TxRate = 6725600 } }];

    [Fact]
    public void OneDeviceList_IsAdmittedOnce_HoweverManyBatchesCarryIt()
    {
        var once = new OncePerDeviceList();
        var cached = Devices();

        Enumerable.Range(0, 9).Count(_ => once.FirstTime(cached)).Should().Be(1);
    }

    [Fact]
    public void ANewConsoleRead_IsAdmittedAgain()
    {
        var once = new OncePerDeviceList();

        once.FirstTime(Devices()).Should().BeTrue();
        once.FirstTime(Devices()).Should().BeTrue("each console read is a new list, and may hold a new rate");
    }

    [Fact]
    public void EachRecorder_KeepsItsOwnAdmissions()
    {
        var cached = Devices();

        new OncePerDeviceList().FirstTime(cached).Should().BeTrue();
        new OncePerDeviceList().FirstTime(cached).Should().BeTrue("the mesh and bridge recorders each write the same list once");
    }

    [Fact]
    public void AnEmptyList_IsNeverAdmitted()
    {
        new OncePerDeviceList().FirstTime(Array.Empty<UniFiDeviceResponse>()).Should().BeFalse();
    }
}
