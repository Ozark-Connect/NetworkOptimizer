using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.Monitoring.IspHealth;
using NetworkOptimizer.Web.Services.Monitoring.PathMap;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring.IspHealth;

public class TransitAncestryFromRoutesTests
{
    private const string Gateway = "203.0.113.1";
    private const string IspHop = "192.0.2.1";
    private const string NearTransit = "198.51.100.1";
    private const string FarTransit = "198.51.100.9";
    private const string Destination = "203.0.113.9";

    private static MonitoringTarget Target(string id, string address, MonitoringTargetType type) =>
        new() { TargetId = id, Address = address, TargetType = type };

    private static readonly List<MonitoringTarget> Targets =
    [
        Target("isp", IspHop, MonitoringTargetType.AccessIsp),
        Target("near", NearTransit, MonitoringTargetType.Transit),
        Target("far", FarTransit, MonitoringTargetType.Transit),
        Target("dest", Destination, MonitoringTargetType.InternetService),
    ];

    private static StoredRoute Route(params string?[] hops) =>
        new(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc), "server", null, hops[^1],
            hops.Select((a, i) => new StoredRouteHop(i + 1, a, null, 1, 3, a == null ? 0 : 3)).ToList(), null);

    [Fact]
    public void BareTransitHop_TakesTheMonitoredHopsBeforeItOnARoute()
    {
        var ancestry = new Dictionary<string, List<string>> { ["far"] = [] };

        IspHealthService.FillTransitAncestryFromRoutes(ancestry, Targets,
            [Route(Gateway, IspHop, null, NearTransit, FarTransit, Destination)]);

        ancestry["far"].Should().Equal(IspHop, NearTransit);
    }

    [Fact]
    public void TransitHopWithNoRowAtAll_IsFilledToo()
    {
        var ancestry = new Dictionary<string, List<string>>();

        IspHealthService.FillTransitAncestryFromRoutes(ancestry, Targets, [Route(Gateway, IspHop, NearTransit, FarTransit)]);

        ancestry["far"].Should().Equal(IspHop, NearTransit);
    }

    [Fact]
    public void StoredAncestry_IsLeftAlone()
    {
        var ancestry = new Dictionary<string, List<string>> { ["far"] = [IspHop] };

        IspHealthService.FillTransitAncestryFromRoutes(ancestry, Targets, [Route(Gateway, IspHop, NearTransit, FarTransit)]);

        ancestry["far"].Should().Equal(IspHop);
    }

    [Fact]
    public void RouteThatDoesNotCrossTheHop_AddsNothing()
    {
        var ancestry = new Dictionary<string, List<string>> { ["far"] = [] };

        IspHealthService.FillTransitAncestryFromRoutes(ancestry, Targets, [Route(Gateway, IspHop, NearTransit, Destination)]);

        ancestry["far"].Should().BeEmpty();
    }

    [Fact]
    public void HopsAfterTheTarget_AreNotItsAncestry()
    {
        var ancestry = new Dictionary<string, List<string>> { ["near"] = [] };

        IspHealthService.FillTransitAncestryFromRoutes(ancestry, Targets, [Route(Gateway, IspHop, NearTransit, FarTransit)]);

        ancestry["near"].Should().Equal(IspHop);
    }

    [Fact]
    public void SeveralRoutes_AreMergedWithoutRepeats()
    {
        var ancestry = new Dictionary<string, List<string>> { ["far"] = [] };

        IspHealthService.FillTransitAncestryFromRoutes(ancestry, Targets,
            [Route(Gateway, IspHop, FarTransit), Route(Gateway, IspHop, NearTransit, FarTransit)]);

        ancestry["far"].Should().Equal(IspHop, NearTransit);
    }

    [Fact]
    public void IspHop_IsNeverFilled()
    {
        var ancestry = new Dictionary<string, List<string>> { ["isp"] = [] };
        List<MonitoringTarget> targets = [.. Targets, Target("isp0", "192.0.2.0", MonitoringTargetType.AccessIsp)];

        IspHealthService.FillTransitAncestryFromRoutes(ancestry, targets, [Route(Gateway, "192.0.2.0", IspHop, NearTransit)]);

        ancestry["isp"].Should().BeEmpty();
    }
}
