using FluentAssertions;
using NetworkOptimizer.Web.Services.DevicePage;
using NetworkOptimizer.WiFi;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests.DevicePage;

public class DeviceWifiMetricsTests
{
    private static readonly DateTime From = new(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Step = TimeSpan.FromMinutes(5);

    private static SiteWiFiMetrics Row(int minute, double? airtime24, double? airtime5 = null) => new()
    {
        Timestamp = new DateTimeOffset(From.AddMinutes(minute)),
        ByBand = new()
        {
            [RadioBand.Band2_4GHz] = new BandMetrics { ChannelUtilization = airtime24 },
            [RadioBand.Band5GHz] = new BandMetrics { ChannelUtilization = airtime5 },
            [RadioBand.Band6GHz] = new BandMetrics(),
        },
    };

    [Fact]
    public void Build_KeepsOnlyTheWindow_OldestFirst()
    {
        var lines = DeviceWifiMetrics.Build([Row(10, 30), Row(-5, 90), Row(5, 20), Row(65, 80)], From, From.AddHours(1), Step);

        lines["airtime"]["2g"].Select(p => p.Value).Should().Equal(20, 30);
    }

    [Fact]
    public void Build_LeavesOutBandsAndMetricsWithNoReading()
    {
        var lines = DeviceWifiMetrics.Build([Row(0, 20, 10), Row(5, 20, 11)], From, From.AddHours(1), Step);

        lines["airtime"].Keys.Should().Equal("2g", "5g");
        lines.Should().NotContainKey("interference");
    }

    [Fact]
    public void Build_ARadioThatSentNothingHasZeroRetries_AndAMissingRadioHasNoLine()
    {
        var busy = Row(5, 20);
        busy.ByBand[RadioBand.Band2_4GHz].TxRetryPct = 12;

        var retries = DeviceWifiMetrics.Build([Row(0, 20), busy, Row(10, 20)], From, From.AddHours(1), Step)["retries"];

        retries.Keys.Should().Equal("2g");
        retries["2g"].Select(p => p.Value).Should().Equal(0, 12, 0);
    }

    [Fact]
    public void Build_BreaksTheLineOverMissingIntervals_NotOverOneLatePoint()
    {
        var lines = DeviceWifiMetrics.Build([Row(0, 1), Row(10, 2), Row(40, 3)], From, From.AddHours(1), Step);

        lines["airtime"]["2g"].Select(p => p.Value).Should().Equal(1, 2, null, 3);
        lines["airtime"]["2g"][2].Time.Should().Be(From.AddMinutes(15));
    }

    [Fact]
    public void Build_ZeroIsAReading()
    {
        DeviceWifiMetrics.Build([Row(0, 0)], From, From.AddHours(1), Step)["airtime"]["2g"].Single().Value.Should().Be(0);
    }

    [Fact]
    public void Clients_AreWholeNumbersPerBand_AndBreakOverMissingReadings()
    {
        var minute = TimeSpan.FromMinutes(1);
        var lines = DeviceWifiMetrics.Clients(new Dictionary<string, List<(DateTime Time, double Value)>>
        {
            ["client_count_5g"] = [(From.AddMinutes(1), 4.5), (From, 3.2), (From.AddMinutes(9), 0)],
            ["client_count_6g"] = [],
        }, minute);

        lines.Keys.Should().Equal("5g");
        lines["5g"].Select(p => p.Value).Should().Equal(3, 4, null, 0);
    }

    [Theory]
    [InlineData(0.25, "FiveMinutes")]
    [InlineData(6, "FiveMinutes,Hourly")]
    [InlineData(24, "FiveMinutes,Hourly")]
    [InlineData(168, "Hourly,Daily")]
    [InlineData(720, "Daily")]
    public void Granularities_FinestFirst_AndNoStepTooCoarseForTheWindow(double hours, string expected)
    {
        string.Join(",", DeviceWifiMetrics.Granularities(TimeSpan.FromHours(hours))).Should().Be(expected);
    }

    [Theory]
    [InlineData("aa:bb:cc:dd:ee:ff")]
    [InlineData("AA-BB-CC-DD-EE-FF")]
    [InlineData("aabbccddeeff")]
    public void The_console_is_asked_by_a_MAC_with_colons(string mac) =>
        Assert.Equal("aa:bb:cc:dd:ee:ff", DeviceWifiMetrics.ConsoleMac(mac));
}
