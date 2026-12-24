using FluentAssertions;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.WiFi;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class WiFiOptimizerSoakTests
{
    private const string Mac = "AA:BB:CC:DD:EE:01";
    private const string Key = "aa:bb:cc:dd:ee:01";
    private static readonly DateTimeOffset MovedAt = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly List<AccessPointSnapshot> Aps = new()
    {
        new() { Mac = Mac, Radios = new() { new() { Band = RadioBand.Band2_4GHz, Channel = 11, ChannelWidth = 20 } } }
    };

    private static Dictionary<string, ChannelSoakInfo> Soak() => new()
    {
        [Key] = new()
        {
            SoakedChannels = new HashSet<int> { 1 },
            LastChangeAt = MovedAt,
            SoakEndsAt = MovedAt.AddHours(16),
            MeasuredOutcome = MoveOutcome.Same
        }
    };

    private static List<ChannelScanResult> Scan(string apMac = Mac, RadioBand band = RadioBand.Band2_4GHz) => new()
    {
        new()
        {
            ApMac = apMac,
            Band = band,
            Neighbors = new() { new() { Bssid = "02:11:22:33:44:50", Channel = 11, Width = 20, Signal = -7 } }
        }
    };

    private static ChannelSoakInfo Mark(List<ChannelScanResult> scans, List<RememberedNeighborSighting>? remembered) =>
        WiFiOptimizerService.WithNewLoudNeighbors(Soak(), Aps, RadioBand.Band2_4GHz, scans, remembered)![Key];

    [Fact]
    public void NewLoudNeighbor_MarksTheSoakAndKeepsTheRest()
    {
        var info = Mark(Scan(), new());
        info.NewLoudNeighbor!.Signal.Should().Be(-7);
        info.Should().BeEquivalentTo(Soak()[Key], o => o.Excluding(s => s.NewLoudNeighbor));
    }

    [Fact]
    public void KnownBeforeTheMove_SoakStands() =>
        Mark(Scan(), new() { new(Key, RadioBand.Band2_4GHz, "02:11:22:33:44:50", 11, 20, -7, 3, MovedAt, null, MovedAt.AddHours(-1)) })
            .NewLoudNeighbor.Should().BeNull();

    [Fact]
    public void MemoryUnreadable_SoakStands() => Mark(Scan(), null).NewLoudNeighbor.Should().BeNull();

    [Fact]
    public void HeardByAnotherApOrBand_SoakStands()
    {
        Mark(Scan(apMac: "aa:bb:cc:dd:ee:02"), new()).NewLoudNeighbor.Should().BeNull();
        Mark(Scan(band: RadioBand.Band5GHz), new()).NewLoudNeighbor.Should().BeNull();
    }

    [Fact]
    public void NothingSoaking_StaysNull() =>
        WiFiOptimizerService.WithNewLoudNeighbors(null, Aps, RadioBand.Band2_4GHz, Scan(), new()).Should().BeNull();
}
