using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.ApAgent;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ApAgent;

public class MeasuredClientReducerTests
{
    private const string CoveredAp = "aa:bb:cc:dd:ee:01";
    private const string BareAp = "aa:bb:cc:dd:ee:02";
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(90);

    /// <summary>An agent-written row: the counters exist only on the AP Agent path.</summary>
    private static MonitoringInfluxClient.WifiClientSamplePoint AgentRow(
        string clientMac,
        string apMac,
        DateTime at,
        string band = "5ghz",
        double signal = -54,
        int rssi = 38) => new()
        {
            Time = at,
            ApMac = apMac,
            Band = band,
            ClientMac = clientMac,
            SignalDbm = signal,
            NoiseDbm = -92,
            Rssi = rssi,
            TxRateKbps = 2_161_800,
            RxRateKbps = 1_080_900,
            Channel = 44,
            ChannelWidth = 80,
            Satisfaction = 97,
            Nss = 2,
            Ccq = 950,
            TxRetries = 42,
            TxAttempts = 5000,
            LatencyAvgMs = 3.2,
        };

    /// <summary>A console-written row: the same measurement, none of the agent-only fields.</summary>
    private static MonitoringInfluxClient.WifiClientSamplePoint ConsoleRow(
        string clientMac,
        string apMac,
        DateTime at) => new()
        {
            Time = at,
            ApMac = apMac,
            Band = "2.4ghz",
            ClientMac = clientMac,
            SignalDbm = -70,
            TxRateKbps = 100_000,
            RxRateKbps = 90_000,
            Channel = 6,
            ChannelWidth = 20,
        };

