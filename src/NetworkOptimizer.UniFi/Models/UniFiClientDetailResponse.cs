using System.Text.Json.Serialization;

namespace NetworkOptimizer.UniFi.Models;

/// <summary>
/// Response from V2 client APIs: /clients/active and /clients/history
/// Used for both active clients (with current IP) and historical clients (with last_ip)
/// </summary>
public class UniFiClientDetailResponse
{
    [JsonPropertyName("id")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("mac")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string Mac { get; set; } = string.Empty;

    [JsonPropertyName("site_id")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string SiteId { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Name { get; set; }

    [JsonPropertyName("display_name")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? DisplayName { get; set; }

    [JsonPropertyName("hostname")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Hostname { get; set; }

    [JsonPropertyName("oui")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Oui { get; set; }

    [JsonPropertyName("model_name")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? ModelName { get; set; }

    [JsonPropertyName("type")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Type { get; set; }  // "WIRED", "WIRELESS", "TELEPORT"

    /// <summary>The VPN server a client of type VPN is on: "wireguard-server", "openvpn-server", "l2tp-server", "pptp-server".</summary>
    [JsonPropertyName("vpn_type")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? VpnType { get; set; }

    [JsonPropertyName("status")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Status { get; set; }  // "online", "offline"

    /// <summary>
    /// Whether this console's UniFi apps own the device (a Protect camera adopted here, a UNAS in Drive).
    /// A separate UniFi OS console on the LAN, such as a CloudKey running its own apps, reads false even
    /// though stat/sta gives it a product_line. Listed only when the request includes UniFi devices.
    /// </summary>
    [JsonPropertyName("unifi_device")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool UnifiDevice { get; set; }

    /// <summary>
    /// Connection tags, e.g. "connected_unifi_client", "connected_unifi_protect_client", "connected_wired_client".
    /// </summary>
    [JsonPropertyName("tags")]
    [JsonConverter(typeof(FlexibleStringListConverter))]
    public List<string>? Tags { get; set; }

    [JsonPropertyName("is_wired")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool IsWired { get; set; }

    [JsonPropertyName("is_guest")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool IsGuest { get; set; }

    [JsonPropertyName("blocked")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool Blocked { get; set; }

    // IP addresses
    [JsonPropertyName("ip")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Ip { get; set; }

    [JsonPropertyName("last_ip")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? LastIp { get; set; }

    [JsonPropertyName("fixed_ip")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? FixedIp { get; set; }

    /// <summary>
    /// Gets the best available IP address (ip > last_ip > fixed_ip)
    /// </summary>
    [JsonIgnore]
    public string? BestIp => Ip ?? LastIp ?? FixedIp;

    [JsonPropertyName("use_fixedip")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool UseFixedIp { get; set; }

    // Network info (active clients use network_id/network_name, history uses last_connection_*)
    [JsonPropertyName("network_id")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? NetworkId { get; set; }

    [JsonPropertyName("network_name")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? NetworkName { get; set; }

    // Last connection info (history clients)
    [JsonPropertyName("last_uplink_mac")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? LastUplinkMac { get; set; }

    [JsonPropertyName("last_uplink_name")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? LastUplinkName { get; set; }

    [JsonPropertyName("last_uplink_remote_port")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? LastUplinkRemotePort { get; set; }

    [JsonPropertyName("last_connection_network_id")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? LastConnectionNetworkId { get; set; }

    [JsonPropertyName("last_connection_network_name")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? LastConnectionNetworkName { get; set; }

    [JsonPropertyName("virtual_network_override_enabled")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool VirtualNetworkOverrideEnabled { get; set; }

    [JsonPropertyName("virtual_network_override_id")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? VirtualNetworkOverrideId { get; set; }

    /// <summary>
    /// The network an offline client belongs to: its virtual network override when that is on, else the one it last
    /// connected on. UniFi can keep another network as the last one for a client with an override.
    /// </summary>
    [JsonIgnore]
    public string? OfflineNetworkId =>
        VirtualNetworkOverrideEnabled && !string.IsNullOrEmpty(VirtualNetworkOverrideId) ? VirtualNetworkOverrideId
        : !string.IsNullOrEmpty(LastConnectionNetworkId) ? LastConnectionNetworkId : NetworkId;

    /// <summary>Whether the override names another network than the last one, so the last IP can be from either.</summary>
    [JsonIgnore]
    public bool OverrideDiffersFromLast =>
        !string.IsNullOrEmpty(LastConnectionNetworkId) && !string.Equals(OfflineNetworkId, LastConnectionNetworkId, StringComparison.OrdinalIgnoreCase);

    // Timestamps (Unix epoch seconds)
    [JsonPropertyName("first_seen")]
    [JsonConverter(typeof(FlexibleLongConverter))]
    public long FirstSeen { get; set; }

    [JsonPropertyName("last_seen")]
    [JsonConverter(typeof(FlexibleLongConverter))]
    public long LastSeen { get; set; }

    // Fingerprint data (nested object)
    [JsonPropertyName("fingerprint")]
    [JsonConverter(typeof(FlexibleObjectConverter<ClientFingerprintData>))]
    public ClientFingerprintData? Fingerprint { get; set; }

    // Notes
    [JsonPropertyName("note")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Note { get; set; }

    [JsonPropertyName("noted")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool Noted { get; set; }

    // DNS
    [JsonPropertyName("local_dns_record")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? LocalDnsRecord { get; set; }

    [JsonPropertyName("local_dns_record_enabled")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool LocalDnsRecordEnabled { get; set; }

    // AP Lock settings
    /// <summary>
    /// Whether this client is locked to a specific AP.
    /// </summary>
    [JsonPropertyName("fixed_ap_enabled")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? FixedApEnabled { get; set; }

    /// <summary>
    /// MAC address of the AP this client is locked to.
    /// Only relevant when FixedApEnabled is true.
    /// </summary>
    [JsonPropertyName("fixed_ap_mac")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? FixedApMac { get; set; }
}

/// <summary>
/// Fingerprint data from client history response
/// </summary>
public class ClientFingerprintData
{
    [JsonPropertyName("dev_cat")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? DevCat { get; set; }

    [JsonPropertyName("dev_family")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? DevFamily { get; set; }

    [JsonPropertyName("dev_id")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? DevId { get; set; }

    [JsonPropertyName("dev_vendor")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? DevVendor { get; set; }

    [JsonPropertyName("os_name")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? OsName { get; set; }

    [JsonPropertyName("os_class")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? OsClass { get; set; }

    [JsonPropertyName("has_override")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool HasOverride { get; set; }

    [JsonPropertyName("dev_id_override")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? DevIdOverride { get; set; }

    [JsonPropertyName("computed_dev_id")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? ComputedDevId { get; set; }

    [JsonPropertyName("computed_engine")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? ComputedEngine { get; set; }

    [JsonPropertyName("confidence")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? Confidence { get; set; }
}
