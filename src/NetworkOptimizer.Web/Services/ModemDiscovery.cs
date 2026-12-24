using System.Net;
using System.Text.Json;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Finds modems, ONTs, and other devices behind a WAN that monitoring is not set up with, by whether a web UI answers at
/// the addresses they ship with. TCP, not ping: an open web port is what the Security Audit warns about. No answer proves
/// nothing, since the firewall can stop this vantage and not an IoT network.
/// </summary>
public static class ModemDiscovery
{
    /// <summary>Management addresses modems and ONTs ship with, and 192.168.5.1 for Netgear's LTE modems.</summary>
    internal static readonly string[] CommonAddresses =
    [
        "192.168.100.1", "192.168.1.254", "192.168.0.1", "192.168.1.1", "192.168.5.1", "192.168.8.1", "192.168.11.1", "192.168.18.1",
    ];

    private static readonly int[] WebPorts = [80, 443];

    /// <summary>
    /// Management ports only some devices open: Telnet, AT commands over TCP on some cellular modems, and alternate web UIs.
    /// One counts only for a device that answers on it.
    /// </summary>
    internal static readonly int[] ExtraPorts = [23, 5510, 8080, 8443];

    /// <summary>
    /// Past this a device is not answering: one that is there answers in milliseconds, and the rest is for a slow tunnel to
    /// the site's On-Site Agent. The caller giving up on a tunneled dial does not count against the tunnel.
    /// </summary>
    private static readonly TimeSpan DialTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The site config that says where an address leads.</summary>
    /// <param name="Networks">Every network config, WANs and VPNs included.</param>
    /// <param name="StaticRoutes">The gateway's static routes.</param>
    /// <param name="TrafficRoutes">Policy-Based Routes.</param>
    /// <param name="DeviceData">stat/device.</param>
    public sealed record SiteConfig(IReadOnlyList<UniFiNetworkConfig> Networks, IReadOnlyList<UniFiStaticRoute> StaticRoutes,
        IReadOnlyList<UniFiTrafficRouteResponse> TrafficRoutes, JsonElement DeviceData);

    /// <summary>
    /// The addresses worth a dial: the common ones and each WAN's private next hop, without those already known and those
    /// that are on the site's own networks or lead over a VPN or to an internal router. A carrier NAT next hop (100.64.0.0/10)
    /// is the ISP's equipment, never one at the site.
    /// </summary>
    public static List<string> Candidates(SiteConfig site, IEnumerable<string> known)
    {
        var wans = site.Networks.Where(IsWan).Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var elsewhere = site.Networks.Where(n => !IsWan(n)).SelectMany(n => (n.RemoteVpnSubnets ?? []).Append(n.IpSubnet ?? ""))
            .Concat(site.StaticRoutes.Where(r => r.Enabled && !(r.InterfaceId is { } id && wans.Contains(id))).Select(r => r.Network))
            .Concat(site.TrafficRoutes.Where(r => r.Enabled && !(r.NetworkId is { } id && wans.Contains(id)))
                .SelectMany(r => r.IpAddresses ?? []).Select(a => a.IpOrSubnet))
            .OfType<string>().Where(s => s.Length > 0).ToList();
        var skip = known.ToHashSet();
        return CommonAddresses.Concat(NextHops(site)).Distinct()
            .Where(a => IPAddress.TryParse(a, out var ip) && NetworkUtilities.IsRfc1918(ip) && !skip.Contains(a) && !elsewhere.Any(entry => NetworkUtilities.IsIpInEntry(a, entry)))
            .ToList();
    }

    /// <summary>
    /// Whether a dial describes this site: from its On-Site Agent, or from this server on one of the default site's LANs.
    /// From anywhere else an answer comes from another network.
    /// </summary>
    public static bool CanDial(bool viaAgent, bool agentOnline, bool isDefaultSite, IEnumerable<UniFiNetworkConfig> networks, IEnumerable<string> hosts) =>
        viaAgent ? agentOnline : isDefaultSite && IsOnLan(networks, hosts);

