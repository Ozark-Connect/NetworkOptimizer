using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Core.Models;
using NetworkOptimizer.WiFi.Data;
using NetworkOptimizer.WiFi.Helpers;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Services;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

/// <summary>
/// Our own APs' signal in scans: a spectrum reading a sibling explains is no noise floor, and a
/// measured AP-to-AP signal sets the internal weights ahead of the placement model.
/// </summary>
public class ChannelRecommendationSiblingSignalTests
{
    private const string MacA = "aa:bb:cc:dd:ee:01";
    private const string MacB = "aa:bb:cc:dd:ee:02";
    private const string BssidB = "aa:bb:cc:dd:ee:12";

    private readonly ChannelRecommendationService _service;

    public ChannelRecommendationSiblingSignalTests()
    {
        var loader = new AntennaPatternLoader(NullLogger<AntennaPatternLoader>.Instance);
        _service = new ChannelRecommendationService(
            new PropagationService(loader, NullLogger<PropagationService>.Instance),
            NullLogger<ChannelRecommendationService>.Instance);
    }

    private static AccessPointSnapshot Ap(string mac, string name, int channel, int txPower = 20) => new()
    {
        Mac = mac,
        Name = name,
        Status = new(DeviceStatusKind.Online, "Online"),
        Radios = new()
        {
            new RadioSnapshot { Band = RadioBand.Band2_4GHz, Channel = channel, ChannelWidth = 20, TxPower = txPower, AntennaGain = 3 }
        }
    };

    private static NeighborNetwork SiteBssid(string bssid, string ownerMac, int channel, int signal) => new()
    {
        Bssid = bssid, Channel = channel, Signal = signal,
        IsOwnNetwork = true, IsSiteBssid = true, OwnApMac = ownerMac, OwnApName = "B"
    };

    private static ChannelInfo Bucket(int channel, int util, int? floor) =>
        new() { Channel = channel, Width = 20, Utilization = util, NoiseFloor = floor };

    /// <summary>A's 2.4 GHz scan: B heard at <paramref name="bSignal"/> on <paramref name="bHeardOn"/>, and the given buckets.</summary>
    private static ChannelScanResult ScanOfA(int bSignal, int bHeardOn, DateTimeOffset? scanTime, params ChannelInfo[] buckets) => new()
    {
        ApMac = MacA,
        Band = RadioBand.Band2_4GHz,
        SpectrumTableTime = scanTime,
        Neighbors = new() { SiteBssid(BssidB, MacB, bHeardOn, bSignal) },
        Channels = buckets.ToList()
    };

