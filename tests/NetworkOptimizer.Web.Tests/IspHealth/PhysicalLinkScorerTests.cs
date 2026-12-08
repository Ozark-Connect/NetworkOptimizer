using FluentAssertions;
using NetworkOptimizer.Web.Services.Monitoring.IspHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.IspHealth;

/// <summary>
/// Unit tests for the pure Access Layer Physical Link scorer: optical (PON/AE) margin-to-floor
/// grading, the bounded born-lossy bracket, the display-only split-ratio inference, DOCSIS RF/FEC
/// (3.0 vs 3.1) scoring, and the cellular signal quality curve.
/// </summary>
public class PhysicalLinkScorerTests
{
    private const double Weight = 0.15;

    private static PhysicalLinkResult ScorePon(double rx, double? worst = null, double? baseline = null,
        bool? operational = null, double? tx = null, bool isXgsPon = false,
        long? fecTotal = null, long? bipTotal = null, double windowDays = 2.0, double? txSpike = null) =>
        PhysicalLinkScorer.Score(new PhysicalLinkInput
        {
            Medium = PhysicalMedium.Pon,
            SourceName = "Test ONT",
            RxPowerMedianDbm = rx,
            RxPowerWorstDbm = worst,
            RxPowerBaselineDbm = baseline,
            PonOperational = operational,
            TxPowerDbm = tx,
            TxPowerSpikeDbm = txSpike ?? tx,   // default: a steady TX (spike == median)
            IsXgsPon = isXgsPon,
            FecErrorsTotal = fecTotal,
            BipErrorsTotal = bipTotal,
            WindowDays = windowDays
        }, expectedUploadMbps: null, Weight);

    // ---- PON receive-power grading ----

    [Fact]
    public void Pon_healthy_rx_scores_high_with_no_issues()
    {
        // TJ's real reading: -22 dBm on a 1:64 split is healthy with margin to the -28 floor.
        var result = ScorePon(-22.0);
        result.Factor.Score.Should().BeInRange(94, 98);
        result.Issues.Should().BeEmpty();
        result.Factor.Weight.Should().Be(Weight);
    }

    [Fact]
    public void Pon_more_insertion_loss_scores_slightly_lower_but_still_healthy()
    {
        // The gentle healthy slope: a deeper-loss but in-spec link reads a touch lower, never a flat 100.
        var shallow = ScorePon(-14.0).Factor.Score!.Value;   // ~1:16, low loss
        var deep = ScorePon(-22.0).Factor.Score!.Value;      // ~1:64, more loss
        shallow.Should().BeGreaterThan(deep);
        deep.Should().BeGreaterThan(90);
    }

    [Fact]
    public void Pon_marginal_rx_penalized_and_raises_warning()
    {
        var result = ScorePon(-26.0);
        result.Factor.Score.Should().BeInRange(40, 75);
        result.Issues.Should().Contain(i => i.Severity == IspIssueSeverity.Warning);
    }

    [Fact]
    public void Pon_below_floor_is_critical_and_near_zero()
    {
        var result = ScorePon(-28.5);
        result.Factor.Score.Should().BeLessThan(10);
        result.Issues.Should().Contain(i => i.Severity == IspIssueSeverity.Critical);
    }

    [Fact]
    public void Pon_born_lossy_bracket_flags_excess_loss_without_baseline()
    {
        // Colder than the coldest realistic 1:64 (~-25.5) is excess loss, not a bigger splitter.
        var result = ScorePon(-26.0);
        result.Issues.Should().Contain(i => i.Title.Contains("excess optical loss"));
    }

    [Fact]
    public void Pon_link_not_operational_caps_score_and_is_critical()
    {
        var result = ScorePon(-22.0, operational: false);
        result.Factor.Score.Should().BeLessThanOrEqualTo(10);
        result.Issues.Should().Contain(i => i.Severity == IspIssueSeverity.Critical && i.Title.Contains("dropped out of O5"));
    }

    [Fact]
    public void Pon_overload_is_penalized()
    {
        var result = ScorePon(-6.0);
        result.Factor.Score.Should().BeLessThan(95);
        result.Issues.Should().Contain(i => i.Title.Contains("too hot"));
    }

