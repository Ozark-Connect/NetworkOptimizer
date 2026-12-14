using FluentAssertions;
using Xunit;
using Kind = NetworkOptimizer.AgentProtocol.GatewayBlocklistSetKind;

namespace NetworkOptimizer.AgentProtocol.Tests;

public class GatewayBlocklistDeltaTests
{
    private static readonly DateTime T0 = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
    private const string Set = "netopt_feed_v4";

    // A list set large enough that a few lines stay under the tenth-of-the-set threshold.
    private static List<(string Address, int Ttl)> Feed(int count, int ttl = 86400) =>
        Enumerable.Range(0, count).Select(i => ($"198.51.{i / 256}.{i % 256}", ttl)).ToList();

    private static GatewayBlocklistSetState State(Kind kind, IEnumerable<(string, int)> entries, DateTime? at = null) =>
        GatewayBlocklistSetState.From(kind, entries, at ?? T0);

    [Fact]
    public void Plan_NoState_IsFullRefill()
    {
        var plan = GatewayBlocklistDelta.Plan(Set, Kind.List, null, Feed(10), T0);
        plan.Full.Should().BeTrue();
        plan.Reason.Should().Be("no state");
    }

    [Fact]
    public void Plan_StateOfAnotherKind_IsFullRefill()
    {
        var plan = GatewayBlocklistDelta.Plan(Set, Kind.List, State(Kind.Block, Feed(10)), Feed(10), T0);
        plan.Full.Should().BeTrue();
    }

    [Fact]
    public void Plan_ListAddsAndRemoves_AddsFirst()
    {
        var before = Feed(100);
        var after = before.Skip(1).Append(("203.0.113.7", 86400)).ToList();

        var plan = GatewayBlocklistDelta.Plan(Set, Kind.List, State(Kind.List, before), after, T0.AddMinutes(10));

        plan.Full.Should().BeFalse();
        plan.Lines.Should().Equal(
            $"add {Set} 203.0.113.7 timeout 86400 -exist",
            $"del {Set} 198.51.0.0 -exist");
    }

    [Fact]
    public void Plan_ListExpiryMovedOnly_NoLines()
    {
        // Every push carries now + 24 h for the lists: a moved expiry alone is no change.
        var plan = GatewayBlocklistDelta.Plan(Set, Kind.List, State(Kind.List, Feed(100)), Feed(100, ttl: 86000), T0.AddMinutes(10));
        plan.Full.Should().BeFalse();
        plan.Lines.Should().BeEmpty();
    }

    [Fact]
    public void Plan_BlockExtended_ReAddsWithNewTimeout()
    {
        var blocks = Enumerable.Range(1, 20).Select(i => ($"203.0.113.{i}", 3600)).ToList();
        var state = State(Kind.Block, blocks);
        // Ten minutes later the same blocks have 50 min left, except one extended to a day.
        var now = T0.AddMinutes(10);
        var next = blocks.Select(b => (b.Item1, b.Item1 == "203.0.113.5" ? 86400 : 3000)).ToList();

        var plan = GatewayBlocklistDelta.Plan("netopt_block_v4", Kind.Block, state, next, now);

        plan.Full.Should().BeFalse();
        plan.Lines.Should().Equal("add netopt_block_v4 203.0.113.5 timeout 86400 -exist");
    }

    [Fact]
    public void Plan_BlockExpiryWithinTolerance_NoLines()
    {
        // The agent's clock rebuilds the same expiry about a second apart, across a minute boundary here.
        var state = State(Kind.Block, [("203.0.113.1", 3599)], T0.AddSeconds(0.5));
        var next = new List<(string, int)> { ("203.0.113.1", 3000) };
        var now = T0.AddSeconds(600.5 + 1);

        GatewayBlocklistDelta.Plan("netopt_block_v4", Kind.Block, state, next, now).Lines.Should().BeEmpty();
    }

    [Fact]
    public void Plan_BlockExpiryPastTolerance_ReAdds()
    {
        var blocks = Enumerable.Range(1, 20).Select(i => ($"203.0.113.{i}", 3600)).ToList();
        var state = State(Kind.Block, blocks);
        var next = blocks.Select(b => (b.Item1, b.Item1 == "203.0.113.1" ? 3600 + 61 : 3600)).ToList();

        GatewayBlocklistDelta.Plan("netopt_block_v4", Kind.Block, state, next, T0).Lines
            .Should().Equal("add netopt_block_v4 203.0.113.1 timeout 3661 -exist");
    }

