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

        var failedAt = await FlowSyncHold.ReadChunksAsync(T0, now,
            (s, e) => { reads.Add((s, e)); return Task.FromResult(true); },
            p => { saved.Add(p); return Task.CompletedTask; });

        failedAt.Should().BeNull();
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

        var failedAt = await FlowSyncHold.ReadChunksAsync(T0, now,
            (s, _) => { reads.Add(s); return Task.FromResult(s != failing); },
            p => { saved.Add(p); return Task.CompletedTask; });

        failedAt.Should().Be(failing);
        reads.Should().HaveCount(21);
        saved.Should().HaveCount(20);
        saved[^1].Should().Be(failing);
    }

    [Fact]
    public async Task A_failed_first_chunk_saves_nothing()
    {
        var saved = new List<DateTimeOffset>();

        var failedAt = await FlowSyncHold.ReadChunksAsync(T0, T0.AddMinutes(7),
            (_, _) => Task.FromResult(false),
            p => { saved.Add(p); return Task.CompletedTask; });

        failedAt.Should().Be(T0);
        saved.Should().BeEmpty();
    }
}
