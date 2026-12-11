using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Enums;

namespace NetworkOptimizer.UniFi.Models;

/// <summary>
/// Response from GET /api/s/{site}/stat/device
/// Represents a UniFi network device (AP, Switch, Gateway, etc.)
/// </summary>
public class UniFiDeviceResponse : IGatewayHaFacts
{
    DeviceType IGatewayHaFacts.HaRoleType => DeviceType;
    string? IGatewayHaFacts.HaModeOverride => DeviceModeOverride;
    string? IGatewayHaFacts.HaVrrpState => Vrrp?.State;
    string? IGatewayHaFacts.HaGatewayVrrpMode => GatewayVrrpMode;
    bool IGatewayHaFacts.HaApplicationMode => ApplicationModeEnabled == true;
    bool IGatewayHaFacts.HaOnline => UniFiDeviceStateMap.IsOnline(State);

    [JsonPropertyName("_id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("mac")]
    public string Mac { get; set; } = string.Empty;

    /// <summary>
    /// Raw UniFi API type code (uap, usw, udm, etc.)
    /// Use DeviceType property for the normalized type constant.
    /// </summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// Normalized device type enum value: the device's role on this site.
    /// Uses product identity to normalize power appliances that the controller reports
    /// as switches, access points, or dedicated SmartPower devices, and the device mode to
    /// make a gateway-class device adopted as an access point (an Express in AP mode) an AP.
    /// </summary>
    public DeviceType DeviceType => UniFiProductDatabase.ClassifyDeviceType(Type, Model, Shortname, DeviceModeOverride);

    /// <summary>
    /// What the device is, regardless of the mode it runs in: an Express in AP mode is still
    /// Gateway here. Use it for hardware facts (SSH credentials, gateway-class templates).
    /// </summary>
    public DeviceType HardwareType => UniFiProductDatabase.ClassifyDeviceType(Type, Model, Shortname);

    /// <summary>
    /// Mode a gateway-class device is adopted in: absent for a gateway, "mesh" for an Express
    /// adopted as an access point, "managed_shadow_gateway" for a shadow gateway.
    /// </summary>
    [JsonPropertyName("device_mode_override")]
    public string? DeviceModeOverride { get; set; }

    /// <summary>
    /// VRRP status of a gateway in a high-availability pair: present on a Managed Shadow Gateway,
    /// absent on a lone gateway.
    /// </summary>
    [JsonPropertyName("vrrp")]
    [JsonConverter(typeof(FlexibleObjectConverter<VrrpStatus>))]
    [VendorSpecific("UniFi", "stat/device vrrp {state, lastTransition}: HA pair VRRP state")]
    public VrrpStatus? Vrrp { get; set; }

    /// <summary>
    /// Per-network VRRP role set at adoption: "primary", "secondary", or empty. UniFi never
    /// treats a "secondary" unit as the site gateway.
    /// </summary>
    [JsonPropertyName("gateway_vrrp_mode")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    [VendorSpecific("UniFi", "stat/device gateway_vrrp_mode: per-network VRRP role")]
    public string? GatewayVrrpMode { get; set; }

    /// <summary>
    /// True when a UDM runs as a console only (application mode). It is then not a gateway.
    /// </summary>
    [JsonPropertyName("application_mode_enabled")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    [VendorSpecific("UniFi", "stat/device application_mode_enabled: UDM console-only mode")]
    public bool? ApplicationModeEnabled { get; set; }

    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// Short model name like "UCG-Fiber", "USW-Enterprise-XG-24"
    /// This is the user-friendly product name
    /// </summary>
    [JsonPropertyName("shortname")]
    public string? Shortname { get; set; }

    /// <summary>
    /// Model in long-term support (legacy field)
    /// </summary>
    [JsonPropertyName("model_in_lts")]
    public bool? ModelInLts { get; set; }

    /// <summary>
    /// Model in end-of-life (legacy field)
    /// </summary>
    [JsonPropertyName("model_in_eol")]
    public bool? ModelInEol { get; set; }

    /// <summary>
    /// Whether AFC (Automated Frequency Coordination) is enabled on this device.
    /// Required for 6 GHz standard-power operation.
    /// </summary>
    [JsonPropertyName("afc_enabled")]
    public bool? AfcEnabled { get; set; }

    /// <summary>
    /// AFC state: "disabled", "location_acquired", etc.
    /// </summary>
    [JsonPropertyName("afc_state")]
    public string? AfcState { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("snmp_contact")]
    public string? SnmpContact { get; set; }

    [JsonPropertyName("snmp_location")]
    public string? SnmpLocation { get; set; }

    /// <summary>
    /// Gets the best available friendly product name using the product database lookup
    /// </summary>
    public string FriendlyModelName =>
        UniFiProductDatabase.GetBestProductName(Model, Shortname);

    /// <summary>
    /// Whether this device can run iperf3 for LAN speed testing
    /// </summary>
    public bool CanRunIperf3 =>
        UniFiProductDatabase.CanRunIperf3(FriendlyModelName);

    [JsonPropertyName("ip")]
    public string Ip { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// User-friendly firmware version string (e.g., "4.0.6" instead of internal build number)
    /// </summary>
    [JsonPropertyName("displayable_version")]
    public string? DisplayableVersion { get; set; }

    /// <summary>
    /// Suricata (the CyberSecure IDS/IPS detection engine) version currently running on the
    /// gateway. Absent until the engine has run a version; only present on CyberSecure-capable
    /// gateways.
    /// </summary>
    [JsonPropertyName("suricata_version")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? SuricataVersion { get; set; }

    /// <summary>
    /// Highest Suricata engine version this gateway's firmware supports.
    /// </summary>
    [JsonPropertyName("supported_suricata_version")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? SupportedSuricataVersion { get; set; }

    /// <summary>
    /// Suricata engine version the gateway is offering to upgrade to. Present (and above the
    /// running <see cref="SuricataVersion"/>) when an upgrade is available but not yet initiated
    /// in UniFi Network -> Settings -> CyberSecure.
    /// </summary>
    [JsonPropertyName("suricata_upgrade_pending_target")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? SuricataUpgradePendingTarget { get; set; }

    private string? _informKey;

    /// <summary>
    /// The device's inform key (hex AES-128), which decrypts the inform frames it sends. Write-only
    /// to the serializer on purpose: it is a device secret, so the private getter keeps it out of
    /// every re-serialized payload (exports, support files, caches). Read it with
    /// <see cref="GetInformKey"/>.
    /// </summary>
    [JsonPropertyName("x_authkey")]
    [VendorSpecific("UniFi", "Per-device inform key; used to decrypt UCI inform frames")]
    public string? XAuthKey { private get => _informKey; set => _informKey = value; }

    /// <summary>The device's inform key, or null when the console did not return one.</summary>
    public string? GetInformKey() => _informKey;

    [JsonPropertyName("adopted")]
    public bool Adopted { get; set; }

    [JsonPropertyName("state")]
    public int State { get; set; }

    /// <summary>
    /// The config version UniFi Network wants the device on. A config write changes it when the
    /// console provisions the device, not in the write's own response.
    /// </summary>
    [JsonPropertyName("cfgversion")]
    public string? CfgVersion { get; set; }

    /// <summary>
    /// The config version the device reports running. Equal to a new <see cref="CfgVersion"/> once a
    /// write has been applied, well before the live radio stats catch up.
    /// </summary>
    [JsonPropertyName("known_cfgversion")]
    public string? KnownCfgVersion { get; set; }

    [JsonPropertyName("uptime")]
    public long Uptime { get; set; }

    [JsonPropertyName("last_seen")]
    public long LastSeen { get; set; }

    [JsonPropertyName("upgradable")]
    public bool Upgradable { get; set; }

    [JsonPropertyName("upgrade_to_firmware")]
    public string? UpgradeToFirmware { get; set; }

    [JsonPropertyName("two_phase_adopt")]
    public bool? TwoPhaseAdopt { get; set; }

    [JsonPropertyName("unsupported")]
    public bool? Unsupported { get; set; }

    [JsonPropertyName("unsupported_reason")]
    public int? UnsupportedReason { get; set; }

    // Network-specific properties
    [JsonPropertyName("ethernet_table")]
    public List<EthernetPort>? EthernetTable { get; set; }

    [JsonPropertyName("port_table")]
    public List<SwitchPort>? PortTable { get; set; }

    [JsonPropertyName("uplink")]
    public UplinkInfo? Uplink { get; set; }

    /// <summary>
    /// The last uplink the console recorded. Survives a reboot, and is the only place a
    /// gateway's LAN-side attachment is written: its live uplink is the WAN side and carries no
    /// uplink_mac.
    /// </summary>
    [JsonPropertyName("last_uplink")]
    public UplinkInfo? LastUplink { get; set; }

    /// <summary>LLDP neighbors this device sees, one entry per local port.</summary>
    [JsonPropertyName("lldp_table")]
    public List<UniFiLldpEntry>? LldpTable { get; set; }

    // Stats
    [JsonPropertyName("stat")]
    public DeviceStats? Stats { get; set; }

    [JsonPropertyName("sys_stats")]
    public SystemStats? SystemStats { get; set; }

    [JsonPropertyName("system-stats")]
    public SystemStatsSimple? SystemStatsSimple { get; set; }

    [JsonPropertyName("temperatures")]
    public System.Text.Json.JsonElement? Temperatures { get; set; }

    [JsonPropertyName("general_temperature")]
    public double? GeneralTemperature { get; set; }

    // Wi-Fi specific (APs only)
    /// <summary>
    /// Radio configuration table - per-radio settings (channel, tx_power, antenna)
    /// Only present on access points.
    /// </summary>
    [JsonPropertyName("radio_table")]
    public List<RadioTableEntry>? RadioTable { get; set; }

    /// <summary>
    /// Radio statistics table - per-radio runtime stats (satisfaction, tx_retries)
    /// Only present on access points.
    /// </summary>
    [JsonPropertyName("radio_table_stats")]
    public List<RadioTableStats>? RadioTableStats { get; set; }

    /// <summary>
    /// Antenna table - available antenna modes (Internal, OMNI, etc.)
    /// Only present on outdoor APs with switchable antenna modes.
    /// </summary>
    [JsonPropertyName("antenna_table")]
    public List<AntennaTableEntry>? AntennaTable { get; set; }

    /// <summary>
    /// Virtual AP table - per-SSID/radio statistics
    /// Only present on access points.
    /// </summary>
    [JsonPropertyName("vap_table")]
    public List<VapTableEntry>? VapTable { get; set; }

    /// <summary>
    /// Downlink table - mesh children connected to this AP (parent's perspective).
    /// Contains signal, rates, and other stats as seen by the parent.
    /// </summary>
    [JsonPropertyName("downlink_table")]
    public List<DownlinkTableEntry>? DownlinkTable { get; set; }

    /// <summary>
    /// The wireless links this device holds as a station, one entry per radio, the device's own
    /// perspective (tx toward the far end). A Building Bridge runs a 60 GHz link with a 5 GHz
    /// fallback and its uplink block can describe the fallback while the 60 GHz link carries the
    /// traffic; the entry flagged active is the live one.
    /// </summary>
    [JsonPropertyName("active_sta_table")]
    public List<DownlinkTableEntry>? ActiveStaTable { get; set; }

    /// <summary>
    /// The other unit of a UniFi Building Bridge pair. The console lists one unit of a pair as a
    /// device and nests the other here, so this is the only place the second unit exists. It has
    /// a device's shape: its own uplink (the listed unit, or the switch it is wired to), and the
    /// far building's switch names it as ITS uplink. Null on every other device.
    /// </summary>
    [JsonPropertyName("peer_ubb")]
    public UniFiDeviceResponse? PeerUbb { get; set; }

    /// <summary>
    /// Device satisfaction score (0-100). Higher is better.
    /// Represents overall Wi-Fi experience quality.
    /// </summary>
    [JsonPropertyName("satisfaction")]
    public int? Satisfaction { get; set; }

    /// <summary>
    /// Whether spectrum scanning is currently active on this device
    /// </summary>
    [JsonPropertyName("spectrum_scanning")]
    public bool? SpectrumScanning { get; set; }

    /// <summary>
    /// Whether quickscan is currently active on this device
    /// </summary>
    [JsonPropertyName("quickscan_scanning")]
    public bool? QuickscanScanning { get; set; }

    /// <summary>
    /// Scan radio table - results from RF environment scans.
    /// May contain a dedicated scan radio (radio: "scan") on supported APs.
    /// </summary>
    [JsonPropertyName("scan_radio_table")]
    public List<ScanRadioEntry>? ScanRadioTable { get; set; }

    /// <summary>
    /// Whether this AP has a dedicated scan radio that can scan without disrupting clients.
    /// APs with dedicated scan hardware have an entry in scan_radio_table with radio="scan".
    /// </summary>
    public bool HasDedicatedScanRadio =>
        ScanRadioTable?.Any(s => s.Radio?.Equals("scan", StringComparison.OrdinalIgnoreCase) == true) ?? false;

    /// <summary>
    /// Whether this AP supports spectrum/RF environment scanning.
    /// All modern APs with scan_radio_table support quickscan; APs with dedicated
    /// scan radio can scan without impacting client connectivity.
    /// </summary>
    public bool SupportsSpectrumScan => ScanRadioTable != null;

    // Configuration
    [JsonPropertyName("config_network")]
    public ConfigNetwork? ConfigNetwork { get; set; }

    /// <summary>
    /// The gateway's address on its LAN side. Present on gateways; absent on everything else, and
    /// not the same as <see cref="Ip"/>, which is the WAN address on a gateway.
    /// </summary>
    [JsonPropertyName("lan_ip")]
    public string? LanIp { get; set; }

    /// <summary>
    /// LAN network configuration - only present on devices acting as the network gateway.
    /// UDM-family devices (including UX Express) won't have this when operating as APs.
    /// </summary>
    [JsonPropertyName("config_network_lan")]
    public ConfigNetworkLan? ConfigNetworkLan { get; set; }

    /// <summary>
    /// Whether Hardware Acceleration is enabled on the gateway.
    /// Only present on gateway devices.
    /// </summary>
    [JsonPropertyName("hardware_offload")]
    public bool? HardwareOffload { get; set; }

    /// <summary>
    /// Whether jumbo frames are enabled on this device.
    /// When the device is NOT in switch_exclusions, this shows false regardless of the global setting.
    /// Use GlobalSwitchSettings.GetEffectiveJumboFrames() to resolve the effective value.
    /// </summary>
    [JsonPropertyName("jumboframe_enabled")]
    public bool? JumboFrameEnabled { get; set; }

    /// <summary>
    /// Whether flow control is enabled on this device.
    /// When the device is NOT in switch_exclusions, this shows false regardless of the global setting.
    /// Use GlobalSwitchSettings.GetEffectiveFlowControl() to resolve the effective value.
    /// </summary>
    [JsonPropertyName("flowctrl_enabled")]
    public bool? FlowControlEnabled { get; set; }

    /// <summary>
    /// Per-WAN geo/ISP info keyed by WAN network group ("WAN", "WAN2", "WAN3").
    /// Each entry carries the resolved ISP name (e.g. "AT&amp;T Wireless"). Geo-IP
    /// derived, so it is the fallback carrier source behind <see cref="Mbb"/>.
    /// </summary>
    [JsonPropertyName("last_geo_info")]
    public Dictionary<string, WanGeoInfo>? LastGeoInfo { get; set; }

    /// <summary>
    /// The gateway's current per-WAN geo-IP lookup, keyed like <see cref="LastGeoInfo"/>. Unlike
    /// it, each entry carries the ASN: the one UniFi Network draws the ISP logo from.
    /// </summary>
    [VendorSpecific("UniFi", "stat/device geo_info: per-WAN geo-IP with asn, isp_name, isp_organization")]
    [JsonPropertyName("geo_info")]
    public Dictionary<string, WanGeoInfo>? GeoInfo { get; set; }

    /// <summary>
    /// Mobile-broadband (cellular) state, present on gateways/modems with an
    /// integrated or attached cellular radio. The SIM's networkoperator/spn is the
    /// preferred carrier source for a cellular WAN.
    /// </summary>
    [JsonPropertyName("mbb")]
    public MbbInfo? Mbb { get; set; }

    /// <summary>Total PoE draw in watts across the device's ports.</summary>
    [JsonPropertyName("total_used_power")]
    [JsonConverter(typeof(FlexibleDoubleConverter))]
    public double? TotalUsedPower { get; set; }

    /// <summary>The device's PoE budget in watts.</summary>
    [JsonPropertyName("total_max_power")]
    [JsonConverter(typeof(FlexibleDoubleConverter))]
    public double? TotalMaxPower { get; set; }

    /// <summary>The PoE budget the device can deliver now, after its power supply's limit.</summary>
    [JsonPropertyName("total_max_effective_power")]
    [JsonConverter(typeof(FlexibleDoubleConverter))]
    public double? TotalMaxEffectivePower { get; set; }

    /// <summary>The console's flag for a device close to its PoE budget.</summary>
    [JsonPropertyName("device_near_power_limit")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? DeviceNearPowerLimit { get; set; }

    /// <summary>The console's flag for a device close to its effective PoE budget.</summary>
    [JsonPropertyName("device_near_effective_power_limit")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? DeviceNearEffectivePowerLimit { get; set; }

    /// <summary>The console's flag for a device whose uplink port is near its PoE class limit.</summary>
    [JsonPropertyName("uplink_near_power_limit")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? UplinkNearPowerLimit { get; set; }

    /// <summary>Hops from the wired network: 1 for a device wired to the gateway's LAN, more behind mesh or switches.</summary>
    [JsonPropertyName("uplink_depth")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? UplinkDepth { get; set; }

    /// <summary>The device's STP priority as configured.</summary>
    [JsonPropertyName("stp_priority")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? StpPriority { get; set; }

    /// <summary>The device's STP version: "rstp", "stp", "mstp", "disabled".</summary>
    [JsonPropertyName("stp_version")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? StpVersion { get; set; }

    /// <summary>
    /// On a cellular modem plugged into a gateway WAN port: the network group ("WAN2") of that WAN,
    /// which the console writes on the modem's record. Absent on a modem tunneled over the LAN.
    /// </summary>
    [JsonPropertyName("wan_networkgroup")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? WanNetworkgroup { get; set; }

    /// <summary>
    /// On a cellular modem plugged into a gateway WAN port: that gateway's MAC, written by the
    /// console together with <see cref="WanNetworkgroup"/>.
    /// </summary>
    [JsonPropertyName("uci_connect_to")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? UciConnectTo { get; set; }

    /// <summary>A gateway's LAN networks, each with the IPv6 prefixes it hands out.</summary>
    [JsonPropertyName("network_table")]
    public List<GatewayNetworkTableEntry>? NetworkTable { get; set; }

    /// <summary>
    /// Captures additional JSON properties not mapped to typed properties.
    /// Used to extract WAN interface objects (wan, wan1, wan2, etc.) which are dynamic keys.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalData { get; set; }

    /// <summary>
    /// The STP part of port_overrides (as configured) and port_system_overrides (what the switch
    /// auto-detected), read from the extension data so the full override objects round-trip untouched.
    /// </summary>
    [VendorSpecific("UniFi", "port_overrides / port_system_overrides STP fields")]
    public (List<PortStpOverride> Configured, List<PortStpOverride> Detected) GetPortStpOverrides()
    {
        List<PortStpOverride> Read(string key)
        {
            if (AdditionalData == null || !AdditionalData.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.Array) return [];
            try { return JsonSerializer.Deserialize<List<PortStpOverride>>(el) ?? []; }
            catch (JsonException) { return []; }
        }
        return (Read("port_overrides"), Read("port_system_overrides"));
    }

    private static readonly Regex WanKeyPattern = new(@"^wan\d*$", RegexOptions.Compiled);

    /// <summary>
    /// Extracts WAN interface objects from AdditionalData.
    /// Matches any key starting with "wan" followed by optional digits (wan, wan1, wan2, wan3, etc.)
    /// </summary>
    public List<GatewayWanInterface> GetWanInterfaces()
    {
        var result = new List<GatewayWanInterface>();
        if (AdditionalData == null)
            return result;

        foreach (var kvp in AdditionalData)
        {
            if (!WanKeyPattern.IsMatch(kvp.Key))
                continue;

            if (kvp.Value.ValueKind != JsonValueKind.Object)
                continue;

            try
            {
                var info = JsonSerializer.Deserialize<GatewayWanInterface>(kvp.Value);
                if (info != null)
                {
                    info.Key = kvp.Key;
                    result.Add(info);
                }
            }
            catch (JsonException ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Failed to deserialize WAN interface '{kvp.Key}': {ex.Message}");
            }
        }

        return result;
    }
}

/// <summary>
/// The <c>vrrp</c> block of a gateway in a high-availability pair. UniFi writes it from the
/// gateway's inform; a failover changes only this, never the primary / shadow label.
/// </summary>
public class VrrpStatus
{
    /// <summary>VRRP state: "master", "backup", "fault", "init", "stop", or "unknown".</summary>
    [JsonPropertyName("state")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? State { get; set; }

    /// <summary>When the state last changed, as UniFi reports it.</summary>
    [JsonPropertyName("lastTransition")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? LastTransition { get; set; }
}

/// <summary>One LAN network in a gateway's network_table.</summary>
public class GatewayNetworkTableEntry
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>A static IPv6 network's gateway address with the prefix length (singular; PD networks use <see cref="Ipv6Subnets"/>).</summary>
    [JsonPropertyName("ipv6_subnet")]
    [JsonConverter(typeof(FlexibleStringListConverter))]
    public List<string>? Ipv6Subnet { get; set; }

    /// <summary>A Prefix Delegation network's gateway address in each delegated prefix, with the prefix length.</summary>
    [JsonPropertyName("ipv6_subnets")]
    [JsonConverter(typeof(FlexibleStringListConverter))]
    public List<string>? Ipv6Subnets { get; set; }
}

/// <summary>
/// Represents a WAN interface from the gateway device JSON.
/// These appear as dynamic keys (wan, wan1, wan2, wan3, etc.) on the device object.
/// </summary>
public class GatewayWanInterface
{
    /// <summary>
    /// The JSON key this was parsed from (e.g., "wan1", "wan2")
    /// </summary>
    [JsonIgnore]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>
    /// WAN type: "ethernet", "wireless_5g", "lte", "wireless_lte"
    /// </summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("up")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool Up { get; set; }

    [JsonPropertyName("ip")]
    public string? Ip { get; set; }

    /// <summary>The WAN's IPv6 addresses: global ones and link-local, without a prefix length.</summary>
    [JsonPropertyName("ipv6")]
    [JsonConverter(typeof(FlexibleStringListConverter))]
    public List<string>? Ipv6 { get; set; }

    [JsonPropertyName("latency")]
    public int? Latency { get; set; }

    [JsonPropertyName("availability")]
    public int? Availability { get; set; }

    /// <summary>
    /// Physical port backing this WAN (e.g., "eth4"). For VLAN-tagged or PPPoE
    /// connections this is the parent port, not the interface carrying the traffic.
    /// </summary>
    [JsonPropertyName("ifname")]
    public string? IfName { get; set; }

    /// <summary>
    /// Logical uplink interface carrying the WAN traffic (e.g., "eth4" for plain
    /// connections, "eth4.100" for VLAN-tagged, "ppp0" for PPPoE).
    /// </summary>
    [JsonPropertyName("uplink_ifname")]
    public string? UplinkIfName { get; set; }

    /// <summary>
    /// port_table index of the physical port backing this WAN. Absent for
    /// virtual WANs (GRE-tunneled cellular).
    /// </summary>
    [JsonPropertyName("port_idx")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? PortIdx { get; set; }

    /// <summary>
    /// Negotiated link speed of the WAN port in Mbps, when reported. Used for the
    /// flow-map WAN link speed label (falls back to the port_table speed).
    /// </summary>
    [JsonPropertyName("speed")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Speed { get; set; }

    /// <summary>
    /// Cumulative bytes received on this WAN interface since device boot.
    /// </summary>
    [JsonPropertyName("rx_bytes")]
    public long RxBytes { get; set; }

    /// <summary>
    /// Cumulative bytes transmitted on this WAN interface since device boot.
    /// </summary>
    [JsonPropertyName("tx_bytes")]
    public long TxBytes { get; set; }

    /// <summary>
    /// Whether this is a cellular WAN interface (5G, LTE)
    /// </summary>
    public bool IsCellular => Type is "wireless_5g" or "lte" or "wireless_lte";
}

/// <summary>Geo/ISP info for a WAN (last_geo_info entry, and the mbb SIM geo_info).</summary>
public class WanGeoInfo
{
    [JsonPropertyName("isp_name")]
    public string? IspName { get; set; }

    [JsonPropertyName("isp")]
    public string? Isp { get; set; }

    /// <summary>The WAN address's ASN; only the device-level geo_info carries it, and 0 means unknown.</summary>
    [JsonPropertyName("asn")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Asn { get; set; }

    /// <summary>Either field, whichever the source populated.</summary>
    public string? AnyName => string.IsNullOrWhiteSpace(IspName) ? Isp : IspName;
}

/// <summary>Mobile-broadband state with one entry per SIM slot.</summary>
public class MbbInfo
{
    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    [JsonPropertyName("sim")]
    public List<MbbSim>? Sim { get; set; }
}

/// <summary>A single cellular SIM slot's carrier identity.</summary>
public class MbbSim
{
    [JsonPropertyName("active")]
    public bool? Active { get; set; }

    /// <summary>Live serving-network operator (preferred over the SIM's SPN when roaming).</summary>
    [JsonPropertyName("networkoperator")]
    public string? NetworkOperator { get; set; }

    /// <summary>Service Provider Name from the SIM card.</summary>
    [JsonPropertyName("spn")]
    public string? Spn { get; set; }

    [JsonPropertyName("geo_info")]
    public WanGeoInfo? GeoInfo { get; set; }

    /// <summary>Best carrier name for this SIM: serving operator, then SPN, then geo ISP.</summary>
    public string? CarrierName =>
        new[] { NetworkOperator, Spn, GeoInfo?.AnyName }
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
}

public class EthernetPort
{
    [JsonPropertyName("mac")]
    public string Mac { get; set; } = string.Empty;

    [JsonPropertyName("num_port")]
    public int NumPort { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
}

public class SwitchPort
{
    [JsonPropertyName("port_idx")]
    public int PortIdx { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Linux interface name (eth0, eth4, etc.) - stable across user renames of Name.
    /// Used to join UniFi port_table entries to SNMP per-interface results.
    /// </summary>
    [JsonPropertyName("ifname")]
    public string? IfName { get; set; }

    [JsonPropertyName("port_poe")]
    public bool PortPoe { get; set; }

    [JsonPropertyName("poe_enable")]
    public bool PoeEnable { get; set; }

    [JsonPropertyName("poe_mode")]
    public string? PoeMode { get; set; }

    [JsonPropertyName("poe_power")]
    public string? PoePower { get; set; }

    [JsonPropertyName("poe_voltage")]
    public string? PoeVoltage { get; set; }

    [JsonPropertyName("speed")]
    public int Speed { get; set; }

    /// <summary>Negotiated duplex. Null when the console omits it.</summary>
    [JsonPropertyName("full_duplex")]
    public bool? FullDuplex { get; set; }

    /// <summary>
    /// Whether auto-negotiation is enabled for this port.
    /// When false, speed is forced/manually configured.
    /// </summary>
    [JsonPropertyName("autoneg")]
    public bool Autoneg { get; set; } = true;

    [JsonPropertyName("up")]
    public bool Up { get; set; }

    [JsonPropertyName("enable")]
    public bool Enable { get; set; }

    [JsonPropertyName("media")]
    public string? Media { get; set; }

    [JsonPropertyName("tx_bytes")]
    public long TxBytes { get; set; }

    [JsonPropertyName("rx_bytes")]
    public long RxBytes { get; set; }

    [JsonPropertyName("tx_packets")]
    public long TxPackets { get; set; }

    [JsonPropertyName("rx_packets")]
    public long RxPackets { get; set; }

    /// <summary>
    /// Parent port index if this port is a LAG (Link Aggregation Group) child member.
    /// When set, this port's traffic is aggregated under the parent port.
    /// The UniFi API sends false (boolean) when not aggregated, or an integer (parent port index) when aggregated.
    /// </summary>
    [JsonPropertyName("aggregated_by")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? AggregatedBy { get; set; }

    /// <summary>
    /// LAG group identifier. Present on both parent and child ports of a LAG.
    /// </summary>
    [JsonPropertyName("lag_idx")]
    public int? LagIdx { get; set; }

    /// <summary>
    /// Whether this port is an uplink (WAN) port.
    /// Present on gateway devices to identify WAN interfaces.
    /// </summary>
    [JsonPropertyName("is_uplink")]
    public bool IsUplink { get; set; }

    /// <summary>
    /// IP address assigned to this port (present on gateway WAN ports).
    /// For WAN ports this is the public-facing IP from DHCP or static config.
    /// </summary>
    [JsonPropertyName("ip")]
    public string? Ip { get; set; }

    /// <summary>
    /// Network name for this port (e.g., "wan", "wan2", "lan").
    /// Used to identify which network/WAN interface the port belongs to.
    /// </summary>
    [JsonPropertyName("network_name")]
    public string? NetworkName { get; set; }

    /// <summary>
    /// OS-level interface name backing this port (e.g., "ethN" or "ethN.M"
    /// for VLAN-tagged uplinks). UniFi populates this on uplink entries in
    /// port_table so callers don't have to guess the kernel device name.
    /// </summary>
    [JsonPropertyName("uplink_ifname")]
    public string? UplinkIfName { get; set; }

    // VLAN trunk configuration fields

    /// <summary>
    /// Port forwarding mode: "customize" = trunk, "native" = access port, "disabled" = disabled
    /// </summary>
    [JsonPropertyName("forward")]
    public string? Forward { get; set; }

    /// <summary>
    /// Tagged VLAN management: "custom" = trunk (allows specific VLANs), "block_all" = access (no tagged VLANs)
    /// </summary>
    [JsonPropertyName("tagged_vlan_mgmt")]
    public string? TaggedVlanMgmt { get; set; }

    /// <summary>
    /// Network config IDs excluded from this trunk port.
    /// Allowed VLANs = All Networks - ExcludedNetworkConfIds
    /// Empty list means all VLANs are allowed.
    /// </summary>
    [JsonPropertyName("excluded_networkconf_ids")]
    public List<string>? ExcludedNetworkConfIds { get; set; }

    /// <summary>
    /// Native VLAN network config ID for this port
    /// </summary>
    [JsonPropertyName("native_networkconf_id")]
    public string? NativeNetworkConfId { get; set; }

    [JsonPropertyName("flow_control_enabled")]
    public bool? FlowControlEnabled { get; set; }

    /// <summary>
    /// Port profile ID if a port profile is assigned to this port.
    /// When set, the port profile settings override the port's direct settings.
    /// </summary>
    [JsonPropertyName("portconf_id")]
    public string? PortConfId { get; set; }

    /// <summary>
    /// Whether port security (MAC restriction) is enabled on this port.
    /// When true, only devices with MACs in PortSecurityMacAddresses can connect.
    /// </summary>
    [JsonPropertyName("port_security_enabled")]
    public bool PortSecurityEnabled { get; set; }

    /// <summary>
    /// List of MAC addresses allowed on this port when PortSecurityEnabled is true.
    /// </summary>
    [JsonPropertyName("port_security_mac_address")]
    public List<string>? PortSecurityMacAddresses { get; set; }

    /// <summary>
    /// MAC of the UniFi device this port is locked to (Lock Port to UniFi Device,
    /// UniFi Network 10.6.101+ with switch firmware 7.6.2+). Null when not locked.
    /// </summary>
    [JsonPropertyName("trusted_port_mac")]
    public string? TrustedPortMac { get; set; }

    // SFP / DDM (Digital Diagnostic Monitoring) — UniFi exposes these on ports populated
    // by an SFP module. Used by NO's monitoring subsystem (spec 5.9) to track GPON ONT
    // and other SFP optical levels over time.

    /// <summary>True if an SFP/SFP+ module is detected in this port.</summary>
    [JsonPropertyName("sfp_found")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? SfpFound { get; set; }

    /// <summary>Receive optical power in dBm (negative values are normal — typical OK range -3 to -25).</summary>
    [JsonPropertyName("sfp_rxpower")]
    [JsonConverter(typeof(FlexibleDoubleConverter))]
    [VendorSpecific("UniFi", "SFP DDM value, units dBm")]
    public double? SfpRxPower { get; set; }

    /// <summary>Transmit optical power in dBm.</summary>
    [JsonPropertyName("sfp_txpower")]
    [JsonConverter(typeof(FlexibleDoubleConverter))]
    [VendorSpecific("UniFi", "SFP DDM value, units dBm")]
    public double? SfpTxPower { get; set; }

    /// <summary>Laser bias current in mA.</summary>
    [JsonPropertyName("sfp_current")]
    [JsonConverter(typeof(FlexibleDoubleConverter))]
    [VendorSpecific("UniFi", "SFP DDM value, units mA")]
    public double? SfpCurrent { get; set; }

    /// <summary>SFP module temperature in degrees Celsius.</summary>
    [JsonPropertyName("sfp_temperature")]
    [JsonConverter(typeof(FlexibleDoubleConverter))]
    [VendorSpecific("UniFi", "SFP DDM value, units °C")]
    public double? SfpTemperature { get; set; }

    /// <summary>SFP module supply voltage in volts.</summary>
    [JsonPropertyName("sfp_voltage")]
    [JsonConverter(typeof(FlexibleDoubleConverter))]
    [VendorSpecific("UniFi", "SFP DDM value, units V")]
    public double? SfpVoltage { get; set; }

    /// <summary>SFP module part / model identifier string.</summary>
    [JsonPropertyName("sfp_part")]
    public string? SfpPart { get; set; }

    /// <summary>SFP module vendor name.</summary>
    [JsonPropertyName("sfp_vendor")]
    public string? SfpVendor { get; set; }

    /// <summary>SFP module compliance type (e.g., "1000BASE-LX", "PON").</summary>
    [JsonPropertyName("sfp_compliance")]
    public string? SfpCompliance { get; set; }

    // Link health counters and state (LAN Health). Switches carry all of them; gateways and the
    // USW-Flex-Mini omit link_down_count and the STP fields.

    /// <summary>Receive errors (CRC/FCS) since the port's counters last reset.</summary>
    [JsonPropertyName("rx_errors")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? RxErrors { get; set; }

    /// <summary>Transmit errors since the port's counters last reset.</summary>
    [JsonPropertyName("tx_errors")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? TxErrors { get; set; }

    /// <summary>Received frames the port dropped.</summary>
    [JsonPropertyName("rx_dropped")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? RxDropped { get; set; }

    /// <summary>Frames the port dropped on transmit (egress queue full).</summary>
    [JsonPropertyName("tx_dropped")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? TxDropped { get; set; }

    /// <summary>Broadcast frames received.</summary>
    [JsonPropertyName("rx_broadcast")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? RxBroadcast { get; set; }

    /// <summary>Multicast frames received.</summary>
    [JsonPropertyName("rx_multicast")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? RxMulticast { get; set; }

    /// <summary>Broadcast frames sent.</summary>
    [JsonPropertyName("tx_broadcast")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? TxBroadcast { get; set; }

    /// <summary>Multicast frames sent.</summary>
    [JsonPropertyName("tx_multicast")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? TxMulticast { get; set; }

    /// <summary>Times the link went down since the switch booted. Switches only.</summary>
    [JsonPropertyName("link_down_count")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    [VendorSpecific("UniFi", "Switch port_table only; absent on gateways and the USW-Flex-Mini")]
    public long? LinkDownCount { get; set; }

    /// <summary>STP port state: "forwarding", "blocking", "learning", "disabled".</summary>
    [JsonPropertyName("stp_state")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? StpState { get; set; }

    /// <summary>STP port role: "root", "designated", "alternate", "backup", "disabled".</summary>
    [JsonPropertyName("stp_role")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? StpRole { get; set; }

    /// <summary>Whether STP treats the port as an Edge port now (auto-detected or forced).</summary>
    [JsonPropertyName("stp_edge_port")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? StpEdgePort { get; set; }

    /// <summary>STP state changes per MST instance.</summary>
    [JsonPropertyName("stp_state_change_count")]
    [JsonConverter(typeof(FlexibleObjectListConverter<StpStateChangeCount>))]
    public List<StpStateChangeCount>? StpStateChangeCount { get; set; }

    /// <summary>STP path cost of the port.</summary>
    [JsonPropertyName("stp_pathcost")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? StpPathCost { get; set; }

    /// <summary>The port's anomaly count as Port Anomalies reports it; -1 when not evaluated.</summary>
    [JsonPropertyName("anomalies")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Anomalies { get; set; }

    /// <summary>Port Anomalies custom anomaly count.</summary>
    [JsonPropertyName("custom_anomalies")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? CustomAnomalies { get; set; }

    /// <summary>Supported speeds as a bitmask; decode with <see cref="PortSpeedCaps"/>.</summary>
    [JsonPropertyName("speed_caps")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    [VendorSpecific("UniFi", "Bitmask: 0/1 10 H/F, 2/3 100 H/F, 4/5 1000 H/F, 6 2500, 7 5000, 8 10000, 13 25000, 20 autoneg")]
    public long? SpeedCaps { get; set; }

    /// <summary>Draw in milliamps; arrives as a string.</summary>
    [JsonPropertyName("poe_current")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? PoeCurrent { get; set; }

    /// <summary>The powered device's class, e.g. "Class 4".</summary>
    [JsonPropertyName("poe_class")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? PoeClass { get; set; }

    /// <summary>Whether the PoE detection and power-up succeeded.</summary>
    [JsonPropertyName("poe_good")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? PoeGood { get; set; }

    /// <summary>MAC addresses learned on the port.</summary>
    [JsonPropertyName("mac_table_count")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? MacTableCount { get; set; }

    /// <summary>Receive flow control (pause frames honored) as negotiated.</summary>
    [JsonPropertyName("flowctrl_rx")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? FlowControlRx { get; set; }

    /// <summary>Transmit flow control (pause frames sent) as negotiated.</summary>
    [JsonPropertyName("flowctrl_tx")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? FlowControlTx { get; set; }

    /// <summary>Whether jumbo frames are on for the port.</summary>
    [JsonPropertyName("jumbo")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? Jumbo { get; set; }

    /// <summary>Broadcast storm control on.</summary>
    [JsonPropertyName("stormctrl_bcast_enabled")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? StormControlBroadcast { get; set; }

    /// <summary>Multicast storm control on.</summary>
    [JsonPropertyName("stormctrl_mcast_enabled")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? StormControlMulticast { get; set; }

    /// <summary>Unknown unicast storm control on.</summary>
    [JsonPropertyName("stormctrl_ucast_enabled")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? StormControlUnicast { get; set; }

    /// <summary>Whether STP runs on the port.</summary>
    [JsonPropertyName("stp_port_mode")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? StpPortMode { get; set; }

    /// <summary>Link Debounce set to Auto (UniFi Network's default).</summary>
    [JsonPropertyName("link_debounce_auto")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? LinkDebounceAuto { get; set; }

    /// <summary>Link Debounce in ms when set to Manual; 0 with Auto off is Off.</summary>
    [JsonPropertyName("link_debounce")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? LinkDebounceMs { get; set; }

    /// <summary>Energy Efficient Ethernet (EEE) on the port.</summary>
    [JsonPropertyName("eee_enabled")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? EeeEnabled { get; set; }

    /// <summary>The device last seen on the port, with when the port last linked to it.</summary>
    [JsonPropertyName("last_connection")]
    [JsonConverter(typeof(FlexibleObjectConverter<PortLastConnection>))]
    public PortLastConnection? LastConnection { get; set; }

    /// <summary>Port operating mode: "switch", "mirror", "aggregate".</summary>
    [JsonPropertyName("op_mode")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? OpMode { get; set; }

    /// <summary>LACP member state on an aggregated port.</summary>
    [JsonPropertyName("lacp_state")]
    [JsonConverter(typeof(FlexibleObjectListConverter<JsonElement>))]
    public List<JsonElement>? LacpState { get; set; }
}

/// <summary>The STP part of a port override: configured or auto-detected Edge state, and BPDU guard.</summary>
public class PortStpOverride
{
    [JsonPropertyName("port_idx")]
    [JsonConverter(typeof(FlexibleNonNullableIntConverter))]
    public int PortIdx { get; set; }

    /// <summary>"enabled" (Edge), "disabled" (Infrastructure), "auto".</summary>
    [JsonPropertyName("stp_edge_state")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? StpEdgeState { get; set; }

    /// <summary>What the switch detected for an auto port: "enabled" or "disabled".</summary>
    [JsonPropertyName("stp_edge_state_auto_detected")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? StpEdgeStateAutoDetected { get; set; }

    [JsonPropertyName("stp_bpdu_guard_enabled")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? StpBpduGuardEnabled { get; set; }

    [JsonPropertyName("stp_port_mode")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? StpPortMode { get; set; }
}

/// <summary>STP state changes on one MST instance.</summary>
public class StpStateChangeCount
{
    [JsonPropertyName("change_count")]
    [JsonConverter(typeof(FlexibleLongConverter))]
    public long ChangeCount { get; set; }

    [JsonPropertyName("mst")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Mst { get; set; }
}

/// <summary>The device last seen on a port.</summary>
public class PortLastConnection
{
    [JsonPropertyName("mac")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Mac { get; set; }

    /// <summary>Epoch seconds the port last linked to this device.</summary>
    [JsonPropertyName("connected_at")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? ConnectedAt { get; set; }

    [JsonPropertyName("last_seen")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? LastSeen { get; set; }
}

/// <summary>Decodes a port's <c>speed_caps</c> bitmask (bit layout from the UniFi Network 11.1 port tables).</summary>
[VendorSpecific("UniFi", "speed_caps bit layout")]
public static class PortSpeedCaps
{
    private static readonly (int Bit, int Mbps)[] FullDuplexBits =
        [(1, 10), (3, 100), (5, 1000), (6, 2500), (7, 5000), (8, 10000), (13, 25000)];

    /// <summary>Every full-duplex speed the port supports, ascending.</summary>
    public static IReadOnlyList<int> Speeds(long? caps) =>
        caps is not long c ? [] : FullDuplexBits.Where(b => (c & (1L << b.Bit)) != 0).Select(b => b.Mbps).ToList();

    /// <summary>The fastest speed the port supports, or null when the console reports no caps.</summary>
    public static int? MaxMbps(long? caps) => Speeds(caps) is { Count: > 0 } s ? s[^1] : null;
}

/// <summary>
/// One LLDP neighbor from a device's lldp_table.
/// </summary>
public class UniFiLldpEntry
{
    /// <summary>Neighbor chassis ID; a MAC address when the subtype is "mac" or "local".</summary>
    [JsonPropertyName("chassis_id")]
    public string? ChassisId { get; set; }

    /// <summary>Chassis ID subtype: "mac", "local", and others.</summary>
    [JsonPropertyName("chassis_id_subtype")]
    public string? ChassisIdSubtype { get; set; }

    /// <summary>Neighbor's port ID.</summary>
    [JsonPropertyName("port_id")]
    public string? PortId { get; set; }

    /// <summary>Local port index the neighbor was seen on.</summary>
    [JsonPropertyName("local_port_idx")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? LocalPortIdx { get; set; }

    /// <summary>Local interface name the neighbor was seen on (e.g. "eth1").</summary>
    [JsonPropertyName("local_port_name")]
    public string? LocalPortName { get; set; }

    /// <summary>Whether the neighbor is on a wired port.</summary>
    [JsonPropertyName("is_wired")]
    public bool IsWired { get; set; }
}

public class UplinkInfo
{
    /// <summary>
    /// Interface name of the active uplink. On gateways some firmwares put the
    /// active WAN's logical interface here (e.g. "eth6.100"); others put a
    /// bridge here and the WAN interface in uplink_ifname instead.
    /// </summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>OS-level interface name of the active uplink, when reported.</summary>
    [JsonPropertyName("ifname")]
    public string? IfName { get; set; }

    /// <summary>
    /// Logical uplink interface of the active WAN on gateways (e.g. "ppp0" for
    /// PPPoE). Firmware-dependent; may be absent when name carries it.
    /// </summary>
    [JsonPropertyName("uplink_ifname")]
    public string? UplinkIfName { get; set; }

    [JsonPropertyName("uplink_mac")]
    public string UplinkMac { get; set; } = string.Empty;

    [JsonPropertyName("uplink_remote_port")]
    [JsonConverter(typeof(FlexibleNonNullableIntConverter))]
    public int UplinkRemotePort { get; set; }

    /// <summary>
    /// Local port index on this device that connects to the upstream device.
    /// For wired uplinks, this is the physical port number. Not present for wireless uplinks.
    /// </summary>
    [JsonPropertyName("port_idx")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? PortIdx { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("up")]
    public bool Up { get; set; }

    [JsonPropertyName("speed")]
    [JsonConverter(typeof(FlexibleNonNullableIntConverter))]
    public int Speed { get; set; }

    [JsonPropertyName("full_duplex")]
    public bool FullDuplex { get; set; }

    /// <summary>
    /// TX rate for wireless uplinks in Kbps. On an MLO mesh backhaul this is the SUM over
    /// <see cref="MloLinks"/>, not the STA link's own rate.
    /// </summary>
    [JsonPropertyName("tx_rate")]
    [JsonConverter(typeof(FlexibleLongConverter))]
    public long TxRate { get; set; }

    /// <summary>
    /// RX rate for wireless uplinks in Kbps. On an MLO mesh backhaul this is the SUM over
    /// <see cref="MloLinks"/>, not the STA link's own rate.
    /// </summary>
    [JsonPropertyName("rx_rate")]
    [JsonConverter(typeof(FlexibleLongConverter))]
    public long RxRate { get; set; }

    /// <summary>
    /// Radio band for wireless uplinks (ng=2.4GHz, na=5GHz, 6e=6GHz). On an MLO mesh backhaul
    /// this, channel, and signal describe only the STA link; see <see cref="MloLinks"/>.
    /// </summary>
    [JsonPropertyName("radio")]
    public string? RadioBand { get; set; }

    /// <summary>
    /// Channel for wireless uplinks
    /// </summary>
    [JsonPropertyName("channel")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Channel { get; set; }

    /// <summary>
    /// Whether this is a Multi-Link Operation (MLO) connection (Wi-Fi 7)
    /// </summary>
    [JsonPropertyName("is_mlo")]
    public bool? IsMlo { get; set; }

    /// <summary>
    /// Signal strength in dBm for wireless uplinks
    /// </summary>
    [JsonPropertyName("signal")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Signal { get; set; }

    /// <summary>
    /// Noise floor in dBm for wireless uplinks
    /// </summary>
    [JsonPropertyName("noise")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Noise { get; set; }

    /// <summary>Cumulative bytes this device has sent over its uplink, toward the parent.</summary>
    [JsonPropertyName("tx_bytes")]
    [JsonConverter(typeof(FlexibleLongConverter))]
    public long TxBytes { get; set; }

    /// <summary>Cumulative bytes this device has received over its uplink, from the parent.</summary>
    [JsonPropertyName("rx_bytes")]
    [JsonConverter(typeof(FlexibleLongConverter))]
    public long RxBytes { get; set; }

    /// <summary>
    /// Per-link detail of an MLO mesh backhaul, the child's own account: every link, with the
    /// signal as the CHILD measures it. The block's top-level name/radio/channel/signal describe
    /// only the STA link. Absent on wired uplinks and classic (single-link) backhauls.
    /// </summary>
    [JsonPropertyName("mlo_links")]
    public List<UplinkMloLink>? MloLinks { get; set; }
}

/// <summary>
/// One link of an MLO mesh backhaul as the child reports it in uplink.mlo_links. Rates are the
/// child's perspective (TX toward the parent) and signal is the child's own reading; the
/// parent's downlink_table carries the same link seen from the other end.
/// </summary>
public class UplinkMloLink
{
    /// <summary>STA backhaul interface carrying this link (e.g. "vwiresta4")</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Radio band code (ng=2.4GHz, na=5GHz, 6e=6GHz)</summary>
    [JsonPropertyName("radio")]
    public string? Radio { get; set; }

    [JsonPropertyName("channel")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Channel { get; set; }

    /// <summary>Signal in dBm as the child measures it</summary>
    [JsonPropertyName("signal")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Signal { get; set; }

    [JsonPropertyName("rssi")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Rssi { get; set; }

    /// <summary>Link rate in Kbps, child toward parent</summary>
    [JsonPropertyName("tx_rate")]
    public long TxRate { get; set; }

    /// <summary>Link rate in Kbps, parent toward child</summary>
    [JsonPropertyName("rx_rate")]
    public long RxRate { get; set; }

    [JsonPropertyName("tx_bytes")]
    public long TxBytes { get; set; }

    [JsonPropertyName("rx_bytes")]
    public long RxBytes { get; set; }

    [JsonPropertyName("tx_packets")]
    public long TxPackets { get; set; }

    [JsonPropertyName("rx_packets")]
    public long RxPackets { get; set; }
}

public class DeviceStats
{
    [JsonPropertyName("tx_bytes")]
    public long TxBytes { get; set; }

    [JsonPropertyName("rx_bytes")]
    public long RxBytes { get; set; }

    [JsonPropertyName("tx_packets")]
    public long TxPackets { get; set; }

    [JsonPropertyName("rx_packets")]
    public long RxPackets { get; set; }
}

public class SystemStats
{
    [JsonPropertyName("cpu")]
    public string? Cpu { get; set; }

    [JsonPropertyName("mem")]
    public string? Mem { get; set; }

    [JsonPropertyName("uptime")]
    public string? Uptime { get; set; }

    [JsonPropertyName("loadavg_1")]
    public double? LoadAvg1 { get; set; }

    [JsonPropertyName("loadavg_5")]
    public double? LoadAvg5 { get; set; }

    [JsonPropertyName("loadavg_15")]
    public double? LoadAvg15 { get; set; }
}

public class SystemStatsSimple
{
    [JsonPropertyName("cpu")]
    public System.Text.Json.JsonElement? Cpu { get; set; }

    [JsonPropertyName("mem")]
    public System.Text.Json.JsonElement? Mem { get; set; }

    [JsonPropertyName("uptime")]
    public System.Text.Json.JsonElement? Uptime { get; set; }
}

public class ConfigNetwork
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("ip")]
    public string? Ip { get; set; }
}

/// <summary>
/// LAN network configuration - only present on gateway devices that manage networks.
/// Used to distinguish actual gateways from UDM-family devices operating as APs.
/// </summary>
public class ConfigNetworkLan
{
    [JsonPropertyName("dhcp_enabled")]
    public bool? DhcpEnabled { get; set; }

    [JsonPropertyName("cidr")]
    public string? Cidr { get; set; }
}

/// <summary>
/// Port override configuration from device port_overrides array.
/// Contains per-port VLAN and profile configuration that may differ from defaults.
/// </summary>
public class PortOverride
{
    [JsonPropertyName("port_idx")]
    public int PortIdx { get; set; }

    [JsonPropertyName("native_networkconf_id")]
    public string? NativeNetworkConfId { get; set; }

    [JsonPropertyName("voice_networkconf_id")]
    public string? VoiceNetworkConfId { get; set; }

    [JsonPropertyName("tagged_networkconf_ids")]
    public List<string>? TaggedNetworkConfIds { get; set; }

    [JsonPropertyName("portconf_id")]
    public string? PortConfId { get; set; }
}

/// <summary>
/// Radio configuration entry from radio_table - per-radio settings
/// </summary>
public class RadioTableEntry
{
    /// <summary>
    /// Radio identifier (wifi0, wifi1, wifi2)
    /// </summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Radio band code: ng=2.4GHz, na=5GHz, 6e=6GHz
    /// </summary>
    [JsonPropertyName("radio")]
    public string Radio { get; set; } = string.Empty;

    /// <summary>
    /// Current channel number (or "auto")
    /// </summary>
    [JsonPropertyName("channel")]
    public object? Channel { get; set; }

    /// <summary>
    /// Channel width in MHz (20, 40, 80, 160)
    /// </summary>
    [JsonPropertyName("ht")]
    public int? ChannelWidth { get; set; }

    /// <summary>
    /// TX power mode: auto, medium, high, low, custom
    /// </summary>
    [JsonPropertyName("tx_power_mode")]
    public string? TxPowerMode { get; set; }

    /// <summary>
    /// Minimum TX power in dBm
    /// </summary>
    [JsonPropertyName("min_txpower")]
    public int? MinTxPower { get; set; }

    /// <summary>
    /// Maximum TX power in dBm
    /// </summary>
    [JsonPropertyName("max_txpower")]
    public int? MaxTxPower { get; set; }

    /// <summary>
    /// Number of spatial streams
    /// </summary>
    [JsonPropertyName("nss")]
    public int? Nss { get; set; }

    /// <summary>
    /// Antenna gain in dBi
    /// </summary>
    [JsonPropertyName("antenna_gain")]
    public int? AntennaGain { get; set; }

    /// <summary>
    /// Current antenna gain being used
    /// </summary>
    [JsonPropertyName("current_antenna_gain")]
    public int? CurrentAntennaGain { get; set; }

    /// <summary>
    /// Whether using built-in antenna
    /// </summary>
    [JsonPropertyName("builtin_antenna")]
    public bool? BuiltinAntenna { get; set; }

    /// <summary>
    /// Active antenna mode ID. Links to antenna_table[].id on the parent device.
    /// -1 means not applicable (indoor APs with "Combined" antenna only).
    /// </summary>
    [JsonPropertyName("antenna_id")]
    public int? AntennaId { get; set; }

    /// <summary>
    /// Whether min RSSI (client steering) is enabled
    /// </summary>
    [JsonPropertyName("min_rssi_enabled")]
    public bool? MinRssiEnabled { get; set; }

    /// <summary>
    /// Minimum RSSI threshold for client steering (dBm)
    /// </summary>
    [JsonPropertyName("min_rssi")]
    public int? MinRssi { get; set; }

    /// <summary>
    /// Whether Roaming Assistant (soft roaming via BSS transition) is enabled (5 GHz only)
    /// </summary>
    [JsonPropertyName("assisted_roaming_enabled")]
    public bool? AssistedRoamingEnabled { get; set; }

    /// <summary>
    /// Roaming Assistant RSSI threshold (dBm) - clients below this get BSS transition request
    /// </summary>
    [JsonPropertyName("assisted_roaming_rssi")]
    public int? AssistedRoamingRssi { get; set; }

    /// <summary>
    /// Whether hard noise floor is enabled
    /// </summary>
    [JsonPropertyName("hard_noise_floor_enabled")]
    public bool? HardNoiseFloorEnabled { get; set; }

    /// <summary>
    /// Whether DFS channels are available
    /// </summary>
    [JsonPropertyName("has_dfs")]
    public bool? HasDfs { get; set; }

    /// <summary>
    /// Whether FCC DFS is available
    /// </summary>
    [JsonPropertyName("has_fccdfs")]
    public bool? HasFccDfs { get; set; }

    /// <summary>
    /// Radio capabilities bitmask
    /// </summary>
    [JsonPropertyName("radio_caps")]
    public long? RadioCaps { get; set; }

    /// <summary>
    /// Radio capabilities bitmask (extended)
    /// </summary>
    [JsonPropertyName("radio_caps2")]
    public long? RadioCaps2 { get; set; }

    /// <summary>
    /// Whether the radio supports 802.11be (Wi-Fi 7).
    /// Required for MLO (Multi-Link Operation) support.
    /// </summary>
    [JsonPropertyName("is_11be")]
    public bool Is11Be { get; set; }
}

/// <summary>
/// Radio statistics entry from radio_table_stats - per-radio runtime metrics
/// </summary>
public class RadioTableStats
{
    /// <summary>
    /// Radio identifier (wifi0, wifi1, wifi2)
    /// </summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Radio band code: ng=2.4GHz, na=5GHz, 6e=6GHz
    /// </summary>
    [JsonPropertyName("radio")]
    public string Radio { get; set; } = string.Empty;

    /// <summary>
    /// Current channel number
    /// </summary>
    [JsonPropertyName("channel")]
    public int? Channel { get; set; }

    /// <summary>
    /// Operating channel width in MHz (the width the radio is actually running at right now).
    /// Distinct from radio_table's configured "ht" - a mesh backhaul radio can be configured
    /// for 160 MHz but negotiate down to the parent's width (e.g. 80 MHz) on the link.
    /// </summary>
    [JsonPropertyName("bw")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Bw { get; set; }

    /// <summary>
    /// Extension channel for 40MHz+ widths
    /// </summary>
    [JsonPropertyName("extchannel")]
    public int? ExtChannel { get; set; }

    /// <summary>
    /// Last channel before any change
    /// </summary>
    [JsonPropertyName("last_channel")]
    public int? LastChannel { get; set; }

    /// <summary>
    /// Current TX power in dBm
    /// </summary>
    [JsonPropertyName("tx_power")]
    public int? TxPower { get; set; }

    /// <summary>
    /// Satisfaction score for this radio (0-100)
    /// </summary>
    [JsonPropertyName("satisfaction")]
    public int? Satisfaction { get; set; }

    /// <summary>
    /// Number of connected clients on this radio
    /// </summary>
    [JsonPropertyName("num_sta")]
    public int? NumSta { get; set; }

    /// <summary>
    /// Total TX packets
    /// </summary>
    [JsonPropertyName("tx_packets")]
    public long? TxPackets { get; set; }

    /// <summary>
    /// TX retries count
    /// </summary>
    [JsonPropertyName("tx_retries")]
    public long? TxRetries { get; set; }

    /// <summary>
    /// TX retries as percentage of total TX
    /// </summary>
    [JsonPropertyName("tx_retries_pct")]
    public double? TxRetriesPct { get; set; }

    /// <summary>
    /// Channel utilization total (0-100)
    /// </summary>
    [JsonPropertyName("cu_total")]
    public int? CuTotal { get; set; }

    /// <summary>
    /// Channel utilization from self (0-100)
    /// </summary>
    [JsonPropertyName("cu_self_rx")]
    public int? CuSelfRx { get; set; }

    /// <summary>
    /// Channel utilization from self TX (0-100)
    /// </summary>
    [JsonPropertyName("cu_self_tx")]
    public int? CuSelfTx { get; set; }

    /// <summary>
    /// Interference level (0-100)
    /// </summary>
    [JsonPropertyName("interference")]
    public int? Interference { get; set; }

    /// <summary>
    /// Guest TX packets
    /// </summary>
    [JsonPropertyName("guest-tx_packets")]
    public long? GuestTxPackets { get; set; }

    /// <summary>
    /// Guest TX retries
    /// </summary>
    [JsonPropertyName("guest-tx_retries")]
    public long? GuestTxRetries { get; set; }

    /// <summary>
    /// User TX packets
    /// </summary>
    [JsonPropertyName("user-tx_packets")]
    public long? UserTxPackets { get; set; }

    /// <summary>
    /// User TX retries
    /// </summary>
    [JsonPropertyName("user-tx_retries")]
    public long? UserTxRetries { get; set; }
}

/// <summary>
/// Antenna mode entry from antenna_table - available antenna configurations.
/// Present on outdoor APs with switchable modes (Internal, OMNI, etc.)
/// </summary>
public class AntennaTableEntry
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("default")]
    public bool IsDefault { get; set; }

    /// <summary>Gain for wifi0 radio (typically 2.4 GHz)</summary>
    [JsonPropertyName("wifi0_gain")]
    public int? Wifi0Gain { get; set; }

    /// <summary>Gain for wifi1 radio (typically 5 GHz)</summary>
    [JsonPropertyName("wifi1_gain")]
    public int? Wifi1Gain { get; set; }

    /// <summary>Gain for wifi2 radio (typically 6 GHz)</summary>
    [JsonPropertyName("wifi2_gain")]
    public int? Wifi2Gain { get; set; }
}

/// <summary>
/// Virtual AP table entry - per-SSID/radio statistics
/// </summary>
public class VapTableEntry
{
    /// <summary>
    /// SSID name
    /// </summary>
    [JsonPropertyName("essid")]
    public string Essid { get; set; } = string.Empty;

    /// <summary>
    /// BSSID (MAC address of this VAP)
    /// </summary>
    [JsonPropertyName("bssid")]
    public string Bssid { get; set; } = string.Empty;

    /// <summary>
    /// Radio band code: ng=2.4GHz, na=5GHz, 6e=6GHz
    /// </summary>
    [JsonPropertyName("radio")]
    public string Radio { get; set; } = string.Empty;

    /// <summary>
    /// Radio name (wifi0, wifi1, wifi2)
    /// </summary>
    [JsonPropertyName("radio_name")]
    public string? RadioName { get; set; }

    /// <summary>
    /// Channel number
    /// </summary>
    [JsonPropertyName("channel")]
    public int? Channel { get; set; }

    /// <summary>
    /// Extension channel for 40MHz+ widths
    /// </summary>
    [JsonPropertyName("extchannel")]
    public int? ExtChannel { get; set; }

    /// <summary>
    /// TX power in dBm
    /// </summary>
    [JsonPropertyName("tx_power")]
    public int? TxPower { get; set; }

    /// <summary>
    /// Usage state: "active" or other
    /// </summary>
    [JsonPropertyName("usage")]
    public string? Usage { get; set; }

    /// <summary>
    /// Number of connected clients on this VAP
    /// </summary>
    [JsonPropertyName("num_sta")]
    public int? NumSta { get; set; }

    /// <summary>
    /// Satisfaction score (0-100)
    /// </summary>
    [JsonPropertyName("satisfaction")]
    public int? Satisfaction { get; set; }

    /// <summary>
    /// Average client signal strength (dBm)
    /// </summary>
    [JsonPropertyName("avg_client_signal")]
    public int? AvgClientSignal { get; set; }

    /// <summary>
    /// Whether this is a guest network
    /// </summary>
    [JsonPropertyName("is_guest")]
    public bool? IsGuest { get; set; }

    /// <summary>
    /// Network configuration ID
    /// </summary>
    [JsonPropertyName("networkconf_id")]
    public string? NetworkConfId { get; set; }

    // Traffic stats
    [JsonPropertyName("rx_bytes")]
    public long? RxBytes { get; set; }

    [JsonPropertyName("tx_bytes")]
    public long? TxBytes { get; set; }

    [JsonPropertyName("rx_packets")]
    public long? RxPackets { get; set; }

    [JsonPropertyName("tx_packets")]
    public long? TxPackets { get; set; }

    [JsonPropertyName("rx_errors")]
    public long? RxErrors { get; set; }

    [JsonPropertyName("tx_errors")]
    public long? TxErrors { get; set; }

    [JsonPropertyName("rx_dropped")]
    public long? RxDropped { get; set; }

    [JsonPropertyName("tx_dropped")]
    public long? TxDropped { get; set; }

    /// <summary>
    /// TX retries count
    /// </summary>
    [JsonPropertyName("tx_retries")]
    public long? TxRetries { get; set; }

    /// <summary>
    /// WiFi TX attempts
    /// </summary>
    [JsonPropertyName("wifi_tx_attempts")]
    public long? WifiTxAttempts { get; set; }

    /// <summary>
    /// WiFi TX dropped
    /// </summary>
    [JsonPropertyName("wifi_tx_dropped")]
    public long? WifiTxDropped { get; set; }

    /// <summary>
    /// TX latency moving average stats
    /// </summary>
    [JsonPropertyName("wifi_tx_latency_mov")]
    public WifiTxLatency? WifiTxLatencyMov { get; set; }
}

/// <summary>
/// WiFi TX latency statistics
/// </summary>
public class WifiTxLatency
{
    [JsonPropertyName("avg")]
    public double? Avg { get; set; }

    [JsonPropertyName("min")]
    public double? Min { get; set; }

    [JsonPropertyName("max")]
    public double? Max { get; set; }

    [JsonPropertyName("total")]
    public long? Total { get; set; }

    [JsonPropertyName("total_count")]
    public long? TotalCount { get; set; }
}

/// <summary>
/// Scan radio entry from scan_radio_table - RF environment scan results
/// </summary>
public class ScanRadioEntry
{
    /// <summary>
    /// Radio name (wifi0, wifi1, wifi2, wifi3 for dedicated scan radio)
    /// </summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>
    /// Radio band code: ng=2.4GHz, na=5GHz, 6e=6GHz, or "scan" for dedicated scan radio
    /// </summary>
    [JsonPropertyName("radio")]
    public string Radio { get; set; } = string.Empty;

    /// <summary>
    /// Scanning state
    /// </summary>
    [JsonPropertyName("scanning")]
    public bool? Scanning { get; set; }

    /// <summary>
    /// Radio capabilities bitmask
    /// </summary>
    [JsonPropertyName("radio_caps")]
    public long? RadioCaps { get; set; }

    /// <summary>
    /// Radio capabilities bitmask (extended)
    /// </summary>
    [JsonPropertyName("radio_caps2")]
    public long? RadioCaps2 { get; set; }

    /// <summary>
    /// Spectrum table with per-channel scan results
    /// </summary>
    [JsonPropertyName("spectrum_table")]
    public List<SpectrumEntry>? SpectrumTable { get; set; }

    /// <summary>Unix time (seconds) the spectrum_table was last populated.</summary>
    [JsonPropertyName("spectrum_table_time")]
    public long? SpectrumTableTime { get; set; }
}

/// <summary>
/// Response item from GET /api/s/{site}/stat/spectrum-scan/{mac} - per-AP RF spectrum scan
/// results (per-channel utilization/interference across each band), held from the AP's last scan.
/// </summary>
public class UniFiSpectrumScanResponse
{
    [JsonPropertyName("mac")]
    public string Mac { get; set; } = string.Empty;

    /// <summary>One entry per radio (radio = "ng"/"na"/"6e"), each with its own spectrum_table.</summary>
    [JsonPropertyName("scans")]
    public List<ScanRadioEntry>? Scans { get; set; }

    /// <summary>State of the most recent quick-scan on this AP (whether one is still running).</summary>
    [JsonPropertyName("quick_scan_state")]
    public UniFiQuickScanState? QuickScanState { get; set; }
}

/// <summary>Quick-scan progress state from the spectrum-scan endpoint.</summary>
public class UniFiQuickScanState
{
    /// <summary>True while a quick-scan is still in progress (results not yet final).</summary>
    [JsonPropertyName("in_progress")]
    public bool InProgress { get; set; }
}

/// <summary>
/// Spectrum entry with per-channel RF environment data
/// </summary>
public class SpectrumEntry
{
    /// <summary>
    /// Channel number
    /// </summary>
    [JsonPropertyName("channel")]
    public int Channel { get; set; }

    /// <summary>
    /// Channel width in MHz
    /// </summary>
    [JsonPropertyName("width")]
    public int? Width { get; set; }

    /// <summary>
    /// Channel utilization percentage
    /// </summary>
    [JsonPropertyName("utilization")]
    public int? Utilization { get; set; }

    /// <summary>
    /// Interference level (dBm noise/interference floor for the channel)
    /// </summary>
    [JsonPropertyName("interference")]
    public int? Interference { get; set; }

    /// <summary>Number of other BSSIDs the scan detected on this channel.</summary>
    [JsonPropertyName("other_bss_count")]
    public int? OtherBssCount { get; set; }

    /// <summary>Number of samples the scan collected for this channel (0 = stale/unsampled).</summary>
    [JsonPropertyName("total_samples")]
    public int? TotalSamples { get; set; }

    /// <summary>
    /// Whether this is a DFS channel
    /// </summary>
    [JsonPropertyName("is_dfs")]
    public bool? IsDfs { get; set; }

    /// <summary>
    /// DFS state if applicable
    /// </summary>
    [JsonPropertyName("dfs_state")]
    public string? DfsState { get; set; }
}

/// <summary>
/// Response from GET /api/s/{site}/stat/rogueap - Neighboring Wi-Fi networks detected by APs
/// </summary>
public class UniFiRogueApResponse
{
    /// <summary>
    /// SSID of the neighboring network (may be empty for hidden networks)
    /// </summary>
    [JsonPropertyName("essid")]
    public string Essid { get; set; } = string.Empty;

    /// <summary>
    /// BSSID (MAC address) of the neighboring network
    /// </summary>
    [JsonPropertyName("bssid")]
    public string Bssid { get; set; } = string.Empty;

    /// <summary>
    /// Channel number
    /// </summary>
    [JsonPropertyName("channel")]
    public int Channel { get; set; }

    /// <summary>
    /// Channel width in MHz
    /// </summary>
    [JsonPropertyName("bw")]
    public int? Width { get; set; }

    /// <summary>
    /// Signal strength in dBm
    /// </summary>
    [JsonPropertyName("signal")]
    public int? Signal { get; set; }

    /// <summary>
    /// RSSI value
    /// </summary>
    [JsonPropertyName("rssi")]
    public int? Rssi { get; set; }

    /// <summary>
    /// Noise floor in dBm
    /// </summary>
    [JsonPropertyName("noise")]
    public int? Noise { get; set; }

    /// <summary>
    /// MAC of the AP that detected this network
    /// </summary>
    [JsonPropertyName("ap_mac")]
    public string ApMac { get; set; } = string.Empty;

    /// <summary>
    /// Radio band code: ng=2.4GHz, na=5GHz, 6e=6GHz
    /// </summary>
    [JsonPropertyName("band")]
    public string Band { get; set; } = string.Empty;

    /// <summary>
    /// Radio code (ng, na, 6e)
    /// </summary>
    [JsonPropertyName("radio")]
    public string Radio { get; set; } = string.Empty;

    /// <summary>
    /// Whether this is a Ubiquiti device
    /// </summary>
    [JsonPropertyName("is_ubnt")]
    public bool IsUbnt { get; set; }

    /// <summary>
    /// Whether this is marked as rogue
    /// </summary>
    [JsonPropertyName("is_rogue")]
    public bool IsRogue { get; set; }

    /// <summary>
    /// Whether this is an ad-hoc network
    /// </summary>
    [JsonPropertyName("is_adhoc")]
    public bool IsAdhoc { get; set; }

    /// <summary>
    /// Security type description
    /// </summary>
    [JsonPropertyName("security")]
    public string? Security { get; set; }

    /// <summary>
    /// Last seen timestamp (Unix seconds)
    /// </summary>
    [JsonPropertyName("last_seen")]
    public long? LastSeen { get; set; }

    /// <summary>
    /// Report time (Unix seconds)
    /// </summary>
    [JsonPropertyName("report_time")]
    public long? ReportTime { get; set; }

    /// <summary>
    /// Center frequency in MHz
    /// </summary>
    [JsonPropertyName("center_freq")]
    public int? CenterFreq { get; set; }

    /// <summary>
    /// Frequency in MHz
    /// </summary>
    [JsonPropertyName("freq")]
    public int? Freq { get; set; }

    /// <summary>
    /// OUI (manufacturer) of the device
    /// </summary>
    [JsonPropertyName("oui")]
    public string? Oui { get; set; }

    /// <summary>
    /// Age of the reading in seconds
    /// </summary>
    [JsonPropertyName("age")]
    public int? Age { get; set; }
}

/// <summary>
/// Entry in a parent AP's downlink_table representing a mesh child connection.
/// Contains the parent's perspective of signal, rates, and other stats.
/// </summary>
public class DownlinkTableEntry
{
    /// <summary>BSSID/vwire MAC of the mesh child (NOT the base MAC)</summary>
    [JsonPropertyName("mac")]
    public string Mac { get; set; } = string.Empty;

    /// <summary>Base MAC / serial number of the mesh child (matches device MAC)</summary>
    [JsonPropertyName("serialno")]
    public string? SerialNo { get; set; }

    /// <summary>
    /// MLD (multi-link device) MAC of the mesh child, i.e. its base MAC. On an MLO mesh
    /// backhaul the parent lists one entry PER LINK, all sharing this value.
    /// </summary>
    [JsonPropertyName("mld_mac")]
    public string? MldMac { get; set; }

    /// <summary>Whether this entry is one link of an MLO (Wi-Fi 7 multi-link) mesh backhaul</summary>
    [JsonPropertyName("is_mlo")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? IsMlo { get; set; }

    /// <summary>
    /// Whether this link carries traffic right now. A Building Bridge lists its 60 GHz link and
    /// its 5 GHz fallback side by side; only one is active.
    /// </summary>
    [JsonPropertyName("active")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? Active { get; set; }

    /// <summary>Signal strength as seen by the parent AP (dBm)</summary>
    [JsonPropertyName("signal")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Signal { get; set; }

    /// <summary>Noise floor (dBm)</summary>
    [JsonPropertyName("noise")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Noise { get; set; }

    /// <summary>RSSI (positive value)</summary>
    [JsonPropertyName("rssi")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Rssi { get; set; }

    /// <summary>TX rate from parent to child (Kbps)</summary>
    [JsonPropertyName("tx_rate")]
    public long TxRate { get; set; }

    /// <summary>RX rate from child to parent (Kbps)</summary>
    [JsonPropertyName("rx_rate")]
    public long RxRate { get; set; }

    /// <summary>Radio band (na=5GHz, ng=2.4GHz, 6e=6GHz)</summary>
    [JsonPropertyName("radio")]
    public string? Radio { get; set; }

    /// <summary>Channel number</summary>
    [JsonPropertyName("channel")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Channel { get; set; }

    /// <summary>The parent's uplink VAP for this peer (vwireapN).</summary>
    [JsonPropertyName("name")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Name { get; set; }

    /// <summary>Seconds this peer link has been associated; a drop is a re-association.</summary>
    [JsonPropertyName("uptime")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? Uptime { get; set; }

    /// <summary>The parent's transmit retries to this peer, since association.</summary>
    [JsonPropertyName("tx_retries")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? TxRetries { get; set; }

    /// <summary>The parent's transmit attempts to this peer, since association.</summary>
    [JsonPropertyName("wifi_tx_attempts")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? WifiTxAttempts { get; set; }

    /// <summary>Bytes per second the parent sends to this peer now.</summary>
    [JsonPropertyName("tx_bytes-r")]
    [JsonConverter(typeof(FlexibleDoubleConverter))]
    public double? TxBytesRate { get; set; }

    /// <summary>Bytes per second the parent receives from this peer now.</summary>
    [JsonPropertyName("rx_bytes-r")]
    [JsonConverter(typeof(FlexibleDoubleConverter))]
    public double? RxBytesRate { get; set; }

    /// <summary>Frames the parent dropped to this peer after its retries, since association.</summary>
    [JsonPropertyName("wifi_tx_dropped")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? WifiTxDropped { get; set; }
}
