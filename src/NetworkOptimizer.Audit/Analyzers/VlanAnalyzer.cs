using System.Text.Json;
using Microsoft.Extensions.Logging;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Audit.Services;
using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi.Models;
using static NetworkOptimizer.Core.Enums.DeviceTypeExtensions;

namespace NetworkOptimizer.Audit.Analyzers;

/// <summary>
/// Analyzes network/VLAN configuration and builds network topology map
/// </summary>
public class VlanAnalyzer
{
    private readonly ILogger<VlanAnalyzer> _logger;

    // Network classification patterns (case-insensitive)
    // Note: "device" removed from IoT - too generic, causes false positives with "Security Devices"
    private static readonly string[] IoTPatterns = { "iot", "smart", "automation", "zero trust" };
    // Media/entertainment patterns - semi-trusted, peers with IoT, accessible from Guest
    private static readonly string[] MediaPatterns = { "entertainment", "streaming", "theater", "theatre", "recreation", "living room", "a/v" };
    // Media patterns requiring word boundary matching (to avoid "Dave" matching "av", etc.)
    private static readonly string[] MediaWordBoundaryPatterns = { "media", "av", "tv" };
    private static readonly string[] SecurityPatterns = { "camera", "security", "nvr", "surveillance", "protect", "cctv" };
    // Patterns that require word boundary matching (to avoid false positives like "Hotspot" matching "not")
    private static readonly string[] SecurityWordBoundaryPatterns = { "not" }; // "NoT" = "Network of Things"
    private static readonly string[] ManagementPatterns = { "management", "mgmt", "admin", "infra" };
    // Management phrases checked after every other pattern, so "Guest Network Devices" stays Guest. Matched with "-" and "_" as spaces.
    private static readonly string[] ManagementPhrases = { "network device", "network equipment", "network gear" };
    private static readonly string[] GuestPatterns = { "guest", "visitor", "hotspot" };
    private static readonly string[] HomePatterns = { "home", "main", "primary", "personal", "family", "trusted", "private" };
    // Gaming networks - same trust level as Home, game consoles need UPnP and full network access
    private static readonly string[] GamingPatterns = { "gaming", "gamer", "games", "xbox", "playstation", "nintendo", "console", "lan party" };
    // Gaming patterns requiring word boundary matching (to avoid "GameChanger" matching "game")
    private static readonly string[] GamingWordBoundaryPatterns = { "game" };
    private static readonly string[] CorporatePatterns = { "corporate", "office", "business", "enterprise", "warehouse" };
    // Word boundary patterns for Corporate (to avoid "network" matching "work")
    private static readonly string[] CorporateWordBoundaryPatterns = { "work", "biz", "branch", "shop", "staff", "employee", "hq", "store" };
    private static readonly string[] PrinterPatterns = { "print" };
    // DMZ patterns - fallback name-based detection (zone-based is primary)
    private static readonly string[] DmzPatterns = { "dmz" };
    private static readonly string[] ServerPatterns = { "server", "datacenter", "data center", "hypervisor", "hosting" };
    // Server patterns requiring word boundary matching (to avoid "domain controller" matching "domain" in other contexts)
    private static readonly string[] ServerWordBoundaryPatterns = { "compute", "data", "domain", "vm", "lab", "services", "controllers", "rack", "cluster", "backend", "virtual" };

