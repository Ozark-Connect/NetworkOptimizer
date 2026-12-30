using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Monitoring.Probes;
using Xunit;

namespace NetworkOptimizer.Monitoring.Tests.Probes;

public class ProbeAddressCacheTests
{
    private const string Host = "region.example.com";
    private static readonly ProbeTarget Target = new(Host, ProbeMode.Icmp);

    private readonly Clock _clock = new();
    private readonly ProbeAddressCache _cache;
    private readonly List<string> _pinged = [];
    private readonly Queue<int> _replies = new();
    private string? _resolvesTo = "192.0.2.10";

    public ProbeAddressCacheTests() => _cache = new ProbeAddressCache(_clock);

    [Fact]
    public async Task Hostname_IsLookedUpOnceThenReused()
    {
        await PingAsync(Target);
        var second = await PingAsync(Target);

        _pinged.Should().Equal(Host, "192.0.2.10");
        second.Target.Should().Be(Target);
        second.ResolvedAddress.Should().Be("192.0.2.10");
    }

    [Fact]
    public async Task Hostname_IsLookedUpAgainOnceTheAnswerIsOld()
    {
        await PingAsync(Target);
        _clock.Now += ProbeAddressCache.ReuseFor;
        await PingAsync(Target);

        _pinged.Should().Equal(Host, Host);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task AnyLoss_IsReportedAsMeasured_AndTheNextProbeLooksTheNameUp(int replies)
    {
        await PingAsync(Target);
        _resolvesTo = "192.0.2.20";
        _replies.Enqueue(replies);

        var lossy = await PingAsync(Target);
        var next = await PingAsync(Target);

        lossy.Received.Should().Be(replies);
        lossy.ResolvedAddress.Should().Be("192.0.2.10");
        next.ResolvedAddress.Should().Be("192.0.2.20");
        _pinged.Should().Equal(Host, "192.0.2.10", Host);
    }

    [Fact]
    public async Task ProbeThatThrows_LeavesNothingRemembered()
    {
        await PingAsync(Target);
        await FluentActions.Awaiting(() => _cache.PingAsync(Target, _ => throw new TimeoutException())).Should().ThrowAsync<TimeoutException>();
        await PingAsync(Target);

        _pinged.Should().Equal(Host, Host);
    }

    [Fact]
    public async Task EachSource_KeepsItsOwnAnswer()
    {
        await PingAsync(Target with { SourceInterface = "eth3" });
        await PingAsync(Target with { SourceInterface = "eth4" });

        _pinged.Should().Equal(Host, Host);
    }

    [Fact]
    public async Task ProbeThatReportsNoAddress_AlwaysGoesByName()
    {
        _resolvesTo = null;

        await PingAsync(Target);
        await PingAsync(Target);

        _pinged.Should().Equal(Host, Host);
    }

    private Task<PingProbeResult> PingAsync(ProbeTarget target) =>
        _cache.PingAsync(target, t =>
        {
            _pinged.Add(t.Address);
            var address = t.Address == Host ? _resolvesTo : t.Address;
            return Task.FromResult(new PingProbeResult
            {
                Target = t,
                Vantage = ProbeVantage.Server,
                Sent = 3,
                Received = _replies.TryDequeue(out var replies) ? replies : 3,
                Timestamp = _clock.Now.UtcDateTime,
                // As the ping parser does: no address when it is the one that was asked for.
                ResolvedAddress = address == t.Address ? null : address
            });
        });

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