    private static IReadOnlySet<string> Covered(params string[] macs) =>
        macs.ToHashSet(StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void TellsAnAgentRowFromAConsoleRow()
    {
        MeasuredClientReducer.IsAgentMeasured(AgentRow("00:11:22:33:44:55", CoveredAp, Now)).Should().BeTrue();
        MeasuredClientReducer.IsAgentMeasured(ConsoleRow("00:11:22:33:44:55", CoveredAp, Now)).Should().BeFalse();
    }

    [Theory]
    [InlineData("2.4ghz", RadioBand.Band2_4GHz)]
    [InlineData("5ghz", RadioBand.Band5GHz)]
    [InlineData("6ghz", RadioBand.Band6GHz)]
    [InlineData("ng", RadioBand.Unknown)]
    [InlineData(null, RadioBand.Unknown)]
    public void MapsTheBandTag(string? tag, RadioBand expected)
        => MeasuredClientReducer.BandFromTag(tag).Should().Be(expected);

    [Fact]
    public void KeepsOnlyTheAccessPointsThatAreCovered()
    {
        var rows = new[]
        {
            AgentRow("00:11:22:33:44:55", CoveredAp, Now),
            AgentRow("00:11:22:33:44:66", BareAp, Now),
        };

        var result = MeasuredClientReducer.Reduce(rows, Covered(CoveredAp), null, Now, MaxAge);

        result.Should().ContainKey(CoveredAp);
        result.Should().NotContainKey(BareAp);
        result[CoveredAp].Should().HaveCount(1);
    }

    [Fact]
    public void DropsConsoleWrittenRowsOnACoveredAccessPoint()
    {
        var rows = new[] { ConsoleRow("00:11:22:33:44:55", CoveredAp, Now) };

        var result = MeasuredClientReducer.Reduce(rows, Covered(CoveredAp), null, Now, MaxAge);

        result.Should().BeEmpty();
    }

    [Fact]
    public void DropsAReadingOlderThanTheAgeGate()
    {
        var rows = new[] { AgentRow("00:11:22:33:44:55", CoveredAp, Now - TimeSpan.FromMinutes(2)) };

        var result = MeasuredClientReducer.Reduce(rows, Covered(CoveredAp), null, Now, MaxAge);

        result.Should().BeEmpty();
    }

    [Fact]
    public void KeepsTheNewestReadingPerClient()
    {
        var rows = new[]
        {
            AgentRow("00:11:22:33:44:55", CoveredAp, Now - TimeSpan.FromSeconds(60), signal: -80),
            AgentRow("00:11:22:33:44:55", CoveredAp, Now - TimeSpan.FromSeconds(10), signal: -54),
        };

        var result = MeasuredClientReducer.Reduce(rows, Covered(CoveredAp), null, Now, MaxAge);

        result[CoveredAp].Should().HaveCount(1);
        result[CoveredAp][0].Signal.Should().Be(-54);
    }

    [Fact]
    public void MapsSignalToDbmAndRssiToSnr()
    {
        var rows = new[] { AgentRow("00:11:22:33:44:55", CoveredAp, Now, signal: -54, rssi: 38) };

        var client = MeasuredClientReducer.Reduce(rows, Covered(CoveredAp), null, Now, MaxAge)[CoveredAp][0];

        client.Signal.Should().Be(-54);
        client.Rssi.Should().Be(38);
        client.Noise.Should().Be(-92);
    }

    [Fact]
    public void CarriesRatesInKbpsAndTheActiveLinkGeometry()
    {
        var rows = new[] { AgentRow("00:11:22:33:44:55", CoveredAp, Now) };

        var client = MeasuredClientReducer.Reduce(rows, Covered(CoveredAp), null, Now, MaxAge)[CoveredAp][0];

        client.TxRate.Should().Be(2_161_800);
        client.RxRate.Should().Be(1_080_900);
        client.Band.Should().Be(RadioBand.Band5GHz);
        client.Channel.Should().Be(44);
        client.ChannelWidth.Should().Be(80);
    }

    [Fact]
    public void ProducesOneClientForAnMloRecordKeyedOnItsMldMac()
    {
        // The agent folds an MLO client onto its MLD MAC before anything is written, so the series
        // holds one row per client rather than one per link.
        var rows = new[]
        {
            AgentRow("00:11:22:33:44:55", CoveredAp, Now - TimeSpan.FromSeconds(30), band: "6ghz"),
            AgentRow("00:11:22:33:44:55", CoveredAp, Now, band: "6ghz"),
        };

        var result = MeasuredClientReducer.Reduce(rows, Covered(CoveredAp), null, Now, MaxAge);

        result[CoveredAp].Should().HaveCount(1);
        result[CoveredAp][0].Mac.Should().Be("00:11:22:33:44:55");
    }

    [Fact]
    public void ReportsTheBandsAClientHasBeenSeenOn()
    {
        var rows = new[] { AgentRow("00:11:22:33:44:55", CoveredAp, Now) };
        var bands = new Dictionary<string, IReadOnlyCollection<string>>
        {
            ["00:11:22:33:44:55"] = new[] { "2.4ghz", "5ghz" },
        };

        var client = MeasuredClientReducer.Reduce(rows, Covered(CoveredAp), bands, Now, MaxAge)[CoveredAp][0];

        client.ObservedBands.Should().BeEquivalentTo(new[] { RadioBand.Band2_4GHz, RadioBand.Band5GHz });
    }

    [Fact]
    public void ReducesHistoryToOnePointPerBucket()
    {
        var bucket = TimeSpan.FromMinutes(5);
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var rows = new[]
        {
            AgentRow("00:11:22:33:44:55", CoveredAp, start, signal: -80),
            AgentRow("00:11:22:33:44:55", CoveredAp, start.AddMinutes(2), signal: -54),
            AgentRow("00:11:22:33:44:55", CoveredAp, start.AddMinutes(7), signal: -60),
        };

        var samples = MeasuredClientReducer.ReduceHistory(rows, bucket);

        samples.Should().HaveCount(2);
        samples[0].Signal.Should().Be(-67);
        samples[1].Signal.Should().Be(-60);
        samples[0].Timestamp.UtcDateTime.Should().Be(start);
        samples[1].Timestamp.UtcDateTime.Should().Be(start.AddMinutes(5));
    }

    [Fact]
    public void AveragesRatesAndIgnoresRowsWithoutOne()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var rows = new[]
        {
            AgentRow("00:11:22:33:44:55", CoveredAp, start) with { TxRateKbps = 60_000, RxRateKbps = 20_000 },
            AgentRow("00:11:22:33:44:55", CoveredAp, start.AddMinutes(1)) with { TxRateKbps = 40_000, RxRateKbps = null },
            AgentRow("00:11:22:33:44:55", CoveredAp, start.AddMinutes(2)) with { TxRateKbps = null, RxRateKbps = 0 },
        };

        var sample = MeasuredClientReducer.ReduceHistory(rows, TimeSpan.FromMinutes(5)).Should().ContainSingle().Subject;

        sample.TxRateKbps.Should().Be(50_000);
        sample.RxRateKbps.Should().Be(20_000);
        sample.IsPartial.Should().BeFalse();
    }

