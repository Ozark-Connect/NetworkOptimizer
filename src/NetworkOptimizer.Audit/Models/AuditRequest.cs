using System.Text.Json;
using NetworkOptimizer.Core.Models;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Audit.Models;

/// <summary>
/// Request parameters for running a security audit.
/// Consolidates all optional inputs into a single parameter object.
/// </summary>
public class AuditRequest
{
    /// <summary>
    /// Required: JSON string containing UniFi device data
    /// </summary>
    public required string DeviceDataJson { get; init; }

    /// <summary>
    /// Optional: List of currently connected clients
    /// </summary>
    public List<UniFiClientResponse>? Clients { get; init; }

    /// <summary>
    /// Optional: Historical client data for offline device analysis
    /// </summary>
    public List<UniFiClientDetailResponse>? ClientHistory { get; init; }

    /// <summary>
    /// Optional: UniFi fingerprint database for device detection
    /// </summary>
    public UniFiFingerprintDatabase? FingerprintDb { get; init; }

    /// <summary>
    /// Optional: UniFi controller settings data
    /// </summary>
    public JsonElement? SettingsData { get; init; }

    /// <summary>
    /// Optional: Custom switch ACLs from the UniFi v2 acl-rules API.
    /// Null means the collection was unavailable; an empty collection means no rules were returned.
    /// </summary>
    public JsonElement? SwitchAclRules { get; init; }

    /// <summary>
    /// Optional: WLAN configurations for checking AP Client Device Isolation.
    /// </summary>
    public IReadOnlyList<UniFiWlanConfig>? WlanConfigs { get; init; }

    /// <summary>
    /// Optional: Parsed firewall rules (from v2 firewall-policies or v1 firewallrule API).
    /// Both formats are normalized to FirewallRule objects before passing here.
    /// </summary>
    public List<FirewallRule>? FirewallRules { get; init; }

    /// <summary>
    /// Optional: Firewall groups (port groups and address groups) for flattening
    /// group references in firewall policies
    /// </summary>
    public List<UniFiFirewallGroup>? FirewallGroups { get; init; }

    /// <summary>
    /// Optional: NAT rules data from UniFi API for DNAT DNS detection
    /// </summary>
    public JsonElement? NatRulesData { get; init; }

    /// <summary>
    /// Optional: User-defined device allowance settings
    /// </summary>
    public DeviceAllowanceSettings? AllowanceSettings { get; init; }

    /// <summary>
    /// Optional: UniFi Protect camera collection
    /// </summary>
    public ProtectCameraCollection? ProtectCameras { get; init; }

    /// <summary>
    /// Optional: Port profiles from UniFi /rest/portconf endpoint.
    /// Used to resolve port settings when ports reference a profile via portconf_id.
    /// </summary>
    public List<UniFiPortProfile>? PortProfiles { get; init; }

    /// <summary>
    /// Optional: MACs of clients this console's UniFi apps own, from the v2 client list with UniFi devices
    /// included (unifi_device). Null when unavailable; a client's product_line decides instead.
    /// </summary>
    public IReadOnlyCollection<string>? UniFiDeviceClientMacs { get; init; }

    /// <summary>
    /// Optional: UniFi Network application version (from stat/sysinfo), e.g. "10.6.106".
    /// Gates rules that need a minimum application version (Lock Port to UniFi Device).
    /// </summary>
    public string? NetworkApplicationVersion { get; init; }

    /// <summary>
    /// Optional: Client name for display purposes
    /// </summary>
    public string? ClientName { get; init; }

    /// <summary>
    /// Optional: VLAN IDs to exclude from DNAT DNS coverage checks
    /// </summary>
    public List<int>? DnatExcludedVlanIds { get; init; }

    /// <summary>
    /// Optional: VLAN IDs to exclude from the DoH blocking check
    /// </summary>
    public List<int>? DohExcludedVlanIds { get; init; }

    /// <summary>
    /// Optional: VLAN IDs to exclude from the DoT and DoQ blocking checks
    /// </summary>
    public List<int>? DotDoqExcludedVlanIds { get; init; }

    /// <summary>
    /// Optional: Additional IPs to accept as valid DNAT DNS redirect targets.
    /// Use for DNS VIPs (keepalived, HAProxy, anycast) or DNS servers not in
    /// LAN DNS configuration. IPs are added to the valid-target set used by
    /// the DNAT redirect destination validator.
    /// </summary>
    public List<string>? TrustedDnsRedirectTargets { get; init; }

    /// <summary>
    /// Optional: leave Guest and Hotspot networks out of DNS coverage checks (Settings: Allow Guest / Hotspot Public DNS).
    /// Off by default: guest DNS is checked like any other network's.
    /// </summary>
    public bool AllowGuestPublicDns { get; init; }

    /// <summary>
    /// Optional: Custom port for third-party DNS management interface (Pi-hole, AdGuard Home, etc.)
    /// If not specified, auto-probes ports 80, 443, 8080, 3000
    /// </summary>
    public int? PiholeManagementPort { get; init; }  // Name kept for backwards compatibility

