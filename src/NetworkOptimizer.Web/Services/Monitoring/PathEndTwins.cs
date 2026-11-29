using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// A path-end host (Apple, AWS, a CDN) is the same host on every WAN, so a person's pause or resume
/// of it can apply to every WAN at once. Transit and access hops are routers on one WAN's path and
/// never pair up this way.
/// </summary>
public static class PathEndTwins
{
    /// <summary>Whether a target is a discovered path-end host.</summary>
    public static bool IsPathEnd(MonitoringTarget t) =>
        t.TargetType == MonitoringTargetType.InternetService && t.DiscoveryMethod == DiscoveryMethod.PathProxy;

    /// <summary>
    /// The same path-end host's rows on the other WANs: same address and probe, a different WAN,
    /// and neither removed nor retired. Empty for anything but a path-end host.
    /// </summary>
    public static List<MonitoringTarget> Of(MonitoringTarget target, IEnumerable<MonitoringTarget> all)
    {
        if (!IsPathEnd(target)) return new();
        var wan = FarTransit.WanKeyOf(target.WanInterface);
        return all.Where(o => o.Id != target.Id && IsPathEnd(o)
                && string.Equals(o.Address, target.Address, StringComparison.OrdinalIgnoreCase)
                && UpstreamTracerService.SameHopProbe(o.ProbeMode, target.ProbeMode)
                && !string.Equals(FarTransit.WanKeyOf(o.WanInterface), wan, StringComparison.OrdinalIgnoreCase)
                && !o.IsHidden && !o.IsRetired)
            .ToList();
    }
}