    [Fact]
    public void TakesTheNewestChannelAndNeverAveragesIt()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var rows = new[]
        {
            AgentRow("00:11:22:33:44:55", CoveredAp, start, band: "2.4ghz") with { Channel = 1, ChannelWidth = 40 },
            AgentRow("00:11:22:33:44:55", CoveredAp, start.AddMinutes(1), band: "2.4ghz") with { Channel = 11, ChannelWidth = 20 },
            AgentRow("00:11:22:33:44:55", CoveredAp, start.AddMinutes(2), band: "2.4ghz") with { Channel = null, ChannelWidth = null, Satisfaction = null },
        };

        var sample = MeasuredClientReducer.ReduceHistory(rows, TimeSpan.FromMinutes(5)).Single();

        sample.Channel.Should().Be(11);
        sample.ChannelWidth.Should().Be(20);
        sample.Satisfaction.Should().Be(97);
    }

    [Fact]
    public void DescribesOneRadioWhenAClientRoamsInsideABucket()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var rows = Enumerable.Range(0, 6).Select(i => AgentRow("00:11:22:33:44:55", CoveredAp, start.AddSeconds(i * 30), signal: -50))
            .Concat(Enumerable.Range(6, 3).Select(i => AgentRow("00:11:22:33:44:55", BareAp, start.AddSeconds(i * 30), band: "6ghz", signal: -80)))
            .ToArray();

        var sample = MeasuredClientReducer.ReduceHistory(rows, TimeSpan.FromMinutes(5)).Single();

        sample.ApMac.Should().Be(CoveredAp);
        sample.Band.Should().Be(RadioBand.Band5GHz);
        sample.Signal.Should().Be(-50);
    }

    [Fact]
    public void ASampledBucketKeepsEveryBandWithTheServingRadioFirst()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var rows = Enumerable.Range(0, 2).Select(i => AgentRow("00:11:22:33:44:55", BareAp, start.AddSeconds(i * 5), band: "6ghz", signal: -80))
            .Concat(Enumerable.Range(2, 6).Select(i => AgentRow("00:11:22:33:44:55", CoveredAp, start.AddSeconds(i * 5), signal: -50)))
            .ToArray();

        var samples = MeasuredClientReducer.ReduceHistory(rows, TimeSpan.FromHours(1), stride: TimeSpan.FromMinutes(15));

        samples.Select(s => (s.Band, s.Signal)).Should().Equal((RadioBand.Band5GHz, -50), (RadioBand.Band6GHz, -80));
        samples.Should().OnlyContain(s => s.IsPartial && s.Timestamp.UtcDateTime == start);
        MeasuredClientReducer.ReduceHistory(rows, TimeSpan.FromHours(1)).Should().ContainSingle();
    }

    [Fact]
    public void ARadioThatStoppedHearingTheClientLosesHoweverManyRowsItWrote()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var departed = Enumerable.Range(0, 9).Select(i => AgentRow("00:11:22:33:44:55", CoveredAp, start.AddSeconds(i * 30), signal: -90)
            with { IdleSeconds = 3000 });
        // Rows without throughput carry no idle time, so the newest row that has it decides.
        var serving = new[]
        {
            AgentRow("00:11:22:33:44:55", BareAp, start.AddMinutes(2), signal: -52) with { IdleSeconds = 1 },
            AgentRow("00:11:22:33:44:55", BareAp, start.AddMinutes(3), signal: -52),
        };

        var sample = MeasuredClientReducer.ReduceHistory(departed.Concat(serving).ToArray(), TimeSpan.FromMinutes(5)).Single();

        sample.ApMac.Should().Be(BareAp);
        sample.Signal.Should().Be(-52);
    }

    [Fact]
    public void KeepsConsoleWrittenRowsInHistory()
    {
        // Over a range our own series is the record whichever tier wrote it, so history takes no
        // source filter - unlike live state, where the console API is fresher than its own echo.
        var rows = new[] { ConsoleRow("00:11:22:33:44:55", CoveredAp, new DateTime(2026, 1, 1, 0, 1, 0, DateTimeKind.Utc)) };

        var samples = MeasuredClientReducer.ReduceHistory(rows, TimeSpan.FromMinutes(5));

        samples.Should().HaveCount(1);
        samples[0].Signal.Should().Be(-70);
        samples[0].Band.Should().Be(RadioBand.Band2_4GHz);
    }

    [Fact]
    public void Reduce_CarriesTheReasonAndSubscores()
    {
        var row = AgentRow("00:11:22:33:44:55", CoveredAp, Now) with
        {
            Satisfaction = 60,
            SatisfactionReason = 1024,
            SatisfactionSubscores = "-1,100,-1,100,100,-1,-1,-1,100,100,60,100,100,100,100,100",
        };

        var client = MeasuredClientReducer.Reduce([row], new HashSet<string> { CoveredAp }, null, Now, MaxAge)[CoveredAp].Single();

        client.SatisfactionReason.Should().Be(1024);
        client.SatisfactionSubscores!.Count.Should().Be(16);
        client.SatisfactionSubscores[10].Should().Be(60);
    }

    [Fact]
    public void Reduce_OlderRow_HasNoReason()
    {
        var client = MeasuredClientReducer.Reduce([AgentRow("00:11:22:33:44:55", CoveredAp, Now)],
            new HashSet<string> { CoveredAp }, null, Now, MaxAge)[CoveredAp].Single();

        client.SatisfactionReason.Should().BeNull();
        client.SatisfactionSubscores.Should().BeNull();
    }

    [Fact]
    public void HistoryRetries_AreRetriesOverAttemptsInTheBucket_AcrossACounterRestart()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        MonitoringInfluxClient.WifiClientSamplePoint Row(int seconds, long? retries, long? attempts) => new()
        {
            Time = start.AddSeconds(seconds), ApMac = CoveredAp, Band = "5ghz", ClientMac = "00:11:22:33:44:55",
            SignalDbm = -60, TxRetries = retries, TxAttempts = attempts,
        };
        double? Pct(params MonitoringInfluxClient.WifiClientSamplePoint[] rows) =>
            MeasuredClientReducer.ReduceHistory(rows, TimeSpan.FromMinutes(5)).Should().ContainSingle().Subject.TxRetryPct;

        // 10 of 100, a row without counters, a new association from zero, then 5 of 100.
        var rows = new[] { Row(0, 1000, 50_000), Row(30, null, null), Row(60, 1010, 50_100), Row(90, 2, 20), Row(120, 7, 120) };
        Pct(rows).Should().Be(7.5);
        // One sample has nothing to compare with, and an idle client sent nothing.
        Pct(Row(0, 1000, 50_000)).Should().BeNull();
        Pct(Row(0, 1000, 50_000), Row(60, 1000, 50_000)).Should().BeNull();
    }

    [Fact]
    public void HistoryRetries_FromSlices_CoverTheWholeStrideBetweenThem()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        MonitoringInfluxClient.WifiClientSamplePoint Row(double minutes, long retries, long attempts) => new()
        {
            Time = start.AddMinutes(minutes), ApMac = CoveredAp, Band = "5ghz", ClientMac = "00:11:22:33:44:55",
            SignalDbm = -60, TxRetries = retries, TxAttempts = attempts,
        };
        // Two samples per slice. 40 of 1,000 in the first hour, a missed slice, then the newest slice.
        var rows = new[] { Row(0, 0, 0), Row(0.5, 9, 10), Row(60, 49, 1010), Row(60.5, 50, 1020), Row(240, 90, 2020), Row(240.5, 91, 2021) };

        var samples = MeasuredClientReducer.ReduceHistory(rows, TimeSpan.FromHours(1), stride: TimeSpan.FromHours(1));

        samples.Select(s => s.TxRetryPct).Should().Equal(4, null, null);
    }
}
