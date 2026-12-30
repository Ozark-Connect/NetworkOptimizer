using FluentAssertions;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>
/// When a device that still answers SNMP counts as having lost its interface counters: up interfaces reading
/// zero both ways, enough of them, for long enough.
/// </summary>
public class SnmpCounterLossDetectorTests
{
    private static readonly DateTime T0 = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);

    private static SnmpInterfaceRead Zero(string name, bool up = true) => new(name, up, 0, 0);
    private static SnmpInterfaceRead Live(string name) => new(name, true, 123_456, 654_321);

    [Fact]
    public void ThreeUpInterfacesAtZero_AreTheFault()
    {
        var zeroed = SnmpCounterLossDetector.ZeroedInterfaces([Zero("eth1"), Zero("wifi0ap0"), Zero("vwireap2"), Live("br0")]);

        zeroed.Should().BeEquivalentTo("eth1", "wifi0ap0", "vwireap2");
    }

    [Fact]
    public void TwoAtZero_AreOrdinary()
    {
        // A VLAN or radio that never carried a frame reads zero; two of them are not a lost counter table.
        SnmpCounterLossDetector.ZeroedInterfaces([Zero("eth1"), Zero("wifi0ap0"), Live("br0")]).Should().BeEmpty();
    }

    [Fact]
    public void DownInterfaces_AndOneWayZeros_DoNotCount()
    {
        var reads = new[]
        {
            Zero("eth5", up: false), Zero("eth6", up: false), Zero("eth7", up: false),
            new SnmpInterfaceRead("eth1", true, 0, 5), new SnmpInterfaceRead("eth2", true, 5, 0), Zero("eth3"),
        };

        SnmpCounterLossDetector.ZeroedInterfaces(reads).Should().BeEmpty();
    }

    [Fact]
    public void TheFault_IsReportedOnlyOnceItHeldFiveMinutes()
    {
        var detector = new SnmpCounterLossDetector();
        IReadOnlyList<string> zeroed = ["eth1", "wifi0ap0", "vwireap2"];

        detector.Observe(zeroed, T0).Should().BeEmpty();
        detector.Observe(zeroed, T0.AddMinutes(4)).Should().BeEmpty();
        detector.Observe(zeroed, T0.AddMinutes(5)).Should().Equal(zeroed);
        detector.Healthy.Should().BeFalse();
    }

    [Fact]
    public void AHealthyPoll_RestartsTheWait()
    {
        var detector = new SnmpCounterLossDetector();
        IReadOnlyList<string> zeroed = ["eth1", "wifi0ap0", "vwireap2"];

        detector.Observe(zeroed, T0);
        detector.Observe(Array.Empty<string>(), T0.AddMinutes(4));
        detector.Healthy.Should().BeTrue();

        detector.Observe(zeroed, T0.AddMinutes(5)).Should().BeEmpty();
        detector.Observe(zeroed, T0.AddMinutes(10)).Should().Equal(zeroed);
    }

    [Fact]
    public void ARestartWorked_WhenTheLostInterfacesRead_EvenWithIdleOnesStillAtZero()
    {
        IReadOnlyList<string> lost = ["eth1", "wifi0ap0", "vwireap2", "vwireap4"];

        // Idle VLANs that never carried traffic stay at zero after a restart that worked.
        SnmpCounterLossDetector.LostAreBack(["br0.30", "br0.40", "br0.50"], lost).Should().BeTrue();
        SnmpCounterLossDetector.LostAreBack(["eth1", "br0.30", "br0.40"], lost).Should().BeTrue();
        SnmpCounterLossDetector.LostAreBack(["eth1", "wifi0ap0", "vwireap2", "br0.30"], lost).Should().BeFalse();
    }

    [Theory]
    [InlineData(22, 32, true)]   // a gateway whose agent stopped serving most of its counter table
    [InlineData(3, 6, true)]     // half counts
    [InlineData(3, 7, false)]
    [InlineData(3, 20, false)]   // an access point after a reboot, with idle Wi-Fi interfaces
    [InlineData(3, 19, false)]
    [InlineData(2, 2, false)]    // too few to tell from ordinary idle interfaces
    [InlineData(0, 0, false)]
    public void OnlyALossOfAtLeastHalfTheInterfacesWithTraffic_IsTheFault(int lost, int withTraffic, bool expected)
    {
        SnmpCounterLossDetector.IsCounterLoss(lost, withTraffic).Should().Be(expected);
    }

    [Fact]
    public void ChecksWithoutARestart_NeverAddToTheBackoff()
    {
        var schedule = new SnmpRestartSchedule();

        for (var hour = 0; hour < 12; hour++)
        {
            schedule.TryBeginCheck(T0.AddHours(hour)).Should().BeTrue();
            schedule.TryBeginCheck(T0.AddHours(hour).AddMinutes(59)).Should().BeFalse();
        }
    }

    [Fact]
    public void Restarts_StillBackOff_AfterChecksThatFoundNothing()
    {
        var schedule = new SnmpRestartSchedule();
        schedule.TryBeginCheck(T0).Should().BeTrue();
        schedule.TryBeginCheck(T0.AddHours(1)).Should().BeTrue();
        schedule.RestartStarted(T0.AddHours(1));

        schedule.TryBeginCheck(T0.AddHours(2)).Should().BeTrue();
        schedule.RestartStarted(T0.AddHours(2));

        schedule.TryBeginCheck(T0.AddHours(3)).Should().BeFalse();
        schedule.TryBeginCheck(T0.AddHours(4)).Should().BeTrue();
    }

    [Fact]
    public void RepeatRestarts_WaitLongerEachTime_UpToADay()
    {
        SnmpCounterRecovery.Backoff(1).Should().Be(TimeSpan.FromHours(1));
        SnmpCounterRecovery.Backoff(2).Should().Be(TimeSpan.FromHours(2));
        SnmpCounterRecovery.Backoff(3).Should().Be(TimeSpan.FromHours(4));
        SnmpCounterRecovery.Backoff(6).Should().Be(TimeSpan.FromHours(24));
        SnmpCounterRecovery.Backoff(40).Should().Be(TimeSpan.FromHours(24));
    }

    [Fact]
    public void AFaultBackEveryHour_IsNotRestartedEveryHour()
    {
        // Three restarts an hour apart would be the old floor; the third waits four hours after the second.
        SnmpCounterRecovery.MayAttempt([], T0).Should().BeTrue();
        SnmpCounterRecovery.MayAttempt([T0], T0.AddMinutes(59)).Should().BeFalse();
        SnmpCounterRecovery.MayAttempt([T0], T0.AddHours(1)).Should().BeTrue();
        SnmpCounterRecovery.MayAttempt([T0, T0.AddHours(1)], T0.AddHours(2)).Should().BeFalse();
        SnmpCounterRecovery.MayAttempt([T0, T0.AddHours(1)], T0.AddHours(3)).Should().BeTrue();
        SnmpCounterRecovery.MayAttempt([T0, T0.AddHours(1), T0.AddHours(3)], T0.AddHours(6)).Should().BeFalse();
        SnmpCounterRecovery.MayAttempt([T0, T0.AddHours(1), T0.AddHours(3)], T0.AddHours(7)).Should().BeTrue();
    }
}
