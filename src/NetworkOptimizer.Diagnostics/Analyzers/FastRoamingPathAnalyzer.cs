using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Diagnostics.Models;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Diagnostics.Analyzers;

/// <summary>
/// Finds APs that cannot exchange 802.11r keys because the gateway sits between them.
/// UniFi's switch rule for loop protection matches EtherType 0x88B7, which hostapd also uses for its
/// key exchange, so key frames from the built-in switch ports never reach the LAN bridge. APs on the
/// same side of the gateway CPU are unaffected.
/// </summary>
[VendorSpecific("UniFi", "UniFi gateway switch chip layout and its loop protection rule")]
public static class FastRoamingPathAnalyzer
{
    /// <summary>Stands in for the gateway's own radios, which are on the CPU and have no port.</summary>
    internal const string BuiltInWiFi = "built-in Wi-Fi";

    /// <summary>One gateway model's LAN ports, by which side of the CPU they are on.</summary>
    /// <param name="Switched">Interfaces on the built-in switch chip.</param>
    /// <param name="Outside">Interfaces attached to the CPU directly.</param>
    /// <param name="HasRadios">True when the gateway runs its own Wi-Fi.</param>
    internal record PortLayout(string[] Switched, string[] Outside, bool HasRadios = false);

    /// <summary>An AP pair whose key exchange crosses from a switch port to the CPU side.</summary>
    internal record Crossing(string Ssid, ApPosition Switched, ApPosition Outside);

    /// <summary>Where an AP's traffic enters the gateway.</summary>
    internal record ApPosition(string Name, string Interface, string PortLabel);

    // Only models whose firmware holds the rule; the layout is each board's own port map
    // (research/gateway-firmware/switch-port-maps.md). Never add a model by its name alone: UDR,
    // UXG-Lite, UXG-Pro, and the Enterprise models have no such rule.
    private static readonly PortLayout FourPortOneOutside = new(["eth0", "eth1", "eth2", "eth3"], ["eth4"]);
    private static readonly PortLayout FourPortOneOutsideWiFi = FourPortOneOutside with { HasRadios = true };
    private static readonly PortLayout FivePortTwoSfp = new(["eth0", "eth1", "eth2", "eth3", "eth4"], ["eth5", "eth6"]);
    private static readonly PortLayout EightPortRack =
        new([.. Enumerable.Range(0, 8).Select(i => $"eth{i}")], ["eth8", "eth9", "eth10"]);

