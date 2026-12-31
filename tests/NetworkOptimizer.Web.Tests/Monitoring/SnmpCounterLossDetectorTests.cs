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

    private static readonly string[] Idle = ["br0.30", "br0.40", "br0.50"];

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
    public void OneBadPoll_OnADeviceWithIdleInterfaces_IsNotTheFault()
    {
        var detector = new SnmpCounterLossDetector();
        IReadOnlyList<string> idle = ["br0.30", "br0.40", "br0.50"];
        IReadOnlyList<string> all = [.. idle, "eth1", "eth2", "eth3", "eth4"];

        detector.Observe(idle, T0);
        detector.Observe(all, T0.AddHours(1)).Should().Equal(idle);
        detector.Observe(all, T0.AddHours(1).AddMinutes(4)).Should().Equal(idle);

        // The counters come back, then drop again: the wait starts over.
        detector.Observe(idle, T0.AddHours(1).AddMinutes(4.5));
        detector.Observe(all, T0.AddHours(1).AddMinutes(5)).Should().Equal(idle);
        detector.Observe(all, T0.AddHours(1).AddMinutes(10)).Should().Equal(all);
    }

    [Fact]
    public void InterfacesAtZeroAtDifferentTimes_AreNotTheFault()
    {
        var detector = new SnmpCounterLossDetector();

        detector.Observe(["eth1", "eth2", "eth3"], T0);
        detector.Observe(["eth2", "eth3", "eth4"], T0.AddMinutes(3));
        detector.Observe(["eth2", "eth3", "eth4"], T0.AddMinutes(6)).Should().BeEmpty();
        detector.Observe(["eth2", "eth3", "eth4"], T0.AddMinutes(8)).Should().Equal("eth2", "eth3", "eth4");
    }

    [Fact]
    public void TrafficHistory_StartsAtTheBoot_WhenThatIsWithinTheLastDay()
    {
        SnmpCounterRecovery.HistoryStart(T0, 1_500).Should().Be(T0.AddSeconds(-1_500));
        SnmpCounterRecovery.HistoryStart(T0, 86_400).Should().Be(T0.AddDays(-1));
        SnmpCounterRecovery.HistoryStart(T0, 900_000).Should().Be(T0.AddDays(-1));
        SnmpCounterRecovery.HistoryStart(T0, 0).Should().Be(T0.AddDays(-1));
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
            schedule.TryBeginCheck(Idle, T0.AddHours(hour)).Should().BeTrue();
            schedule.TryBeginCheck(Idle, T0.AddHours(hour).AddMinutes(59)).Should().BeFalse();
        }
    }

    [Fact]
    public void ARealFault_RightAfterAnIdleCheck_IsCheckedAtOnce()
    {
        var schedule = new SnmpRestartSchedule();
        string[] fault = [.. Idle, "eth1", "eth2", "eth3", "eth4"];

        schedule.TryBeginCheck(Idle, T0).Should().BeTrue();
        schedule.TryBeginCheck([.. Idle, "eth1", "eth2"], T0.AddMinutes(1)).Should().BeFalse();
        schedule.TryBeginCheck(fault, T0.AddMinutes(1)).Should().BeTrue();
        schedule.TryBeginCheck(fault, T0.AddMinutes(2)).Should().BeFalse();
    }

    [Fact]
    public void AFaultStartingRightAfterAnIdleCheck_IsCheckedFiveMinutesIn()
    {
        var detector = new SnmpCounterLossDetector();
        var schedule = new SnmpRestartSchedule();
        string[] fault = [.. Idle, .. Enumerable.Range(1, 22).Select(i => $"eth{i}")];
        var faultAt = T0.AddMinutes(6);
        var checks = new List<(DateTime At, int Count)>();

        for (var now = T0; now < T0.AddMinutes(40); now = now.AddSeconds(5))
        {
            var sustained = detector.Observe(now < faultAt ? Idle : fault, now);
            if (sustained.Count > 0 && schedule.TryBeginCheck(sustained, now)) checks.Add((now, sustained.Count));
        }

        checks.Should().Equal((T0.AddMinutes(5), 3), (faultAt.AddMinutes(5), 25));
    }

    [Fact]
    public void NewlyLostInterfaces_NeverSkipTheBackoffAfterARestart()
    {
        var schedule = new SnmpRestartSchedule();
        schedule.TryBeginCheck(Idle, T0).Should().BeTrue();
        schedule.RestartStarted(T0);

        schedule.TryBeginCheck([.. Idle, "eth1", "eth2", "eth3"], T0.AddMinutes(30)).Should().BeFalse();
        schedule.TryBeginCheck([.. Idle, "eth1", "eth2", "eth3"], T0.AddHours(1)).Should().BeTrue();
    }

    [Fact]
    public void Restarts_StillBackOff_AfterChecksThatFoundNothing()
    {
        var schedule = new SnmpRestartSchedule();
        schedule.TryBeginCheck(Idle, T0).Should().BeTrue();
        schedule.TryBeginCheck(Idle, T0.AddHours(1)).Should().BeTrue();
        schedule.RestartStarted(T0.AddHours(1));

        schedule.TryBeginCheck(Idle, T0.AddHours(2)).Should().BeTrue();
        schedule.RestartStarted(T0.AddHours(2));

        schedule.TryBeginCheck(Idle, T0.AddHours(3)).Should().BeFalse();
        schedule.TryBeginCheck(Idle, T0.AddHours(4)).Should().BeTrue();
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