    /// <summary>
    /// Optional: Custom URL for third-party DNS management interface (e.g., https://pihole.local)
    /// Used when Pi-hole/AdGuard Home is behind a reverse proxy.
    /// </summary>
    public string? PiholeManagementUrl { get; init; }

    /// <summary>
    /// Optional: Opens the third-party DNS probes' connections inside the audited site's network.
    /// Null probes from this server, which is right only when the server is on that network.
    /// </summary>
    public IDeviceDialer? Dialer { get; init; }

    /// <summary>
    /// Optional: Whether UPnP is enabled on the gateway (from GetUpnpEnabledAsync)
    /// </summary>
    public bool? UpnpEnabled { get; init; }

    /// <summary>
    /// Optional: Port forwarding rules including UPnP mappings (from GetPortForwardRulesAsync)
    /// </summary>
    public List<UniFiPortForwardRule>? PortForwardRules { get; init; }

    /// <summary>
    /// Optional: Console accounts (GetConsoleUsersAsync). Null when the connection cannot read them;
    /// the unused local admin check is then skipped.
    /// </summary>
    public List<UniFiOsUser>? ConsoleUsers { get; init; }

    /// <summary>
    /// Optional: Console API keys (GetConsoleApiKeysAsync). Null when the connection cannot read them;
    /// the unused API key check is then skipped.
    /// </summary>
    public List<UniFiOsApiKey>? ConsoleApiKeys { get; init; }

    /// <summary>
    /// Optional: The account Network Optimizer signs in as. It is in use by definition, so the unused
    /// local admin check skips it whatever its last sign-in time says.
    /// </summary>
    public string? ConnectedUsername { get; init; }

    /// <summary>
    /// Optional: Network configurations from /rest/networkconf API.
    /// Used to determine the External/WAN firewall zone ID for firewall rule analysis.
    /// </summary>
    public List<UniFiNetworkConfig>? NetworkConfigs { get; init; }

    /// <summary>
    /// Optional: Firewall zones from /proxy/network/v2/api/site/{site}/firewall/zone API.
    /// Used to validate zone assumptions and identify DMZ/Hotspot networks.
    /// </summary>
    public List<UniFiFirewallZone>? FirewallZones { get; init; }

    /// <summary>
    /// Optional: Port Automations from the v2 port-automations API (Network 11.1+); empty or null on older apps.
    /// </summary>
    public List<UniFiPortAutomation>? PortAutomations { get; init; }

    /// <summary>
    /// Optional: Policy-Based Routes from v2 trafficroutes, for the VPN Kill Switch check.
    /// </summary>
    public List<UniFiTrafficRouteResponse>? TrafficRoutes { get; init; }

    /// <summary>
    /// Optional: Wi-Fi networks from rest/wlanconf, for the guest Wi-Fi encryption check.
    /// </summary>
    public List<UniFiWlanConfig>? Wlans { get; init; }

    /// <summary>
    /// Optional: Management addresses of the modems, ONTs, and dishes the site's monitoring is set up with.
    /// </summary>
    public IReadOnlyList<ModemManagementAddress>? ModemAddresses { get; init; }

    /// <summary>
    /// Optional: This server, when it is on the audited site's network, and the site's On-Site Agents.
    /// </summary>
    public IReadOnlyList<ManagementHost>? ManagementHosts { get; init; }

    /// <summary>
    /// Optional: WAN network groups ("WAN", "WAN2") the gateway has an interface for. Null when unknown: every enabled
    /// WAN record counts, including UniFi Network's unused default WAN profile.
    /// </summary>
    public IReadOnlySet<string>? LiveWanGroups { get; init; }

    /// <summary>
    /// Optional: User overrides for network purpose classification.
    /// Keys are UniFi network IDs, values are NetworkPurpose enum names (e.g., "IoT", "Guest").
    /// Overrides are applied after VlanAnalyzer extraction in Phase 1.
    /// </summary>
    public Dictionary<string, string>? NetworkPurposeOverrides { get; init; }

    /// <summary>
    /// Optional: Threat intelligence context for threat-informed scoring.
    /// When present, port forward issues targeting actively attacked ports get severity bumps.
    /// </summary>
    public ConfigAuditEngine.ThreatContext? ThreatContext { get; init; }

    /// <summary>
    /// Optional: The gateway's own firewall state, read over gateway SSH. Null when the site has no gateway SSH or
    /// the read failed; the gateway firewall checks are then skipped.
    /// </summary>
    public GatewayFirewallSnapshot? GatewayFirewall { get; init; }

    /// <summary>Optional: Each WAN's data-path interface on the gateway, for the gateway firewall checks.</summary>
    public List<GatewayWanPath>? GatewayWanInterfaces { get; init; }

    /// <summary>
    /// Optional: What Threat Intelligence's gateway agent blocking should have in place on the gateway. Null when the
    /// site does not block through a gateway agent.
    /// </summary>
    public GatewayBlocklistExpectation? GatewayBlocklist { get; init; }
}
