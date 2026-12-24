using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class PageLoadTimerTests
{
    private readonly List<string> _ran = [];

    private async Task Slow() { _ran.Add(nameof(Slow)); await Task.Delay(120); }
    private async Task Slower() { _ran.Add(nameof(Slower)); await Task.Delay(300); }
    private Task Instant() { _ran.Add(nameof(Instant)); return Task.CompletedTask; }

    [Fact]
    public async Task RunsInOrder_AndNamesTheSlowStepsFirst()
    {
        var timer = new PageLoadTimer(NullLogger.Instance, "Test");
        await timer.RunAsync(Slow, Instant, Slower);

        _ran.Should().Equal(nameof(Slow), nameof(Instant), nameof(Slower));
        timer.Summary().Should().MatchRegex(@"^Slower \d+ ms, Slow \d+ ms");
    }

    [Fact]
    public async Task AFailingStep_StopsTheRest_AsPlainAwaitsWould()
    {
        var timer = new PageLoadTimer(NullLogger.Instance, "Test");
        var run = () => timer.RunAsync(Slow, () => throw new InvalidOperationException("x"), Slower);

        await run.Should().ThrowAsync<InvalidOperationException>();
        _ran.Should().Equal(nameof(Slow));
    }
}
