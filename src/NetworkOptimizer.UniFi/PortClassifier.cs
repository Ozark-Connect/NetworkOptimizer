using System.Text.RegularExpressions;
using NetworkOptimizer.UniFi.Helpers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.UniFi;

/// <summary>
/// Sorts one device's interfaces into the categories Port Statistics filters by: Trunk or Access on a switch, WAN,
/// VPN, or LAN on a gateway, and Uplink, LAN (its other ports), Mesh, or the Wi-Fi band on an access point. A gateway with its own Wi-Fi has
/// Mesh and the bands too. Built once per device, then asked per interface. An interface with no category (null) shows only under All.
/// </summary>
public sealed class PortClassifier
{
    public const string Trunk = "Trunk";
    public const string Access = "Access";
    public const string Wan = "WAN";
    public const string Vpn = "VPN";
    public const string Lan = "LAN";
    public const string Uplink = "Uplink";
    public const string Mesh = "Mesh";

    // Devices the Linux kernel and the switch driver create on every box, with no traffic of their own.
    private static readonly Regex Stub = new(
        @"^(gre0|gretap0|erspan0|ip6gre0|ip6tnl0|sit0|teql0|ip_vti0|ip6_vti0|miireg|soc\d+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // VLAN ("eth0.100") and mesh station ("vwireap10.sta1") suffixes.
    private static readonly Regex Suffix = new(@"\.(\d+|sta\d+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // By Linux name, or by the VPN's own name: a gateway can report a tunnel under its UniFi name ("WireGuard Server").
    private static readonly Regex VpnName = new(
        @"^(wg|tlprt|tun|vtun|ovpn|vti|l2tp|ipsec|xfrm)|\b(WireGuard|OpenVPN|Teleport|VPN)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Cellular WANs arrive over GRE, PPPoE over ppp, and SQM shapes each WAN on an ifb device.
    private static readonly Regex WanName = new(@"^(ifb|gre\d|ppp\d)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WiredUplink = new(@"^(eth|bond)\d+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // The uplink VAPs (vwireap, vwiresta) and the per-child VLAN interfaces under them (vwap10s1).
    private static readonly Regex MeshName = new(@"^(vwire|vwap)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex VapOfRadio = new(@"^(wifi\d+)(ap\d+)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Any Wi-Fi interface, by driver name: Qualcomm's wifi0ap1 and mld-wifi0, MediaTek's ra0, rai0, rax0, and apcli0.
    private static readonly Regex WifiName = new(@"^(wifi\d|mld|ath\d|ra[ix]?\d|apcli)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly string _type;
    private readonly Dictionary<int, string?> _switchPorts = new();
    private readonly HashSet<string> _wanNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _wanPorts = new();
    private readonly Dictionary<string, string> _bandByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _meshVaps = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _uplinkNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _uplinkPorts = new();
    // This device as a mesh parent: the children on each of its mesh VAPs.
    private readonly Dictionary<string, HashSet<string>> _meshChildren = new(StringComparer.OrdinalIgnoreCase);
    private bool _meshUplink;

    /// <param name="type">"switch", "gateway", or "ap"; any other type has no categories.</param>
    /// <param name="device">The console's device, or null when it is not answering: only the names then decide.</param>
    /// <param name="profiles">Port profiles by id, for the ports that take their VLANs from one.</param>
    /// <param name="wanSideInterfaces">Interfaces the app adds on a gateway to reach WAN equipment (a modem's page).</param>
    public PortClassifier(string type, UniFiDeviceResponse? device,
        IReadOnlyDictionary<string, UniFiPortProfile>? profiles = null, IEnumerable<string>? wanSideInterfaces = null)
    {
        _type = type;
        switch (type)
        {
            case "switch":
                foreach (var port in device?.PortTable ?? [])
                    _switchPorts[port.PortIdx] = SwitchCategory(port, profiles);
                break;
            case "gateway":
                foreach (var name in wanSideInterfaces ?? []) _wanNames.Add(name);
                foreach (var wan in device?.GetWanInterfaces() ?? [])
                {
                    foreach (var name in new[] { wan.Name, wan.IfName, wan.UplinkIfName })
                        if (!string.IsNullOrWhiteSpace(name)) _wanNames.Add(name);
                    if (wan.PortIdx is > 0) _wanPorts.Add(wan.PortIdx.Value);
                }
                // By model, never by the reported radios: some firmware lists radios on gateways that have none.
                if (device != null && UniFiDiscovery.IsWifiGateway(device)) AddRadios(device);
                break;
            case "ap":
                if (device == null) break;
                AddRadios(device);
                AddUplink(device);
                break;
        }
    }

    // An access point's way onto the network: a wired port (or a bond of two), or the mesh stations, one per MLO link.
    private void AddUplink(UniFiDeviceResponse device)
    {
        if (device.Uplink is not { } uplink) return;
        _meshUplink = string.Equals(uplink.Type, "wireless", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(uplink.Name)) _uplinkNames.Add(uplink.Name);
        if (_meshUplink)
        {
            foreach (var link in uplink.MloLinks ?? [])
                if (!string.IsNullOrWhiteSpace(link.Name)) _uplinkNames.Add(link.Name);
            return;
        }
        if (uplink.PortIdx is not > 0) return;
        _uplinkPorts.Add(uplink.PortIdx.Value);
        foreach (var port in device.PortTable ?? [])
            if (port.AggregatedBy == uplink.PortIdx) _uplinkPorts.Add(port.PortIdx);
    }

    /// <summary>
    /// True for the interface an access point reaches the network through, a mesh station included. A mesh uplink's
    /// category is Mesh, so this is what puts it under Uplink too. Never its VLAN sub-interfaces.
    /// </summary>
    public bool IsUplink(string ifName) => _uplinkNames.Contains(ifName);

    /// <summary>True for a mesh station this access point is uplinked over: one per link of an MLO backhaul.</summary>
    public bool IsMeshUplink(string ifName) => _meshUplink && IsUplink(ifName);

    /// <summary>
    /// The base MAC of the mesh child on this device's interface, or null. Null as well when several children share the
    /// interface: its counters are then no one link's.
    /// </summary>
    public string? MeshChildOf(string ifName) =>
        _meshChildren.GetValueOrDefault(ifName) is { Count: 1 } children ? children.First() : null;

    private void AddRadios(UniFiDeviceResponse device)
    {
        foreach (var child in device.DownlinkTable ?? [])
        {
            // Never child.Mac: on a mesh link it is the station's own address, which is no device's.
            if ((child.SerialNo ?? child.MldMac) is not { Length: > 0 } mac || string.IsNullOrEmpty(child.Name)) continue;
            if (!_meshChildren.TryGetValue(child.Name, out var children))
                _meshChildren[child.Name] = children = new(StringComparer.OrdinalIgnoreCase);
            children.Add(mac);
        }
        foreach (var radio in device.RadioTable ?? [])
            AddBand(radio.Name, radio.Radio);
        foreach (var vap in device.VapTable ?? [])
        {
            if (string.IsNullOrEmpty(vap.Name)) continue;
            // A MediaTek AP names its mesh VAP like any other (rai3); only its SSID says what it is.
            if (vap.Essid?.StartsWith("vwire-", StringComparison.OrdinalIgnoreCase) == true) _meshVaps.Add(vap.Name);
            AddBand(vap.Name, vap.Radio);
        }
    }

    /// <summary>True for an interface every access point has and none uses, which its port table leaves out.</summary>
    public static bool IsStub(string ifName) => Stub.IsMatch(ifName);

    /// <summary>
    /// The interface's category, or null. <paramref name="portNumber"/> is its physical port, or its parent port for a
    /// VLAN sub-interface.
    /// </summary>
    public string? CategoryOf(string ifName, int? portNumber) => _type switch
    {
        "switch" => portNumber is int n ? _switchPorts.GetValueOrDefault(n) : null,
        "gateway" => GatewayCategory(ifName, portNumber),
        "ap" => ApCategory(ifName, portNumber),
        _ => null,
    };

    private static string? SwitchCategory(SwitchPort port, IReadOnlyDictionary<string, UniFiPortProfile>? profiles)
    {
        var profile = !string.IsNullOrEmpty(port.PortConfId) ? profiles?.GetValueOrDefault(port.PortConfId) : null;
        var settings = VlanAnalysisHelper.GetEffectiveVlanSettings(port, null, profile);
        // A disabled port is neither, and a port with no mode reported is not guessed at.
        if (string.IsNullOrEmpty(settings.Forward) || settings.Forward.Equals("disabled", StringComparison.OrdinalIgnoreCase))
            return null;
        return VlanAnalysisHelper.AllowsTaggedVlans(settings.Forward, settings.TaggedVlanMgmt) ? Trunk : Access;
    }

    private string? GatewayCategory(string ifName, int? portNumber)
    {
        if (Stub.IsMatch(ifName)) return null;
        if (WanName.IsMatch(ifName) || _wanNames.Contains(ifName) || _wanNames.Contains(BaseOf(ifName))
            || (portNumber is int n && _wanPorts.Contains(n)))
            return Wan;
        var name = BaseOf(ifName);
        if (portNumber == null && (IsMesh(name) || WifiName.IsMatch(name) || _bandByName.ContainsKey(name)))
            return WifiCategory(name);
        // A numbered port is a socket on the box, whatever its name says.
        return portNumber == null && VpnName.IsMatch(ifName) ? Vpn : Lan;
    }

    private string? ApCategory(string ifName, int? portNumber)
    {
        var name = BaseOf(ifName);
        if (IsMesh(name)) return Mesh;
        if (portNumber != null || WiredUplink.IsMatch(name)) return IsWiredUplink(name, portNumber) ? Uplink : Lan;
        return WifiCategory(name);
    }

    // Some access points have switch ports, and a meshed one has every wired port free. With no uplink reported, any may be it.
    private bool IsWiredUplink(string name, int? portNumber)
    {
        if (_meshUplink) return false;
        if (_uplinkNames.Count == 0 && _uplinkPorts.Count == 0) return true;
        return _uplinkNames.Contains(name)
            || (portNumber is int n && _uplinkPorts.Contains(n))
            // A bond's members carry no port number of their own.
            || (portNumber == null && _uplinkNames.Any(u => u.StartsWith("bond", StringComparison.OrdinalIgnoreCase)));
    }

    private bool IsMesh(string name) => MeshName.IsMatch(name) || _meshVaps.Contains(name);

    /// <summary>Mesh or the radio's band; null for a Wi-Fi interface with no one band, such as an MLO link.</summary>
    private string? WifiCategory(string name)
    {
        if (IsMesh(name)) return Mesh;
        if (_bandByName.TryGetValue(name, out var band)) return band;
        // A VAP the console has not listed yet still names its radio: wifi1ap6 is on wifi1.
        var vap = VapOfRadio.Match(name);
        return vap.Success ? _bandByName.GetValueOrDefault(vap.Groups[1].Value) : null;
    }

    private void AddBand(string? name, string? radio)
    {
        if (!string.IsNullOrEmpty(name) && radio is ("ng" or "na" or "6e"))
            _bandByName[name] = RadioFormatHelper.FormatBand(radio);
    }

    private static string BaseOf(string ifName) => Suffix.Replace(ifName, "");
}