    [Fact]
    public void Pon_trend_drop_from_baseline_raises_degrading_issue()
    {
        var result = ScorePon(-22.0, baseline: -19.0);   // fell 3 dB from its own baseline
        result.Issues.Should().Contain(i => i.Title.Contains("degrading"));
    }

    [Fact]
    public void Pon_elevated_errors_cap_score_and_warn()
    {
        // A high absolute error count (well above the ~50/day poor line) caps the optical score and
        // raises an issue, even though the RX reading itself is fine.
        var result = ScorePon(-20.0, fecTotal: 1000, windowDays: 2);   // ~500/day
        result.Factor.Score.Should().BeLessThan(85);
        result.Issues.Should().Contain(i => i.Title.Contains("optical errors accumulating"));
    }

    [Fact]
    public void Pon_zero_errors_do_not_penalize()
    {
        var healthy = ScorePon(-20.0).Factor.Score!.Value;
        var withZeroErrors = ScorePon(-20.0, fecTotal: 0, bipTotal: 0, windowDays: 2);
        withZeroErrors.Factor.Score!.Value.Should().Be(healthy);
        withZeroErrors.Issues.Should().NotContain(i => i.Title.Contains("optical errors"));
    }

    [Fact]
    public void Pon_bip_errors_share_the_same_per_day_line_as_fec()
    {
        // BIP and uncorrectable FEC use the same per-day curve; a high BIP count raises the issue.
        var result = ScorePon(-20.0, bipTotal: 1000, windowDays: 2);   // ~500/day
        result.Issues.Should().Contain(i => i.Title.Contains("optical errors accumulating"));
    }

    [Fact]
    public void Pon_value_text_shows_tx_when_present()
    {
        ScorePon(-20.0, tx: 2.5).Factor.ValueText.Should().Contain("TX");
    }

    [Fact]
    public void Pon_healthy_steady_link_has_no_anomaly_note()
    {
        ScorePon(-22.0).Factor.Description.Should().NotContain("anomaly");
    }

    [Fact]
    public void Pon_dip_appends_anomaly_note_even_without_an_issue()
    {
        // Worst sample well below the (healthy) median: the worst-cap engaged, so a dip was factored
        // in even though no threshold-crossing issue was raised.
        var result = ScorePon(-22.0, worst: -24.0);
        result.Issues.Should().BeEmpty();
        result.Factor.Description.Should().Contain("anomaly");
    }

    [Fact]
    public void Pon_steady_marginal_rx_has_issue_but_no_anomaly_note()
    {
        // A steadily-low RX raises marginal/excess-loss issues but is NOT a transient event - it's
        // visible in the displayed value, so it must not get the "anomaly during this window" note.
        var result = ScorePon(-26.0);
        result.Issues.Should().NotBeEmpty();
        result.Factor.Description.Should().NotContain("anomaly");
    }

    [Fact]
    public void Docsis_steady_hot_power_has_no_anomaly_note()
    {
        var result = ScoreDocsis(dsPower: 10);
        result.Issues.Should().NotBeEmpty();
        result.Factor.Description.Should().NotContain("anomaly");
    }

    [Fact]
    public void Docsis_channel_loss_appends_anomaly_note()
    {
        ScoreDocsis(locked: 24, peak: 32).Factor.Description.Should().Contain("anomaly");
    }

    [Fact]
    public void Pon_high_tx_power_caps_and_warns()
    {
        var result = ScorePon(-22.0, tx: 6.0);   // sustained TX above PonTxPowerHighDbm (4.0)
        result.Factor.Score.Should().BeLessThanOrEqualTo(75);
        result.Issues.Should().Contain(i => i.Title.Contains("transmit power high"));
        // Sustained (median over threshold): "is", and no transient anomaly note.
        result.Factor.Description.Should().NotContain("anomaly");
    }

