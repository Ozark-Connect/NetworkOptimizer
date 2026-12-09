using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.Monitoring.PathMap;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring.PathMap;

/// <summary>Which targets the trace loop traces on its own: the Path Map waits for these and no others.</summary>
public class PathMapScopeTests
{
    private static readonly DateTime At = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static StoredRoute Route(params string?[] hops) =>
        new(At, "server", null, hops[^1], hops.Select((a, i) => new StoredRouteHop(i + 1, a, null, 1, 3, a == null ? 0 : 3)).ToList(), null);

    [Fact]
    public void TracedAlone_ARouterADestinationsLatestRouteCrosses_IsNot()
    {
        var site = new MonitoringTarget { Id = 1, Address = "203.0.113.50", TargetType = MonitoringTargetType.InternetService };
        var crossedRouter = new MonitoringTarget { Id = 2, Address = "198.51.100.7", TargetType = MonitoringTargetType.AccessIsp };
        var aloneRouter = new MonitoringTarget { Id = 3, Address = "198.51.100.9", TargetType = MonitoringTargetType.AccessIsp };
        var noRowRouter = new MonitoringTarget { Id = 4, Address = "198.51.100.11", TargetType = MonitoringTargetType.Transit };
        var earlierOnly = new MonitoringTarget { Id = 5, Address = "198.51.100.13", TargetType = MonitoringTargetType.Transit };
        var routes = new Dictionary<int, StoredRouteState>
        {
            [1] = new(Route("198.51.100.1", null, "198.51.100.7", "203.0.113.50"), Route("198.51.100.13", "203.0.113.50"), Route("198.51.100.13", "203.0.113.50")),
        };
        var targets = new[] { site, crossedRouter, aloneRouter, noRowRouter, earlierOnly };
        var crossed = PathMapScope.CrossedAddresses(targets, routes);
        var rows = new HashSet<int> { 1, 2, 3, 5 };

        PathMapScope.TracedAlone(site, crossed, rows).Should().BeTrue("a destination is always traced");
        PathMapScope.TracedAlone(crossedRouter, crossed, rows).Should().BeFalse("it rides the destination's route");
        PathMapScope.TracedAlone(aloneRouter, crossed, rows).Should().BeTrue();
        PathMapScope.TracedAlone(noRowRouter, crossed, rows).Should().BeFalse("discovery gave it no row");
        PathMapScope.TracedAlone(earlierOnly, crossed, rows).Should().BeTrue("only the latest route counts, as the loop reads it");
    }
}
