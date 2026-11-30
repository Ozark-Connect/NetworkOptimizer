using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

public class TargetAncestryTests
{
    private static UpstreamDiscovery Row(string? ancestry) => new() { AncestorHopIps = ancestry };

    private static Task<bool> Keeps(string? stored, int hops, bool reached, Func<CancellationToken, Task<string?>>? distrust = null) =>
        TargetAncestry.KeepsAncestryAsync(Row(stored), hops, reached, distrust, null, 1, CancellationToken.None);

    [Fact]
    public async Task UnreachedTraceShorterThanTheStoredAncestry_KeepsIt()
    {
        (await Keeps("192.0.2.1 198.51.100.1 203.0.113.1", hops: 1, reached: false)).Should().BeTrue();
    }

    [Fact]
    public async Task UnreachedShorterTracePastTheGrace_ReplacesIt()
    {
        var row = Row("192.0.2.1 198.51.100.1 203.0.113.1");
        row.LastTracerouteAt = DateTime.UtcNow - TargetAncestry.CutShortGrace - TimeSpan.FromMinutes(1);

        (await TargetAncestry.KeepsAncestryAsync(row, 1, false, null, null, 1, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task ReachedTrace_ReplacesAShorterRoute()
    {
        (await Keeps("192.0.2.1 198.51.100.1 203.0.113.1", hops: 1, reached: true)).Should().BeFalse();
    }

    [Fact]
    public async Task UnreachedTraceAsLongAsTheStoredAncestry_ReplacesIt()
    {
        (await Keeps("192.0.2.1 198.51.100.1", hops: 2, reached: false)).Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task FirstTrace_IsWritten(string? stored)
    {
        (await Keeps(stored, hops: 1, reached: false)).Should().BeFalse();
    }

    [Fact]
    public async Task DistrustedDefaultPath_KeepsTheAncestryOfAReachedTrace()
    {
        (await Keeps("192.0.2.1", hops: 4, reached: true, _ => Task.FromResult<string?>("the gateway is not online")))
            .Should().BeTrue();
    }

    [Fact]
    public async Task TrustedDefaultPath_IsWritten()
    {
        (await Keeps("192.0.2.1", hops: 4, reached: true, _ => Task.FromResult<string?>(null))).Should().BeFalse();
    }

    [Fact]
    public async Task FailedDefaultPathCheck_IsWritten()
    {
        (await Keeps("192.0.2.1", hops: 4, reached: true, _ => throw new InvalidOperationException())).Should().BeFalse();
    }
}
