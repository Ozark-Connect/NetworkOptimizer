using FluentAssertions;
using NetworkOptimizer.WiFi.Helpers;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

public class ChannelMemoryHelperTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

    private static ChannelChangeEvent Change(DateTimeOffset at, int from, int to) => new()
    {
        Timestamp = at,
        ApMac = "aa:bb:cc:dd:ee:01",
        Band = RadioBand.Band2_4GHz,
        PreviousChannel = from,
        NewChannel = to
    };

    // --- IsMoveAheadOfLiveStats ---

    [Fact]
    public void IsMoveAheadOfLiveStats_FreshMoveOffTheLiveChannel_IsAhead()
    {
        // Applied 6 -> 1 thirty seconds ago; the console still reports ch6.
        ChannelMemoryHelper.IsMoveAheadOfLiveStats(6, 6, 1, Now.UtcDateTime.AddSeconds(-30), Now.UtcDateTime)
            .Should().BeTrue();
    }

    [Fact]
    public void IsMoveAheadOfLiveStats_StatsCaughtUp_IsNotAhead()
    {
        ChannelMemoryHelper.IsMoveAheadOfLiveStats(1, 6, 1, Now.UtcDateTime.AddSeconds(-30), Now.UtcDateTime)
            .Should().BeFalse();
    }

    [Fact]
    public void IsMoveAheadOfLiveStats_OlderThanTheLag_TrustsTheStats()
    {
        // Back on ch6 after the window: a later move nothing recorded, not lag.
        ChannelMemoryHelper.IsMoveAheadOfLiveStats(6, 6, 1, Now.UtcDateTime - ChannelMemoryHelper.LiveStatsLag - TimeSpan.FromSeconds(1), Now.UtcDateTime)
            .Should().BeFalse();
    }

    [Fact]
    public void IsMoveAheadOfLiveStats_LiveChannelIsNotTheOrigin_TrustsTheStats()
    {
        // The move left ch6, but the radio reports ch11: something else moved it since.
        ChannelMemoryHelper.IsMoveAheadOfLiveStats(11, 6, 1, Now.UtcDateTime.AddSeconds(-30), Now.UtcDateTime)
            .Should().BeFalse();
    }

    // --- GetChannelAtTime ---

    [Fact]
    public void GetChannelAtTime_NoEvents_ReturnsCurrentChannel()
    {
        var channel = ChannelMemoryHelper.GetChannelAtTime(Now, new List<ChannelChangeEvent>(), 6);
        channel.Should().Be(6);
    }

    [Fact]
    public void GetChannelAtTime_BeforeFirstEvent_ReturnsFirstEventPreviousChannel()
    {
        var events = new List<ChannelChangeEvent> { Change(Now.AddDays(-1), from: 1, to: 6) };

        var channel = ChannelMemoryHelper.GetChannelAtTime(Now.AddDays(-2), events, 6);

        channel.Should().Be(1);
    }

    [Fact]
    public void GetChannelAtTime_BetweenEvents_ReturnsChannelLiveAtThatTime()
    {
        var events = new List<ChannelChangeEvent>
        {
            Change(Now.AddDays(-5), from: 1, to: 6),
            Change(Now.AddDays(-2), from: 6, to: 11)
        };

        ChannelMemoryHelper.GetChannelAtTime(Now.AddDays(-3), events, 11).Should().Be(6);
        ChannelMemoryHelper.GetChannelAtTime(Now.AddDays(-1), events, 11).Should().Be(11);
    }

    // --- Outcome memory keyed by measured block ---

    private static ChannelOutcomeBucket Bucket(int channel, int width, int? center, double interf = 40, int samples = 24, double? floorSum = null, int floorSamples = 0) =>
        new(channel, width, UtilizationSum: 20 * samples, InterferenceSum: interf * samples, TxRetrySum: 5 * samples,
            samples, Now.AddDays(-1), center, floorSum, floorSamples);

    [Fact]
    public void MergeLongTermOutcomes_320MHz_PoolsByMeasuredBlockNotByGuess()
    {
        // Primary 69 measured in 33-93 (center 63) and in 65-125 (center 95): two histories.
        var buckets = new[]
        {
            Bucket(69, 320, center: 63, interf: 10),
            Bucket(69, 320, center: 95, interf: 80),
        };

        var merged = ChannelMemoryHelper.MergeLongTermOutcomes(null, buckets, 320, Now, band: RadioBand.Band6GHz)!;

        // Channel 33 belongs only to the lower block, 125 only to the upper.
        merged[33].Interference.Should().BeApproximately(10, 0.001);
        merged[125].Interference.Should().BeApproximately(80, 0.001);
    }

    [Fact]
    public void MergeLongTermOutcomes_320MHz_WithoutCentersPoolsByTheGuess()
    {
        var buckets = new[]
        {
            Bucket(69, 320, center: null, interf: 10),
            Bucket(69, 320, center: null, interf: 80),
        };

        var merged = ChannelMemoryHelper.MergeLongTermOutcomes(null, buckets, 320, Now, band: RadioBand.Band6GHz)!;

        // Both file under the guessed block 33-93 and average together, as before centers existed.
        merged[33].Interference.Should().BeApproximately(45, 0.001);
        merged.Should().NotContainKey(125);
    }

    [Fact]
    public void MergeLongTermOutcomes_ReportsThePooledNoiseFloorPerChannel()
    {
        var buckets = new[]
        {
            Bucket(36, 80, center: null, floorSum: -90.0 * 24, floorSamples: 24),
            Bucket(44, 80, center: null, floorSum: -80.0 * 24, floorSamples: 24),
            Bucket(149, 80, center: null),
        };
        var floors = new Dictionary<int, double>();

        ChannelMemoryHelper.MergeLongTermOutcomes(null, buckets, 80, Now, band: RadioBand.Band5GHz, noiseFloorOut: floors);

        // 36 and 44 share the 36-48 block: their floors average. 149 carried no floor.
        floors[36].Should().BeApproximately(-85, 0.001);
        floors[48].Should().BeApproximately(-85, 0.001);
        floors.Should().NotContainKey(149);
    }

    // --- IsUnloggedChange ---
    // UniFi Network logs nothing for a Channel AI move; the radio is simply on a channel the
    // record never saw it reach.

    [Fact]
    public void IsUnloggedChange_RadioMovedWithNoEvent_IsTrue()
    {
        ChannelMemoryHelper.IsUnloggedChange(11, lastRecordedChannel: 6, knownEvents: [])
            .Should().BeTrue();
    }

    [Fact]
    public void IsUnloggedChange_MoveAlreadyRecorded_IsFalse()
    {
        var events = new[] { Change(Now.AddHours(-1), from: 6, to: 11) };

        ChannelMemoryHelper.IsUnloggedChange(11, lastRecordedChannel: 6, events).Should().BeFalse();
    }

    [Fact]
    public void IsUnloggedChange_RadioStillOnRecordedChannel_IsFalse()
    {
        ChannelMemoryHelper.IsUnloggedChange(6, lastRecordedChannel: 6, knownEvents: []).Should().BeFalse();
    }

    [Fact]
    public void IsUnloggedChange_NoRecordedConfig_IsFalse()
    {
        // A radio never recorded has nothing to be compared against; the collector's initial
        // record establishes the baseline, not a fabricated move.
        ChannelMemoryHelper.IsUnloggedChange(11, lastRecordedChannel: null, knownEvents: []).Should().BeFalse();
        ChannelMemoryHelper.IsUnloggedChange(11, lastRecordedChannel: 0, knownEvents: []).Should().BeFalse();
    }

    [Fact]
    public void IsUnloggedChange_EventOnAnotherChannel_IsStillTrue()
    {
        // The recorded move went to 1; the radio is on 11 now, and nothing explains that.
        var events = new[] { Change(Now.AddHours(-3), from: 6, to: 1) };

        ChannelMemoryHelper.IsUnloggedChange(11, lastRecordedChannel: 1, events).Should().BeTrue();
    }

    // --- FindNewLoudNeighbor ---

    private const string LoudBssid = "02:11:22:33:44:50";

    private static NeighborNetwork? FindLoud(
        int signal = -7, int channel = 11, string bssid = LoudBssid, bool own = false,
        params RememberedNeighborSighting[] remembered) =>
        ChannelMemoryHelper.FindNewLoudNeighbor(
            new[] { new NeighborNetwork { Bssid = bssid, Channel = channel, Width = 20, Signal = signal, IsOwnNetwork = own } },
            remembered, "AA:BB:CC:DD:EE:01", RadioBand.Band2_4GHz,
            ChannelSpanHelper.GetChannelSpan(RadioBand.Band2_4GHz, 11, 20), Now);

    private static RememberedNeighborSighting Seen(
        double hoursAfterMove, string bssid = LoudBssid, int channel = 11, string ap = "aa:bb:cc:dd:ee:01",
        RadioBand band = RadioBand.Band2_4GHz) =>
        new(ap, band, bssid, channel, 20, -7, 3, Now.AddHours(8), null, Now.AddHours(hoursAfterMove));

    [Theory]
    [InlineData(-7, true)]
    [InlineData(-50, true)]
    [InlineData(-51, false)]
    public void FindNewLoudNeighbor_NeedsFullInterferenceWeight(int signal, bool found) =>
        (FindLoud(signal) != null).Should().Be(found);

    [Fact]
    public void FindNewLoudNeighbor_FirstRecordedAfterTheMove_IsNew() =>
        FindLoud(remembered: Seen(0.7)).Should().NotBeNull();

    [Fact]
    public void FindNewLoudNeighbor_RecordedBeforeTheMove_IsNotNew() =>
        FindLoud(remembered: Seen(-3)).Should().BeNull();

    [Fact]
    public void FindNewLoudNeighbor_AnotherSsidOnAKnownRadio_IsNotNew() =>
        FindLoud(remembered: Seen(-3, bssid: "06:11:22:33:44:51")).Should().BeNull();

    [Fact]
    public void FindNewLoudNeighbor_KnownElsewhereOnly_IsNew()
    {
        // Another channel, another access point, and another band say nothing about this one.
        FindLoud(remembered: new[]
        {
            Seen(-3, channel: 1), Seen(-3, ap: "aa:bb:cc:dd:ee:02"), Seen(-3, band: RadioBand.Band5GHz)
        }).Should().NotBeNull();
    }

    [Fact]
    public void FindNewLoudNeighbor_OffChannelOrOwnNetwork_Ignored()
    {
        FindLoud(channel: 1).Should().BeNull();
        FindLoud(own: true).Should().BeNull();
    }

    [Theory]
    [InlineData(44, true)]   // inside the held 80 MHz block
    [InlineData(149, false)] // another block
    public void FindNewLoudNeighbor_WideChannel_CountsTheWholeBlock(int channel, bool found) =>
        (ChannelMemoryHelper.FindNewLoudNeighbor(
            new[] { new NeighborNetwork { Bssid = LoudBssid, Channel = channel, Width = 20, Signal = -13 } },
            Array.Empty<RememberedNeighborSighting>(), "aa:bb:cc:dd:ee:01", RadioBand.Band5GHz,
            ChannelSpanHelper.GetChannelSpan(RadioBand.Band5GHz, 36, 80), Now) != null).Should().Be(found);

    // --- BuildSoakInfo ---

    [Fact]
    public void BuildSoakInfo_RecentChange_SoaksPreviousChannel()
    {
        var changedAt = Now - ChannelMemoryHelper.SoakPeriod / 2;
        var events = new[] { Change(changedAt, from: 1, to: 6) };

        var soak = ChannelMemoryHelper.BuildSoakInfo(events, currentChannel: 6, Now);

        soak.Should().NotBeNull();
        soak!.SoakedChannels.Should().BeEquivalentTo(new[] { 1 });
        soak.LastChangeAt.Should().Be(changedAt);
        soak.SoakEndsAt.Should().Be(changedAt + ChannelMemoryHelper.SoakPeriod);
    }

    [Fact]
    public void BuildSoakInfo_ChangeOlderThanSoakPeriod_ReturnsNull()
    {
        var events = new[] { Change(Now - ChannelMemoryHelper.SoakPeriod - TimeSpan.FromHours(1), from: 1, to: 6) };

        ChannelMemoryHelper.BuildSoakInfo(events, currentChannel: 6, Now).Should().BeNull();
    }

    [Fact]
    public void BuildSoakInfo_PreviousChannelIsCurrentAgain_NotSoaked()
    {
        // Hopped 6 -> 1 -> 6: channel 6 was "left" mid-window but the radio is back on it now.
        var events = new[]
        {
            Change(Now - ChannelMemoryHelper.SoakPeriod * 0.75, from: 6, to: 1),
            Change(Now - ChannelMemoryHelper.SoakPeriod * 0.25, from: 1, to: 6)
        };

        var soak = ChannelMemoryHelper.BuildSoakInfo(events, currentChannel: 6, Now);

        soak.Should().NotBeNull();
        soak!.SoakedChannels.Should().BeEquivalentTo(new[] { 1 });
    }

    [Fact]
    public void BuildSoakInfo_DuplicateEventsFromTwoSources_Tolerated()
    {
        // The same change can arrive from both the UniFi system log and the persisted change log.
        var events = new[]
        {
            Change(Now - ChannelMemoryHelper.SoakPeriod / 2, from: 1, to: 6),
            Change(Now - ChannelMemoryHelper.SoakPeriod / 2, from: 1, to: 6)
        };

        var soak = ChannelMemoryHelper.BuildSoakInfo(events, currentChannel: 6, Now);

        soak!.SoakedChannels.Should().BeEquivalentTo(new[] { 1 });
    }

    [Fact]
    public void BuildSoakInfo_UnknownPreviousChannel_Ignored()
    {
        var events = new[] { Change(Now - ChannelMemoryHelper.SoakPeriod / 2, from: 0, to: 6) };

        ChannelMemoryHelper.BuildSoakInfo(events, currentChannel: 6, Now).Should().BeNull();
    }

    // --- MergeLongTermOutcomes ---

    private static ChannelOutcomeBucket Bucket(
        int channel, int width, int samples, double util, double interf, double txRetry,
        DateTimeOffset? lastSampleAt = null) => new(
            channel, width,
            UtilizationSum: util * samples,
            InterferenceSum: interf * samples,
            TxRetrySum: txRetry * samples,
            SampleCount: samples,
            LastSampleAt: lastSampleAt ?? Now.AddDays(-10));

    [Fact]
    public void MergeLongTermOutcomes_FillsChannelMissingFromRecent()
    {
        var recent = new Dictionary<int, (double, double, double)> { [6] = (30, 20, 10) };
        var buckets = new[] { Bucket(1, 20, samples: 24, util: 50, interf: 40, txRetry: 15) };

        var merged = ChannelMemoryHelper.MergeLongTermOutcomes(recent, buckets, currentWidthMhz: 20, Now);

        merged.Should().NotBeNull();
        merged![6].Should().Be((30d, 20d, 10d));
        // Decay scales weight and sums equally, so a single bucket's averages are unchanged
        merged[1].Utilization.Should().BeApproximately(50, 0.001);
        merged[1].Interference.Should().BeApproximately(40, 0.001);
        merged[1].TxRetryPct.Should().BeApproximately(15, 0.001);
    }

    [Fact]
    public void MergeLongTermOutcomes_RecentDataWins()
    {
        var recent = new Dictionary<int, (double, double, double)> { [1] = (10, 10, 10) };
        var buckets = new[] { Bucket(1, 20, samples: 100, util: 90, interf: 90, txRetry: 90) };

        var merged = ChannelMemoryHelper.MergeLongTermOutcomes(recent, buckets, currentWidthMhz: 20, Now);

        merged![1].Should().Be((10d, 10d, 10d));
    }

    [Fact]
    public void MergeLongTermOutcomes_JustBelowFloor_AdmittedAtReducedCredibility()
    {
        // Nearly-there evidence is kept and marked, not discarded: dropping it reverts the channel
        // to "never measured", where the mild unknown penalty beats a channel known to be mediocre.
        var buckets = new[] { Bucket(1, 20, samples: ChannelMemoryHelper.MinLongTermSamples - 1, util: 50, interf: 40, txRetry: 15) };
        var credibility = new Dictionary<int, double>();

        var merged = ChannelMemoryHelper.MergeLongTermOutcomes(
            null, buckets, currentWidthMhz: 20, Now, credibilityOut: credibility);

        merged.Should().NotBeNull();
        merged![1].Utilization.Should().BeApproximately(50, 0.001, "the average itself is unchanged");
        credibility[1].Should().BeInRange(ChannelMemoryHelper.SoftFloorFraction, 1.0);
        credibility[1].Should().BeLessThan(1.0);
    }

    [Fact]
    public void MergeLongTermOutcomes_FarBelowFloor_StillIgnored()
    {
        // Genuinely too thin to mean anything - the soft floor is not an open door.
        var buckets = new[] { Bucket(1, 20, samples: 3, util: 50, interf: 40, txRetry: 15) };

        var merged = ChannelMemoryHelper.MergeLongTermOutcomes(null, buckets, currentWidthMhz: 20, Now);

        merged.Should().BeNull();
    }

    [Fact]
    public void MergeLongTermOutcomes_FullStrengthEvidence_IsFullyCredible()
    {
        var buckets = new[] { Bucket(1, 20, samples: 200, util: 50, interf: 40, txRetry: 15) };
        var credibility = new Dictionary<int, double>();

        ChannelMemoryHelper.MergeLongTermOutcomes(
            null, buckets, currentWidthMhz: 20, Now, credibilityOut: credibility);

        credibility[1].Should().Be(1.0);
    }

    [Fact]
    public void MergeLongTermOutcomes_OtherWidthExcluded_UnknownWidthIncluded()
    {
        var buckets = new[]
        {
            Bucket(1, 40, samples: 100, util: 90, interf: 90, txRetry: 90),
            Bucket(11, 0, samples: 24, util: 30, interf: 20, txRetry: 5)
        };

        var merged = ChannelMemoryHelper.MergeLongTermOutcomes(null, buckets, currentWidthMhz: 20, Now);

        merged.Should().NotBeNull();
        merged!.Should().NotContainKey(1);
        merged.Should().ContainKey(11);
    }

    [Fact]
    public void MergeLongTermOutcomes_MultipleBuckets_WeightedAverage()
    {
        var buckets = new[]
        {
            Bucket(1, 20, samples: 10, util: 20, interf: 10, txRetry: 0),
            Bucket(1, 20, samples: 30, util: 60, interf: 50, txRetry: 20)
        };

        var merged = ChannelMemoryHelper.MergeLongTermOutcomes(null, buckets, currentWidthMhz: 20, Now);

        // Same age, so decay cancels: (20*10 + 60*30) / 40 = 50; (10*10 + 50*30) / 40 = 40;
        // (0*10 + 20*30) / 40 = 15
        merged![1].Utilization.Should().BeApproximately(50, 0.001);
        merged[1].Interference.Should().BeApproximately(40, 0.001);
        merged[1].TxRetryPct.Should().BeApproximately(15, 0.001);
    }

    [Fact]
    public void MergeLongTermOutcomes_HalfLifeDecay_TiltsAverageTowardNewerEvidence()
    {
        // Equal sample counts, one bucket exactly one half-life older: its weight is halved,
        // so the average lands at (30*1.0 + 90*0.5) / 1.5 = 50, not the flat midpoint 60.
        var buckets = new[]
        {
            Bucket(1, 20, samples: 24, util: 30, interf: 30, txRetry: 30, lastSampleAt: Now),
            Bucket(1, 20, samples: 24, util: 90, interf: 90, txRetry: 90,
                lastSampleAt: Now - ChannelMemoryHelper.OutcomeHalfLife)
        };

        var merged = ChannelMemoryHelper.MergeLongTermOutcomes(null, buckets, currentWidthMhz: 20, Now);

        merged![1].Utilization.Should().BeApproximately(50, 0.001);
        merged[1].Interference.Should().BeApproximately(50, 0.001);
        merged[1].TxRetryPct.Should().BeApproximately(50, 0.001);
    }

    [Fact]
    public void MergeLongTermOutcomes_FullyAgedEvidence_RevertsToUnknown()
    {
        // A day's worth of samples from ~three half-lives ago decays to ~3 effective samples,
        // below the minimum gate - stale memory must not speak with full authority.
        var buckets = new[]
        {
            Bucket(1, 20, samples: 24, util: 50, interf: 40, txRetry: 15,
                lastSampleAt: Now.AddDays(-170))
        };

        var merged = ChannelMemoryHelper.MergeLongTermOutcomes(null, buckets, currentWidthMhz: 20, Now);

        merged.Should().BeNull();
    }

    [Fact]
    public void MergeLongTermOutcomes_NoData_ReturnsNull()
    {
        ChannelMemoryHelper.MergeLongTermOutcomes(null, Array.Empty<ChannelOutcomeBucket>(), 20, Now)
            .Should().BeNull();
    }

    // --- DetectSiteMove / ResolveSiteMove ---

    private static readonly DateTimeOffset MovedAt = Now.AddDays(-3);

    private static RememberedNeighborSighting Heard(
        string bssid, DateTimeOffset first, DateTimeOffset last, RadioBand band = RadioBand.Band5GHz,
        int channel = 36, string apMac = "aa:bb:cc:dd:ee:01") =>
        new(apMac, band, bssid, channel, 20, -60, 5, last, "Net", first);

    /// <summary>Three neighbors heard for a day at the old place, three from the move on at the new one.</summary>
    private static List<RememberedNeighborSighting> StagedThenInstalled() => new()
    {
        Heard("00:11:22:33:01:00", MovedAt.AddDays(-1), MovedAt.AddHours(-9)),
        Heard("00:11:22:33:02:00", MovedAt.AddDays(-1), MovedAt.AddHours(-10)),
        Heard("00:11:22:33:03:00", MovedAt.AddDays(-1), MovedAt.AddHours(-11)),
        Heard("00:11:22:44:01:00", MovedAt, Now),
        Heard("00:11:22:44:02:00", MovedAt.AddMinutes(5), Now),
        Heard("00:11:22:44:03:00", MovedAt.AddHours(2), Now)
    };

    [Fact]
    public void DetectSiteMove_EveryNeighborReplaced_ReturnsFirstSightingAtTheNewPlace() =>
        ChannelMemoryHelper.DetectSiteMove(StagedThenInstalled(), Now).Should().Be(MovedAt);

    [Fact]
    public void DetectSiteMove_NothingRemembered_IsNull() =>
        ChannelMemoryHelper.DetectSiteMove(new List<RememberedNeighborSighting>(), Now).Should().BeNull();

    [Fact]
    public void DetectSiteMove_OneNeighborHeardOnBothSides_IsNotAMove()
    {
        var sightings = StagedThenInstalled();
        sightings.Add(Heard("00:11:22:55:01:00", MovedAt.AddDays(-1), Now));
        ChannelMemoryHelper.DetectSiteMove(sightings, Now).Should().BeNull();
    }

    [Theory]
    [InlineData("00:11:22:55:01:00", RadioBand.Band2_4GHz)] // the same BSSID on another channel and band
    [InlineData("02:11:22:55:01:04", RadioBand.Band5GHz)]   // another SSID of the same device
    public void DetectSiteMove_SameDeviceUnderAnotherRow_IsNotAMove(string laterBssid, RadioBand laterBand)
    {
        var sightings = StagedThenInstalled();
        sightings.Add(Heard("00:11:22:55:01:00", MovedAt.AddDays(-1), MovedAt.AddHours(-12)));
        sightings.Add(Heard(laterBssid, MovedAt.AddHours(3), Now, laterBand, 11, "aa:bb:cc:dd:ee:02"));
        ChannelMemoryHelper.DetectSiteMove(sightings, Now).Should().BeNull();
    }

    [Fact]
    public void DetectSiteMove_UnknownFirstSighting_CannotProveAMove()
    {
        var sightings = StagedThenInstalled();
        sightings.Add(Heard("00:11:22:55:01:00", Now, Now) with { FirstSeenAt = null });
        ChannelMemoryHelper.DetectSiteMove(sightings, Now).Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void DetectSiteMove_TooFewNeighborsOnEitherSide_IsNotAMove(int removed)
    {
        // A quiet area where a neighbor left and another arrived.
        var sightings = StagedThenInstalled();
        sightings.RemoveAt(removed);
        ChannelMemoryHelper.DetectSiteMove(sightings, Now).Should().BeNull();
    }

    [Fact]
    public void DetectSiteMove_PassingHotspots_AreNotANeighborhood()
    {
        var sightings = Enumerable.Range(1, 12)
            .Select(i => Heard($"00:11:22:{i:x2}:01:00", Now.AddDays(-i), Now.AddDays(-i).AddMinutes(20)))
            .ToList();
        ChannelMemoryHelper.DetectSiteMove(sightings, Now).Should().BeNull();
    }

    [Theory]
    [InlineData(23, false)]
    [InlineData(24, true)]
    public void DetectSiteMove_WaitsAFullDay(int hoursAfter, bool moved) =>
        ChannelMemoryHelper.DetectSiteMove(
            StagedThenInstalled().Select(s => s.LastSeenAt > MovedAt ? s with { LastSeenAt = MovedAt.AddHours(20) } : s).ToList(),
            MovedAt.AddHours(hoursAfter)).HasValue.Should().Be(moved);

    [Fact]
    public void DetectSiteMove_MovedTwice_ReturnsTheLatest()
    {
        var sightings = StagedThenInstalled();
        foreach (var i in Enumerable.Range(1, 3))
            sightings.Add(Heard($"00:11:22:66:0{i}:00", MovedAt.AddDays(-9), MovedAt.AddDays(-8)));
        ChannelMemoryHelper.DetectSiteMove(sightings, Now).Should().Be(MovedAt);
    }

    [Fact]
    public void ResolveSiteMove_RecordOutlivesTheSightingsThatProvedIt()
    {
        var onlyNew = StagedThenInstalled().Where(s => s.FirstSeenAt >= MovedAt).ToList();
        ChannelMemoryHelper.ResolveSiteMove(onlyNew, null, Now).Should().BeNull();
        ChannelMemoryHelper.ResolveSiteMove(onlyNew, MovedAt, Now).Should().Be(MovedAt);
    }

    [Fact]
    public void ResolveSiteMove_NeighborHeardAgain_ClearsTheRecord()
    {
        var sightings = StagedThenInstalled();
        sightings[0] = sightings[0] with { LastSeenAt = Now };
        ChannelMemoryHelper.ResolveSiteMove(sightings, MovedAt, Now).Should().BeNull();
    }

    [Fact]
    public void ResolveSiteMove_ANewerMoveReplacesTheRecord() =>
        ChannelMemoryHelper.ResolveSiteMove(StagedThenInstalled(), MovedAt.AddDays(-30), Now).Should().Be(MovedAt);

    [Fact]
    public void IsDayBeforeSiteMove_TheMoveDayCountsAsBefore()
    {
        ChannelMemoryHelper.IsDayBeforeSiteMove(MovedAt.UtcDateTime.Date, MovedAt).Should().BeTrue();
        ChannelMemoryHelper.IsDayBeforeSiteMove(MovedAt.UtcDateTime.Date.AddDays(1), MovedAt).Should().BeFalse();
        ChannelMemoryHelper.IsDayBeforeSiteMove(DateTime.MinValue, null).Should().BeFalse("no move, nothing is left out");
    }

    // --- MergeRememberedNeighbors ---

    private static ChannelScanResult Scan(
        string apMac, params NeighborNetwork[] neighbors) => new()
    {
        ApMac = apMac,
        Band = RadioBand.Band2_4GHz,
        ScanTime = Now,
        Neighbors = neighbors.ToList()
    };

    private static NeighborNetwork LiveNeighbor(string bssid, int channel, int signal = -70) => new()
    {
        Bssid = bssid,
        Channel = channel,
        Signal = signal
    };

    private static RememberedNeighborSighting Remembered(
        string apMac, string bssid, int channel, DateTimeOffset lastSeen, int signal = -65,
        int sightingCount = 10) => new(
            apMac, RadioBand.Band2_4GHz, bssid, channel, WidthMhz: 20, signal, sightingCount, lastSeen, Ssid: "Net");

    [Fact]
    public void MergeRememberedNeighbors_AddsUnseenNeighbor_WithDecayedConfidence()
    {
        var scans = new List<ChannelScanResult> { Scan("aa:bb:cc:dd:ee:01") };
        var remembered = new[]
        {
            Remembered("aa:bb:cc:dd:ee:01", "11:22:33:44:55:66", channel: 11,
                lastSeen: Now - ChannelMemoryHelper.NeighborHalfLife)
        };

        var merged = ChannelMemoryHelper.MergeRememberedNeighbors(scans, remembered, Now);

        var nb = merged.Single().Neighbors.Single();
        nb.Bssid.Should().Be("11:22:33:44:55:66");
        nb.Channel.Should().Be(11);
        nb.Confidence.Should().BeApproximately(0.5, 0.001, "one half-life halves the confidence");
        scans[0].Neighbors.Should().BeEmpty("the input scan must not be mutated");
    }

    [Fact]
    public void MergeRememberedNeighbors_TransientSighting_ScaledDownByPersistence()
    {
        // Seen only once (a one-off): confidence is scaled by 1/MinSightings even though the
        // sighting is fresh, so a transient neighbor can't accumulate into full phantom load.
        var scans = new List<ChannelScanResult> { Scan("aa:bb:cc:dd:ee:01") };
        var remembered = new[]
        {
            Remembered("aa:bb:cc:dd:ee:01", "11:22:33:44:55:66", channel: 11,
                lastSeen: Now, sightingCount: 1)
        };

        var merged = ChannelMemoryHelper.MergeRememberedNeighbors(scans, remembered, Now);

        var expected = 1.0 / ChannelMemoryHelper.MinNeighborSightingsForFullWeight;
        merged.Single().Neighbors.Single().Confidence.Should().BeApproximately(expected, 0.001);
    }

    [Fact]
    public void MergeRememberedNeighbors_DurableSighting_FullPersistence()
    {
        // Seen well past the full-weight threshold and fresh: confidence is the age decay
        // (1.0) with no persistence penalty.
        var scans = new List<ChannelScanResult> { Scan("aa:bb:cc:dd:ee:01") };
        var remembered = new[]
        {
            Remembered("aa:bb:cc:dd:ee:01", "11:22:33:44:55:66", channel: 11,
                lastSeen: Now, sightingCount: ChannelMemoryHelper.MinNeighborSightingsForFullWeight + 5)
        };

        var merged = ChannelMemoryHelper.MergeRememberedNeighbors(scans, remembered, Now);

        merged.Single().Neighbors.Single().Confidence.Should().BeApproximately(1.0, 0.001);
    }

    [Fact]
    public void MergeRememberedNeighbors_TransientAndAged_DroppedBelowFloor()
    {
        // One-off (persistence 1/3) AND two age half-lives old (0.25): combined confidence
        // 0.083 falls below the 0.125 floor, so a stale transient is dropped entirely.
        var scans = new List<ChannelScanResult> { Scan("aa:bb:cc:dd:ee:01") };
        var remembered = new[]
        {
            Remembered("aa:bb:cc:dd:ee:01", "11:22:33:44:55:66", channel: 11,
                lastSeen: Now - ChannelMemoryHelper.NeighborHalfLife * 2, sightingCount: 1)
        };

        var merged = ChannelMemoryHelper.MergeRememberedNeighbors(scans, remembered, Now);

        merged.Single().Neighbors.Should().BeEmpty();
    }

    [Fact]
    public void MergeRememberedNeighbors_FullyAgedSighting_Dropped()
    {
        var scans = new List<ChannelScanResult> { Scan("aa:bb:cc:dd:ee:01") };
        var remembered = new[]
        {
            Remembered("aa:bb:cc:dd:ee:01", "11:22:33:44:55:66", channel: 11,
                lastSeen: Now - ChannelMemoryHelper.NeighborMemoryWindow - TimeSpan.FromDays(1))
        };

        var merged = ChannelMemoryHelper.MergeRememberedNeighbors(scans, remembered, Now);

        merged.Single().Neighbors.Should().BeEmpty();
    }

    [Fact]
    public void MergeRememberedNeighbors_BssidLiveOnDifferentChannel_Suppressed()
    {
        // Another AP currently sees the BSSID on ch1 - it moved, so the remembered ch11 row
        // is obsolete for everyone.
        var scans = new List<ChannelScanResult>
        {
            Scan("aa:bb:cc:dd:ee:01"),
            Scan("aa:bb:cc:dd:ee:02", LiveNeighbor("11:22:33:44:55:66", channel: 1))
        };
        var remembered = new[]
        {
            Remembered("aa:bb:cc:dd:ee:01", "11:22:33:44:55:66", channel: 11, lastSeen: Now.AddDays(-2))
        };

        var merged = ChannelMemoryHelper.MergeRememberedNeighbors(scans, remembered, Now);

        merged[0].Neighbors.Should().BeEmpty();
    }

    [Fact]
    public void MergeRememberedNeighbors_BssidLiveOnSameChannel_KeptForOtherObserver()
    {
        // AP2 sees the neighbor live on ch6; AP1 can't currently hear it but remembers it on
        // the same channel - AP1's own vantage is kept (triangulation would understate it),
        // while a remembered sighting for AP2 itself is suppressed (its live sighting wins).
        var scans = new List<ChannelScanResult>
        {
            Scan("aa:bb:cc:dd:ee:01"),
            Scan("aa:bb:cc:dd:ee:02", LiveNeighbor("11:22:33:44:55:66", channel: 6))
        };
        var remembered = new[]
        {
            Remembered("aa:bb:cc:dd:ee:01", "11:22:33:44:55:66", channel: 6, lastSeen: Now.AddDays(-2)),
            Remembered("aa:bb:cc:dd:ee:02", "11:22:33:44:55:66", channel: 6, lastSeen: Now.AddDays(-2))
        };

        var merged = ChannelMemoryHelper.MergeRememberedNeighbors(scans, remembered, Now);

        merged[0].Neighbors.Should().ContainSingle()
            .Which.Confidence.Should().BeLessThan(1.0);
        merged[1].Neighbors.Should().ContainSingle("only the live sighting remains")
            .Which.Confidence.Should().Be(1.0);
    }

    [Fact]
    public void MergeRememberedNeighbors_NoScanEntryForRadio_SightingIgnored()
    {
        // No synthetic scan entries: the engine must not believe it has scan data it doesn't.
        var scans = new List<ChannelScanResult> { Scan("aa:bb:cc:dd:ee:01") };
        var remembered = new[]
        {
            Remembered("aa:bb:cc:dd:ee:99", "11:22:33:44:55:66", channel: 6, lastSeen: Now.AddDays(-1))
        };

        var merged = ChannelMemoryHelper.MergeRememberedNeighbors(scans, remembered, Now);

        merged.Should().HaveCount(1);
        merged[0].Neighbors.Should().BeEmpty();
    }

    // --- Span-aware pooling (5/6 GHz bonding groups) ---

    [Fact]
    public void MergeLongTermOutcomes_5GHz_PoolsSameBondingGroup()
    {
        // 149/153/157/161 is one 80 MHz block. Apart, each bucket decays under the floor;
        // pooled they clear it - which is the whole point of keying on occupied spectrum.
        var buckets = new[]
        {
            Bucket(149, 80, samples: 5, util: 20, interf: 10, txRetry: 5),
            Bucket(157, 80, samples: 5, util: 20, interf: 10, txRetry: 5)
        };

        var apart = ChannelMemoryHelper.MergeLongTermOutcomes(
            null, buckets, currentWidthMhz: 80, Now, band: RadioBand.Unknown);
        apart.Should().BeNull("neither bucket clears even the soft floor on its own");

        var pooled = ChannelMemoryHelper.MergeLongTermOutcomes(
            null, buckets, currentWidthMhz: 80, Now, band: RadioBand.Band5GHz);
        pooled.Should().NotBeNull();
        pooled!.Keys.Should().Contain(new[] { 149, 153, 157, 161 },
            "pooled stats must be written back to every control channel the span answers for");
        pooled[153].Utilization.Should().BeApproximately(20, 0.001);
    }

    [Fact]
    public void MergeLongTermOutcomes_5GHz_KeepsDifferentBondingGroupsApart()
    {
        var buckets = new[]
        {
            Bucket(100, 80, samples: 30, util: 10, interf: 5, txRetry: 2),
            Bucket(116, 80, samples: 30, util: 60, interf: 40, txRetry: 20)
        };

        var merged = ChannelMemoryHelper.MergeLongTermOutcomes(
            null, buckets, currentWidthMhz: 80, Now, band: RadioBand.Band5GHz);

        merged.Should().NotBeNull();
        merged![100].Utilization.Should().BeApproximately(10, 0.001);
        merged[112].Utilization.Should().BeApproximately(10, 0.001);
        merged[116].Utilization.Should().BeApproximately(60, 0.001);
        merged[128].Utilization.Should().BeApproximately(60, 0.001);
    }

    [Fact]
    public void MergeLongTermOutcomes_2_4GHz_DoesNotPool()
    {
        var buckets = new[]
        {
            Bucket(1, 20, samples: 5, util: 20, interf: 10, txRetry: 5),
            Bucket(6, 20, samples: 5, util: 20, interf: 10, txRetry: 5)
        };

        var merged = ChannelMemoryHelper.MergeLongTermOutcomes(
            null, buckets, currentWidthMhz: 20, Now, band: RadioBand.Band2_4GHz);

        merged.Should().BeNull("2.4 GHz keys on control channel, so neither clears the floor");
    }

    [Fact]
    public void MergeLongTermOutcomes_RecentStillWinsPerChannelWithinAPooledSpan()
    {
        var recent = new Dictionary<int, (double, double, double)> { [153] = (99, 99, 99) };
        var buckets = new[]
        {
            Bucket(149, 80, samples: 5, util: 20, interf: 10, txRetry: 5),
            Bucket(157, 80, samples: 5, util: 20, interf: 10, txRetry: 5)
        };

        var merged = ChannelMemoryHelper.MergeLongTermOutcomes(
            null!, buckets, currentWidthMhz: 80, Now, band: RadioBand.Band5GHz);
        merged.Should().NotBeNull();

        var withRecent = ChannelMemoryHelper.MergeLongTermOutcomes(
            recent, buckets, currentWidthMhz: 80, Now, band: RadioBand.Band5GHz);
        withRecent![153].Should().Be((99d, 99d, 99d), "live data outranks memory on the channel it covers");
        withRecent[149].Utilization.Should().BeApproximately(20, 0.001);
    }

    // --- Neighbor-weighted history confidence ---

    [Fact]
    public void HistoryConfidence_QuietBandTrustsHistoryFully()
    {
        ChannelMemoryHelper.HistoryConfidenceFromNeighbors(0).Should().Be(1.0);
    }

    [Fact]
    public void HistoryConfidence_FallsAsNeighborLoadRises_AndNeverBelowFloor()
    {
        var quiet = ChannelMemoryHelper.HistoryConfidenceFromNeighbors(1);
        var suburban = ChannelMemoryHelper.HistoryConfidenceFromNeighbors(20);
        var dense = ChannelMemoryHelper.HistoryConfidenceFromNeighbors(130);

        quiet.Should().BeGreaterThan(suburban);
        suburban.Should().BeGreaterThan(dense);
        dense.Should().BeGreaterThan(ChannelMemoryHelper.MinHistoryConfidence);
        ChannelMemoryHelper.HistoryConfidenceFromNeighbors(100000)
            .Should().BeApproximately(ChannelMemoryHelper.MinHistoryConfidence, 0.01);
    }

    [Fact]
    public void MergeLongTermOutcomes_LowConfidenceRaisesTheEvidenceBar()
    {
        var buckets = new[] { Bucket(1, 20, samples: 16, util: 50, interf: 40, txRetry: 15) };

        var trusted = ChannelMemoryHelper.MergeLongTermOutcomes(
            null, buckets, currentWidthMhz: 20, Now, band: RadioBand.Band2_4GHz, historyConfidence: 1.0);
        trusted.Should().NotBeNull();
        trusted![1].Utilization.Should().BeApproximately(50, 0.001);

        var discounted = ChannelMemoryHelper.MergeLongTermOutcomes(
            null, buckets, currentWidthMhz: 20, Now, band: RadioBand.Band2_4GHz, historyConfidence: 0.2);
        discounted.Should().BeNull("the same evidence must clear a higher bar on a churning band");
    }
}
