using FluentAssertions;
using NetworkOptimizer.WiFi.Analyzers;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

public class SiteHealthScorerAirtimeTests
{
    private static RadioSnapshot Radio(double? live, double? hour = null, RadioTopRetryClient? top = null) => new()
    {
        Band = RadioBand.Band5GHz, Channel = 36, ClientCount = 5,
        TxRetriesPct = live, HourTxRetryPct = hour, HourTopRetryClient = top
    };

    private static (int Score, string Rate, int Impact) Airtime(params RadioSnapshot[] radios)
    {
        var ap = new AccessPointSnapshot { Mac = "aa:bb:cc:dd:ee:01", Name = "AP-1", Radios = [.. radios] };
        var client = new WirelessClientSnapshot { Mac = "aa:bb:cc:dd:ee:10", Band = RadioBand.Band5GHz, WifiProtocol = "ax" };
        var airtime = new SiteHealthScorer().Calculate([ap], [client]).AirtimeEfficiency;
        var factor = airtime.Factors.Single(f => f.Name == "Average TX retry rate");
        return (airtime.Score, factor.Value, factor.Impact);
    }

    [Fact]
    public void Without_an_hour_the_latest_reading_scores_as_before()
    {
        Airtime(Radio(20), Radio(4)).Should().Be((94, "12.0%", -15));
        Airtime(Radio(null)).Should().Be((100, "0.0%", 0));
    }

    [Fact]
    public void The_hour_replaces_the_latest_reading_both_ways()
    {
        Airtime(Radio(live: 48, hour: 4)).Should().Be((98, "4.0%", 0));
        Airtime(Radio(live: 2, hour: 20)).Should().Be((90, "20.0%", -15));
    }

    [Fact]
    public void One_clients_retries_do_not_count_against_the_radio()
    {
        var top = new RadioTopRetryClient("aa:bb:cc:dd:ee:10", "Laptop", 80, 21, 4);

        Airtime(Radio(live: 20, hour: 20, top: top)).Should().Be((98, "4.0%", 0));
        Airtime(Radio(live: 20, hour: 20, top: top with { PctWithout = 16 })).Should().Be((90, "20.0%", -15));
    }
}
