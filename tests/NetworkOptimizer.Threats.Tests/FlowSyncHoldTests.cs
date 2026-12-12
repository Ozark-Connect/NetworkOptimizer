using FluentAssertions;
using Xunit;

namespace NetworkOptimizer.Threats.Tests;

/// <summary>
/// The flow-collection sync point: it holds at a failed chunk so the next poll reads the window again,
/// at most for <see cref="FlowSyncHold.MaxHold"/>, and a console that never answers falls back to advancing.
/// </summary>
public class FlowSyncHoldTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);

    [Fact]
    public void A_failed_read_holds()
    {
        var hold = new FlowSyncHold();

        hold.Failed(T0).Should().Be(FlowSyncDecision.Hold);
        hold.Since.Should().Be(T0);
    }

    [Fact]
    public void Failures_inside_the_bound_keep_holding_from_the_first_one()
    {
        var hold = new FlowSyncHold();
        hold.Failed(T0);

        hold.Failed(T0.AddMinutes(30)).Should().Be(FlowSyncDecision.Hold);
        hold.Failed(T0 + FlowSyncHold.MaxHold - TimeSpan.FromSeconds(1)).Should().Be(FlowSyncDecision.Hold);
        hold.Since.Should().Be(T0);
    }

    [Fact]
    public void A_completed_poll_ends_the_hold()
    {
        var hold = new FlowSyncHold();
        hold.Failed(T0);

        hold.Completed();

        hold.Since.Should().BeNull();
        hold.Failed(T0.AddHours(2)).Should().Be(FlowSyncDecision.Hold);
    }

    [Fact]
    public void A_hold_past_the_bound_gives_up_once_then_advances()
    {
        var hold = new FlowSyncHold();
        hold.Failed(T0);

        hold.Failed(T0 + FlowSyncHold.MaxHold).Should().Be(FlowSyncDecision.GiveUp);
        hold.Failed(T0 + FlowSyncHold.MaxHold + TimeSpan.FromMinutes(5)).Should().Be(FlowSyncDecision.Advance);
        hold.Failed(T0.AddDays(1)).Should().Be(FlowSyncDecision.Advance);
    }

    [Fact]
    public void A_completed_poll_after_giving_up_lets_the_next_failure_hold()
    {
        var hold = new FlowSyncHold();
        hold.Failed(T0);
        hold.Failed(T0 + FlowSyncHold.MaxHold);

        hold.Completed();

        hold.Failed(T0.AddHours(3)).Should().Be(FlowSyncDecision.Hold);
    }

    [Fact]
    public void The_bound_is_one_hour()
    {
        FlowSyncHold.MaxHold.Should().Be(TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task Every_chunk_read_saves_its_end_and_returns_null()
    {
        var reads = new List<(DateTimeOffset, DateTimeOffset)>();
        var saved = new List<DateTimeOffset>();
        var now = T0.AddMinutes(150);

        var failedAt = await FlowSyncHold.ReadChunksAsync(T0, now, Hour, int.MaxValue,
            (s, e) => { reads.Add((s, e)); return Task.FromResult(true); },
            p => { saved.Add(p); return Task.CompletedTask; });

        failedAt.Should().Be(new FlowChunksResult(null, true));
        reads.Should().Equal((T0, T0.AddHours(1)), (T0.AddHours(1), T0.AddHours(2)), (T0.AddHours(2), now));
        saved.Should().Equal(T0.AddHours(1), T0.AddHours(2), now);
    }

    [Fact]
    public async Task A_failed_chunk_keeps_the_chunks_before_it_and_stops_the_sweep()
    {
        var reads = new List<DateTimeOffset>();
        var saved = new List<DateTimeOffset>();
        var now = T0.AddHours(24);
        var failing = T0.AddHours(20);

        var failedAt = await FlowSyncHold.ReadChunksAsync(T0, now, Hour, int.MaxValue,
            (s, _) => { reads.Add(s); return Task.FromResult(s != failing); },
            p => { saved.Add(p); return Task.CompletedTask; });

        failedAt.Should().Be(new FlowChunksResult(failing, false));
        reads.Should().HaveCount(21);
        saved.Should().HaveCount(20);
        saved[^1].Should().Be(failing);
    }

    [Fact]
    public async Task A_failed_first_chunk_saves_nothing()
    {
        var saved = new List<DateTimeOffset>();

        var failedAt = await FlowSyncHold.ReadChunksAsync(T0, T0.AddMinutes(7), Hour, int.MaxValue,
            (_, _) => Task.FromResult(false),
            p => { saved.Add(p); return Task.CompletedTask; });

        failedAt.Should().Be(new FlowChunksResult(T0, false));
        saved.Should().BeEmpty();
    }

    [Fact]
    public async Task A_remainder_under_half_a_chunk_joins_the_last_chunk()
    {
        var reads = new List<(DateTimeOffset, DateTimeOffset)>();
        var now = T0.AddMinutes(80);

        await FlowSyncHold.ReadChunksAsync(T0, now, Hour, int.MaxValue,
            (s, e) => { reads.Add((s, e)); return Task.FromResult(true); },
            _ => Task.CompletedTask);

        reads.Should().Equal((T0, now));
    }

    [Fact]
    public async Task A_capped_read_stops_short_and_is_not_caught_up()
    {
        var saved = new List<DateTimeOffset>();
        var chunk = TimeSpan.FromMinutes(7);

        var result = await FlowSyncHold.ReadChunksAsync(T0, T0.AddMinutes(60), chunk, 3,
            (_, _) => Task.FromResult(true),
            p => { saved.Add(p); return Task.CompletedTask; });

        result.Should().Be(new FlowChunksResult(null, false));
        saved.Should().Equal(T0.AddMinutes(7), T0.AddMinutes(14), T0.AddMinutes(21));
    }

    /// <summary>One poll through <see cref="FlowSyncHold.ReadAsync"/>, recording the chunks it reads.</summary>
    private static async Task<(FlowReadOutcome Outcome, List<(DateTimeOffset Start, DateTimeOffset End)> Reads, List<DateTimeOffset> Saved)> Poll(
        FlowSyncHold hold, DateTimeOffset start, DateTimeOffset now, Func<DateTimeOffset, bool> succeeds)
    {
        var reads = new List<(DateTimeOffset, DateTimeOffset)>();
        var saved = new List<DateTimeOffset>();
        var outcome = await hold.ReadAsync(start, now, FiveMinutes,
            (s, e) => { reads.Add((s, e)); return Task.FromResult(succeeds(s)); },
            p => { saved.Add(p); return Task.CompletedTask; });
        return (outcome, reads, saved);
    }

    [Fact]
    public async Task A_normal_poll_is_one_read_and_saves_its_end()
    {
        var hold = new FlowSyncHold();
        var now = T0.AddMinutes(8);

        var (outcome, reads, saved) = await Poll(hold, T0, now, _ => true);

        outcome.Should().Be(new FlowReadOutcome(null, null, null, true));
        reads.Should().Equal((T0, now));
        saved.Should().Equal(now);
        hold.CatchingUp.Should().BeFalse();
    }

    [Fact]
    public async Task A_failed_poll_holds_and_saves_nothing()
    {
        var hold = new FlowSyncHold();

        var (outcome, _, saved) = await Poll(hold, T0, T0.AddMinutes(7), _ => false);

        outcome.FailedAt.Should().Be(T0);
        outcome.Decision.Should().Be(FlowSyncDecision.Hold);
        saved.Should().BeEmpty();
        hold.CatchingUp.Should().BeTrue();
    }

    [Fact]
    public async Task A_held_range_is_read_in_poll_sized_chunks_three_a_poll()
    {
        var hold = new FlowSyncHold();
        await Poll(hold, T0, T0.AddMinutes(7), _ => false);

        // 40 minutes are held. Chunks are the interval plus the overlap: 7 minutes.
        var (outcome, reads, saved) = await Poll(hold, T0, T0.AddMinutes(40), _ => true);

        reads.Should().Equal(
            (T0, T0.AddMinutes(7)), (T0.AddMinutes(7), T0.AddMinutes(14)), (T0.AddMinutes(14), T0.AddMinutes(21)));
        saved.Should().Equal(T0.AddMinutes(7), T0.AddMinutes(14), T0.AddMinutes(21));
        outcome.Should().Be(new FlowReadOutcome(null, null, null, false));
        hold.CatchingUp.Should().BeTrue();
    }

    [Fact]
    public async Task Catching_up_ends_when_a_poll_reaches_the_present()
    {
        var hold = new FlowSyncHold();
        await Poll(hold, T0, T0.AddMinutes(7), _ => false);

        var (outcome, reads, _) = await Poll(hold, T0, T0.AddMinutes(12), _ => true);

        reads.Should().Equal((T0, T0.AddMinutes(7)), (T0.AddMinutes(7), T0.AddMinutes(12)));
        outcome.CaughtUp.Should().BeTrue();
        hold.CatchingUp.Should().BeFalse();
        hold.Since.Should().BeNull();
    }

    [Fact]
    public async Task A_completed_chunk_restarts_the_hold_clock()
    {
        var hold = new FlowSyncHold();
        await Poll(hold, T0, T0.AddMinutes(7), _ => false);

        // 50 minutes later the first chunk reads and the second fails: the hold counts from here.
        var later = T0.AddMinutes(50);
        var (outcome, _, saved) = await Poll(hold, T0, later, s => s == T0);

        saved.Should().Equal(T0.AddMinutes(7));
        outcome.FailedAt.Should().Be(T0.AddMinutes(7));
        outcome.Decision.Should().Be(FlowSyncDecision.Hold);
        hold.Since.Should().Be(later);
    }

    [Fact]
    public async Task A_hold_with_no_progress_gives_up_and_saves_the_present()
    {
        var hold = new FlowSyncHold();
        await Poll(hold, T0, T0.AddMinutes(7), _ => false);

        var now = T0.AddMinutes(7) + FlowSyncHold.MaxHold;
        var (outcome, _, saved) = await Poll(hold, T0, now, _ => false);

        outcome.Decision.Should().Be(FlowSyncDecision.GiveUp);
        outcome.HeldSince.Should().Be(T0.AddMinutes(7));
        saved.Should().Equal(now);
        hold.CatchingUp.Should().BeFalse();
    }

    [Fact]
    public async Task After_giving_up_a_failed_poll_advances_to_the_present()
    {
        var hold = new FlowSyncHold();
        await Poll(hold, T0, T0.AddMinutes(7), _ => false);
        await Poll(hold, T0, T0.AddMinutes(7) + FlowSyncHold.MaxHold, _ => false);

        var now = T0.AddHours(2);
        var (outcome, _, saved) = await Poll(hold, now.AddMinutes(-7), now, _ => false);

        outcome.Decision.Should().Be(FlowSyncDecision.Advance);
        saved.Should().Equal(now);
    }

    [Fact]
    public async Task A_sweep_with_no_failure_behind_it_reads_hour_chunks_without_a_cap()
    {
        var hold = new FlowSyncHold();

        var (outcome, reads, _) = await Poll(hold, T0, T0.AddHours(24), _ => true);

        reads.Should().HaveCount(24);
        outcome.CaughtUp.Should().BeTrue();
    }
}