using FluentAssertions;
using NetworkOptimizer.Core.Models;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Rules;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

public class HighTxRetryRuleTests
{
    private readonly HighTxRetryRule _rule = new();

    private static AccessPointSnapshot Ap(RadioBand band, double retries, int clients, int? busy = null, int? interference = null) => new()
    {
        Mac = "aa:bb:cc:dd:ee:01",
        Name = "AP-1",
        Status = new(DeviceStatusKind.Online, "Online"),
        Radios = new()
        {
            new RadioSnapshot
            {
                Band = band, Channel = 6, TxRetriesPct = retries, ClientCount = clients,
                MeasuredUtilization = busy, MeasuredInterference = interference
            }
        }
    };

    private static WiFiOptimizerContext Context(params AccessPointSnapshot[] aps) => new()
    {
        AccessPoints = aps.ToList(), Clients = [], Wlans = [], Networks = [], LegacyClients = [], SteerableClients = []
    };

    [Theory]
    [InlineData(RadioBand.Band2_4GHz, 18.3, false)]
    [InlineData(RadioBand.Band2_4GHz, 26.0, true)]
    [InlineData(RadioBand.Band5GHz, 14.0, false)]
    [InlineData(RadioBand.Band5GHz, 16.0, true)]
    [InlineData(RadioBand.Band6GHz, 9.0, false)]
    [InlineData(RadioBand.Band6GHz, 11.0, true)]
    public void The_bar_is_per_band(RadioBand band, double retries, bool raised)
    {
        var issue = _rule.Evaluate(Context(Ap(band, retries, 4)));

        (issue != null).Should().Be(raised);
    }

    [Fact]
    public void Each_radio_links_to_its_clients_on_that_band()
    {
        var issue = _rule.Evaluate(Context(Ap(RadioBand.Band5GHz, 18.5, 3)))!;

        issue.AffectedLinks.Should().ContainSingle()
            .Which.Url.Should().Be("./wifi-optimizer?tab=client&ap=aa%3Abb%3Acc%3Add%3Aee%3A01&band=5");
        issue.AffectedEntity.Should().Be("AP-1 (5 GHz 18.5%, 3 clients, threshold 15%)");
    }

    [Fact]
    public void Two_clients_are_not_a_radio_problem()
    {
        _rule.Evaluate(Context(Ap(RadioBand.Band5GHz, 30, 2))).Should().BeNull();
    }

    [Theory]
    [InlineData(RadioBand.Band2_4GHz, 41.0)]
    [InlineData(RadioBand.Band5GHz, 30.0)]
    [InlineData(RadioBand.Band6GHz, 20.0)]
    public void The_bands_critical_rate_makes_it_critical(RadioBand band, double retries)
    {
        var issue = _rule.Evaluate(Context(Ap(band, retries, 3)))!;

        issue.Severity.Should().Be(HealthIssueSeverity.Critical);
        issue.ScoreImpact.Should().Be(-12);
    }

    [Fact]
    public void A_console_radio_says_nothing_about_the_cause()
    {
        var issue = _rule.Evaluate(Context(Ap(RadioBand.Band5GHz, 20, 4)))!;

        issue.Severity.Should().Be(HealthIssueSeverity.Warning);
        issue.Description.Should().EndWith("which then transmit at the same time.");
        issue.AffectedEntity.Should().Be("AP-1 (5 GHz 20.0%, 4 clients, threshold 15%)");
    }

    [Fact]
    public void Measured_contention_names_the_cause()
    {
        var issue = _rule.Evaluate(Context(Ap(RadioBand.Band5GHz, 20, 4, busy: 60, interference: 35)))!;

        issue.Description.Should().EndWith(" AP-1 5 GHz: other devices use 35% of this channel's airtime.");
        issue.Recommendation.Should().Be("Move this radio to a quieter channel: run the Channel Recommendation on Channels.");
    }

    [Fact]
    public void Measured_quiet_air_names_the_other_cause()
    {
        var issue = _rule.Evaluate(Context(Ap(RadioBand.Band5GHz, 20, 4, busy: 12, interference: 3)))!;

        issue.Description.Should().EndWith(" AP-1 5 GHz: the channel is quiet (12% busy), so the cause is weak signal, or clients too far apart to hear each other that transmit at the same time.");
        issue.Recommendation.Should().StartWith("Check the weak-signal clients on this radio first.");
    }

    [Fact]
    public void A_measured_cause_is_said_once()
    {
        // The screenshot case: one quiet radio. The general causes would repeat the measured one.
        var issue = _rule.Evaluate(Context(Ap(RadioBand.Band5GHz, 22.2, 3, busy: 2, interference: 1)))!;

        issue.Description.Should().StartWith("1 radio has more retries than normal for its band, across 3 clients. Retries waste airtime. AP-1 5 GHz:");
        issue.Description.Should().NotContain("The usual causes");
    }

