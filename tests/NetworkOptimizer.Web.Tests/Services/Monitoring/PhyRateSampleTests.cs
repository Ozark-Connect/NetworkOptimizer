using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.WiFi.Helpers;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring;

/// <summary>Which client samples rate at signal is built from, and the 3 dB buckets they fall in.</summary>
public class PhyRateSampleTests
{
    [Theory]
    [InlineData("5ghz")]
    [InlineData("6ghz")]
    public void TheFloor_IsWhereTheAppsGoodSignalEnds(string band)
    {
        // Storage cannot reference SignalClassification, so this keeps the two together.
        var floor = MonitoringInfluxClient.PhySignalFloorDbm(band);
        SignalClassification.GetSignalClass(floor, band).Should().Be("signal-good");
        SignalClassification.GetSignalClass(floor - 1, band).Should().Be("signal-fair");
    }

    [Theory]
    [InlineData("5ghz", -70, true)]
    [InlineData("5ghz", -71, false)]
    [InlineData("6ghz", -71, true)]
    [InlineData("6ghz", -78, true)]
    [InlineData("6ghz", -79, false)]
    public void ASampleCounts_DownToItsBandsFloor(string band, double signal, bool counts) =>
        MonitoringInfluxClient.PhySampleCounts(band, signal, 1_200_000, 0).Should().Be(counts);

    [Theory]
    [InlineData(1_200_000, 5.0, true)]
    [InlineData(1_200_000, 6.0, false)]
    [InlineData(1_200_000, null, true)]
    [InlineData(0, 0.0, false)]
    public void AStaleOrMissingRate_DoesNotCount(double tx, double? idle, bool counts) =>
        MonitoringInfluxClient.PhySampleCounts("6ghz", -60, tx, idle).Should().Be(counts);

    [Theory]
    [InlineData(-65, -67)]
    [InlineData(-67, -67)]
    [InlineData(-64, -64)]
    [InlineData(-68, -70)]
    [InlineData(-70, -70)]
    [InlineData(-77, -79)]
    [InlineData(-78, -79)]
    public void Buckets_KeepTheNamesStoredHoursUse(double signal, int bucket) =>
        MonitoringInfluxClient.PhySignalBucket(signal).Should().Be(bucket);
}
