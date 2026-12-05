using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services.Monitoring.PathMap;

/// <summary>
/// Whether a trace on the default route describes the primary WAN's path right now. A trace bound to a
/// WAN fails when that WAN is down; an unbound one still answers, from the probe host or over the
/// backup WAN, and that path is not the one the target's latency series measures.
/// </summary>
public static class DefaultPathTrust
{
    /// <summary>
    /// Why a default-route trace is not the primary WAN's path, or null when nothing says so. Only
    /// positive evidence counts: a gateway the console does not manage, or an uplink it does not name,
    /// is trusted, since a site like that must never lose its ancestry for good.
    /// </summary>
    /// <param name="connected">Whether the console connection is up.</param>
    /// <param name="devices">The console's devices; empty when it returned none.</param>
    /// <param name="networks">The console's networks, for the configured primary WAN.</param>
    public static string? Distrust(bool connected, IReadOnlyList<UniFiDeviceResponse> devices, IReadOnlyList<NetworkInfo> networks)
    {
        if (!connected) return "the console is unreachable";
        // A connected console that lists nothing is restarting: its state says nothing yet.
        if (devices.Count == 0) return "the console returned no devices";

        var gateway = UniFiConnectionService.FindWanGateway(devices);
        if (gateway == null) return null;
        if (!UniFiDeviceStateMap.IsOnline(gateway.State)) return "the gateway is not online";

        // Load balancing spreads the default route across WANs by design: no uplink is the wrong one.
        if (UniFiConnectionService.ResolveSiteLoadBalances(networks)) return null;
        var primaryGroup = UniFiConnectionService.ResolvePrimaryWanNetwork(networks)?.WanNetworkgroup;
        var live = !string.IsNullOrEmpty(gateway.Uplink?.UplinkIfName) ? gateway.Uplink.UplinkIfName
            : !string.IsNullOrEmpty(gateway.Uplink?.IfName) ? gateway.Uplink.IfName
            : gateway.Uplink?.Name;
        if (string.IsNullOrEmpty(primaryGroup) || string.IsNullOrEmpty(live)) return null;

        var groupByIfname = GatewayWanHelper.BuildNetworkGroupByIfname(
            gateway.AdditionalData != null && gateway.AdditionalData.TryGetValue("ethernet_overrides", out var overrides)
                ? overrides : default);
        var wan = gateway.GetWanInterfaces().FirstOrDefault(w => w.UplinkIfName == live || w.IfName == live);
        if (wan == null) return null;
        string? group = null;
        if (!string.IsNullOrEmpty(wan.IfName)) groupByIfname.TryGetValue(wan.IfName, out group);
        group ??= GatewayWanHelper.WanNetworkGroupFromKey(wan.Key);
        return string.Equals(group, primaryGroup, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"the gateway's uplink is {group}, not the primary {primaryGroup}";
    }
}