    [Fact]
    public void Pon_transient_tx_spike_caps_warns_and_notes_anomaly()
    {
        // Displayed (median) TX is normal but the window's highest clean sample spiked over the
        // threshold - the rule grades the spike, and the note explains the value doesn't show it.
        var result = ScorePon(-22.0, tx: 3.0, txSpike: 6.0);
        result.Factor.Score.Should().BeLessThanOrEqualTo(75);
        result.Issues.Should().Contain(i => i.Title.Contains("transmit power high")
                                            && i.Description.Contains("peaked at"));
        result.Factor.Description.Should().Contain("anomaly");
    }

    [Fact]
    public void Pon_normal_tx_spike_does_not_warn()
    {
        // A spike still under the threshold must not trip the rule.
        var result = ScorePon(-22.0, tx: 3.0, txSpike: 3.8);
        result.Issues.Should().NotContain(i => i.Title.Contains("transmit power high"));
    }

    [Fact]
    public void Pon_xgs_tolerates_higher_tx_than_gpon()
    {
        // +7 dBm ONU TX flags on GPON (>+4) but is normal on XGS-PON (<+8), which transmits hotter.
        PhysicalLinkResult Tx7(bool xgs) => PhysicalLinkScorer.Score(new PhysicalLinkInput
        {
            Medium = PhysicalMedium.Pon, SourceName = "ONT", RxPowerMedianDbm = -20.0,
            TxPowerDbm = 7.0, TxPowerSpikeDbm = 7.0, IsXgsPon = xgs
        }, null, Weight);

        Tx7(false).Issues.Should().Contain(i => i.Title.Contains("transmit power high"));
        Tx7(true).Issues.Should().NotContain(i => i.Title.Contains("transmit power high"));
    }

    // ---- Split-ratio inference (display only) ----

    [Theory]
    [InlineData(-16.0, "1:16")]
    [InlineData(-19.5, "1:32")]
    [InlineData(-20.5, "1:32")]   // field calibration: -20.5 stays in the 1:32 realm
    [InlineData(-21.0, "1:64")]
    [InlineData(-22.6, "1:64")]
    public void Split_ratio_inference_snaps_to_nearest_rung(double rx, string expected)
    {
        PhysicalLinkScorer.InferSplitRatio(rx, isXgs: false).Should().Contain(expected);
    }

    [Fact]
    public void Split_ratio_caps_at_1_64_for_very_cold_rx()
    {
        // Deeper than 1:64 is reported as 1:64+/excess, never 1:128.
        PhysicalLinkScorer.InferSplitRatio(-30.0, isXgs: false).Should().Contain("1:64+");
    }

    // ---- Active Ethernet ----

    [Fact]
    public void ActiveEthernet_healthy_rx_scores_high()
    {
        var result = PhysicalLinkScorer.Score(new PhysicalLinkInput
        {
            Medium = PhysicalMedium.ActiveEthernet,
            SourceName = "AE SFP",
            RxPowerMedianDbm = -6.0
        }, null, Weight);
        result.Factor.Score.Should().BeGreaterThan(90);
        result.Issues.Should().BeEmpty();
    }

    // ---- DOCSIS ----

    private static PhysicalLinkResult ScoreDocsis(double? snr = 40, double? dsPower = 0, double? usPower = 44,
        long corr = 1_000_000, long unc = 0, int? locked = 32, int? peak = 32, bool? ofdma = true,
        double? expectedUp = null, double windowDays = 2.0) =>
        PhysicalLinkScorer.Score(new PhysicalLinkInput
        {
            Medium = PhysicalMedium.Docsis,
            SourceName = "Test CM",
            DsSnrDb = snr,
            DsPowerDbmv = dsPower,
            UsPowerDbmv = usPower,
            CorrectablesDelta = corr,
            UncorrectablesDelta = unc,
            LockedDsChannels = locked,
            PeakDsChannels = peak,
            OfdmaActive = ofdma,
            WindowDays = windowDays
        }, expectedUp, Weight);

