using FluentAssertions;
using NetworkOptimizer.Monitoring.Models;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.CableModem;

public class CmLockTrackerTests
{
    private static DsChannel Ch(int id, string lockStatus = "Locked") =>
        new() { ChannelId = id, Frequency = 393_000_000 + id * 6_000_000L, Modulation = "QAM256", LockStatus = lockStatus };

    private static List<DsChannel> Channels(int count, params int[] missing) =>
        Enumerable.Range(1, count).Where(id => !missing.Contains(id)).Select(id => Ch(id)).ToList();

    [Fact]
    public void ChannelsBlankedForUpToThreePolls_StillCountAsLocked()
    {
        var tracker = new CmLockTracker();
        tracker.Advance(Channels(30)).Should().Be(30);

        for (var poll = 0; poll < CmLockTracker.HoldPolls; poll++)
            tracker.Advance(Channels(30, 27, 28, 29, 30)).Should().Be(30);

        tracker.Advance(Channels(30)).Should().Be(30);
    }

    [Fact]
    public void ChannelsMissingPastTheHold_CountAsLost()
    {
        var tracker = new CmLockTracker();
        tracker.Advance(Channels(30));
        for (var poll = 0; poll < CmLockTracker.HoldPolls; poll++)
            tracker.Advance(Channels(30, 29, 30));

        tracker.Advance(Channels(30, 29, 30)).Should().Be(28);
        tracker.Advance(Channels(30, 29, 30)).Should().Be(28);
    }

    [Fact]
    public void AChannelReadingNotLocked_CountsAsLostAtOnce()
    {
        var tracker = new CmLockTracker();
        tracker.Advance(Channels(30));

        var polled = Channels(30);
        polled[29] = Ch(30, "Not Locked");
        tracker.Advance(polled).Should().Be(29);
    }

    [Fact]
    public void AReturnRestartsTheHold()
    {
        var tracker = new CmLockTracker();
        tracker.Advance(Channels(30));
        tracker.Advance(Channels(30, 30));
        tracker.Advance(Channels(30, 30));
        tracker.Advance(Channels(30));

        for (var poll = 0; poll < CmLockTracker.HoldPolls; poll++)
            tracker.Advance(Channels(30, 30)).Should().Be(30);
    }

    [Fact]
    public void ChannelsMovedToNewFrequencies_NeverCountAboveTheLastPoll()
    {
        var tracker = new CmLockTracker();
        tracker.Advance(Channels(30)).Should().Be(30);

        var moved = Channels(30);
        for (var i = 26; i < 30; i++)
            moved[i] = new DsChannel { ChannelId = i + 1, Frequency = 900_000_000 + i * 6_000_000L, Modulation = "QAM256", LockStatus = "Locked" };

        for (var poll = 0; poll <= CmLockTracker.HoldPolls + 1; poll++)
            tracker.Advance(moved).Should().Be(30);
    }

    [Fact]
    public void RowsWithoutADistinctKey_CountAsReported()
    {
        var tracker = new CmLockTracker();
        var anonymous = Enumerable.Range(0, 8).Select(_ => new DsChannel { LockStatus = "Locked" }).ToList();
        tracker.Advance(anonymous).Should().Be(8);

        tracker.Advance(anonymous.Take(4).ToList()).Should().Be(4);
    }
}