    [Fact]
    public void SiblingExplainedReading_IsNoNoiseFloor_AndKeepsUtilization()
    {
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 11), Ap(MacB, "B", 6) };
        var scans = new List<ChannelScanResult>
        {
            ScanOfA(-39, 6, null, Bucket(1, 11, -68), Bucket(6, 15, -37), Bucket(11, 10, -64))
        };

        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, scans, null);

        graph.ScanChannelData[0][(6, 20)].Should().Be((15, (int?)null), "B sits on ch 6 and its -39 dBm explains the -37 reading");
        graph.ScanChannelData[0][(1, 20)].NoiseFloor.Should().Be(-68, "no sibling sits on ch 1");
        graph.ScanChannelData[0][(11, 20)].NoiseFloor.Should().Be(-64);
    }

    [Theory]
    [InlineData(-70, -37)] // reading 33 dB louder than B: something else is there
    [InlineData(-39, -80)] // reading 41 dB quieter than B: B was not on the channel when the scan ran
    public void ReadingFarFromSiblingSignal_Stays(int bSignal, int reading)
    {
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 11), Ap(MacB, "B", 6) };
        var scans = new List<ChannelScanResult> { ScanOfA(bSignal, 6, null, Bucket(6, 15, reading)) };

        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, scans, null);

        graph.ScanChannelData[0][(6, 20)].NoiseFloor.Should().Be(reading);
    }

    [Fact]
    public void SiblingHeardOnAnotherBand_ExplainsNothing()
    {
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 11), Ap(MacB, "B", 6) };
        var scans = new List<ChannelScanResult>
        {
            new() { ApMac = MacA, Band = RadioBand.Band2_4GHz, Channels = new() { Bucket(6, 15, -37) } },
            // A 6 GHz sighting of B on ch 5: no evidence about 2.4 GHz.
            new() { ApMac = MacA, Band = RadioBand.Band6GHz, Neighbors = new() { SiteBssid(BssidB, MacB, 5, -38) } }
        };

        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, scans, null);

        graph.ScanChannelData[0][(6, 20)].NoiseFloor.Should().Be(-37);
        graph.SiblingSignalDbm[1, 0].Should().BeNull("unplaced and unheard on this band");
    }

    [Fact]
    public void SiblingThatJustLeft_ExplainsAScanOfUnknownAge_ButNotANewerOne()
    {
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 1), Ap(MacB, "B", 11) };
        var changedAt = DateTimeOffset.UtcNow.AddHours(-2);
        var soak = new Dictionary<string, ChannelSoakInfo>
        {
            [MacB] = new() { SoakedChannels = new() { 6 }, LastChangeAt = changedAt, SoakEndsAt = changedAt + ChannelMemoryHelper.SoakPeriod }
        };

        ChannelScanResult Scan(DateTimeOffset? at) => ScanOfA(-39, 11, at, Bucket(6, 15, -37));

        var unknownAge = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, new() { Scan(null) }, null, soakInfo: soak);
        var olderScan = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, new() { Scan(changedAt.AddHours(-1)) }, null, soakInfo: soak);
        var newerScan = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, new() { Scan(changedAt.AddMinutes(30)) }, null, soakInfo: soak);

        unknownAge.ScanChannelData[0][(6, 20)].NoiseFloor.Should().BeNull("B may have been on ch 6 when the scan ran");
        olderScan.ScanChannelData[0][(6, 20)].NoiseFloor.Should().BeNull("the scan predates B's move off ch 6");
        newerScan.ScanChannelData[0][(6, 20)].NoiseFloor.Should().Be(-37, "B had left ch 6 before this scan");
    }

    [Fact]
    public void MeasuredSignal_SetsTheWeights_AheadOfTheDefault()
    {
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 1), Ap(MacB, "B", 6) };
        var scans = new List<ChannelScanResult>
        {
            ScanOfA(-60, 6, null),                                                        // A hears B at -60
            new() { ApMac = MacB, Band = RadioBand.Band2_4GHz,
                    Neighbors = new() { SiteBssid("aa:bb:cc:dd:ee:11", MacA, 1, -70) } } // B hears A at -70
        };

        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, scans, null);

        // [aggressor, victim]: A's signal at B is what B heard of A.
        graph.SiblingSignalDbm[0, 1].Should().Be(-70);
        graph.SiblingSignalDbm[1, 0].Should().Be(-60);
        graph.DirectionalWeights[0, 1].Should().BeApproximately(ChannelSpanHelper.SignalToInterferenceWeight(-65), 1e-9, "a pair heard on too few days never drops below the unplaced default");
        graph.DirectionalWeights[1, 0].Should().BeApproximately(ChannelSpanHelper.SignalToInterferenceWeight(-60), 1e-9);
        graph.InternalWeights[0, 1].Should().BeApproximately(ChannelSpanHelper.SignalToInterferenceWeight(-60), 1e-9, "the worst direction");
    }

    [Fact]
    public void OneMeasuredDirection_IsTakenForBoth()
    {
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 1), Ap(MacB, "B", 6) };
        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, new() { ScanOfA(-39, 6, null) }, null);

        graph.SiblingSignalDbm[0, 1].Should().Be(-39);
        graph.SiblingSignalDbm[1, 0].Should().Be(-39);
        graph.InternalWeights[0, 1].Should().Be(1.0);
    }

    [Fact]
    public void OneMeasuredDirection_IsCorrectedForTransmitPower()
    {
        // B transmits 6 dB hotter than A. A hears B at -65, so B hears A at -71.
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 1, txPower: 17), Ap(MacB, "B", 1, txPower: 23) };
        var scans = new List<ChannelScanResult> { ScanOfA(-65, 1, null, Bucket(1, 20, -64)) };

        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, scans, null);

        graph.SiblingSignalDbm[1, 0].Should().Be(-65, "measured: B's signal at A");
        graph.SiblingSignalDbm[0, 1].Should().Be(-71, "reciprocal: A's signal at B, 6 dB less transmit power");
        graph.ScanChannelData[0][(1, 20)].NoiseFloor.Should().BeNull("B on ch 1 at -65 explains A's -64 reading");
    }

    [Fact]
    public void PlacedButUnheardSibling_ExplainsNoReading()
    {
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 11), Ap(MacB, "B", 6) };
        var props = new ApPropagationContext
        {
            ApsByMac = new()
            {
                [MacA] = new PropagationAp { Mac = MacA, Latitude = 0, Longitude = 0, Floor = 1, TxPowerDbm = 20, AntennaGainDbi = 3 },
                [MacB] = new PropagationAp { Mac = MacB, Latitude = 0, Longitude = 0.0002, Floor = 1, TxPowerDbm = 20, AntennaGainDbi = 3 }
            },
            WallsByFloor = new()
        };
        var scans = new List<ChannelScanResult>
        {
            new() { ApMac = MacA, Band = RadioBand.Band2_4GHz, Channels = new() { Bucket(6, 15, -50) } }
        };

        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, props, scans, null);

        graph.InternalWeights[0, 1].Should().BeGreaterThan(0, "the model still sets the weight");
        graph.SiblingSignalDbm[1, 0].Should().BeNull();
        graph.ScanChannelData[0][(6, 20)].NoiseFloor.Should().Be(-50, "a modeled signal never explains a measured reading");
    }

    private static ApPropagationContext PlacedApart(double longitudeDeg) => new()
    {
        ApsByMac = new()
        {
            [MacA] = new PropagationAp { Mac = MacA, Latitude = 0, Longitude = 0, Floor = 1, TxPowerDbm = 20, AntennaGainDbi = 3 },
            [MacB] = new PropagationAp { Mac = MacB, Latitude = 0, Longitude = longitudeDeg, Floor = 1, TxPowerDbm = 20, AntennaGainDbi = 3 }
        },
        WallsByFloor = new()
    };

    [Fact]
    public void PlacedPair_TakesTheStrongerOfModelAndMeasurement()
    {
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 1), Ap(MacB, "B", 6) };
        var props = PlacedApart(0.0015); // about 170 m: a weak but nonzero model weight
        var modelOnly = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, props, new(), null);
        var weakerMeasured = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, props, new() { ScanOfA(-95, 6, null) }, null);
        var strongerMeasured = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, props, new() { ScanOfA(-39, 6, null) }, null);

        modelOnly.InternalWeights[0, 1].Should().BeInRange(0.01, 0.99, "the fixture needs room on both sides of the model");
        weakerMeasured.InternalWeights[0, 1].Should().Be(modelOnly.InternalWeights[0, 1], "a weak sighting never lowers the model");
        weakerMeasured.DirectionalWeights.Should().BeEquivalentTo(modelOnly.DirectionalWeights);
        strongerMeasured.InternalWeights[0, 1].Should().Be(1.0, "a measured line-of-sight path raises it");
        strongerMeasured.SiblingSignalDbm[1, 0].Should().Be(-39);
    }

    [Fact]
    public void RememberedSignal_FillsAPairTheLiveScansMissed()
    {
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 11), Ap(MacB, "B", 6) };
        var remembered = new Dictionary<(string, string), RememberedSiblingSignal> { [(MacA, MacB)] = new(-39, 1) };
        var scans = new List<ChannelScanResult>
        {
            new() { ApMac = MacA, Band = RadioBand.Band2_4GHz, Channels = new() { Bucket(6, 15, -37) } }
        };

        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, scans, null,
            rememberedSiblingSignals: remembered);

        graph.SiblingSignalDbm[1, 0].Should().Be(-39);
        graph.InternalWeights[0, 1].Should().Be(1.0);
        graph.ScanChannelData[0][(6, 20)].NoiseFloor.Should().BeNull("the remembered signal explains B's reading too");
    }

    [Theory]
    [InlineData(-70, -39, -39)] // a weak live sample never lowers the remembered signal
    [InlineData(-39, -70, -39)] // a louder live sighting raises it at once
    public void LiveAndRememberedSignal_TakeTheStronger(int live, int remembered, int expected)
    {
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 11), Ap(MacB, "B", 6) };
        var memory = new Dictionary<(string, string), RememberedSiblingSignal> { [(MacA, MacB)] = new(remembered, 1) };

        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, new() { ScanOfA(live, 6, null) }, null,
            rememberedSiblingSignals: memory);

        graph.SiblingSignalDbm[1, 0].Should().Be(expected);
    }

    [Fact]
    public void NoSiteSightings_LeavesWeightsAndReadingsAsBefore()
    {
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 1), Ap(MacB, "B", 6) };
        var scans = new List<ChannelScanResult>
        {
            new() { ApMac = MacA, Band = RadioBand.Band2_4GHz, Channels = new() { Bucket(6, 15, -37) },
                    Neighbors = new() { new NeighborNetwork { Bssid = "00:11:22:33:44:55", Channel = 6, Signal = -39 } } }
        };

        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, scans, null);

        var unplacedDefault = ChannelSpanHelper.SignalToInterferenceWeight(-65);
        graph.InternalWeights[0, 1].Should().BeApproximately(unplacedDefault, 1e-9);
        graph.SiblingSignalDbm[0, 1].Should().BeNull();
        graph.ScanChannelData[0][(6, 20)].NoiseFloor.Should().Be(-37, "an external neighbor's energy is untouched");
    }

    [Fact]
    public void Optimize_SiblingThatMovedAway_NoLongerHoldsAnApOffItsOldChannel()
    {
        // A suffers on ch 1 and its history says ch 6 is clean. B just left ch 6 for ch 11, but A's
        // scan (age unknown) still shows B's -37 dBm on ch 6. Read as a noise floor, that held A on
        // ch 1; it is B's signal, and B is gone.
        var reg = new RegulatoryChannelData
        {
            Channels2_4GHz = new() { [20] = new[] { 1, 6, 11 } }
        };
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 1), Ap(MacB, "B", 11) };
        var stress = new Dictionary<string, Dictionary<int, (double Utilization, double Interference, double TxRetryPct)>>
        {
            [MacA] = new() { [1] = (55, 45, 25), [6] = (18, 10, 3) },
            [MacB] = new() { [11] = (20, 12, 3) }
        };
        var changedAt = DateTimeOffset.UtcNow.AddHours(-2);
        var soak = new Dictionary<string, ChannelSoakInfo>
        {
            [MacB] = new() { SoakedChannels = new() { 6 }, LastChangeAt = changedAt, SoakEndsAt = changedAt + ChannelMemoryHelper.SoakPeriod }
        };
        var scans = new List<ChannelScanResult>
        {
            ScanOfA(-39, 11, null, Bucket(1, 20, -80), Bucket(6, 12, -37), Bucket(11, 10, -82))
        };
        var options = new RecommendationOptions { DfsPreference = DfsPreference.IncludeWithPenalty };

        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, scans, reg, options, stress, soak);
        var plan = _service.Optimize(graph, RadioBand.Band2_4GHz, reg, options);

        plan.Recommendations.First(r => r.ApMac == MacA).RecommendedChannel.Should().Be(6);
    }

    [Theory]
    [InlineData(-72, -72)] // the loudest outside network on ch 6 is what is left
    [InlineData(-30, -37)] // never above the reading itself
    public void SiblingExplainedReading_TakesTheStrongestOutsideNetworkOnTheChannel(int outsideSignal, int expected)
    {
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 11), Ap(MacB, "B", 6) };
        var scan = ScanOfA(-39, 6, null, Bucket(6, 15, -37));
        scan.Neighbors.Add(new NeighborNetwork { Bssid = "00:11:22:33:44:55", Channel = 6, Signal = outsideSignal });
        scan.Neighbors.Add(new NeighborNetwork { Bssid = "00:11:22:33:44:56", Channel = 1, Signal = -45 });                    // off the channel
        scan.Neighbors.Add(new NeighborNetwork { Bssid = "00:11:22:33:44:57", Channel = 6, Signal = -40, Confidence = 0.5 }); // remembered, not live

        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, new() { scan }, null);

        graph.ScanChannelData[0][(6, 20)].Should().Be((15, (int?)expected));
        graph.RawScanChannelData[0][(6, 20)].NoiseFloor.Should().Be(-37, "the raw reading is kept beside it");
    }

    [Theory]
    [InlineData(0, -65)]  // never heard before today: the default holds
    [InlineData(2, -65)]  // two days is still thin
    [InlineData(3, -78)]  // three days of sightings: the measurement stands
    public void UnplacedPair_WeakMeasurementLowersTheDefault_OnlyAfterEnoughDays(int daysHeard, int expectedDbm)
    {
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 1), Ap(MacB, "B", 6) };
        var memory = new Dictionary<(string, string), RememberedSiblingSignal>();
        if (daysHeard > 0) memory[(MacA, MacB)] = new(-78, daysHeard);

        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, new() { ScanOfA(-78, 6, null) }, null,
            rememberedSiblingSignals: memory);

        graph.InternalWeights[0, 1].Should().BeApproximately(ChannelSpanHelper.SignalToInterferenceWeight(expectedDbm), 1e-9);
        graph.SiblingSignalDbm[1, 0].Should().Be(-78, "the measurement still explains readings at any depth");
    }

    [Fact]
    public void UnplacedPair_LoudMeasurementRaisesTheDefault_AtOnce()
    {
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 1), Ap(MacB, "B", 6) };

        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, new() { ScanOfA(-50, 6, null) }, null);

        graph.InternalWeights[0, 1].Should().Be(1.0);
    }

    [Fact]
    public void Optimize_CurrentChannelReadingASiblingExplains_StillHoldsTheApOffALouderChannel()
    {
        // B's current ch 6 reading (-58) was a sibling's signal and no outside network stands in, so
        // the cleaned reading is empty. Its raw value still bounds ch 6, and ch 11 reads -37 with
        // nothing of ours on it: the guard holds B on ch 6.
        var reg = new RegulatoryChannelData { Channels2_4GHz = new() { [20] = new[] { 1, 6, 11 } } };
        var options = new RecommendationOptions { DfsPreference = DfsPreference.IncludeWithPenalty };
        var aps = new List<AccessPointSnapshot> { Ap(MacA, "A", 1), Ap(MacB, "B", 6) };
        var graph = _service.BuildInterferenceGraph(aps, RadioBand.Band2_4GHz, null, null, reg, options);
        graph.InternalWeights[0, 1] = graph.InternalWeights[1, 0] = 1.0;
        graph.DirectionalWeights[0, 1] = graph.DirectionalWeights[1, 0] = 1.0;
        graph.ExternalLoad[0] = new() { { 1, 0.2 }, { 6, 30.0 }, { 11, 10.0 } };
        graph.DirectlyObservedChannels[0] = new() { 1, 6, 11 };
        graph.ExternalLoad[1] = new() { { 1, 18.0 }, { 6, 30.0 }, { 11, 0.3 } };
        graph.DirectlyObservedChannels[1] = new() { 1, 6, 11 };
        graph.ScanChannelData[1] = new() { { (6, 20), (26, (int?)null) }, { (11, 20), (25, (int?)(-37)) } };
        graph.RawScanChannelData[1] = new() { { (6, 20), (26, (int?)(-58)) }, { (11, 20), (25, (int?)(-37)) } };

        var plan = _service.Optimize(graph, RadioBand.Band2_4GHz, reg, options);

        plan.Recommendations.First(r => r.ApMac == MacB).RecommendedChannel.Should().Be(6);
    }
}