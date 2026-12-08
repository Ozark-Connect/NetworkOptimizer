using FluentAssertions;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.CableModem;

public class CmChannelCountersTests
{
    private static DsChannel Ch(int id, long corr, long uncorr, string modulation = "QAM256") =>
        new() { ChannelId = id, Frequency = 500_000_000 + id * 6_000_000L, Modulation = modulation, LockStatus = "Locked", Correctables = corr, Uncorrectables = uncorr };

    // Channels 25-30 of a 30-channel modem; 29 and 30 carry lifetime errors.
    private static List<DsChannel> Full(long uncorr29 = 1157, long uncorr30 = 38) =>
    [
        Ch(25, 0, 0), Ch(26, 0, 0), Ch(27, 0, 0), Ch(28, 0, 0), Ch(29, 112, uncorr29), Ch(30, 33, uncorr30),
    ];

    [Fact]
    public void FirstPoll_CountsNothing()
    {
        var counters = new CmChannelCounters();
        counters.Advance(Full(), 400_000).Should().Be(new CmCounterDeltas(0, 0, 0, 0));
    }

    [Fact]
    public void ChannelsDropOutAndReturn_CountOnlyNewErrors()
    {
        var counters = new CmChannelCounters();
        counters.Advance(Full(), 400_000);

        // Deep dip: channels 29 and 30 leave the list.
        counters.Advance(Full().Where(c => c.ChannelId < 29).ToList(), 400_144)
            .Should().Be(new CmCounterDeltas(0, 0, 0, 0));
        counters.Advance(Full(), 400_288).Should().Be(new CmCounterDeltas(0, 0, 0, 0));

        // Shallow dip: channel 30 alone, then 5 new errors on it after it returns.
        counters.Advance(Full().Where(c => c.ChannelId != 30).ToList(), 400_432);
        counters.Advance(Full(uncorr30: 43), 400_576).Uncorrectables.Should().Be(5);
    }

    [Fact]
    public void ChannelReportedWithZeroedCounters_HoldsItsBaseline()
    {
        var counters = new CmChannelCounters();
        counters.Advance(Full(), 400_000);

        var dipped = Full();
        dipped[4] = Ch(29, 0, 0);
        counters.Advance(dipped, 400_144).Uncorrectables.Should().Be(0);
        counters.Advance(Full(uncorr29: 1160), 400_288).Uncorrectables.Should().Be(3);
    }

    [Fact]
    public void ZeroedChannelReturnsBelowItsBaseline_CountsItsNewValue()
    {
        // Channel 29 relocks while reading 0/0: what it reads after that is all new.
        var counters = new CmChannelCounters();
        counters.Advance(Full(), 400_000);

        var dipped = Full();
        dipped[4] = Ch(29, 0, 0);
        counters.Advance(dipped, 400_144);
        var back = Full();
        back[4] = Ch(29, 10, 600);
        counters.Advance(back, 400_288).Should().Be(new CmCounterDeltas(10, 600, 0, 0));
        back[4] = Ch(29, 10, 605);
        counters.Advance(back, 400_432).Uncorrectables.Should().Be(5);
    }

    [Fact]
    public void NoUptime_ChannelsThatNeverCounted_DoNotBlockTheRestart()
    {
        var counters = new CmChannelCounters();
        counters.Advance([Ch(1, 50, 10), Ch(2, 40, 20), Ch(3, 0, 0)], null);
        counters.Advance([Ch(1, 3, 1), Ch(2, 2, 0), Ch(3, 0, 0)], null).Uncorrectables.Should().Be(0);
        counters.Advance([Ch(1, 3, 4), Ch(2, 2, 0), Ch(3, 0, 0)], null).Uncorrectables.Should().Be(3);
    }

    [Fact]
    public void ErrorsWhileAway_CountOnReturn()
    {
        var counters = new CmChannelCounters();
        counters.Advance(Full(), 400_000);
        counters.Advance(Full().Where(c => c.ChannelId != 29).ToList(), 400_144);
        counters.Advance(Full(uncorr29: 2257), 400_288).Uncorrectables.Should().Be(1100);
    }

    [Fact]
    public void UptimeGoesBack_StartsOver()
    {
        var counters = new CmChannelCounters();
        counters.Advance(Full(), 400_000);
        counters.Advance(Full(uncorr29: 2, uncorr30: 1), 120).Should().Be(new CmCounterDeltas(0, 0, 0, 0));
        counters.Advance(Full(uncorr29: 7, uncorr30: 1), 264).Uncorrectables.Should().Be(5);
    }

    [Fact]
    public void NoUptime_EveryKnownChannelFalling_StartsOver()
    {
        var counters = new CmChannelCounters();
        var before = new List<DsChannel> { Ch(1, 50, 10), Ch(2, 40, 20) };
        counters.Advance(before, null);
        counters.Advance([Ch(1, 3, 1), Ch(2, 2, 0)], null).Uncorrectables.Should().Be(0);
        counters.Advance([Ch(1, 3, 4), Ch(2, 2, 0)], null).Uncorrectables.Should().Be(3);
    }

    [Fact]
    public void OneChannelFallsWhileOthersCount_CountsFromItsNewValue()
    {
        var counters = new CmChannelCounters();
        counters.Advance([Ch(1, 50, 10), Ch(2, 40, 20)], null);
        counters.Advance([Ch(1, 50, 4), Ch(2, 40, 26)], null).Uncorrectables.Should().Be(6);
        counters.Advance([Ch(1, 50, 9), Ch(2, 40, 26)], null).Uncorrectables.Should().Be(5);
    }

    [Fact]
    public void OfdmPart_IsCountedApart()
    {
        var counters = new CmChannelCounters();
        counters.Advance([Ch(1, 10, 1), Ch(193, 1_000, 5, "OFDM")], 1_000);
        counters.Advance([Ch(1, 12, 2), Ch(193, 1_500, 9, "OFDM")], 1_144)
            .Should().Be(new CmCounterDeltas(502, 5, 500, 4));
    }

    [Fact]
    public void RepeatedKeys_AreSummed()
    {
        var counters = new CmChannelCounters();
        var a = new DsChannel { Correctables = 10, Uncorrectables = 1 };
        var b = new DsChannel { Correctables = 20, Uncorrectables = 2 };
        counters.Advance([a, b], null);
        b.Uncorrectables = 6;
        counters.Advance([a, b], null).Uncorrectables.Should().Be(4);
    }

    [Fact]
    public void ChannelGoneLongerThanTheHold_CountsFromNewOnReturn()
    {
        var counters = new CmChannelCounters();
        counters.Advance([Ch(1, 0, 0), Ch(2, 5, 100)], null);
        for (var i = 0; i <= CmChannelCounters.HoldPolls; i++)
            counters.Advance([Ch(1, 0, 0)], null);
        counters.Advance([Ch(1, 0, 0), Ch(2, 5, 150)], null).Uncorrectables.Should().Be(0);
    }
}
