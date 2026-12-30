using FluentAssertions;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.DevicePage;

public class DevicePageLinkTests
{
    [Fact]
    public void Device_NormalizesTheMac_AndOmitsLive()
    {
        MonitoringLinks.Device("AA-BB-CC-DD-EE-FF").Should().Be("/monitoring/device/aa%3Abb%3Acc%3Add%3Aee%3Aff");
    }

    [Fact]
    public void Device_CarriesTheMomentAndFragment()
    {
        MonitoringLinks.Device("aa:bb:cc:dd:ee:ff", "1767225600000", "port-statistics")
            .Should().Be("/monitoring/device/aa%3Abb%3Acc%3Add%3Aee%3Aff?at=1767225600000#port-statistics");
    }

    [Fact]
    public void PortStatistics_OpensTheDevicePageCard()
    {
        MonitoringLinks.PortStatistics("aa:bb:cc:dd:ee:ff")
            .Should().Be("/monitoring/device/aa%3Abb%3Acc%3Add%3Aee%3Aff#" + MonitoringLinks.PortStatisticsAnchor);
    }

    [Fact]
    public void DeviceStats_WithNoDevice_IsTheFleetTab_WithTheWindow()
    {
        MonitoringLinks.DeviceStats(null, MonitoringLinks.LiveAtToken, 24).Should().Be("/monitoring?tab=devices&at=live&range=24");
        MonitoringLinks.DeviceStats(null, "1767225600000", null, 3_600_000).Should().Be("/monitoring?tab=devices&at=1767225600000&span=3600000");
    }

    [Fact]
    public void ClientCounts_CountWirelessOnTheAp_AndWiredOnTheSwitch()
    {
        var counts = DeviceClientCounts.Count(new (bool, string?, string?, string?)[]
        {
            (false, "AA:BB:CC:DD:EE:01", null, "00:11:22:33:44:01"),
            (false, "aa-bb-cc-dd-ee-01", null, "00:11:22:33:44:02"),
            (true, null, "aa:bb:cc:dd:ee:02", "00:11:22:33:44:03"),
            (true, null, null, "00:11:22:33:44:04"),
            (false, "aa:bb:cc:dd:ee:01", null, null),
        });
        counts.Should().BeEquivalentTo(new Dictionary<string, int> { ["aa:bb:cc:dd:ee:01"] = 2, ["aa:bb:cc:dd:ee:02"] = 1 });
    }

    [Fact]
    public void ClientCounts_PerBand_ZeroOnARadioWithNoClient_AndNoFieldForAMissingRadio()
    {
        var counts = DeviceClientCounts.CountByBand(new (string?, string, string?)[]
        {
            ("AA-BB-CC-DD-EE-01", "5ghz", "00:11:22:33:44:01"),
            ("aa:bb:cc:dd:ee:01", "5ghz", "00:11:22:33:44:02"),
            ("aa:bb:cc:dd:ee:02", "2.4ghz", "00:11:22:33:44:03"),
            ("aa:bb:cc:dd:ee:01", "", "00:11:22:33:44:04"),
        });

        DeviceClientCounts.FieldsByBand("AA:BB:CC:DD:EE:01", ["2.4ghz", "5ghz"], counts)
            .Should().Equal(new KeyValuePair<string, object>("client_count_2g", 0L), new KeyValuePair<string, object>("client_count_5g", 2L));
        DeviceClientCounts.FieldsByBand("aa:bb:cc:dd:ee:03", [], counts).Should().BeEmpty();
    }

    [Fact]
    public void ClientCounts_Site_CountsEachClientOnce_WiredOrNot()
    {
        // The gateway's count: a client with no AP or switch (behind an unmanaged switch) counts too, a missing MAC does not.
        DeviceClientCounts.Site(new string?[] { "00:11:22:33:44:01", "00-11-22-33-44-01", "00:11:22:33:44:02", null, "" })
            .Should().Be(2);
    }
}