    public VlanAnalyzer(ILogger<VlanAnalyzer> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Extract network map from UniFi device JSON data
    /// </summary>
    public List<NetworkInfo> ExtractNetworks(JsonElement deviceData, FirewallZoneLookup? zoneLookup = null)
    {
        var networks = new List<NetworkInfo>();

        foreach (var device in deviceData.UnwrapDataArray())
        {
            var deviceType = device.GetStringOrNull("type");
            if (deviceType == null)
                continue;
            var isGateway = NetworkOptimizer.UniFi.UniFiProductDatabase.ClassifyDeviceType(
                deviceType, device.GetStringOrNull("model"), device.GetStringOrNull("shortname"),
                device.GetStringOrNull("device_mode_override")).IsGateway();

            var networkTableItems = device.GetArrayOrEmpty("network_table").ToList();
            if (networkTableItems.Count == 0)
            {
                if (!isGateway)
                    continue;
            }

            _logger.LogInformation("Found network_table on {DeviceType} device", deviceType);

            foreach (var network in networkTableItems)
            {
                var networkInfo = ParseNetwork(network, zoneLookup);
                // A gateway can list a network more than once while it provisions it.
                if (networkInfo != null && !networks.Any(n => string.Equals(n.Id, networkInfo.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    networks.Add(networkInfo);
                    _logger.LogDebug("Discovered network: {Name} (VLAN {VlanId}, DHCP: {DhcpEnabled})",
                        networkInfo.Name, networkInfo.VlanId, networkInfo.DhcpEnabled);
                }
            }

            // Found network table, no need to check other devices
            if (networks.Any())
                break;
        }

        DesignateVlan1(networks);

        return networks;
    }

    /// <summary>
    /// Settle every network's purpose, in one order for the audit and Change Control: a purpose set in Network
    /// Reference, then the name, then where the switches and APs are, then VLAN 1.
    /// </summary>
    public void ResolvePurposes(List<NetworkInfo> networks, Dictionary<string, string>? overrides, JsonElement deviceData)
    {
        DesignateVlan1(networks);
        ApplyPurposeOverrides(networks, overrides);
        AssignManagementByDeviceLocation(networks, deviceData);
    }

    /// <summary>
    /// If no Management network was found, designate an unclassified VLAN 1 as Management: enterprise networks
    /// typically use VLAN 1 as the native/management VLAN.
    /// </summary>
    private void DesignateVlan1(List<NetworkInfo> networks)
    {
        if (!networks.Any(n => n.Purpose == NetworkPurpose.Management))
        {
            var vlan1Network = networks.FirstOrDefault(n => n.VlanId == 1);
            if (vlan1Network != null && vlan1Network.Purpose == NetworkPurpose.Unknown)
            {
                _logger.LogInformation("No Management network found - designating VLAN 1 '{Name}' as Management", vlan1Network.Name);
                // NetworkInfo is immutable, so we need to replace it
                var index = networks.IndexOf(vlan1Network);
                networks[index] = vlan1Network.WithPurpose(NetworkPurpose.Management, vlan1Network.HasPurposeOverride);
            }
        }
    }

    /// <summary>
    /// Apply user purpose overrides to a list of networks.
    /// Rebuilds NetworkInfo objects (since Purpose is init-only) and sets HasPurposeOverride = true.
    /// </summary>
    public void ApplyPurposeOverrides(List<NetworkInfo> networks, Dictionary<string, string>? overrides)
    {
        if (overrides is not { Count: > 0 })
            return;

        for (var i = 0; i < networks.Count; i++)
        {
            var network = networks[i];
            if (overrides.TryGetValue(network.Id, out var purposeStr) &&
                Enum.TryParse<NetworkPurpose>(purposeStr, ignoreCase: true, out var purpose))
            {
                var oldPurpose = network.Purpose;
                networks[i] = network.WithPurpose(purpose, hasPurposeOverride: true);
                if (oldPurpose != purpose)
                {
                    _logger.LogInformation("Applied user override: Network '{Name}' ({Id}) purpose changed from {OldPurpose} to {NewPurpose}",
                        network.Name, network.Id, oldPurpose, purpose);
                }
            }
        }
    }

    /// <summary>
    /// With no network known as Management, by its name or a set purpose, class the unfamiliar-named one that
    /// holds the most switches and APs as Management. Called through <see cref="ResolvePurposes"/>.
    /// </summary>
    public void AssignManagementByDeviceLocation(List<NetworkInfo> networks, JsonElement deviceData)
    {
        if (networks.Any(n => n.Enabled && n.Purpose == NetworkPurpose.Management && !IsVlan1Guess(n)))
            return;

        // VLAN 1 breaks a tie. With no device location known, the VLAN 1 guess stands.
        var home = SwitchAndApNetworks(deviceData, networks)
            .GroupBy(n => n.Id)
            .OrderByDescending(g => g.Count())
            .ThenByDescending(g => g.First().VlanId == 1)
            .ThenBy(g => g.First().VlanId)
            .FirstOrDefault()?.First();
        if (home == null)
            return;

        // A familiar name wins on purpose: every switch on a flat "Default" LAN does not make it a Management network.
        // An isolated network's purpose is inferred from its flags alone, so its devices outweigh that.
        var isManagement = !home.HasPurposeOverride && IsUnfamiliarName(home.Name)
            && home.Purpose is NetworkPurpose.Unknown or NetworkPurpose.Management or NetworkPurpose.IoT or NetworkPurpose.Security;

        for (var i = 0; i < networks.Count; i++)
        {
            var network = networks[i];
            if (isManagement && network.Id == home.Id)
            {
                networks[i] = network.WithPurpose(NetworkPurpose.Management, hasPurposeOverride: false);
                _logger.LogInformation("Network '{Name}' (VLAN {VlanId}) holds the most switches and APs - classifying as Management",
                    network.Name, network.VlanId);
            }
            else if (IsVlan1Guess(network))
            {
                networks[i] = network.WithPurpose(NetworkPurpose.Unknown, hasPurposeOverride: false);
                _logger.LogInformation("VLAN 1 '{Name}' does not hold the most switches and APs - not classifying as Management", network.Name);
            }
        }
    }

    /// <summary>
    /// Whether the audit worked out that a network is Management, with no recognized name or set purpose to say so.
    /// It can also be the site's main network, so its findings must not steer someone into cutting it off.
    /// Isolated or with its internet turned off it is not one, and counts as a Management network like any other.
    /// </summary>
    public static bool IsInferredManagement(NetworkInfo network) =>
        network.Purpose == NetworkPurpose.Management && !network.HasPurposeOverride && !IsManagementNetwork(network.Name)
        && !network.NetworkIsolationEnabled && !network.InternetAccessTurnedOff;

    /// <summary>Metadata key set on a finding about a network <see cref="IsInferredManagement"/> matches.</summary>
    public const string InferredPurposeKey = "purpose_inferred";

    private static string MainNetworkWarning(NetworkInfo network) =>
        $"If your personal devices use {network.Name} too, don't isolate it or turn off its internet. Create a Management network for your switches and APs instead. ";

    private static Dictionary<string, object> TagInferred(Dictionary<string, object> metadata, bool inferred)
    {
        if (inferred) metadata[InferredPurposeKey] = true;
        return metadata;
    }

    /// <summary>Whether a network is classed as Management only for being VLAN 1 with an unfamiliar name.</summary>
    private bool IsVlan1Guess(NetworkInfo network) =>
        network.VlanId == 1 && network.Purpose == NetworkPurpose.Management && !network.HasPurposeOverride && IsUnfamiliarName(network.Name);

    /// <summary>Whether no name pattern matches, so nothing about the name says what the network is for.</summary>
    private bool IsUnfamiliarName(string name) => ClassifyNetwork(name) == NetworkPurpose.Unknown;

    /// <summary>The enabled network each switch and AP has its address on, one entry per device.</summary>
    private IEnumerable<NetworkInfo> SwitchAndApNetworks(JsonElement deviceData, List<NetworkInfo> networks)
    {
        var enabled = networks.Where(n => n.Enabled).ToList();
        return deviceData.UnwrapDataArray()
            .Where(IsSwitchOrAccessPoint)
            .Select(d => d.GetStringOrNull("ip") is { Length: > 0 } ip ? FindNetworkByIp(ip, enabled) : null)
            .OfType<NetworkInfo>();
    }

    /// <summary>
    /// Build a NetworkInfo from a UniFiNetworkConfig (rest/networkconf).
    /// Used to supplement gateway network_table with switch-routed networks.
    /// </summary>
    public NetworkInfo NetworkInfoFromConfig(UniFiNetworkConfig nc, FirewallZoneLookup? zoneLookup = null)
    {
        var vlanId = nc.Vlan ?? 1;
        var isGuest = string.Equals(nc.Purpose, "guest", StringComparison.OrdinalIgnoreCase);
        var purpose = ClassifyNetwork(nc.Name, nc.Purpose, vlanId,
            nc.DhcpdEnabled, nc.NetworkIsolationEnabled, nc.InternetAccessEnabled,
            nc.FirewallZoneId, zoneLookup);

        List<string>? dnsServers = null;
        if (nc.DhcpdDnsEnabled)
        {
            dnsServers = new List<string>();
            if (!string.IsNullOrEmpty(nc.DhcpdDns1)) dnsServers.Add(nc.DhcpdDns1);
            if (!string.IsNullOrEmpty(nc.DhcpdDns2)) dnsServers.Add(nc.DhcpdDns2);
            if (!string.IsNullOrEmpty(nc.DhcpdDns3)) dnsServers.Add(nc.DhcpdDns3);
            if (!string.IsNullOrEmpty(nc.DhcpdDns4)) dnsServers.Add(nc.DhcpdDns4);
            if (dnsServers.Count == 0) dnsServers = null;
        }

        var hasIpv6 = IsIpv6InterfaceEnabled(nc.Ipv6InterfaceType);

        return new NetworkInfo
        {
            Id = nc.Id,
            Name = nc.Name ?? "Unknown",
            VlanId = vlanId,
            Purpose = purpose,
            Subnet = NormalizeSubnet(nc.IpSubnet),
            Gateway = ExtractGatewayFromSubnet(nc.IpSubnet),
            DnsServers = dnsServers,
            DhcpEnabled = nc.DhcpdEnabled,
            NetworkIsolationEnabled = nc.NetworkIsolationEnabled,
            InternetAccessEnabled = nc.InternetAccessEnabled,
            InternetAccessTurnedOff = !nc.InternetAccessEnabled,
            IsUniFiGuestNetwork = isGuest,
            FirewallZoneId = nc.FirewallZoneId,
            NetworkGroup = nc.Networkgroup,
            UpnpLanEnabled = nc.UpnpLanEnabled,
            Enabled = nc.Enabled,
            HasIpv6 = hasIpv6,
            Ipv6Subnets = NormalizeIpv6Prefixes([nc.Ipv6Subnet]),
            Ipv6GatewayAddresses = ExtractIpv6GatewayAddresses([nc.Ipv6Subnet]),
            Ipv6DnsServers = SelectIpv6DnsServers(hasIpv6, nc.Dhcpdv6DnsAuto,
                [nc.Dhcpdv6Dns1, nc.Dhcpdv6Dns2, nc.Dhcpdv6Dns3, nc.Dhcpdv6Dns4])
        };
    }

    /// <summary>
    /// The custom IPv6 DNS servers a network hands out, or null when it hands out the gateway.
    /// An absent dhcpdv6_dns_auto means auto, and IPv6 off means no IPv6 DNS is handed out at all.
    /// Only IPv6 literals are kept, so nothing here reaches an IPv4 consumer.
    /// </summary>
    internal static List<string>? SelectIpv6DnsServers(bool hasIpv6, bool? dnsAuto, IEnumerable<string?> servers)
    {
        if (!hasIpv6 || dnsAuto != false)
            return null;

        var result = servers
            .Where(s => System.Net.IPAddress.TryParse(s?.Trim(), out var ip) &&
                ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            .Select(s => s!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return result.Count > 0 ? result : null;
    }

    /// <summary>
    /// Whether an ipv6_interface_type value turns IPv6 on for the network ("static", "pd", ...).
    /// </summary>
    internal static bool IsIpv6InterfaceEnabled(string? ipv6InterfaceType) =>
        !string.IsNullOrEmpty(ipv6InterfaceType) &&
        !ipv6InterfaceType.Equals("none", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Normalize gateway-form IPv6 prefixes ("2001:db8:1::1/64") to network form ("2001:db8:1::/64"),
    /// dropping blanks and anything that is not an IPv6 CIDR. Returns null when none remain.
    /// </summary>
    internal static List<string>? NormalizeIpv6Prefixes(IEnumerable<string?> prefixes)
    {
        var result = new List<string>();
        foreach (var prefix in prefixes)
        {
            if (string.IsNullOrWhiteSpace(prefix))
                continue;

            var parts = prefix.Trim().Split('/');
            if (parts.Length != 2 || !int.TryParse(parts[1], out var length) || length is < 0 or > 128 ||
                !System.Net.IPAddress.TryParse(parts[0], out var address) ||
                address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                continue;

            var bytes = address.GetAddressBytes();
            for (var bit = length; bit < 128; bit++)
                bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));

            var normalized = $"{new System.Net.IPAddress(bytes)}/{length}";
            if (!result.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                result.Add(normalized);
        }

        return result.Count > 0 ? result : null;
    }

    /// <summary>
    /// The gateway addresses in gateway-form IPv6 prefixes ("2001:db8:1::1/64" gives "2001:db8:1::1"),
    /// plus its link-local address when the gateway's network_table reports one. A prefix written in
    /// network form names no gateway and is skipped. Returns null when none remain.
    /// </summary>
    internal static List<string>? ExtractIpv6GatewayAddresses(IEnumerable<string?> prefixes, string? linkLocal = null)
    {
        var result = new List<string>();
        if (System.Net.IPAddress.TryParse(linkLocal?.Trim(), out var ll) && ll.IsIPv6LinkLocal)
            result.Add(ll.ToString());

        foreach (var prefix in prefixes)
        {
            var parts = prefix?.Trim().Split('/');
            if (parts is not { Length: 2 } || !int.TryParse(parts[1], out var length) || length is < 0 or > 128 ||
                !System.Net.IPAddress.TryParse(parts[0], out var address) ||
                address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                continue;

            var bytes = address.GetAddressBytes();
            var hasHostBits = false;
            for (var bit = length; bit < 128 && !hasHostBits; bit++)
                hasHostBits = (bytes[bit / 8] & (0x80 >> (bit % 8))) != 0;

            var gateway = address.ToString();
            if (hasHostBits && !result.Contains(gateway, StringComparer.OrdinalIgnoreCase))
                result.Add(gateway);
        }

        return result.Count > 0 ? result : null;
    }

    private static string? ExtractGatewayFromSubnet(string? ipSubnet)
    {
        if (string.IsNullOrEmpty(ipSubnet))
            return null;
        var slashIndex = ipSubnet.IndexOf('/');
        return slashIndex > 0 ? ipSubnet[..slashIndex] : null;
    }

    /// <summary>
    /// A network_table entry for a WAN: purpose "wan", a WAN network group ("WAN", "WAN3"), or a WAN type.
    /// </summary>
    [VendorSpecific("UniFi", "network_table WAN markers; the UDR 5G Max's cellular WAN shape is inferred (#1384)")]
    internal static bool IsWanEntry(JsonElement network)
    {
        if (string.Equals(network.GetStringOrNull("purpose"), "wan", StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var key in new[] { "networkgroup", "wan_networkgroup" })
        {
            if (network.GetStringOrNull(key)?.StartsWith("WAN", StringComparison.OrdinalIgnoreCase) == true)
                return true;
        }
        return !string.IsNullOrEmpty(network.GetStringOrNull("wan_type"));
    }

    /// <summary>
    /// Parse a single network from JSON
    /// </summary>
    private NetworkInfo? ParseNetwork(JsonElement network, FirewallZoneLookup? zoneLookup = null)
    {
        var networkId = network.GetStringFromAny("_id", "network_id");
        if (string.IsNullOrEmpty(networkId))
            return null;

        // Skip system/infrastructure networks (e.g., "Inter-VLAN routing" for L3 switching)
        var attrHiddenId = network.GetStringOrNull("attr_hidden_id");
        if (string.Equals(attrHiddenId, "ROUTE", StringComparison.OrdinalIgnoreCase))
        {
            var sysName = network.GetStringOrDefault("name", "Unknown");
            _logger.LogDebug("Skipping system network '{Name}' (attr_hidden_id=ROUTE)", sysName);
            return null;
        }

        // Skip a WAN. The table lists LAN networks, but a UDR 5G Max lists its built-in cellular WAN too,
        // which then read as a VLAN 1 network with no subnet. Any one WAN marker is enough.
        if (IsWanEntry(network))
        {
            _logger.LogDebug("Skipping WAN '{Name}' in network_table", network.GetStringOrDefault("name", "Unknown"));
            return null;
        }

        var name = network.GetStringOrDefault("name", "Unknown");
        var vlanId = network.GetIntOrDefault("vlan", network.GetIntOrDefault("vlan_id", 1));
        var purposeStr = network.GetStringOrNull("purpose");
        var dhcpEnabled = network.GetBoolOrDefault("dhcpd_enabled");
        var networkIsolationEnabled = network.GetBoolOrDefault("network_isolation_enabled");
        var internetAccessEnabled = network.GetBoolOrDefault("internet_access_enabled");
        var upnpLanEnabled = network.GetBoolOrDefault("upnp_lan_enabled");
        var networkEnabled = network.GetBoolOrDefault("enabled", true); // Defaults to true if not specified
        var firewallZoneId = network.GetStringOrNull("firewall_zone_id");
        // Network group: "LAN" for internal networks, "WAN"/"WAN2" for external
        var networkGroup = network.GetStringFromAny("networkgroup", "wan_networkgroup");

        // Check if this is an official UniFi Guest network (has implicit isolation at switch/AP level)
        var isUniFiGuestNetwork = purposeStr?.Equals("guest", StringComparison.OrdinalIgnoreCase) == true
            || network.GetBoolOrDefault("is_guest");

        var purpose = ClassifyNetwork(name, purposeStr, vlanId, dhcpEnabled, networkIsolationEnabled, internetAccessEnabled, firewallZoneId, zoneLookup);

        _logger.LogDebug("Network '{Name}' classified as: {Purpose}, DHCP: {DhcpEnabled}, Isolated: {Isolated}, Internet: {Internet}, UniFiGuest: {UniFiGuest}, ZoneId: {ZoneId}",
            name, purpose, dhcpEnabled, networkIsolationEnabled, internetAccessEnabled, isUniFiGuestNetwork, firewallZoneId);

        var rawSubnet = network.GetStringOrNull("ip_subnet");

        // Gateway IP can come from explicit field or be extracted from ip_subnet
        // UniFi stores ip_subnet as "192.168.1.1/24" where the IP is the gateway
        var gateway = network.GetStringFromAny("gateway_ip", "dhcpd_gateway");
        if (string.IsNullOrEmpty(gateway) && !string.IsNullOrEmpty(rawSubnet))
        {
            // Extract gateway IP from ip_subnet (the IP before the /)
            var slashIndex = rawSubnet.IndexOf('/');
            if (slashIndex > 0)
            {
                gateway = rawSubnet[..slashIndex];
                _logger.LogDebug("Extracted gateway {Gateway} from ip_subnet for network '{Name}'", gateway, name);
            }
        }

        // DNS servers are in separate fields: dhcpd_dns_1, dhcpd_dns_2, dhcpd_dns_3, dhcpd_dns_4
        var dnsServers = ExtractDnsServers(network);
        if (dnsServers.Count > 0)
        {
            _logger.LogDebug("Network '{Name}' has DNS servers: {DnsServers}", name, string.Join(", ", dnsServers));
        }

        // Static prefixes arrive as ipv6_subnet; a delegated prefix only as the gateway's ipv6_subnets array.
        var hasIpv6 = IsIpv6InterfaceEnabled(network.GetStringOrNull("ipv6_interface_type"));
        var rawIpv6Prefixes = new List<string?> { network.GetStringOrNull("ipv6_subnet") };
        if (network.TryGetProperty("ipv6_subnets", out var ipv6Subnets) && ipv6Subnets.ValueKind == JsonValueKind.Array)
        {
            rawIpv6Prefixes.AddRange(ipv6Subnets.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()));
        }

        return new NetworkInfo
        {
            Id = networkId,
            Name = name,
            VlanId = vlanId,
            Purpose = purpose,
            Subnet = NormalizeSubnet(rawSubnet),
            Gateway = gateway,
            DnsServers = dnsServers.Count > 0 ? dnsServers : null,
            DhcpEnabled = dhcpEnabled,
            NetworkIsolationEnabled = networkIsolationEnabled,
            InternetAccessEnabled = internetAccessEnabled,
            InternetAccessTurnedOff = !network.GetBoolOrDefault("internet_access_enabled", true),
            IsUniFiGuestNetwork = isUniFiGuestNetwork,
            FirewallZoneId = firewallZoneId,
            NetworkGroup = networkGroup,
            UpnpLanEnabled = upnpLanEnabled,
            Enabled = networkEnabled,
            HasIpv6 = hasIpv6,
            Ipv6Subnets = NormalizeIpv6Prefixes(rawIpv6Prefixes),
            Ipv6GatewayAddresses = ExtractIpv6GatewayAddresses(rawIpv6Prefixes,
                network.GetStringOrNull("ipv6_link_local_address")),
            Ipv6DnsServers = SelectIpv6DnsServers(hasIpv6,
                network.GetBoolOrDefault("dhcpdv6_dns_auto", true),
                Enumerable.Range(1, 4).Select(i => network.GetStringOrNull($"dhcpdv6_dns_{i}")))
        };
    }

    /// <summary>
    /// Extract DNS servers from network config.
    /// UniFi stores these in separate fields: dhcpd_dns_1, dhcpd_dns_2, dhcpd_dns_3, dhcpd_dns_4
    /// Only returns DNS servers if dhcpd_dns_enabled is true (custom DNS configured).
    /// When dhcpd_dns_enabled is false, the network uses gateway DNS and these fields are ignored.
    /// </summary>
    private static List<string> ExtractDnsServers(JsonElement network)
    {
        var dnsServers = new List<string>();

        // Check if custom DNS is enabled - if not, network uses gateway DNS
        if (!network.GetBoolOrDefault("dhcpd_dns_enabled", false))
        {
            return dnsServers;
        }

        for (int i = 1; i <= 4; i++)
        {
            var dns = network.GetStringOrNull($"dhcpd_dns_{i}");
            if (!string.IsNullOrEmpty(dns))
            {
                dnsServers.Add(dns);
            }
        }

        return dnsServers;
    }

    /// <summary>
    /// Normalize subnet to use the network address instead of a host address.
    /// Converts "192.168.1.1/24" to "192.168.1.0/24"
    /// </summary>
    private static string? NormalizeSubnet(string? subnet)
    {
        if (string.IsNullOrEmpty(subnet))
            return null;

        var parts = subnet.Split('/');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var cidr))
            return subnet;

        var ipParts = parts[0].Split('.');
        if (ipParts.Length != 4)
            return subnet;

        // Parse IP octets
        if (!ipParts.All(p => byte.TryParse(p, out _)))
            return subnet;

        var octets = ipParts.Select(byte.Parse).ToArray();

        // Calculate network address based on CIDR
        // For /24 we zero the last octet, for /16 we zero last 2, etc.
        var hostBits = 32 - cidr;
        var mask = hostBits >= 32 ? 0u : ~((1u << hostBits) - 1);

        var ip = ((uint)octets[0] << 24) | ((uint)octets[1] << 16) | ((uint)octets[2] << 8) | octets[3];
        var network = ip & mask;

        var networkOctets = new[]
        {
            (byte)((network >> 24) & 0xFF),
            (byte)((network >> 16) & 0xFF),
            (byte)((network >> 8) & 0xFF),
            (byte)(network & 0xFF)
        };

        return $"{networkOctets[0]}.{networkOctets[1]}.{networkOctets[2]}.{networkOctets[3]}/{cidr}";
    }

    /// <summary>
    /// Classify a network based on its firewall zone, name, purpose, and UniFi configuration flags.
    /// Priority: 1) Firewall zone (authoritative), 2) UniFi purpose field, 3) Name patterns, 4) Flag-based adjustments.
    /// </summary>
    public NetworkPurpose ClassifyNetwork(string networkName, string? purpose = null, int? vlanId = null,
        bool? dhcpEnabled = null, bool? networkIsolationEnabled = null, bool? internetAccessEnabled = null,
        string? firewallZoneId = null, FirewallZoneLookup? zoneLookup = null)
    {
        // Step 0: Zone-based classification (authoritative - highest priority)
        if (zoneLookup?.HasZoneData == true && !string.IsNullOrEmpty(firewallZoneId))
        {
            if (zoneLookup.IsDmzZone(firewallZoneId))
            {
                _logger.LogDebug("Network '{NetworkName}' classified as DMZ based on firewall zone", networkName);
                return NetworkPurpose.Dmz;
            }
            if (zoneLookup.IsHotspotZone(firewallZoneId))
            {
                _logger.LogDebug("Network '{NetworkName}' classified as Guest based on Hotspot firewall zone", networkName);
                return NetworkPurpose.Guest;
            }
        }

        // Check explicit UniFi "guest" purpose (UniFi marks guest networks specially)
        if (!string.IsNullOrEmpty(purpose) && purpose.Equals("guest", StringComparison.OrdinalIgnoreCase))
        {
            return NetworkPurpose.Guest;
        }

        // Step 1: Name-based classification
        // Order matters: more specific patterns first
        NetworkPurpose nameBasedPurpose;

        // Security first to avoid false positives with "Security Devices" matching IoT
        if (SecurityPatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase)))
            nameBasedPurpose = NetworkPurpose.Security;
        // Word-boundary patterns for Security (e.g., "NoT" should not match "Hotspot")
        else if (SecurityWordBoundaryPatterns.Any(p => ContainsWord(networkName, p)))
            nameBasedPurpose = NetworkPurpose.Security;
        // DMZ networks - isolated zone with internet but restricted LAN access
        else if (DmzPatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase)))
            nameBasedPurpose = NetworkPurpose.Dmz;
        // Printer networks before IoT (more specific)
        else if (PrinterPatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase)))
            nameBasedPurpose = NetworkPurpose.Printer;
        // Media/entertainment networks (semi-trusted, peers with IoT)
        else if (MediaPatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase)))
            nameBasedPurpose = NetworkPurpose.Media;
        // Word-boundary patterns for Media (e.g., "Media Room" but not "Dave")
        else if (MediaWordBoundaryPatterns.Any(p => ContainsWord(networkName, p)))
            nameBasedPurpose = NetworkPurpose.Media;
        else if (IoTPatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase)))
            nameBasedPurpose = NetworkPurpose.IoT;
        else if (ManagementPatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase)))
            nameBasedPurpose = NetworkPurpose.Management;
        else if (ServerPatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase)))
            nameBasedPurpose = NetworkPurpose.Server;
        // Word-boundary patterns for Server (e.g., "VM VLAN" but not "ViewModel")
        else if (ServerWordBoundaryPatterns.Any(p => ContainsWord(networkName, p)))
            nameBasedPurpose = NetworkPurpose.Server;
        else if (GuestPatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase)))
            nameBasedPurpose = NetworkPurpose.Guest;
        else if (CorporatePatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase)))
            nameBasedPurpose = NetworkPurpose.Corporate;
        // Word-boundary patterns for Corporate (e.g., "Work Devices" but not "Network")
        else if (CorporateWordBoundaryPatterns.Any(p => ContainsWord(networkName, p)))
            nameBasedPurpose = NetworkPurpose.Corporate;
        else if (HomePatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase)))
            nameBasedPurpose = NetworkPurpose.Home;
        // Gaming networks - same trust level as Home
        else if (GamingPatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase)))
            nameBasedPurpose = NetworkPurpose.Gaming;
        // Word-boundary patterns for Gaming (e.g., "Game Room" but not "GameChanger")
        else if (GamingWordBoundaryPatterns.Any(p => ContainsWord(networkName, p)))
            nameBasedPurpose = NetworkPurpose.Gaming;
        else if (HasManagementPhrase(networkName))
            nameBasedPurpose = NetworkPurpose.Management;
        // Fallback: if name starts with "default" or "main", or is exactly "lan", treat as Home
        else if (networkName.StartsWith("default", StringComparison.OrdinalIgnoreCase) ||
                 networkName.StartsWith("main", StringComparison.OrdinalIgnoreCase) ||
                 networkName.Equals("lan", StringComparison.OrdinalIgnoreCase))
            nameBasedPurpose = NetworkPurpose.Home;
        // For VLAN 1 (native) that doesn't match home/corporate patterns, assume Management
        else if (vlanId == 1)
            nameBasedPurpose = NetworkPurpose.Management;
        else
            nameBasedPurpose = NetworkPurpose.Unknown;

        // Step 2: Flag-based adjustments
        // Use UniFi's isolation and internet access flags to refine classification

        // Home/Corporate/Gaming networks should have internet access
        // If they don't, the name-based classification is likely wrong
        if (nameBasedPurpose is NetworkPurpose.Home or NetworkPurpose.Corporate or NetworkPurpose.Gaming)
        {
            if (internetAccessEnabled == false)
            {
                // Network named like Home/Corporate but has no internet - suspicious
                if (networkIsolationEnabled == true)
                {
                    // VLAN 1 is special - it's UniFi's default/native VLAN used for device adoption
                    if (vlanId == 1)
                    {
                        _logger.LogDebug("Network '{NetworkName}' on VLAN 1 has unusual flags - classifying as Management (UniFi default VLAN)",
                            networkName);
                        return NetworkPurpose.Management;
                    }

                    // Non-VLAN-1: Isolated + no internet = likely a security/camera VLAN
                    _logger.LogDebug("Network '{NetworkName}' matches Home/Corporate pattern but has no internet and is isolated - reclassifying as Security",
                        networkName);
                    return NetworkPurpose.Security;
                }
                else
                {
                    // No internet but not isolated - unusual config, can't determine
                    _logger.LogDebug("Network '{NetworkName}' matches Home/Corporate pattern but has no internet - reclassifying as Unknown",
                        networkName);
                    return NetworkPurpose.Unknown;
                }
            }
        }

        // For Unknown networks, use flags to infer purpose
        if (nameBasedPurpose == NetworkPurpose.Unknown)
        {
            if (networkIsolationEnabled == true)
            {
                if (internetAccessEnabled == false)
                {
                    // Isolated + no internet = likely security/camera VLAN
                    _logger.LogDebug("Network '{NetworkName}' is isolated with no internet - classifying as Security",
                        networkName);
                    return NetworkPurpose.Security;
                }
                else if (internetAccessEnabled == true)
                {
                    // Isolated + internet = likely IoT (needs internet for updates/cloud)
                    _logger.LogDebug("Network '{NetworkName}' is isolated with internet access - classifying as IoT",
                        networkName);
                    return NetworkPurpose.IoT;
                }
            }

            // Log unclassified networks for debugging and pattern improvement
            _logger.LogDebug("Network '{NetworkName}' (VLAN {VlanId}) could not be classified - consider adding a matching pattern",
                networkName, vlanId);
        }

        // Log when isolation confirms secure VLAN classification (positive indicator)
        if (nameBasedPurpose is NetworkPurpose.Security or NetworkPurpose.IoT or NetworkPurpose.Media or NetworkPurpose.Management)
        {
            if (networkIsolationEnabled == true)
            {
                _logger.LogDebug("Network '{NetworkName}' isolation setting confirms {Purpose} classification",
                    networkName, nameBasedPurpose);
            }
        }

        return nameBasedPurpose;
    }

    /// <summary>
    /// Check if a string contains a word with word boundaries (not as a substring).
    /// For example, "NoT" matches "NoT Network" but not "Hotspot".
    /// </summary>
    private static bool ContainsWord(string text, string word)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(word))
            return false;

        var textLower = text.ToLowerInvariant();
        var wordLower = word.ToLowerInvariant();
        var index = textLower.IndexOf(wordLower);

        while (index >= 0)
        {
            // Check if character before is a word boundary (start of string or non-letter)
            var beforeOk = index == 0 || !char.IsLetter(textLower[index - 1]);
            // Check if character after is a word boundary (end of string or non-letter)
            var afterIndex = index + wordLower.Length;
            var afterOk = afterIndex >= textLower.Length || !char.IsLetter(textLower[afterIndex]);

            if (beforeOk && afterOk)
                return true;

            // Look for next occurrence
            index = textLower.IndexOf(wordLower, index + 1);
        }

        return false;
    }

    /// <summary>
    /// Check if a network name suggests IoT usage
    /// </summary>
    public bool IsIoTNetwork(string? networkName)
    {
        if (string.IsNullOrEmpty(networkName))
            return false;

        return IoTPatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Check if a network name suggests media/entertainment usage
    /// </summary>
    public bool IsMediaNetwork(string? networkName)
    {
        if (string.IsNullOrEmpty(networkName))
            return false;

        return MediaPatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase))
            || MediaWordBoundaryPatterns.Any(p => ContainsWord(networkName, p));
    }

    /// <summary>
    /// Check if a network name suggests home usage
    /// </summary>
    public bool IsHomeNetwork(string? networkName)
    {
        if (string.IsNullOrEmpty(networkName))
            return false;

        return HomePatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Check if a network name suggests gaming usage
    /// </summary>
    public bool IsGamingNetwork(string? networkName)
    {
        if (string.IsNullOrEmpty(networkName))
            return false;

        return GamingPatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase))
            || GamingWordBoundaryPatterns.Any(p => ContainsWord(networkName, p));
    }

    /// <summary>
    /// Check if a network name suggests security/camera usage
    /// </summary>
    public bool IsSecurityNetwork(string? networkName)
    {
        if (string.IsNullOrEmpty(networkName))
            return false;

        return SecurityPatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase))
            || SecurityWordBoundaryPatterns.Any(p => ContainsWord(networkName, p));
    }

    /// <summary>
    /// Check if a network name suggests management usage
    /// </summary>
    public static bool IsManagementNetwork(string? networkName)
    {
        if (string.IsNullOrEmpty(networkName))
            return false;

        return ManagementPatterns.Any(p => networkName.Contains(p, StringComparison.OrdinalIgnoreCase))
            || HasManagementPhrase(networkName);
    }

    private static bool HasManagementPhrase(string networkName)
    {
        var spaced = networkName.Replace('-', ' ').Replace('_', ' ');
        return ManagementPhrases.Any(p => spaced.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Find the first IoT network in the list
    /// </summary>
    public NetworkInfo? FindIoTNetwork(List<NetworkInfo> networks)
    {
        return networks.FirstOrDefault(n => n.Purpose == NetworkPurpose.IoT);
    }

    /// <summary>
    /// Find the first security network in the list
    /// </summary>
    public NetworkInfo? FindSecurityNetwork(List<NetworkInfo> networks)
    {
        return networks.FirstOrDefault(n => n.Purpose == NetworkPurpose.Security);
    }

    /// <summary>
    /// Find the first printer network in the list
    /// </summary>
    public NetworkInfo? FindPrinterNetwork(List<NetworkInfo> networks)
    {
        return networks.FirstOrDefault(n => n.Purpose == NetworkPurpose.Printer);
    }

    /// <summary>
    /// Build a network display string like "Main (1)" or "Security (42)"
    /// </summary>
    public string GetNetworkDisplay(NetworkInfo network)
    {
        var vlanStr = network.IsNative ? $"{network.VlanId} (native)" : network.VlanId.ToString();
        return $"{network.Name} ({vlanStr})";
    }

    /// <summary>
    /// Analyze DNS configuration for potential leakage
    /// </summary>
    public List<AuditIssue> AnalyzeDnsConfiguration(List<NetworkInfo> networks)
    {
        var issues = new List<AuditIssue>();

        // Find networks that should be isolated but share DNS with corporate
        var corporateNetworks = networks.Where(n => n.Purpose == NetworkPurpose.Corporate).ToList();
        var isolatedNetworks = networks.Where(n =>
            n.Purpose is NetworkPurpose.IoT or NetworkPurpose.Guest or NetworkPurpose.Security or NetworkPurpose.Media).ToList();

        foreach (var isolated in isolatedNetworks)
        {
            if (isolated.DnsServers == null || !isolated.DnsServers.Any())
                continue;

            foreach (var corporate in corporateNetworks)
            {
                if (corporate.DnsServers == null || !corporate.DnsServers.Any())
                    continue;

                // Check if they share DNS servers
                var sharedDns = isolated.DnsServers.Intersect(corporate.DnsServers).ToList();
                if (sharedDns.Any())
                {
                    issues.Add(new AuditIssue
                    {
                        Type = IssueTypes.DnsSharedServers,
                        Severity = AuditSeverity.Informational,
                        Message = $"Network '{isolated.Name}' shares DNS servers with corporate network",
                        Metadata = new Dictionary<string, object>
                        {
                            { "isolated_network", isolated.Name },
                            { "corporate_network", corporate.Name },
                            { "shared_dns", sharedDns }
                        },
                        RuleId = "DNS-001",
                        ScoreImpact = 3
                    });
                }
            }
        }

        // The same check for custom IPv6 DNS, compared by value so any written form matches
        foreach (var isolated in isolatedNetworks.Where(n => n.Ipv6DnsServers is { Count: > 0 }))
        {
            foreach (var corporate in corporateNetworks.Where(n => n.Ipv6DnsServers is { Count: > 0 }))
            {
                var sharedDns = isolated.Ipv6DnsServers!
                    .Where(s => corporate.Ipv6DnsServers!.Any(c => NetworkUtilities.IpAddressesAreEqual(s, c)))
                    .ToList();
                if (sharedDns.Count == 0)
                    continue;

                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.DnsSharedServers,
                    Severity = AuditSeverity.Informational,
                    Message = $"Network '{isolated.Name}' shares DNS servers with corporate network{IpFamilyText.OverIpv6}",
                    Metadata = IpFamilyText.Tag(new Dictionary<string, object>
                    {
                        { "isolated_network", isolated.Name },
                        { "corporate_network", corporate.Name },
                        { "shared_dns", sharedDns }
                    }, ipv6Only: true),
                    RuleId = "DNS-001",
                    ScoreImpact = 3
                });
            }
        }

        return issues;
    }

    /// <summary>
    /// Analyze gateway configuration for potential routing leakage
    /// </summary>
    public List<AuditIssue> AnalyzeGatewayConfiguration(List<NetworkInfo> networks)
    {
        var issues = new List<AuditIssue>();

        // Check if IoT/Guest/Media networks have routing enabled
        var isolatedNetworks = networks.Where(n =>
            n.Purpose is NetworkPurpose.IoT or NetworkPurpose.Guest or NetworkPurpose.Media).ToList();

        foreach (var network in isolatedNetworks)
        {
            if (network.AllowsRouting)
            {
                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.RoutingEnabled,
                    Severity = AuditSeverity.Informational,
                    Message = $"Isolated network '{network.Name}' has routing enabled - may allow cross-VLAN access",
                    Metadata = new Dictionary<string, object>
                    {
                        { "network", network.Name },
                        { "vlan", network.VlanId }
                    },
                    RuleId = "ROUTE-001",
                    ScoreImpact = 5
                });
            }
        }

        return issues;
    }

    /// <summary>
    /// Analyze management VLAN DHCP configuration.
    /// DHCP is fine on management VLANs as long as all clients have fixed IP (DHCP reservation) assignments.
    /// Only flags networks where clients exist without fixed IPs.
    /// </summary>
    public List<AuditIssue> AnalyzeManagementVlanDhcp(
        List<NetworkInfo> networks,
        List<UniFiClientResponse>? clients,
        string gatewayName = "Gateway")
    {
        var issues = new List<AuditIssue>();

        // Find management networks (native VLAN included if classified or overridden as Management)
        var managementNetworks = networks.Where(n =>
            n.Purpose == NetworkPurpose.Management).ToList();

        foreach (var network in managementNetworks)
        {
            if (!network.DhcpEnabled)
                continue;

            // Find clients on this management network
            var networkClients = clients?.Where(c =>
                c.EffectiveNetworkId == network.Id).ToList() ?? [];

            // No clients on network - nothing to flag
            if (networkClients.Count == 0)
                continue;

            var clientsWithoutFixedIp = networkClients
                .Where(c => !c.UseFixedIp)
                .ToList();

            // All clients have fixed IPs - DHCP with full reservations is fine
            if (clientsWithoutFixedIp.Count == 0)
                continue;

            var deviceNames = clientsWithoutFixedIp
                .Select(c => UniFi.ClientNames.For(c) ?? c.Mac)
                .ToList();

            var deviceList = string.Join(", ", deviceNames.Take(5));
            if (deviceNames.Count > 5)
                deviceList += $" (+{deviceNames.Count - 5} more)";

            issues.Add(new AuditIssue
            {
                Type = IssueTypes.MgmtNoFixedIps,
                Severity = AuditSeverity.Recommended,
                Message = $"Management VLAN '{network.Name}' has {clientsWithoutFixedIp.Count} of {networkClients.Count} device(s) without DHCP reservations: {deviceList}",
                DeviceName = gatewayName,
                CurrentNetwork = network.Name,
                CurrentVlan = network.VlanId,
                Metadata = new Dictionary<string, object>
                {
                    { "network", network.Name },
                    { "vlan", network.VlanId },
                    { "totalClients", networkClients.Count },
                    { "clientsWithoutFixedIp", clientsWithoutFixedIp.Count },
                    { "devicesWithoutFixedIp", deviceNames }
                },
                RuleId = "MGMT-DHCP-001",
                ScoreImpact = 3,
                RecommendedAction = "Configure DHCP reservations (fixed IPs) for all management devices in the UniFi client settings."
            });
        }

        return issues;
    }

    /// <summary>
    /// Analyze network isolation configuration.
    /// Security, Management, and IoT networks should have network isolation enabled,
    /// or have an equivalent firewall rule blocking outbound to other internal networks.
    /// </summary>
    public List<AuditIssue> AnalyzeNetworkIsolation(
        List<NetworkInfo> networks,
        string gatewayName = "Gateway",
        List<FirewallRule>? firewallRules = null,
        FirewallZoneLookup? zoneLookup = null)
    {
        var issues = new List<AuditIssue>();

        foreach (var network in networks)
        {
            // Skip native VLAN unless it's classified as a purpose that needs isolation
            if (network.IsNative && !network.HasPurposeOverride
                && network.Purpose != NetworkPurpose.Management)
                continue;

            // Check if network is effectively isolated (via setting or firewall rule). The setting
            // covers IPv6 too: UniFi lists static prefixes in Isolated Networks and adds PD rules.
            var isolatedOverIpv4 = network.NetworkIsolationEnabled ||
                IsIsolatedViaFirewall(network, networks, firewallRules, IpFamily.IPv4);
            var ipv6Only = isolatedOverIpv4 && !network.NetworkIsolationEnabled && network.IsIpv6Evaluable &&
                !IsIsolatedViaFirewall(network, networks, firewallRules, IpFamily.IPv6);
            var isEffectivelyIsolated = isolatedOverIpv4 && !ipv6Only;
            var suffix = IpFamilyText.Suffix(ipv6Only);

            // Check Security/Camera networks
            if (network.Purpose == NetworkPurpose.Security && !isEffectivelyIsolated)
            {
                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.SecurityNetworkNotIsolated,
                    Severity = AuditSeverity.Critical,
                    Message = $"Security/Camera VLAN '{network.Name}' is not isolated{suffix}",
                    DeviceName = gatewayName,
                    CurrentNetwork = network.Name,
                    CurrentVlan = network.VlanId,
                    Metadata = IpFamilyText.Tag(new Dictionary<string, object>
                    {
                        { "network", network.Name },
                        { "vlan", network.VlanId },
                        { "network_isolation_enabled", network.NetworkIsolationEnabled }
                    }, ipv6Only),
                    RuleId = "NET-ISO-001",
                    ScoreImpact = 15,
                    RecommendedAction = "Enable network isolation to prevent cameras from accessing other network segments. If incorrect, set a different Purpose for the network in Network Reference below."
                });
            }

            // Check Management networks
            if (network.Purpose == NetworkPurpose.Management && !isEffectivelyIsolated)
            {
                var inferred = IsInferredManagement(network);
                var action = network.VlanId == 1
                    ? "Add inbound/outbound inter-VLAN blocking Firewall Rules to protect management infrastructure."
                    : "Enable Isolate Network or add inbound/outbound inter-VLAN blocking Firewall Rules to protect management infrastructure.";
                if (inferred)
                    action = MainNetworkWarning(network) + "Otherwise, " + char.ToLowerInvariant(action[0]) + action[1..];
                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.MgmtNetworkNotIsolated,
                    Severity = AuditSeverity.Critical,
                    Message = $"Management VLAN '{network.Name}' is not isolated{suffix}",
                    DeviceName = gatewayName,
                    CurrentNetwork = network.Name,
                    CurrentVlan = network.VlanId,
                    Metadata = TagInferred(IpFamilyText.Tag(new Dictionary<string, object>
                    {
                        { "network", network.Name },
                        { "vlan", network.VlanId },
                        { "network_isolation_enabled", network.NetworkIsolationEnabled }
                    }, ipv6Only), inferred),
                    RuleId = "NET-ISO-002",
                    ScoreImpact = 15,
                    RecommendedAction = action + " If incorrect, set a different Purpose for the network in Network Reference below."
                });
            }

            // Check IoT networks
            if (network.Purpose == NetworkPurpose.IoT && !isEffectivelyIsolated)
            {
                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.IotNetworkNotIsolated,
                    Severity = AuditSeverity.Recommended,
                    Message = $"IoT VLAN '{network.Name}' is not isolated{suffix}",
                    DeviceName = gatewayName,
                    CurrentNetwork = network.Name,
                    CurrentVlan = network.VlanId,
                    Metadata = IpFamilyText.Tag(new Dictionary<string, object>
                    {
                        { "network", network.Name },
                        { "vlan", network.VlanId },
                        { "network_isolation_enabled", network.NetworkIsolationEnabled }
                    }, ipv6Only),
                    RuleId = "NET-ISO-003",
                    ScoreImpact = 10,
                    RecommendedAction = "Enable Isolate Network in Network Settings, or add inter-VLAN blocking Firewall Rules to prevent IoT devices from reaching other VLANs. If incorrect, set a different Purpose for the network in Network Reference below."
                });
            }

            // Check Media networks
            if (network.Purpose == NetworkPurpose.Media && !isEffectivelyIsolated)
            {
                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.MediaNetworkNotIsolated,
                    Severity = AuditSeverity.Recommended,
                    Message = $"Media VLAN '{network.Name}' is not isolated{suffix}",
                    DeviceName = gatewayName,
                    CurrentNetwork = network.Name,
                    CurrentVlan = network.VlanId,
                    Metadata = IpFamilyText.Tag(new Dictionary<string, object>
                    {
                        { "network", network.Name },
                        { "vlan", network.VlanId },
                        { "network_isolation_enabled", network.NetworkIsolationEnabled }
                    }, ipv6Only),
                    RuleId = "NET-ISO-006",
                    ScoreImpact = 10,
                    RecommendedAction = "Enable Isolate Network in Network Settings, or add inter-VLAN blocking Firewall Rules to prevent media devices from reaching other VLANs. If incorrect, set a different Purpose for the network in Network Reference below."
                });
            }
        }

        return issues;
    }

    /// <summary>
    /// Check if a network is isolated via firewall rules.
    /// A network is considered isolated if one or more firewall rules collectively block it
    /// from reaching all other internal networks (outbound isolation).
    /// Supports both network-based rules and zone-based rules (e.g., custom zone → Internal zone).
    /// </summary>
    private bool IsIsolatedViaFirewall(
        NetworkInfo network,
        List<NetworkInfo> allNetworks,
        List<FirewallRule>? firewallRules,
        IpFamily family)
    {
        // IPv6 traffic only reaches networks that carry IPv6 themselves
        var otherNetworks = allNetworks
            .Where(n => n.Id != network.Id && (family == IpFamily.IPv4 || n.IsIpv6Evaluable))
            .ToList();

        if (family == IpFamily.IPv6 && otherNetworks.Count == 0)
            return true;

        if (firewallRules == null || firewallRules.Count == 0)
            return false;

        // Isolation can only be claimed by a rule that blocks every protocol and port, so
        // require one before asking what actually takes effect below.
        var hasBroadBlock = firewallRules.Any(rule =>
            rule.Enabled && IsBroadBlock(rule) && rule.AppliesToSourceNetwork(network, family));

        if (!hasBroadBlock)
            return false;

        // UniFi is first-match by index, so a block isolates only when no allow for the same
        // traffic sits ahead of it. Never collect the block rules alone and ask whether they
        // cover every network: an allow at index 1 with a block at 5000 reads as isolated that
        // way, and the audit then calls an open network secure.
        var allBlocked = otherNetworks.All(otherNet =>
            FirewallRuleEvaluator.Evaluate(
                firewallRules,
                rule => rule.AppliesToSourceNetwork(network, family)
                        && RuleTargetsNetwork(rule, otherNet, family)
                        && (rule.ActionType.IsAllowAction() || IsBroadBlock(rule)),
                forNewConnections: true,
                family: family).IsBlocked);

        if (allBlocked)
        {
            _logger.LogDebug(
                "Network '{NetworkName}' is isolated over {Family}: the effective rule to every other network blocks it",
                network.Name, family);
        }

        return allBlocked;
    }

    /// <summary>
    /// Whether a rule blocks new connections across every protocol and port - the only shape
    /// that can stand in for the network isolation setting.
    /// </summary>
    private static bool IsBroadBlock(FirewallRule rule) =>
        rule.ActionType.IsBlockAction()
        && rule.BlocksNewConnections()
        && (string.IsNullOrEmpty(rule.Protocol) || rule.Protocol.Equals("all", StringComparison.OrdinalIgnoreCase))
        && string.IsNullOrEmpty(rule.SourcePort)
        && string.IsNullOrEmpty(rule.DestinationPort);

    /// <summary>
    /// Check whether a single firewall rule's destination covers a specific network - action
    /// agnostic, so it answers the same question for an allow rule as for a block.
    /// Considers destination zone scoping, network ID matching (with Match Opposite), and IP/CIDR coverage.
    /// </summary>
    private static bool RuleTargetsNetwork(FirewallRule rule, NetworkInfo targetNetwork, IpFamily family)
    {
        // If rule specifies a destination zone and target has a zone, they must match.
        // A zone-scoped rule only blocks traffic to networks within that zone.
        if (!string.IsNullOrEmpty(rule.DestinationZoneId) && !string.IsNullOrEmpty(targetNetwork.FirewallZoneId))
        {
            if (!string.Equals(rule.DestinationZoneId, targetNetwork.FirewallZoneId, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        var destTarget = rule.DestinationMatchingTarget?.ToUpperInvariant();

        // ANY destination blocks to everything (within the destination zone, if specified)
        if (destTarget == "ANY" || string.IsNullOrEmpty(destTarget))
            return true;

        // NETWORK destination - check if target network is in the block list
        if (destTarget == "NETWORK")
        {
            var destNetworkIds = rule.DestinationNetworkIds ?? [];
            var isInList = destNetworkIds.Contains(targetNetwork.Id, StringComparer.OrdinalIgnoreCase);

            // Match Opposite: "block to all networks EXCEPT those in the list"
            return rule.DestinationMatchOppositeNetworks ? !isInList : isInList;
        }

        // IP destination - check if CIDRs cover the target network's subnets for this family
        var subnets = targetNetwork.SubnetsFor(family);
        if (destTarget == "IP" && rule.DestinationIps?.Count > 0 && subnets.Count > 0)
        {
            return subnets.All(s => NetworkUtilities.AnyCidrCoversSubnet(rule.DestinationIps, s));
        }

        return false;
    }

    /// <summary>
    /// Analyze internet access configuration.
    /// Security/Camera and Management networks should not have internet access enabled.
    /// </summary>
    /// <param name="networks">List of networks to analyze</param>
    /// <param name="gatewayName">Name of the gateway device</param>
    /// <param name="firewallRules">Optional firewall rules to check for internet-blocking rules</param>
    /// <param name="externalZoneId">The External/WAN firewall zone ID (pre-computed from network configs)</param>
    public List<AuditIssue> AnalyzeInternetAccess(
        List<NetworkInfo> networks,
        string gatewayName = "Gateway",
        List<FirewallRule>? firewallRules = null,
        string? externalZoneId = null,
        FirewallRuleAnalyzer? firewallAnalyzer = null)
    {
        var issues = new List<AuditIssue>();

        if (externalZoneId != null)
        {
            _logger.LogDebug("Using External Zone ID: {ExternalZoneId}", externalZoneId);
        }

        foreach (var network in networks)
        {
            // Skip native VLAN unless it's classified as a purpose that needs internet checks
            if (network.IsNative && !network.HasPurposeOverride
                && network.Purpose != NetworkPurpose.Management)
                continue;

            // Check if internet is effectively enabled (not disabled via setting OR firewall rule),
            // in any family the network carries
            var ipv4InternetAccess = HasEffectiveInternetAccess(network, firewallRules, externalZoneId, firewallAnalyzer, IpFamily.IPv4);
            var ipv6Only = !ipv4InternetAccess && network.IsIpv6Evaluable &&
                HasEffectiveInternetAccess(network, firewallRules, externalZoneId, firewallAnalyzer, IpFamily.IPv6);
            var hasEffectiveInternetAccess = ipv4InternetAccess || ipv6Only;
            var suffix = IpFamilyText.Suffix(ipv6Only);

            // Check Security/Camera networks - should NOT have internet access
            if (network.Purpose == NetworkPurpose.Security && hasEffectiveInternetAccess)
            {
                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.SecurityNetworkHasInternet,
                    Severity = AuditSeverity.Critical,
                    Message = $"Security/Camera VLAN '{network.Name}' has internet access enabled{suffix}",
                    DeviceName = gatewayName,
                    CurrentNetwork = network.Name,
                    CurrentVlan = network.VlanId,
                    Metadata = IpFamilyText.Tag(new Dictionary<string, object>
                    {
                        { "network", network.Name },
                        { "vlan", network.VlanId },
                        { "internet_access_enabled", network.InternetAccessEnabled }
                    }, ipv6Only),
                    RuleId = "NET-INT-001",
                    ScoreImpact = 15,
                    RecommendedAction = "Disable internet access to prevent cameras from phoning home to unknown servers."
                });
            }

            // Check Management networks - should NOT have internet access (with exceptions for UniFi cloud)
            if (network.Purpose == NetworkPurpose.Management && hasEffectiveInternetAccess)
            {
                var inferred = IsInferredManagement(network);
                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.MgmtNetworkHasInternet,
                    Severity = AuditSeverity.Recommended,
                    Message = $"Management VLAN '{network.Name}' has internet access enabled{suffix}",
                    DeviceName = gatewayName,
                    CurrentNetwork = network.Name,
                    CurrentVlan = network.VlanId,
                    Metadata = TagInferred(IpFamilyText.Tag(new Dictionary<string, object>
                    {
                        { "network", network.Name },
                        { "vlan", network.VlanId },
                        { "internet_access_enabled", network.InternetAccessEnabled }
                    }, ipv6Only), inferred),
                    RuleId = "NET-INT-002",
                    ScoreImpact = 5,
                    RecommendedAction = inferred
                        ? MainNetworkWarning(network) + "Otherwise, consider disabling internet access and using firewall rules to allow specific traffic (UniFi cloud, AFC, etc.). If incorrect, set a different Purpose for the network in Network Reference below."
                        : "Consider disabling internet access and using firewall rules to allow specific traffic (UniFi cloud, AFC, etc.)."
                });
            }
        }

        return issues;
    }

    /// <summary>
    /// Determine if a network has effective internet access.
    /// Internet is considered blocked if EITHER:
    /// 1. internet_access_enabled is false in network config, OR
    /// 2. A firewall rule blocks all traffic from this network to the External zone
    /// </summary>
    private bool HasEffectiveInternetAccess(
        NetworkInfo network,
        List<FirewallRule>? firewallRules,
        string? externalZoneId,
        FirewallRuleAnalyzer? firewallAnalyzer,
        IpFamily family)
    {
        // If internet access is disabled in network config, it's blocked
        if (!network.InternetAccessEnabled)
        {
            _logger.LogDebug("Network '{Name}' has internet_access_enabled=false", network.Name);
            return false;
        }

        // If no firewall rules provided or no External zone detected, use the config setting
        if (firewallRules == null || firewallRules.Count == 0 || string.IsNullOrEmpty(externalZoneId))
        {
            return network.InternetAccessEnabled;
        }

        // Delegate to FirewallRuleAnalyzer which uses FirewallRuleEvaluator for correct
        // rule ordering and connection state checks (e.g., skipping INVALID-only rules)
        if (firewallAnalyzer != null)
        {
            var isBlockedByFirewall = firewallAnalyzer.IsInternetBlockedViaFirewall(network, firewallRules, externalZoneId, family);
            if (isBlockedByFirewall)
            {
                _logger.LogDebug("Network '{Name}' has internet blocked via firewall rule", network.Name);
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Analyze infrastructure device VLAN placement.
    /// Switches and APs should be on a Management VLAN, not on user/IoT networks.
    /// </summary>
    public List<AuditIssue> AnalyzeInfrastructureVlanPlacement(JsonElement deviceData, List<NetworkInfo> networks, string gatewayName = "Gateway")
    {
        var issues = new List<AuditIssue>();

        // Find management network
        var managementNetwork = networks.FirstOrDefault(n => n.Purpose == NetworkPurpose.Management);
        if (managementNetwork == null)
        {
            _logger.LogDebug("No Management network found - skipping infrastructure VLAN check");
            return issues;
        }

        foreach (var device in deviceData.UnwrapDataArray())
        {
            var deviceType = device.GetStringOrNull("type");
            if (string.IsNullOrEmpty(deviceType))
                continue;

            var model = device.GetStringOrNull("model");
            var shortname = device.GetStringOrNull("shortname");
            var parsedType = NetworkOptimizer.UniFi.UniFiProductDatabase.ClassifyDeviceType(
                deviceType, model, shortname, device.GetStringOrNull("device_mode_override"));

            // Skip gateways - they're typically on VLAN 1 by default and that's OK
            if (parsedType.IsGateway())
                continue;

            // Check all UniFi network infrastructure devices (switches, APs, cellular modems, building bridges, cloud keys)
            if (!parsedType.IsUniFiNetworkDevice())
                continue;

            var name = device.GetStringFromAny("name", "mac") ?? "Unknown Device";
            var ip = device.GetStringOrNull("ip");

            if (string.IsNullOrEmpty(ip))
            {
                _logger.LogDebug("Device {Name} has no IP address - skipping", name);
                continue;
            }

            // Find which network this device is on based on its IP
            var deviceNetwork = FindNetworkByIp(ip, networks);

            if (deviceNetwork == null)
            {
                _logger.LogDebug("Could not determine network for {Name} ({Ip})", name, ip);
                continue;
            }

            // Check if device is on Management network
            if (deviceNetwork.Purpose != NetworkPurpose.Management)
            {
                var deviceTypeLabel = parsedType.ToDisplayName();

                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.InfraNotOnMgmt,
                    Severity = AuditSeverity.Critical,
                    Message = $"{deviceTypeLabel} '{name}' is on {deviceNetwork.Name} VLAN - should be on Management VLAN",
                    DeviceName = name,
                    CurrentNetwork = deviceNetwork.Name,
                    CurrentVlan = deviceNetwork.VlanId,
                    RecommendedNetwork = managementNetwork.Name,
                    RecommendedVlan = managementNetwork.VlanId,
                    Metadata = new Dictionary<string, object>
                    {
                        { "device_type", deviceTypeLabel },
                        { "device_ip", ip },
                        { "current_network_purpose", deviceNetwork.Purpose.ToString() }
                    },
                    RuleId = "INFRA-VLAN-001",
                    ScoreImpact = 10,
                    RecommendedAction = Rules.VlanPlacementChecker.GetMoveRecommendation($"{managementNetwork.Name} ({managementNetwork.VlanId})", includeReclassifyHint: false)
                        + ". If incorrect, network purposes can be reassigned below in Network Reference."
                });

                _logger.LogInformation("{DeviceType} '{Name}' on {Network} VLAN - should be on Management",
                    deviceTypeLabel, name, deviceNetwork.Name);
            }
        }

        return issues;
    }

    /// <summary>
    /// Recommend a Management network on a site that has none and has a switch or AP to put on it.
    /// </summary>
    public List<AuditIssue> AnalyzeMissingManagementNetwork(JsonElement deviceData, List<NetworkInfo> networks, string gatewayName = "Gateway")
    {
        // A site's only network is its LAN, whatever the audit classed it as: only a name or a set purpose makes it Management.
        var hasOtherNetworks = networks.Count(n => n.Enabled) > 1;
        if (networks.Any(n => n.Enabled && n.Purpose == NetworkPurpose.Management
                && (hasOtherNetworks || n.HasPurposeOverride || IsManagementNetwork(n.Name))))
            return [];

        // Never for a gateway on its own, its built-in AP included: it has nothing to move to another network.
        var shared = SwitchAndApNetworks(deviceData, networks)
            .GroupBy(n => n.Id)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault()?.First();
        if (shared == null)
            return [];

        return
        [
            new AuditIssue
            {
                Type = IssueTypes.NoMgmtNetwork,
                Severity = AuditSeverity.Recommended,
                Message = $"UniFi devices share {shared.Name} with other devices",
                DeviceName = gatewayName,
                CurrentNetwork = shared.Name,
                CurrentVlan = shared.VlanId,
                Metadata = new Dictionary<string, object>
                {
                    { "network", shared.Name },
                    { "vlan", shared.VlanId }
                },
                RuleId = "MGMT-NET-001",
                ScoreImpact = Scoring.ScoreConstants.RecommendedImpact,
                RecommendedAction = "Create a Management network and move your switches and APs to it. If incorrect, set a different Purpose for the network in Network Reference below."
            }
        ];
    }

    private static bool IsSwitchOrAccessPoint(JsonElement device) =>
        device.GetStringOrNull("type") is { Length: > 0 } type
        && NetworkOptimizer.UniFi.UniFiProductDatabase.ClassifyDeviceType(type, device.GetStringOrNull("model"),
            device.GetStringOrNull("shortname"), device.GetStringOrNull("device_mode_override"))
            is Core.Enums.DeviceType.Switch or Core.Enums.DeviceType.AccessPoint;

    /// <summary>
    /// Find which network an IP address belongs to based on subnet matching.
    /// </summary>
    private NetworkInfo? FindNetworkByIp(string ip, List<NetworkInfo> networks)
    {
        if (!System.Net.IPAddress.TryParse(ip, out var ipAddress))
            return null;

        foreach (var network in networks)
        {
            if (string.IsNullOrEmpty(network.Subnet))
                continue;

            if (NetworkUtilities.IsIpInSubnet(ipAddress, network.Subnet))
                return network;
        }

        return null;
    }
}