    private static readonly Dictionary<string, PortLayout> LayoutByModel = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UXG-Fiber"] = FivePortTwoSfp,
        ["UCG-Fiber"] = FivePortTwoSfp,
        ["UCG-Industrial"] = new(["eth0", "eth1", "eth2", "eth3"], ["eth4", "eth5", "eth6"]),
        ["UCG-Max"] = FourPortOneOutside,
        ["UCG-Ultra"] = FourPortOneOutside,
        ["UXG-Max"] = FourPortOneOutside,
        ["UDR7"] = FourPortOneOutsideWiFi,
        ["UDR-5G-Max"] = FourPortOneOutsideWiFi,
        ["UDM"] = new(["eth0", "eth1", "eth2", "eth3", "eth4"], [], HasRadios: true),
        ["UDM-Pro"] = EightPortRack,
        ["UDM-SE"] = EightPortRack,
        ["UDM-Pro-Max"] = EightPortRack,
        ["UDW"] = new([.. Enumerable.Range(0, 17).Select(i => $"eth{i}"), "eth19"], ["eth17", "eth18"]),
    };

    /// <summary>
    /// The gateway interfaces worth reading over SSH: the switch ports that key frames enter by.
    /// Empty when the wiring cannot be affected, so no gateway is asked for nothing.
    /// </summary>
    public static IReadOnlyList<string> InterfacesToRead(
        IReadOnlyList<UniFiDeviceResponse> devices, IReadOnlyList<UniFiWlanConfig>? wlans) =>
        FindCrossings(devices, wlans).Select(c => c.Switched.Interface).Distinct().Order().ToList();

    /// <summary>
    /// Raises one issue when APs that share a Fast Roaming SSID sit on both sides of the gateway CPU.
    /// </summary>
    /// <param name="devices">All network devices</param>
    /// <param name="wlans">WLAN configurations; null skips the check</param>
    /// <param name="gatewayState">The rule as read from the gateway; null when it could not be read</param>
    public static List<PerformanceIssue> Analyze(
        IReadOnlyList<UniFiDeviceResponse> devices,
        IReadOnlyList<UniFiWlanConfig>? wlans,
        FastRoamingGatewayState? gatewayState = null)
    {
        if (gatewayState is { RulePresent: false })
            return [];

        var crossings = FindCrossings(devices, wlans)
            .Where(c => gatewayState?.ForwardedPairs.Contains((c.Switched.Interface, c.Outside.Interface)) != true)
            .ToList();
        if (crossings.Count == 0)
            return [];

        var gateway = devices.First(d => d.DeviceType == DeviceType.Gateway);
        var layout = LayoutByModel[gateway.FriendlyModelName];
        var switchPorts = PortNumbers(gateway, layout.Switched);
        var outsidePorts = PortNumbers(gateway, layout.Outside);
        var builtInWiFi = crossings.Any(c => c.Outside.Interface == BuiltInWiFi);

        var switched = Describe(crossings.Select(c => c.Switched));
        var outside = Describe(crossings.Select(c => c.Outside));
        var ssids = string.Join(", ", crossings.Select(c => c.Ssid).Distinct().Order());

        var source = gatewayState != null
            ? "Confirmed in the gateway's switch rules."
            : "Based on your wiring and gateway model; the gateway's switch rules could not be read over SSH.";

        const string turnOff = "turn off Fast Roaming in UniFi Network: Settings > WiFi > (SSID) > Advanced > Fast Roaming.";
        var recommendation = (builtInWiFi, outsidePorts != null) switch
        {
            (true, false) => "To stop the failed attempts, " + turnOff,
            (true, true) => $"Connect the wired APs through {outsidePorts} on the gateway, or " + turnOff,
            _ => "Connect these APs to your other switches instead of the gateway, so traffic between the APs doesn't pass through the gateway. " +
                $"Or connect them all to {switchPorts} on the gateway, or " + turnOff,
        };

        return
        [
            new PerformanceIssue
            {
                Title = "Fast Roaming Blocked by the Gateway",
                Description = $"Clients on {ssids} can't fast roam between {switched} and {outside}. " +
                    $"The {gateway.FriendlyModelName} drops the 802.11r key exchange between {switchPorts} and " +
                    string.Join(" or ", new[] { outsidePorts, builtInWiFi ? "its built-in Wi-Fi" : null }.OfType<string>()) +
                    ", so clients need a full login to move, or stay on a farther AP. " + source,
                Recommendation = recommendation,
                Severity = PerformanceSeverity.Recommendation,
                Category = PerformanceCategory.Performance,
                DeviceName = gateway.Name,
            }
        ];
    }

    /// <summary>
    /// Every pair of online APs that broadcasts one Fast Roaming SSID from opposite sides of the gateway CPU.
    /// </summary>
    internal static List<Crossing> FindCrossings(
        IReadOnlyList<UniFiDeviceResponse> devices, IReadOnlyList<UniFiWlanConfig>? wlans)
    {
        var crossings = new List<Crossing>();
        var gateway = devices.FirstOrDefault(d => d.DeviceType == DeviceType.Gateway);
        if (wlans == null || gateway == null || !LayoutByModel.TryGetValue(gateway.FriendlyModelName, out var layout))
            return crossings;

        var ssids = wlans
            .Where(w => w.Enabled && w.FastRoamingEnabled && !string.IsNullOrWhiteSpace(w.Name)
                && !string.Equals(w.Security, "open", StringComparison.OrdinalIgnoreCase))
            .Select(w => w.Name)
            .Distinct()
            .ToList();
        if (ssids.Count == 0)
            return crossings;

        var byMac = new Dictionary<string, UniFiDeviceResponse>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices)
            byMac.TryAdd(device.Mac, device);

        var positions = devices
            .Where(d => d.State == 1 && d.DeviceType == DeviceType.AccessPoint)
            .Select(ap => (Ap: ap, Position: Locate(ap, gateway, byMac)))
            .Where(p => p.Position != null)
            .Select(p => (p.Ap, Position: p.Position!))
            .ToList();

        foreach (var ssid in ssids)
        {
            var here = positions.Where(p => Broadcasts(p.Ap, ssid)).Select(p => p.Position).ToList();
            var outside = here.Where(p => layout.Outside.Contains(p.Interface)).ToList();
            if (layout.HasRadios && Broadcasts(gateway, ssid))
                outside.Add(new ApPosition(gateway.Name, BuiltInWiFi, BuiltInWiFi));

            crossings.AddRange(
                from s in here.Where(p => layout.Switched.Contains(p.Interface))
                from o in outside
                select new Crossing(ssid, s, o));
        }

        return crossings;
    }

    private static bool Broadcasts(UniFiDeviceResponse device, string ssid) =>
        device.VapTable?.Any(v => string.Equals(v.Essid, ssid, StringComparison.Ordinal)) == true;

    /// <summary>
    /// Follows an AP's uplinks (switches, mesh parents) to the gateway port they arrive on.
    /// Null when the path is incomplete, so a gap in the topology is never read as a side.
    /// </summary>
    private static ApPosition? Locate(
        UniFiDeviceResponse ap, UniFiDeviceResponse gateway, Dictionary<string, UniFiDeviceResponse> byMac)
    {
        var current = ap;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (visited.Add(current.Mac))
        {
            if (current.Uplink is not { } uplink || !byMac.TryGetValue(uplink.UplinkMac, out var parent))
                return null;

            if (ReferenceEquals(parent, gateway))
            {
                var port = gateway.PortTable?.FirstOrDefault(p => p.PortIdx == uplink.UplinkRemotePort);
                return string.IsNullOrEmpty(port?.IfName)
                    ? null
                    : new ApPosition(ap.Name, port.IfName, $"Port {port.PortIdx}");
            }

            current = parent;
        }

        return null;
    }

    /// <summary>
    /// The gateway's port numbers for the given interfaces, as "Ports 1-5" or "Port 5". WAN and
    /// disabled ports are included: the side is fixed in hardware, the assignment is not. Null when there are none.
    /// </summary>
    private static string? PortNumbers(UniFiDeviceResponse gateway, string[] interfaces)
    {
        var ports = (gateway.PortTable ?? [])
            .Where(p => interfaces.Contains(p.IfName))
            .Select(p => p.PortIdx).Distinct().ToList();
        return ports.Count == 0 ? null
            : (ports.Count == 1 ? "Port " : "Ports ") + DisplayFormatters.FormatNumberRanges(ports);
    }

    private static string Describe(IEnumerable<ApPosition> positions) =>
        string.Join(", ", positions.Distinct()
            .GroupBy(p => p.PortLabel)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{string.Join(", ", g.Select(p => p.Name).Order())} ({g.Key})"));
}
