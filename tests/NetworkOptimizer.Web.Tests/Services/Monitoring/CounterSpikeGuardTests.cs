using FluentAssertions;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;
using Reading = NetworkOptimizer.Web.Services.Monitoring.CounterStepGuard.Reading;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring;

public class CounterSpikeGuardTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 6, 56, 0, DateTimeKind.Utc);

    private static Reading R(long bytesIn, long bytesOut, long ucastIn, long ucastOut) =>
        Reading.Of(bytesIn, bytesOut, ucastIn, ucastOut, 0, 0, 0, 0);

    [Fact]
    public void DoubledRead_ThatFallsBack_IsHeld_ThenRepairedOnTheLine()
    {
        // A radio answering one read with every counter doubled, as captured from UniFi AP radios.
        var g = new CounterSpikeGuard<int>();
        var line = R(52_991_050, 3_274_502_869, 465_451, 2_337_914);
        var spike = R(105_985_392, 6_549_007_578, 930_926, 4_675_852);
        var back = R(53_001_258, 3_274_513_675, 465_495, 2_337_977);

        g.Offer(0, line, T0).Should().ContainSingle();
        g.Offer(1, spike, T0.AddSeconds(5)).Should().BeEmpty();
        var released = g.Offer(2, back, T0.AddSeconds(25));

        released.Select(r => r.Sample).Should().Equal(1, 2);
        released[0].Repaired.Should().BeTrue();
        released[0].At.Should().Be(T0.AddSeconds(5));
        // Held at 5 s of the 25 s between the reads either side: one fifth of the way along the line.
        released[0].Counters.Values.Should().Equal(52_993_092, 3_274_505_030, 465_460, 2_337_927, 0, 0, 0, 0);
        released[1].Counters.Values.Should().Equal(back.Values);
    }

    [Fact]
    public void SpikeOverSeveralReads_IsRepairedWhole()
    {
        var g = new CounterSpikeGuard<int>();
        g.Offer(0, R(25_715_081, 1_529_717_626, 159_493, 2_078_165), T0);
        g.Offer(1, R(50_071_840, 2_989_511_267, 313_160, 3_744_911), T0.AddSeconds(2)).Should().BeEmpty();
        g.Offer(2, R(50_071_840, 2_989_511_267, 313_160, 3_744_911), T0.AddSeconds(4)).Should().BeEmpty();
        var released = g.Offer(3, R(25_715_127, 1_529_740_435, 159_494, 2_078_327), T0.AddSeconds(10));

        released.Should().HaveCount(3);
        released.Take(2).Should().OnlyContain(r => r.Repaired);
        released.Take(2).Should().OnlyContain(r => r.Counters[CounterStepGuard.Counter.BytesOut] < 1_529_740_435);
    }

    [Fact]
    public void RealJump_ThatKeepsGrowing_IsReleasedExactlyAsRead()
    {
        // A young counter can grow 50% in a poll; the next read keeps climbing, so nothing is repaired.
        var g = new CounterSpikeGuard<int>();
        var a = R(1_000, 2_000, 10, 20);
        var x = R(5_000, 9_000, 50, 90);
        var y = R(6_000, 11_000, 60, 110);
        g.Offer(0, a, T0);
        g.Offer(1, x, T0.AddSeconds(5)).Should().BeEmpty();
        var released = g.Offer(2, y, T0.AddSeconds(10));

        released.Select(r => (r.Sample, r.Repaired, r.At)).Should().Equal((1, false, T0.AddSeconds(5)), (2, false, T0.AddSeconds(10)));
        released[0].Counters.Values.Should().Equal(x.Values);
        released[1].Counters.Values.Should().Equal(y.Values);
    }

    [Fact]
    public void ResetAfterAJump_ReleasesTheJumpAsRead()
    {
        var g = new CounterSpikeGuard<int>();
        g.Offer(0, R(1_000_000, 2_000_000, 1_000, 2_000), T0);
        var x = R(3_000_000, 4_000_000, 3_000, 4_000);
        g.Offer(1, x, T0.AddSeconds(5));
        var released = g.Offer(2, R(500, 600, 5, 6), T0.AddSeconds(10));

        released.Should().HaveCount(2);
        released[0].Repaired.Should().BeFalse();
        released[0].Counters.Values.Should().Equal(x.Values);
    }

    [Fact]
    public void SpikeLongerThanTheHoldLimit_IsReleasedAsRead()
    {
        var g = new CounterSpikeGuard<int>();
        g.Offer(0, R(1_000_000, 2_000_000, 1_000, 2_000), T0);
        var spike = R(2_000_000, 4_000_000, 2_000, 4_000);
        for (var i = 1; i <= CounterSpikeGuard<int>.MaxHeld; i++)
            g.Offer(i, spike, T0.AddSeconds(i * 2)).Should().BeEmpty();
        var released = g.Offer(9, spike, T0.AddSeconds(20));

        released.Should().HaveCount(CounterSpikeGuard<int>.MaxHeld + 1);
        released.Should().OnlyContain(r => !r.Repaired);
    }

    [Fact]
    public void OrdinaryReads_PassStraightThrough()
    {
        var g = new CounterSpikeGuard<int>();
        for (var i = 0; i < 10; i++)
        {
            var r = R(1_000_000 + i * 50_000, 2_000_000 + i * 90_000, 1_000 + i * 40, 2_000 + i * 70);
            var released = g.Offer(i, r, T0.AddSeconds(i * 5));
            released.Should().ContainSingle().Which.Counters.Values.Should().Equal(r.Values);
        }
    }

    [Fact]
    public void StaleReadAfterATinyRise_IsNotAGlitch()
    {
        // A read that repeats an earlier value after a small rise holds nothing: the rise is far under the spike ratio.
        var g = new CounterSpikeGuard<int>();
        g.Offer(0, R(179_556_119, 1_000, 10, 10), T0);
        g.Offer(1, R(179_559_276, 1_000, 10, 10), T0.AddSeconds(2)).Should().ContainSingle();
        g.Offer(2, R(179_556_119, 1_000, 10, 10), T0.AddSeconds(4)).Should().ContainSingle();
    }
}