    private static PhysicalLinkResult ScoreDocsisSplit(long scCorr, long scUnc, long ofdmCorr, long ofdmUnc,
        bool? ofdma = true, double windowDays = 2.0) =>
        PhysicalLinkScorer.Score(new PhysicalLinkInput
        {
            Medium = PhysicalMedium.Docsis,
            SourceName = "Test CM",
            DsSnrDb = 40,
            DsPowerDbmv = 0,
            UsPowerDbmv = 44,
            CorrectablesDelta = scCorr + ofdmCorr,
            UncorrectablesDelta = scUnc + ofdmUnc,
            OfdmCorrectablesDelta = ofdmCorr,
            OfdmUncorrectablesDelta = ofdmUnc,
            LockedDsChannels = 32,
            PeakDsChannels = 32,
            OfdmaActive = ofdma,
            WindowDays = windowDays
        }, null, Weight);

    private const string FecIssue = "DOCSIS: uncorrectable errors";

    [Fact]
    public void Docsis_scqam_damage_hidden_behind_ofdm_correcteds_is_found_once_split()
    {
        // A CGA437A's day: 2,471,879,577 OFDM correcteds against 21,000 SC-QAM, with 30,000 SC-QAM
        // uncorrectables. In the totals the ratio is about 0; the SC-QAM part alone is 59%.
        const long ofdmCorr = 2_471_879_577, scCorr = 21_000, scUnc = 30_000;

        var legacy = ScoreDocsis(corr: scCorr + ofdmCorr, unc: scUnc);
        var split = ScoreDocsisSplit(scCorr, scUnc, ofdmCorr, ofdmUnc: 0);

        legacy.Issues.Should().NotContain(i => i.Title == FecIssue);
        split.Issues.Should().ContainSingle(i => i.Title == FecIssue)
            .Which.Description.Should().Contain("58.8% of errored codewords");
        split.Factor.Score!.Value.Should().BeLessThan(legacy.Factor.Score!.Value);
    }

    [Fact]
    public void Docsis_ofdm_only_uncorrectables_score_on_the_ofdm_thresholds()
    {
        // 15,000 OFDM uncorrectables a day is under the OFDM good line (20,000), even on a plant
        // the scorer reads as 3.0, where the totals would meet the SC-QAM poor line.
        var split = ScoreDocsisSplit(scCorr: 1_000, scUnc: 0, ofdmCorr: 1_000_000_000, ofdmUnc: 30_000, ofdma: false);
        var legacy = ScoreDocsis(corr: 1_000_001_000, unc: 30_000, ofdma: false);

        split.Issues.Should().BeEmpty();
        split.Factor.Description.Should().Contain("~0/day SC-QAM, ~15000/day OFDM");
        split.Factor.Score!.Value.Should().BeGreaterThan(legacy.Factor.Score!.Value);
    }

    [Fact]
    public void Docsis_ofdm_uncorrectables_past_the_ofdm_poor_line_raise_the_issue()
    {
        var result = ScoreDocsisSplit(scCorr: 1_000, scUnc: 0, ofdmCorr: 1_000_000_000, ofdmUnc: 500_000);

        result.Issues.Should().ContainSingle(i => i.Title == FecIssue)
            .Which.Description.Should().Contain("~250000/day OFDM");
    }

    [Fact]
    public void Docsis_window_without_the_ofdm_split_scores_on_the_totals()
    {
        // History written before the split carries no OFDM part: the totals score as before it.
        var fec = PhysicalLinkScorer.ScoreFec(1_000_000, 30_000, ofdmCorr: null, ofdmUnc: null, windowDays: 2, isOfdm: true);

        fec.Ratio.Should().BeApproximately(30_000.0 / 1_030_000, 1e-12);
        fec.RateText.Should().Be("~15000/day");
        ScoreDocsis(corr: 1_000_000, unc: 30_000).Factor.Description.Should().Contain("FEC 2.9% uncorr (~15000/day)");
    }

    [Fact]
    public void Docsis_split_scqam_part_never_goes_negative()
    {
        // A counter reset can leave the OFDM part above the total for one window.
        var fec = PhysicalLinkScorer.ScoreFec(100, 5, ofdmCorr: 200, ofdmUnc: 10, windowDays: 1, isOfdm: true);

        fec.Ratio.Should().Be(0);
        fec.RateText.Should().Be("~0/day SC-QAM, ~10/day OFDM");
    }

    [Fact]
    public void Docsis_healthy_scores_high_with_no_issues()
    {
        var result = ScoreDocsis();
        result.Factor.Score.Should().BeGreaterThan(92);
        result.Issues.Should().BeEmpty();
    }

