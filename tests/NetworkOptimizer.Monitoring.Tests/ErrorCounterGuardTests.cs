using FluentAssertions;
using Xunit;

namespace NetworkOptimizer.Monitoring.Tests;

public class ErrorCounterGuardTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>discards_in alone; the other three counters hold still at 0.</summary>
    private static long? DiscardsIn(ErrorCounterGuard g, long value, double seconds) =>
        g.Check(Octets, Octets, 0, 0, value, 0, T0.AddSeconds(seconds)).DiscardsIn;

    private const long Octets = 15_640_000;

    private static (long?, long?, long?, long?) L(long? a, long? b, long? c, long? d) => (a, b, c, d);

    [Fact]
    public void FirstReadingAndRises_AreStored()
    {
        var g = new ErrorCounterGuard();
        DiscardsIn(g, 280, 0).Should().Be(280);
        DiscardsIn(g, 280, 2).Should().Be(280);
        DiscardsIn(g, 300, 4).Should().Be(300);
    }

    [Fact]
    public void AnSnmpAgentRestartsDip_IsHeldBack_AndTheOldValueReturns()
    {
        // A gateway's SNMP agent restarting: discards read 0 for about 10 s while packets keep counting.
        var g = new ErrorCounterGuard();
        DiscardsIn(g, 280, 0).Should().Be(280);
        foreach (var s in new[] { 45, 47, 49, 52, 54 })
            DiscardsIn(g, 0, s).Should().BeNull($"the 0 at +{s} s is the restart, not a reset");
        DiscardsIn(g, 280, 56).Should().Be(280);
    }

    [Fact]
    public void ACounterStillLowAfterTwoMinutes_WasCleared_AndIsAccepted()
    {
        var g = new ErrorCounterGuard();
        DiscardsIn(g, 280, 0).Should().Be(280);
        DiscardsIn(g, 0, 10).Should().BeNull();
        DiscardsIn(g, 1, 60).Should().BeNull();
        DiscardsIn(g, 2, 129).Should().BeNull("under two minutes low");
        DiscardsIn(g, 2, 130).Should().Be(2);
        DiscardsIn(g, 5, 132).Should().Be(5, "the cleared value is the new baseline");
    }

    [Fact]
    public void ADipThatRecovers_StartsTheNextDipsClockAfresh()
    {
        var g = new ErrorCounterGuard();
        DiscardsIn(g, 280, 0);
        DiscardsIn(g, 0, 10).Should().BeNull();
        DiscardsIn(g, 280, 20).Should().Be(280);
        DiscardsIn(g, 0, 125).Should().BeNull("this dip began at +125 s, not at the first one");
    }

    [Fact]
    public void AnOctetCounterRestart_AcceptsTheLowerValuesAtOnce()
    {
        var g = new ErrorCounterGuard();
        g.Check(Octets, Octets, 15, 4, 280, 56, T0).Should().Be(L(15, 4, 280, 56));
        g.OctetsReset(Octets, Octets);
        g.Check(1_200, 900, 0, 0, 3, 0, T0.AddSeconds(30)).Should().Be(L(0, 0, 3, 0), "octets below the last trusted ones restarted");
    }

    [Fact]
    public void AConfigApplyGap_ConfirmsAnOctetReset_ButTheOldOctetsReturn_SoTheDipIsHeldBack()
    {
        // The rate calculator confirms a reset from two low octet reads in the gap; the next trusted read is back above
        // the old octets while discards still read 0 for about 20 s.
        var g = new ErrorCounterGuard();
        g.Check(Octets, Octets, 0, 0, 100, 0, T0).Should().Be(L(0, 0, 100, 0));
        g.OctetsReset(Octets, Octets);
        foreach (var s in new[] { 45, 51, 56, 61 })
            g.Check(Octets + 10_000, Octets + 10_000, 0, 0, 0, 0, T0.AddSeconds(s)).DiscardsIn.Should().BeNull($"the 0 at +{s} s is the gap");
        g.Check(Octets + 20_000, Octets + 20_000, 0, 0, 100, 0, T0.AddSeconds(66)).DiscardsIn.Should().Be(100);
    }

    [Fact]
    public void OnlyTheFirstReadingAfterAReset_DecidesIt()
    {
        var g = new ErrorCounterGuard();
        g.Check(Octets, Octets, 0, 0, 100, 0, T0);
        g.OctetsReset(Octets, Octets);
        g.Check(Octets, Octets, 0, 0, 100, 0, T0.AddSeconds(5)).DiscardsIn.Should().Be(100);
        g.Check(5, 5, 0, 0, 0, 0, T0.AddSeconds(10)).DiscardsIn.Should().BeNull("no reset is pending any more");
    }

    /// <summary>
    /// The collectors' glue: the calculator first, the guard told of a confirmed reset, untrusted reads not checked.
    /// Returns the discards_in stored, or null when nothing (or no discards value) is stored.
    /// </summary>
    private sealed class Collector
    {
        private InterfaceRateCalculator.State? _state;
        public readonly ErrorCounterGuard Guard = new();

        public long? Read(long octets, long discardsIn, double seconds)
        {
            var now = T0.AddSeconds(seconds);
            var calc = InterfaceRateCalculator.Compute(_state, octets, octets, now, useHcCounters: true, linkSpeedBps: 2_500_000_000);
            if (calc.Outcome == InterfaceRateCalculator.Outcome.ResetConfirmed && _state is { } before)
                Guard.OctetsReset(before.InOctets, before.OutOctets);
            _state = calc.NewState;
            return calc.IsUntrusted ? null : Guard.Check(octets, octets, 0, 0, discardsIn, 0, now).DiscardsIn;
        }
    }

    [Fact]
    public void ThroughTheRateCalculator_AConfigApplyGap_StoresNoZero()
    {
        var c = new Collector();
        c.Read(Octets, 100, 0);
        c.Read(Octets + 500, 100, 5).Should().Be(100);
        c.Read(1_000, 0, 21).Should().BeNull("low octets in the gap: reset pending");
        c.Read(1_000, 0, 31).Should().BeNull("second low read: reset confirmed, not stored");
        c.Read(Octets + 7_000, 0, 40).Should().BeNull("the first read after the confirmation decides: octets came back, so its 0 is held");
        foreach (var s in new[] { 45, 51, 56, 61 })
            c.Read(Octets + 10_000 + s, 0, s).Should().BeNull($"octets came back, so the 0 at +{s} s is held");
        c.Read(Octets + 20_000, 100, 66).Should().Be(100);
    }

    [Fact]
    public void ThroughTheRateCalculator_AReboot_RebasesTheCounters()
    {
        var c = new Collector();
        c.Read(Octets, 100, 0);
        c.Read(Octets + 500, 100, 5);
        c.Read(1_000, 0, 120).Should().BeNull();
        c.Read(2_000, 0, 125).Should().BeNull();
        c.Read(3_000, 0, 130).Should().Be(0, "octets restarted, so the low discards are the new baseline");
        c.Read(4_000, 2, 135).Should().Be(2);
    }

    [Fact]
    public void EachCounter_IsGuardedOnItsOwn()
    {
        var g = new ErrorCounterGuard();
        g.Check(Octets, Octets, 1, 4, 280, 56, T0);
        g.Check(Octets, Octets, 1, 5, 0, 56, T0.AddSeconds(45)).Should().Be(L(1, 5, null, 56));
    }
}