    [Fact]
    public void Plan_GuardLines_HaveNoTimeout()
    {
        var before = Enumerable.Range(1, 20).Select(i => ($"192.0.2.{i}", 0)).ToList();
        var after = before.Append(("192.0.2.100", 0)).ToList();

        GatewayBlocklistDelta.Plan("netopt_guard_v4", Kind.Guard, State(Kind.Guard, before), after, T0).Lines
            .Should().Equal("add netopt_guard_v4 192.0.2.100 -exist");
    }

    [Fact]
    public void Plan_ChangeOverATenthOfTheSet_IsFullRefill()
    {
        var before = Feed(100);
        var after = before.Skip(11).ToList();

        var plan = GatewayBlocklistDelta.Plan(Set, Kind.List, State(Kind.List, before), after, T0);

        plan.Full.Should().BeTrue();
        plan.Reason.Should().Be("large change");
    }

    [Fact]
    public void Plan_ChangeOfATenthOfTheSet_IsDelta()
    {
        var before = Feed(100);
        var after = before.Skip(10).ToList();

        var plan = GatewayBlocklistDelta.Plan(Set, Kind.List, State(Kind.List, before), after, T0);

        plan.Full.Should().BeFalse();
        plan.Lines.Should().HaveCount(10);
    }

    [Fact]
    public void Plan_OverMaxLines_IsFullRefill()
    {
        var before = Feed(60000);
        var after = before.Skip(GatewayBlocklistDelta.MaxDeltaLines + 1).ToList();

        GatewayBlocklistDelta.Plan(Set, Kind.List, State(Kind.List, before), after, T0).Full.Should().BeTrue();
    }

    [Fact]
    public void Plan_SmallSetAnyChange_IsFullRefill()
    {
        // A tiny block set swaps whole: cheaper to reason about, and trivial to write.
        var before = new List<(string, int)> { ("203.0.113.1", 3600) };
        var after = new List<(string, int)> { ("203.0.113.1", 3600), ("203.0.113.2", 3600) };

        GatewayBlocklistDelta.Plan("netopt_block_v4", Kind.Block, State(Kind.Block, before), after, T0).Full.Should().BeTrue();
    }

    [Fact]
    public void Plan_Unchanged_IsEmptyDelta()
    {
        var plan = GatewayBlocklistDelta.Plan(Set, Kind.List, State(Kind.List, Feed(5)), Feed(5), T0);
        plan.Full.Should().BeFalse();
        plan.Lines.Should().BeEmpty();
    }

    [Fact]
    public void Plan_AddressCaseDiffers_IsSameEntry()
    {
        var state = State(Kind.List, Enumerable.Range(1, 20).Select(i => ($"2001:DB8::{i:x}", 86400)));
        var next = Enumerable.Range(1, 20).Select(i => ($"2001:db8::{i:x}", 86400)).ToList();

        GatewayBlocklistDelta.Plan("netopt_feed_v6", Kind.List, state, next, T0).Lines.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(0, false)]
    [InlineData(11 * 60 + 59, false)]
    [InlineData(12 * 60, true)]
    public void RefreshDue_AtTwelveHours(int? minutesAgo, bool due)
    {
        DateTime? at = minutesAgo is { } m ? T0.AddMinutes(-m) : null;
        GatewayBlocklistDelta.RefreshDue(at, T0).Should().Be(due);
    }

    [Fact]
    public void CanSkip_UnchangedPushWithState()
    {
        GatewayBlocklistDelta.CanSkip("fp", true, "fp", true, everySetHasState: true, refreshDue: false).Should().BeTrue();
    }

    [Theory]
    [InlineData("other", true, true, true, false)]
    [InlineData(null, true, true, true, false)]
    [InlineData("fp", false, true, true, false)]
    [InlineData("fp", true, false, true, false)]
    [InlineData("fp", true, true, false, false)]
    [InlineData("fp", true, true, true, true)]
    public void CanSkip_Refused(string? last, bool lastSplit, bool split, bool everySetHasState, bool refreshDue)
    {
        GatewayBlocklistDelta.CanSkip(last, lastSplit, "fp", split, everySetHasState, refreshDue).Should().BeFalse();
    }