    /// <summary>
    /// The monitored modems, then the extra ports they and the adopted UniFi modems answer on, then the devices that answer
    /// at a common address. Without the static routes an address over a VPN would read as a modem, so none is looked for.
    /// Deliberately not cached, not even for a few minutes: nothing announces a modem plugged in or removed, so only a fresh
    /// dial is right, and a repeat audit is often run to check that very change. The cost is one <see cref="DialTimeout"/>.
    /// </summary>
    public static async Task<List<ModemManagementAddress>> WithFoundAsync(IDeviceDialer dialer, IReadOnlyList<ModemManagementAddress> monitored,
        IReadOnlyList<UniFiNetworkConfig> networks, IReadOnlyList<UniFiTrafficRouteResponse> trafficRoutes, JsonElement deviceData,
        Func<Task<List<UniFiStaticRoute>?>> readStaticRoutes, CancellationToken ct = default)
    {
        var known = monitored.Concat(ModemAccessAnalyzer.UniFiModemsOf(deviceData)).Select(m => m.Address).ToList();
        // Together, so the addresses that never answer cost one timeout, not two.
        var results = await Task.WhenAll(OpenExtraPortsAsync(dialer, known.Where(a => !IsOnLan(networks, [a])), ct), FindUnmonitoredAsync());
        return [.. monitored, .. results.SelectMany(found => found)];

        async Task<List<ModemManagementAddress>> FindUnmonitoredAsync() => await readStaticRoutes() is { } staticRoutes
            ? await FindAsync(dialer, Candidates(new SiteConfig(networks, staticRoutes, trafficRoutes, deviceData), known), ct)
            : [];
    }

    /// <summary>Whether one of the addresses is on the site's LAN side.</summary>
    public static bool IsOnLan(IEnumerable<UniFiNetworkConfig> networks, IEnumerable<string> addresses)
    {
        var lans = networks.Where(n => n.Purpose is "corporate" or "guest" && !string.IsNullOrEmpty(n.IpSubnet)).ToList();
        return addresses.Any(a => lans.Any(n => NetworkUtilities.IsIpInSubnet(a, n.IpSubnet!)));
    }

    /// <summary>
    /// The candidates whose web UI answers. Every one of several answering is a proxy that takes any connection, not
    /// that many modems, so it counts as none.
    /// </summary>
    public static async Task<List<ModemManagementAddress>> FindAsync(IDeviceDialer dialer, IReadOnlyList<string> candidates, CancellationToken ct = default)
    {
        var answered = await Task.WhenAll(candidates.Select(async address =>
            (await Task.WhenAll(WebPorts.Select(port => AnswersAsync(dialer, address, port, ct)))).Any(open => open)));
        var found = candidates.Where((_, i) => answered[i]).ToList();
        return found.Count > 2 && found.Count == candidates.Count ? [] : found.Select(a => new ModemManagementAddress(a, null, Found: true)).ToList();
    }

    /// <summary>
    /// Each <see cref="ExtraPorts"/> entry a monitored device answers on. A device answering on all of them is a proxy
    /// in the path, so it counts as none.
    /// </summary>
    public static async Task<List<ModemManagementAddress>> OpenExtraPortsAsync(IDeviceDialer dialer, IEnumerable<string> addresses, CancellationToken ct = default)
    {
        var perDevice = await Task.WhenAll(addresses.Distinct().Select(async address =>
        {
            var answered = await Task.WhenAll(ExtraPorts.Select(port => AnswersAsync(dialer, address, port, ct)));
            return answered.All(open => open) ? [] : ExtraPorts.Where((_, i) => answered[i]).Select(port => new ModemManagementAddress(address, null, port)).ToList();
        }));
        return perDevice.SelectMany(ports => ports).ToList();
    }

    private static async Task<bool> AnswersAsync(IDeviceDialer dialer, string address, int port, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DialTimeout);
        try
        {
            await using var stream = await dialer.DialAsync(address, port, timeout.Token);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private static IEnumerable<string> NextHops(SiteConfig site)
    {
        var configured = site.Networks.Where(IsWan).Select(n => n.WanGateway);
        var live = site.DeviceData.ValueKind is JsonValueKind.Array or JsonValueKind.Object
            ? site.DeviceData.UnwrapDataArray()
                .Where(d => d.GetStringOrNull("type") is { } type && DeviceTypeExtensions.FromUniFiApiType(type) == DeviceType.Gateway
                    && d.TryGetProperty("uplink", out var uplink) && uplink.ValueKind == JsonValueKind.Object
                    && uplink.TryGetProperty("gateways", out var hops) && hops.ValueKind == JsonValueKind.Array)
                .SelectMany(d => d.GetProperty("uplink").GetProperty("gateways").EnumerateArray())
                .Where(h => h.ValueKind == JsonValueKind.String).Select(h => h.GetString())
            : [];
        return configured.Concat(live).Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a!.Trim());
    }

    private static bool IsWan(UniFiNetworkConfig network) => string.Equals(network.Purpose, "wan", StringComparison.OrdinalIgnoreCase);
}
