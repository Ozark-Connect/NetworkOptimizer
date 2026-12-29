using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.DevicePage;
using Xunit;

namespace NetworkOptimizer.Web.Tests.DevicePage;

public class DeviceSpeedTestTrackerTests
{
    private const string Mac = "aa:bb:cc:dd:ee:ff";
    private readonly DeviceSpeedTestTracker _tracker = new(NullLogger<DeviceSpeedTestTracker>.Instance);

    [Fact]
    public async Task ARunningTestIsSharedByEveryPage_AndASecondStartRunsNothing()
    {
        var end = new TaskCompletionSource<string?>();
        var second = 0;
        var changes = 0;
        _tracker.Changed += (_, _) => changes++;

        var run = _tracker.StartAsync("main", Mac, 10, () => end.Task);
        await _tracker.StartAsync("main", Mac, 10, () => { second++; return Task.FromResult<string?>(null); });

        second.Should().Be(0);
        _tracker.Get("main", Mac)!.Finished.Should().BeFalse();
        _tracker.Get("other", Mac).Should().BeNull();

        end.SetResult(null);
        await run;
        _tracker.Get("main", Mac).Should().Match<DeviceSpeedTestRun>(r => r.Finished && r.Error == null);
        changes.Should().Be(2);
    }

    [Fact]
    public async Task AFailureIsKept_AThrowIncluded_AndTheNextTestClearsIt()
    {
        await _tracker.StartAsync("main", Mac, 10, () => Task.FromResult<string?>("refused"));
        _tracker.Get("main", Mac)!.Error.Should().Be("refused");

        await _tracker.StartAsync("main", Mac, 10, () => throw new InvalidOperationException("no role"));
        _tracker.Get("main", Mac)!.Error.Should().Be("no role");

        await _tracker.StartAsync("main", Mac, 10, () => Task.FromResult<string?>(null));
        _tracker.Get("main", Mac)!.Error.Should().BeNull();
    }

    [Fact]
    public async Task APageThatThrowsStopsNeitherTheTestNorTheNextPage()
    {
        var told = 0;
        _tracker.Changed += (_, _) => throw new ObjectDisposedException("page");
        _tracker.Changed += (_, _) => told++;

        await _tracker.StartAsync("main", Mac, 10, () => Task.FromResult<string?>(null));

        told.Should().Be(2);
        _tracker.Get("main", Mac)!.Finished.Should().BeTrue();
    }

    [Fact]
    public async Task ASiteRemovedMidTestStaysGone()
    {
        var end = new TaskCompletionSource<string?>();
        var run = _tracker.StartAsync("branch", Mac, 10, () => end.Task);
        _tracker.EvictSite("branch");
        end.SetResult(null);
        await run;
        _tracker.Get("branch", Mac).Should().BeNull();
    }

    [Theory]
    [InlineData(0, 0, "Starting")]
    [InlineData(2.9, 12, "Starting")]
    [InlineData(3, 13, "From device")]
    [InlineData(8, 34, "From device")]
    [InlineData(13, 56, "To device")]
    [InlineData(18, 78, "To device")]
    [InlineData(23, 100, "Finishing")]
    [InlineData(90, 100, "Finishing")]
    public void ProgressFollowsTheClock(double seconds, int percent, string phase)
    {
        var p = LanSpeedTestProgress.At(TimeSpan.FromSeconds(seconds), 10);
        p.Percent.Should().Be(percent);
        p.Phase.Should().Be(phase);
    }
}
