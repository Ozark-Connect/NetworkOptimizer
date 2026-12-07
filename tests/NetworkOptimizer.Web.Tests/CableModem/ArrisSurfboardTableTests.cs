using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Web.Services.CableModemProviders;
using Xunit;

namespace NetworkOptimizer.Web.Tests.CableModem;

/// <summary>
/// The SB8200 and SB6183 channel tables in <see cref="ArrisSurfboardHttpProvider"/>, against status
/// pages captured from real modems. Fixtures derive from captures published by
/// solentlabs/cable_modem_monitor (MIT).
/// </summary>
public class ArrisSurfboardTableTests
{
    private static readonly string FixtureDir =
        Path.Combine(AppContext.BaseDirectory, "CableModem", "Fixtures");

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(FixtureDir, name));

    private static readonly CmPollContext Context = new() { Id = 1, Name = "CM1", Host = "192.0.2.10" };

    private static ArrisSurfboardHttpProvider Provider() => new(NullLogger<ArrisSurfboardHttpProvider>.Instance);

    [Fact]
    public void ParseSb8200_ReadsDownstreamIncludingOfdm()
    {
        var stats = Provider().ParseSb8200(Fixture("arris-sb8200-connection.html"), Context);

        stats.DownstreamChannels.Should().HaveCount(34);
        stats.DownstreamChannels.Should().OnlyContain(c => c.LockStatus == "Locked");

        var first = stats.DownstreamChannels[0];
        first.ChannelId.Should().Be(45);
        first.Modulation.Should().Be("QAM256");
        first.Frequency.Should().Be(237_000_000);
        first.Power.Should().Be(1.1);
        first.Snr.Should().Be(43.4);
        first.Correctables.Should().Be(37157);
        first.Uncorrectables.Should().Be(65781);

        // The page lists the OFDM channels with modulation "Other".
        stats.DownstreamChannels.Where(c => c.Modulation == "OFDM").Select(c => (c.ChannelId, c.Frequency))
            .Should().Equal((159, 300_000_000L), (160, 950_000_000L));
    }

    [Fact]
    public void ParseSb8200_UpstreamSkipsTheLeadingChannelCounter()
    {
        var stats = Provider().ParseSb8200(Fixture("arris-sb8200-connection.html"), Context);

        stats.UpstreamChannels.Select(c => (c.ChannelId, c.LockStatus, c.ChannelType, c.Frequency, c.Power))
            .Should().Equal(
                (1, "Locked", "SC-QAM Upstream", 17_600_000L, (double?)47.0),
                (2, "Locked", "SC-QAM Upstream", 24_000_000L, 47.0),
                (3, "Locked", "SC-QAM Upstream", 30_400_000L, 47.0),
                (4, "Locked", "SC-QAM Upstream", 36_800_000L, 47.0),
                (6, "Locked", "OFDM Upstream", 36_800_000L, 41.0));
    }

    [Fact]
    public void ParseSb8200_OfdmUpstreamCountsAsOfdma()
    {
        var stats = Provider().ParseSb8200(Fixture("arris-sb8200-connection.html"), Context);

        stats.UpstreamChannels.Single(c => c.ChannelId == 6).IsOfdma().Should().BeTrue();
        stats.UpstreamPowerAvgDbmv.Should().Be(47.0);
    }

    [Fact]
    public void ParseSb6183_ReadsChannelIdFromItsOwnColumn()
    {
        var stats = Provider().ParseSb6183(Fixture("arris-sb6183-connection.html"), Context);

        stats.DownstreamChannels.Should().HaveCount(16);
        stats.DownstreamChannels.Select(c => c.ChannelId).Should().Equal(Enumerable.Range(32, 16));
        var first = stats.DownstreamChannels[0];
        first.LockStatus.Should().Be("Locked");
        first.Modulation.Should().Be("QAM256");
        first.Frequency.Should().Be(579_000_000);
        first.Power.Should().Be(0.1);
        first.Snr.Should().Be(38.5);
        first.Correctables.Should().Be(13260);
        first.Uncorrectables.Should().Be(0);
    }

    [Fact]
    public void ParseSb6183_UpstreamReadsTypeIdAndSymbolRate()
    {
        var stats = Provider().ParseSb6183(Fixture("arris-sb6183-connection.html"), Context);

        stats.UpstreamChannels.Select(c => (c.ChannelId, c.LockStatus, c.ChannelType, c.Frequency, c.Power, c.SymbolRate))
            .Should().Equal(
                (52, "Locked", "ATDMA", 35_600_000L, (double?)46.3, 5_120_000L),
                (49, "Locked", "ATDMA", 16_400_000L, 44.5, 5_120_000L),
                (50, "Locked", "ATDMA", 22_800_000L, 44.8, 5_120_000L),
                (51, "Locked", "ATDMA", 29_200_000L, 45.5, 5_120_000L));
    }
}
