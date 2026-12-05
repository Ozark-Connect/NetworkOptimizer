using FluentAssertions;
using Xunit;

namespace NetworkOptimizer.Monitoring.Tests;

public class ErrorCounterGuardTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>discards_in alone; the other three counters hold still at 0.</summary>
    private static long? DiscardsIn(ErrorCounterGuard g, long value, double seconds) =>
        g.Check(0, 0, value, 0, T0.AddSeconds(seconds)).DiscardsIn;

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
    public void AnOctetCounterReset_AcceptsTheLowerValuesAtOnce()
    {
        var g = new ErrorCounterGuard();
        g.Check(15, 4, 280, 56, T0).Should().Be(L(15, 4, 280, 56));
        g.Reset();
        g.Check(0, 0, 3, 0, T0.AddSeconds(30)).Should().Be(L(0, 0, 3, 0));
    }

    [Fact]
    public void EachCounter_IsGuardedOnItsOwn()
    {
        var g = new ErrorCounterGuard();
        g.Check(1, 4, 280, 56, T0);
        g.Check(1, 5, 0, 56, T0.AddSeconds(45)).Should().Be(L(1, 5, null, 56));
    }
}
