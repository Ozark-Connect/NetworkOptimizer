using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.Monitoring.HealthChecks;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

public class HealthCheckDisconnectedTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    private static HealthCheckDefinition Check(double minutes = 10) => new()
    {
        Name = "Check1", Kind = HealthCheckKind.Disconnected, Threshold = minutes,
    };

    [Fact]
    public void Connected_device_reads_zero_and_passes()
    {
        var r = HealthCheckEvaluation.EvaluateDisconnected(Check(), state: 1, Now.AddHours(-3), Now, heldReason: null);
        r.Value.Should().Be(0);
        r.Failing.Should().BeFalse();
    }

    [Fact]
    public void Disconnected_device_reads_minutes_since_last_seen()
    {
        var r = HealthCheckEvaluation.EvaluateDisconnected(Check(), state: 0, Now.AddMinutes(-4), Now, null);
        r.Value.Should().Be(4);
        r.Failing.Should().BeFalse();
    }

    [Fact]
    public void A_console_clock_running_behind_does_not_inflate_the_minutes()
    {
        // The console is 10 minutes behind: a device it heard 4 minutes ago carries a last-seen 14 minutes old.
        var skew = HealthCheckEvaluation.ConsoleClockSkew([(1, Now.AddMinutes(-10)), (1, Now.AddMinutes(-11)), (0, Now.AddMinutes(-14))], Now);
        skew.Should().Be(TimeSpan.FromMinutes(10));

        var r = HealthCheckEvaluation.EvaluateDisconnected(Check(), state: 0, Now.AddMinutes(-14), Now, null, skew);
        r.Value.Should().Be(4);
        r.Failing.Should().BeFalse();
    }

    [Fact]
    public void A_console_clock_running_ahead_does_not_hide_the_minutes()
    {
        var skew = HealthCheckEvaluation.ConsoleClockSkew([(1, Now.AddMinutes(5))], Now);
        skew.Should().Be(TimeSpan.FromMinutes(-5));
        HealthCheckEvaluation.EvaluateDisconnected(Check(), state: 0, Now.AddMinutes(-7), Now, null, skew).Value.Should().Be(12);
    }

    [Fact]
    public void Inform_lag_is_not_clock_skew()
    {
        HealthCheckEvaluation.ConsoleClockSkew([(1, Now.AddSeconds(-90)), (1, Now.AddHours(-3))], Now).Should().Be(TimeSpan.Zero);
        HealthCheckEvaluation.ConsoleClockSkew([(0, Now.AddHours(-3)), (1, DateTime.UnixEpoch)], Now).Should().Be(TimeSpan.Zero, "no connected device, no reading");
        HealthCheckEvaluation.ConsoleClockSkew([], Now).Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void Disconnected_past_the_threshold_fails()
    {
        var r = HealthCheckEvaluation.EvaluateDisconnected(Check(), state: 0, Now.AddMinutes(-10), Now, null);
        r.Failing.Should().BeTrue();
    }

    [Fact]
    public void Heartbeat_missed_is_not_disconnected()
    {
        HealthCheckEvaluation.EvaluateDisconnected(Check(), state: 6, Now.AddMinutes(-30), Now, null).Failing.Should().BeFalse();
    }

    [Fact]
    public void A_held_sample_is_not_applicable()
    {
        var r = HealthCheckEvaluation.EvaluateDisconnected(Check(), state: 0, Now.AddHours(-1), Now, "held: a firmware rollout is in progress");
        r.NotApplicable.Should().BeTrue();
        r.Failing.Should().BeFalse();
        r.Output.Should().Contain("firmware rollout");
    }

    [Fact]
    public void No_last_seen_time_is_not_applicable()
    {
        HealthCheckEvaluation.EvaluateDisconnected(Check(), state: 0, DateTime.UnixEpoch, Now, null).NotApplicable.Should().BeTrue();
    }

    [Fact]
    public void Condition_reads_in_minutes()
    {
        HealthCheckEvaluation.DescribeCondition(Check(15)).Should().Be("disconnected for 15 minutes or longer");
        HealthCheckEvaluation.DescribeCondition(new HealthCheckDefinition { Operator = HealthCheckOperator.GreaterOrEqual, Threshold = 25 })
            .Should().Be("at or above 25");
    }
}