    [Fact]
    public void An_unmeasured_radio_keeps_the_general_causes_and_advice()
    {
        var ap1 = Ap(RadioBand.Band5GHz, 20, 4, busy: 12, interference: 3);
        var ap2 = Ap(RadioBand.Band5GHz, 20, 4);
        ap2.Mac = "aa:bb:cc:dd:ee:02";
        ap2.Name = "AP-2";

        var issue = _rule.Evaluate(Context(ap1, ap2))!;

        issue.Description.Should().StartWith("2 radios have more retries than normal for their band, across 8 clients.");
        issue.Description.Should().Contain("The usual causes are");
        issue.Recommendation.Should().StartWith("Check these radios for interference");
    }

    private static AccessPointSnapshot HourAp(double live, double? hour, double? peak = null, int clients = 4, RadioTopRetryClient? top = null)
    {
        var ap = Ap(RadioBand.Band5GHz, live, clients);
        ap.Radios[0].HourTxRetryPct = hour;
        ap.Radios[0].HourTxRetryPeakPct = peak;
        ap.Radios[0].HourTopRetryClient = top;
        return ap;
    }

    private static RadioTopRetryClient Top(double radio, double? without, double share = 76) =>
        new("aa:bb:cc:dd:ee:10", "Laptop", share, radio, without);

    [Fact]
    public void A_burst_in_a_quiet_hour_raises_nothing()
    {
        _rule.EvaluateAll(Context(HourAp(live: 47.3, hour: 8.9, peak: 47.3))).Should().BeEmpty();
    }

    [Fact]
    public void A_bad_hour_is_raised_whatever_the_latest_reading_says()
    {
        var issue = _rule.EvaluateAll(Context(HourAp(live: 4, hour: 18.24, peak: 47.3, clients: 5))).Should().ContainSingle().Which;

        issue.Severity.Should().Be(HealthIssueSeverity.Warning);
        issue.AffectedEntity.Should().Be("AP-1 (5 GHz 18.2% over the last hour, peak 47.3%, 5 clients, threshold 15%)");
    }

    [Fact]
    public void The_hour_decides_critical_not_its_peak()
    {
        _rule.Evaluate(Context(HourAp(live: 60, hour: 20, peak: 60)))!.Severity.Should().Be(HealthIssueSeverity.Warning);
        _rule.Evaluate(Context(HourAp(live: 5, hour: 31, peak: 60)))!.Severity.Should().Be(HealthIssueSeverity.Critical);
    }

    [Fact]
    public void A_radio_normal_without_its_top_client_is_info_and_costs_nothing()
    {
        var ap = HourAp(live: 20, hour: 20, peak: 30, top: Top(radio: 21, without: 6.2));
        ap.Radios[0].ClientCount = 20;

        var issue = _rule.EvaluateAll(Context(ap)).Should().ContainSingle().Which;

        issue.Severity.Should().Be(HealthIssueSeverity.Info);
        issue.ScoreImpact.Should().Be(0);
        issue.Description.Should().Be("Laptop causes 76% of the retries on AP-1 5 GHz. Without it, the radio is at 6.2%, which is normal for its band.");
        issue.AffectedLinks[0].Url.Should().Be("./wifi-optimizer?tab=client&client=aa%3Abb%3Acc%3Add%3Aee%3A10");
        HighTxRetryRule.ScoredRate(ap.Radios[0]).Should().Be(6.2);
    }

    [Theory]
    [InlineData(21.0, 17.0)]   // the others are over the bar too
    [InlineData(21.0, null)]   // the others sent too little to tell
    [InlineData(12.0, 4.0)]    // the agent's own count is under the bar: another hour than the console's
    public void A_radio_still_bad_without_it_stays_the_radios_issue(double radio, double? without)
    {
        var ap = HourAp(live: 20, hour: 20, peak: 30, top: Top(radio, without, share: 40));

        var issue = _rule.EvaluateAll(Context(ap)).Should().ContainSingle().Which;

        issue.Severity.Should().Be(HealthIssueSeverity.Warning);
        issue.Description.Should().Contain("Laptop causes 40% of the retries on AP-1 5 GHz.");
        HighTxRetryRule.ScoredRate(ap.Radios[0]).Should().Be(20);
    }

    [Fact]
    public void A_client_with_a_small_share_is_not_named()
    {
        _rule.Evaluate(Context(HourAp(live: 20, hour: 20, top: Top(21, 20, share: 12))))!.Description.Should().NotContain("Laptop");
    }

    [Fact]
    public void One_radio_of_each_kind_gives_one_issue_of_each_with_its_own_key()
    {
        var shared = HourAp(live: 20, hour: 20);
        var lone = HourAp(live: 20, hour: 20, top: Top(21, 6));
        lone.Mac = "aa:bb:cc:dd:ee:02";
        lone.Name = "AP-2";

        var issues = _rule.EvaluateAll(Context(shared, lone)).ToList();

        issues.Select(i => i.Severity).Should().Equal(HealthIssueSeverity.Warning, HealthIssueSeverity.Info);
        issues[0].AffectedEntity.Should().NotContain("AP-2");
        issues.Select(i => i.Key).Should().OnlyHaveUniqueItems();
    }
}