    [Fact]
    public void ExpectedCount_BlockLeavesOutLapsedEntries()
    {
        var state = State(Kind.Block, [("203.0.113.1", 60), ("203.0.113.2", 3600), ("203.0.113.3", 3)]);

        // Ten minutes on, the 60 s and 3 s blocks have lapsed in the kernel.
        state.ExpectedCount(T0.AddMinutes(10)).Should().Be((1, 1));
        state.ActiveCount(T0.AddMinutes(10)).Should().Be(1);
    }

    [Fact]
    public void ExpectedCount_BlockAtItsExpiry_AcceptsEither()
    {
        var state = State(Kind.Block, [("203.0.113.1", 60), ("203.0.113.2", 3600)]);
        state.ExpectedCount(T0.AddSeconds(60)).Should().Be((1, 2));
    }

    [Fact]
    public void ExpectedCount_ListIsExact()
    {
        State(Kind.List, Feed(42)).ExpectedCount(T0.AddDays(2)).Should().Be((42, 42));
    }

    [Fact]
    public void ParseEntryCount_ReadsTerseListing()
    {
        const string terse = "Name: netopt_feed_v4\nType: hash:net\nRevision: 7\nHeader: family inet hashsize 32768 maxelem 262144 timeout 0\nSize in memory: 3201928\nReferences: 2\nNumber of entries: 80718\n";
        GatewayBlocklistDelta.ParseEntryCount(terse).Should().Be(80718);
    }

    [Fact]
    public void ParseEntryCount_NoCount_IsNull()
    {
        GatewayBlocklistDelta.ParseEntryCount("ipset v7.17: The set with the given name does not exist\n").Should().BeNull();
    }

    [Fact]
    public void PlanListChange_WritesOnlyTheChange_AndCommits()
    {
        var held = State(Kind.List, Feed(100));

        var change = GatewayBlocklistDelta.PlanListChange(Set, held,
            [("198.51.0.0", 0, false), ("203.0.113.7", 86400, true)])!;

        change.Plan.Full.Should().BeFalse();
        change.Plan.Lines.Should().Equal($"add {Set} 203.0.113.7 timeout 86400 -exist", $"del {Set} 198.51.0.0 -exist");
        held.Commit(change.Added, change.Removed);
        held.Contains("203.0.113.7").Should().BeTrue();
        held.Contains("198.51.0.0").Should().BeFalse();
        held.Count.Should().Be(100);
    }

    [Fact]
    public void PlanListChange_RemovedThenAddedBack_WritesNothing()
    {
        var change = GatewayBlocklistDelta.PlanListChange(Set, State(Kind.List, Feed(100)),
            [("198.51.0.5", 0, false), ("198.51.0.5", 86400, true)])!;

        change.Plan.Lines.Should().BeEmpty();
        change.Added.Should().BeEmpty();
        change.Removed.Should().BeEmpty();
    }

    [Fact]
    public void PlanListChange_AddedThenRemoved_WritesNothing()
    {
        var change = GatewayBlocklistDelta.PlanListChange(Set, State(Kind.List, Feed(100)),
            [("203.0.113.7", 86400, true), ("203.0.113.7", 0, false)])!;

        change.Plan.Lines.Should().BeEmpty();
    }

    [Theory]
    [InlineData("198.51.0.5", true)]   // already held: two list entries would share one set address
    [InlineData("203.0.113.7", false)] // removing what the set does not hold
    public void PlanListChange_ChangeThatDoesNotFit_IsNull(string address, bool added)
    {
        GatewayBlocklistDelta.PlanListChange(Set, State(Kind.List, Feed(100)), [(address, 86400, added)]).Should().BeNull();
    }

    [Fact]
    public void PlanListChange_NoTimeout_IsNull()
    {
        GatewayBlocklistDelta.PlanListChange(Set, State(Kind.List, Feed(100)), [("203.0.113.7", 0, true)]).Should().BeNull();
    }

    [Fact]
    public void PlanListChange_LargeChange_IsFullRefill()
    {
        var ops = Enumerable.Range(0, 20).Select(i => ($"203.0.113.{i}", 86400, true)).ToList();

        var change = GatewayBlocklistDelta.PlanListChange(Set, State(Kind.List, Feed(100)), ops)!;

        change.Plan.Full.Should().BeTrue();
        change.Plan.Reason.Should().Be("large change");
    }

    [Fact]
    public void PlanListChange_BlockState_IsNull()
    {
        GatewayBlocklistDelta.PlanListChange(Set, State(Kind.Block, Feed(10)), []).Should().BeNull();
    }
}
