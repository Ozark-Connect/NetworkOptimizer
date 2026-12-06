using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Joins configured cellular modems and WANs to the UniFi cellular modem devices behind them.
/// MACs come back lowercase with colons.
/// </summary>
public static class CellularModemCarriers
{
    /// <summary>The UniFi cellular modem a modem configuration's host points at, matched by IP; null when none.</summary>
    public static UniFiDeviceResponse? FindModemByHost(IReadOnlyList<UniFiDeviceResponse> devices, string? host)
    {
        var h = host?.Trim() ?? "";
        return h.Length == 0 ? null : devices.FirstOrDefault(d =>
            d.DeviceType == DeviceType.CellularModem && string.Equals(d.Ip, h, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The UniFi cellular modem carrying each WAN, keyed by network group ("WAN", "WAN3"): tunneled
    /// over the LAN or on a gateway WAN port, as <see cref="LanFlowMap.LanFlowMapService.ResolveWanCarrier"/>
    /// proves it. A WAN no UniFi modem carries is absent.
    /// </summary>
    public static Dictionary<string, string> ModemMacByWanGroup(
        IReadOnlyList<UniFiDeviceResponse> devices,
        IEnumerable<(string? Group, string? TunnelDevice)> wanNetworks)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var gateways = devices.Where(d => d.DeviceType == DeviceType.Gateway).ToList();
        if (gateways.Count == 0) return result;

        var rawByMac = devices.GroupBy(d => NormalizeMac(d.Mac)).ToDictionary(g => g.Key, g => g.First());
        var tunnelByGroup = wanNetworks.Where(n => !string.IsNullOrEmpty(n.Group))
            .GroupBy(n => n.Group!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().TunnelDevice, StringComparer.OrdinalIgnoreCase);

        foreach (var gw in gateways)
        {
            foreach (var (group, tunnel) in tunnelByGroup)
            {
                if (result.ContainsKey(group)) continue;
                var via = LanFlowMap.LanFlowMapService.ResolveWanCarrier(group, gw.Mac, tunnel, rawByMac).ViaMac;
                if (!string.IsNullOrEmpty(via)
                    && rawByMac.TryGetValue(via, out var carrier) && carrier.DeviceType == DeviceType.CellularModem)
                    result[group] = via;
            }
        }
        return result;
    }

    /// <summary>Lowercase, colon-separated.</summary>
    public static string NormalizeMac(string? mac) => (mac ?? "").ToLowerInvariant().Replace("-", ":");
}
