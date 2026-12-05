using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.Monitoring;
using NetworkOptimizer.Web.Services.Monitoring.PathMap;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

public class TargetAncestryTests
{
    private static UpstreamDiscovery Row(string? ancestry) => new() { AncestorHopIps = ancestry };

    private static Task<bool> Keeps(string? stored, int hops, bool reached, Func<CancellationToken, Task<string?>>? distrust = null) =>
        TargetAncestry.KeepsAncestryAsync(Row(stored), hops, reached, distrust, null, 1, CancellationToken.None);

    private const string Placed = "Lakeview|64500 > Riverton|64501";

    private static StoredRoute Route(string? signature, params string?[] hops) =>
        new(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc), "server", null, "203.0.113.9",
            hops.Select((a, i) => new StoredRouteHop(i + 1, a, null, 1, 3, a == null ? 0 : 3)).ToList(), signature);

    // A trace cut off at the probe host: silent hops, then the host's own unreachable reply.
    private static readonly StoredRoute CutOff = Route(null, null, null, null, "192.0.2.220");

    [Fact]
    public void FirstTraceCutOffInsideTheLocalNetwork_IsNotStored()
    {
        TargetAncestry.IsUnusableFirstRoute(null, reached: false, CutOff, placed: true).Should().BeTrue();
    }

    [Fact]
    public void FirstTraceThatReachesItsDestination_IsStored()
    {
        // A router answering at hop 1 has nothing placed before it, and still has a route.
        TargetAncestry.IsUnusableFirstRoute(null, reached: true, Route(null, "203.0.113.9"), placed: true).Should().BeFalse();
    }

    [Fact]
    public void FirstTraceWithAPlacedHop_IsStoredThoughItStopsShort()
    {
        TargetAncestry.IsUnusableFirstRoute(null, reached: false, Route(Placed, "192.0.2.1", "198.51.100.1", null), placed: true)
            .Should().BeFalse();
    }

    [Fact]
    public void LaterTrace_IsAlwaysFoldedIn()
    {
        var (current, _) = StoredRoutes.Advance(null, Route(Placed, "192.0.2.1", "198.51.100.1", "203.0.113.9"));

        TargetAncestry.IsUnusableFirstRoute(current, reached: false, CutOff, placed: true).Should().BeFalse();
        // And the confirmed route survives it, as before.
        StoredRoutes.Advance(current, CutOff).State.Stable.Signature.Should().Be(Placed);
    }

    [Fact]
    public void WithoutAPlacer_EveryFirstTraceIsStored()
    {
        TargetAncestry.IsUnusableFirstRoute(null, reached: false, CutOff, placed: false).Should().BeFalse();
    }

    [Fact]
    public void TraceAfterASkippedOne_BecomesTheConfirmedRoute()
    {
        var good = Route(Placed, "192.0.2.1", "198.51.100.1", "203.0.113.9");

        TargetAncestry.IsUnusableFirstRoute(null, reached: true, good, placed: true).Should().BeFalse();
        StoredRoutes.Advance(null, good).State.Stable.Should().BeSameAs(good);
    }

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