    [Fact]
    public void Docsis_31_tolerates_a_higher_absolute_uncorrectable_rate()
    {
        // Same uncorrectable count: 3.1 OFDM processes ~10x the codewords, so its allowable per-day
        // rate is higher and it scores above 3.0 SC-QAM for the same absolute count.
        var ofdm = ScoreDocsis(corr: 1_000_000, unc: 30_000, ofdma: true).Factor.Score!.Value;
        var scqam = ScoreDocsis(corr: 1_000_000, unc: 30_000, ofdma: false).Factor.Score!.Value;
        ofdm.Should().BeGreaterThan(scqam);
    }

    [Fact]
    public void Docsis_plant_generation_inferred_from_plan_speed_when_no_ofdma_reading()
    {
        // No live OFDMA reading, but a >50 Mbps plan implies OFDMA - more codewords, higher allowable rate.
        var byPlan = ScoreDocsis(corr: 1_000_000, unc: 30_000, ofdma: null, expectedUp: 200).Factor.Score!.Value;
        var legacy = ScoreDocsis(corr: 1_000_000, unc: 30_000, ofdma: null, expectedUp: 20).Factor.Score!.Value;
        byPlan.Should().BeGreaterThan(legacy);
    }

    [Fact]
    public void Docsis_high_ratio_but_low_rate_scores_ok_and_no_issue()
    {
        // The real-world case: uncorrectables are a high fraction of ERRORED codewords (30%) but the
        // absolute rate is low. The rate half keeps the FEC score healthy and the issue (gated at the
        // 40% ratio line, here just below... actually 30% < 40%) does not fire.
        var result = ScoreDocsis(corr: 700, unc: 300, ofdma: true);   // ratio 30%, ~150/day
        result.Factor.Score.Should().BeGreaterThan(85);
        result.Issues.Should().NotContain(i => i.Title.Contains("uncorrectable"));
    }

    [Fact]
    public void Docsis_high_ratio_on_a_handful_of_uncorrectables_is_not_judged()
    {
        // 3 SC-QAM uncorrectables against 2 correcteds in 2 days: 60%, but too few to mean anything.
        var split = ScoreDocsisSplit(scCorr: 2, scUnc: 3, ofdmCorr: 1_000_000_000, ofdmUnc: 0);
        var legacy = ScoreDocsis(corr: 2, unc: 3, ofdma: false);

        split.Issues.Should().NotContain(i => i.Title == FecIssue);
        legacy.Issues.Should().NotContain(i => i.Title == FecIssue);
        PhysicalLinkScorer.ScoreFec(2, 3, 0, 0, windowDays: 2, isOfdm: true).Score.Should().BeGreaterThan(99);
    }

    [Fact]
    public void Docsis_high_ratio_below_the_good_rate_is_not_judged()
    {
        // A 3.0 plant's ordinary day: ~1,000 uncorrectables at 45%. The rate is under the good line.
        var result = ScoreDocsis(corr: 2_400, unc: 2_000, ofdma: false);
        result.Issues.Should().NotContain(i => i.Title == FecIssue);
    }

    [Fact]
    public void Docsis_uncorrectable_ratio_over_40pct_raises_issue()
    {
        var result = ScoreDocsis(corr: 4_000, unc: 6_000, ofdma: true);   // ratio 60% > 40%, ~3,000/day
        result.Issues.Should().Contain(i => i.Title.Contains("uncorrectable"));
    }

    [Fact]
    public void Docsis_hot_downstream_recommends_attenuator()
    {
        var result = ScoreDocsis(dsPower: 10);
        result.Issues.Should().Contain(i => i.Title.Contains("downstream power too hot")
            && i.Recommendation!.Contains("attenuator"));
    }

    [Fact]
    public void Docsis_high_upstream_flags_straining()
    {
        var result = ScoreDocsis(usPower: 52);
        result.Issues.Should().Contain(i => i.Title.Contains("upstream transmit power high"));
    }

