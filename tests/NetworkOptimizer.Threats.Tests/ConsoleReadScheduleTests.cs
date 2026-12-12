using FluentAssertions;
using Xunit;

namespace NetworkOptimizer.Threats.Tests;

/// <summary>
/// Threat collection's cadence: the loop runs every minute for work that never calls the console (WAF,
/// gateway-agent drops), and each site's console reads wait for the Background Collection Interval.
/// </summary>
public class ConsoleReadScheduleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("abc")]
    public void An_unsaved_or_invalid_interval_is_five_minutes(string? saved)
    {
        ConsoleReadSchedule.IntervalMinutes(saved).Should().Be(5);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("5", 5)]
    [InlineData("30", 30)]
    public void A_saved_interval_wins(string saved, int expected)
    {
        ConsoleReadSchedule.IntervalMinutes(saved).Should().Be(expected);
    }

    [Fact]
    public void The_loop_runs_every_minute_whatever_the_interval()
    {
        ConsoleReadSchedule.LocalInterval.Should().Be(TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void A_site_never_read_is_due()
    {
        new ConsoleReadSchedule().IsDue("", T0, TimeSpan.FromMinutes(5)).Should().BeTrue();
    }

    [Fact]
    public void A_site_read_within_the_interval_waits()
    {
        var schedule = new ConsoleReadSchedule();
        schedule.MarkRead("", T0);

        schedule.IsDue("", T0.AddMinutes(1), TimeSpan.FromMinutes(5)).Should().BeFalse();
        schedule.IsDue("", T0.AddMinutes(4), TimeSpan.FromMinutes(5)).Should().BeFalse();
    }

    [Fact]
    public void A_loop_tick_a_little_short_of_the_interval_still_reads()
    {
        var schedule = new ConsoleReadSchedule();
        schedule.MarkRead("", T0);

        // Ticks land about a minute apart, give or take the cycle's own time.
        schedule.IsDue("", T0.AddMinutes(5).AddSeconds(-20), TimeSpan.FromMinutes(5)).Should().BeTrue();
    }

    [Fact]
    public void A_one_minute_interval_reads_on_every_tick()
    {
        var schedule = new ConsoleReadSchedule();
        schedule.MarkRead("", T0);

        schedule.IsDue("", T0.AddSeconds(55), TimeSpan.FromMinutes(1)).Should().BeTrue();
    }

    [Fact]
    public void Sites_keep_their_own_schedule()
    {
        var schedule = new ConsoleReadSchedule();
        schedule.MarkRead("", T0);

        schedule.IsDue("branch", T0.AddMinutes(1), TimeSpan.FromMinutes(5)).Should().BeTrue();
        schedule.IsDue("", T0.AddMinutes(1), TimeSpan.FromMinutes(5)).Should().BeFalse();
    }

    [Fact]
    public void A_forced_read_runs_on_a_site_never_read()
    {
        new ConsoleReadSchedule().IsForcedDue("", T0).Should().BeTrue();
    }

    [Fact]
    public void A_forced_read_waits_until_the_last_read_is_a_minute_old()
    {
        var schedule = new ConsoleReadSchedule();
        schedule.MarkRead("", T0);

        schedule.IsForcedDue("", T0.AddSeconds(30)).Should().BeFalse();
        schedule.IsForcedDue("", T0.AddSeconds(50)).Should().BeFalse();
        schedule.IsForcedDue("", T0.AddSeconds(58)).Should().BeTrue();
        schedule.IsForcedDue("", T0.AddMinutes(1)).Should().BeTrue();
    }

    [Fact]
    public void A_forced_read_floor_is_per_site()
    {
        var schedule = new ConsoleReadSchedule();
        schedule.MarkRead("", T0);

        schedule.IsForcedDue("branch", T0.AddSeconds(30)).Should().BeTrue();
    }
}