    [Fact]
    public void Docsis_channel_loss_caps_score()
    {
        var result = ScoreDocsis(locked: 24, peak: 32);   // dropped 8 channels
        result.Factor.Score.Should().BeLessThanOrEqualTo(40);
        result.Issues.Should().Contain(i => i.Title.Contains("channels dropped"));
    }

    [Fact]
    public void Docsis_no_metrics_yields_null_factor()
    {
        var result = PhysicalLinkScorer.Score(new PhysicalLinkInput
        {
            Medium = PhysicalMedium.Docsis,
            SourceName = "Dead CM"
        }, null, Weight);
        result.Factor.Score.Should().BeNull();
    }

    // ---- Cellular ----

    [Theory]
    [InlineData(100, 100)]
    [InlineData(95, 100)]
    [InlineData(90, 98)]
    [InlineData(84, 96)]   // between anchors: linear (96.2)
    [InlineData(80, 95)]
    [InlineData(60, 88)]
    [InlineData(40, 75)]
    [InlineData(25, 55)]
    [InlineData(10, 20)]
    [InlineData(0, 0)]
    public void Cellular_signal_quality_maps_through_the_curve(int quality, int expected)
    {
        var result = PhysicalLinkScorer.Score(new PhysicalLinkInput
        {
            Medium = PhysicalMedium.Cellular,
            SourceName = "U5G",
            SignalQuality = quality,
            NetworkMode = "5G SA"
        }, null, Weight);
        result.Factor.Score.Should().Be(expected);
    }

    [Fact]
    public void Cellular_excellent_signal_scores_high_with_no_issue()
    {
        var result = PhysicalLinkScorer.Score(new PhysicalLinkInput
        {
            Medium = PhysicalMedium.Cellular,
            SourceName = "U5G",
            SignalQuality = 80,
            NetworkMode = "5G SA"
        }, null, Weight);
        result.Factor.Score.Should().Be(95);
        result.Factor.ValueText.Should().Contain("Signal 80/100");
        result.Issues.Should().BeEmpty();
    }

    [Fact]
    public void Cellular_sustained_dip_pulls_the_score_halfway_down()
    {
        // Median 80 scores 95; a 10th percentile of 25 scores 55; the cap averages them to 75.
        var result = PhysicalLinkScorer.Score(new PhysicalLinkInput
        {
            Medium = PhysicalMedium.Cellular,
            SourceName = "U5G",
            SignalQuality = 80,
            SignalQualityWorst = 25
        }, null, Weight);
        result.Factor.Score.Should().Be(75);
    }

    [Fact]
    public void Cellular_steady_signal_is_not_capped()
    {
        var result = PhysicalLinkScorer.Score(new PhysicalLinkInput
        {
            Medium = PhysicalMedium.Cellular,
            SourceName = "U5G",
            SignalQuality = 80,
            SignalQualityWorst = 80
        }, null, Weight);
        result.Factor.Score.Should().Be(95);
    }

    [Fact]
    public void Cellular_poor_signal_raises_warning()
    {
        var result = PhysicalLinkScorer.Score(new PhysicalLinkInput
        {
            Medium = PhysicalMedium.Cellular,
            SourceName = "U5G",
            SignalQuality = 18
        }, null, Weight);
        result.Issues.Should().Contain(i => i.Severity == IspIssueSeverity.Warning);
    }

    [Fact]
    public void Cellular_5g_to_lte_downgrade_only_dings_when_5g_capable()
    {
        var capable = PhysicalLinkScorer.Score(new PhysicalLinkInput
        {
            Medium = PhysicalMedium.Cellular,
            SourceName = "U5G",
            SignalQuality = 70,
            NetworkModeDowngraded = true,
            Is5gCapable = true
        }, null, Weight);
        capable.Issues.Should().Contain(i => i.Title.Contains("downgraded to LTE"));

        var lteOnly = PhysicalLinkScorer.Score(new PhysicalLinkInput
        {
            Medium = PhysicalMedium.Cellular,
            SourceName = "LTE modem",
            SignalQuality = 70,
            NetworkModeDowngraded = true,
            Is5gCapable = false
        }, null, Weight);
        lteOnly.Issues.Should().NotContain(i => i.Title.Contains("downgraded"));
    }
}
