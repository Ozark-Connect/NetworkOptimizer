using System.Text.Json.Serialization;

namespace NetworkOptimizer.UniFi.Models;

/// <summary>
/// Response from GET /api/s/{site}/rest/wlanconf
/// Represents a WLAN (WiFi network) configuration
/// </summary>
public class UniFiWlanConfig
{
    [JsonPropertyName("_id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("is_guest")]
    public bool IsGuest { get; set; }

    [JsonPropertyName("hide_ssid")]
    public bool HideSsid { get; set; }

    [JsonPropertyName("security")]
    public string? Security { get; set; }

    /// <summary>WPA3 on a password network; Enhanced Open (OWE) when <see cref="Security"/> is open.</summary>
    [JsonPropertyName("wpa3_support")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? Wpa3Support { get; set; }

    [JsonPropertyName("wpa_mode")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? WpaMode { get; set; }

    /// <summary>WPA2/WPA3 on a password network, Enhanced Open with Transition on an open one.</summary>
    [JsonPropertyName("wpa3_transition")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? Wpa3Transition { get; set; }

    /// <summary>
    /// MLO (Multi-Link Operation) - Wi-Fi 7 feature that allows simultaneous
    /// transmission across multiple bands for improved throughput.
    /// </summary>
    [JsonPropertyName("mlo_enabled")]
    public bool MloEnabled { get; set; }

    [JsonPropertyName("fast_roaming_enabled")]
    public bool FastRoamingEnabled { get; set; }

    [JsonPropertyName("bss_transition")]
    public bool BssTransition { get; set; }

    [JsonPropertyName("l2_isolation")]
    public bool L2Isolation { get; set; }

    /// <summary>
    /// Band steering - prefer 5GHz over 2.4GHz
    /// </summary>
    [JsonPropertyName("no2ghz_oui")]
    public bool No2ghzOui { get; set; }

    /// <summary>
    /// Enabled bands: ["2g", "5g", "6g"]
    /// </summary>
    [JsonPropertyName("wlan_bands")]
    public List<string>? WlanBands { get; set; }

    // Minimum rate settings
    [JsonPropertyName("minrate_ng_enabled")]
    public bool MinrateNgEnabled { get; set; }

    [JsonPropertyName("minrate_ng_data_rate_kbps")]
    public int MinrateNgDataRateKbps { get; set; }

    [JsonPropertyName("minrate_na_enabled")]
    public bool MinrateNaEnabled { get; set; }

    [JsonPropertyName("minrate_na_data_rate_kbps")]
    public int MinrateNaDataRateKbps { get; set; }

    [JsonPropertyName("minrate_ng_advertising_rates")]
    public bool MinrateNgAdvertisingRates { get; set; }

    [JsonPropertyName("minrate_na_advertising_rates")]
    public bool MinrateNaAdvertisingRates { get; set; }

    [JsonPropertyName("roaming_assistant_na_enabled")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? RoamingAssistantNaEnabled { get; set; }

    [JsonPropertyName("roaming_assistant_na_rssi")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? RoamingAssistantNaRssi { get; set; }

    [JsonPropertyName("roaming_assistant_6e_enabled")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? RoamingAssistant6eEnabled { get; set; }

    [JsonPropertyName("roaming_assistant_6e_rssi")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? RoamingAssistant6eRssi { get; set; }

    /// <summary>
    /// AP group mode: "all" means broadcast on all APs, otherwise check ap_group_ids
    /// </summary>
    [JsonPropertyName("ap_group_mode")]
    public string? ApGroupMode { get; set; }

    /// <summary>
    /// AP group IDs that broadcast this WLAN (when ap_group_mode != "all")
    /// </summary>
    [JsonPropertyName("ap_group_ids")]
    public List<string>? ApGroupIds { get; set; }

    /// <summary>
    /// Network configuration ID that this WLAN is bound to.
    /// Links the WLAN to its associated network/VLAN.
    /// </summary>
    [JsonPropertyName("networkconf_id")]
    public string? NetworkConfId { get; set; }

    /// <summary>
    /// Whether Private Pre-Shared Keys (PPSK) are enabled.
    /// When enabled, different passwords route to different VLANs.
    /// </summary>
    [JsonPropertyName("private_preshared_keys_enabled")]
    public bool PrivatePresharedKeysEnabled { get; set; }

    /// <summary>
    /// Private Pre-Shared Key configurations.
    /// Each entry maps a password to a network/VLAN.
    /// </summary>
    [JsonPropertyName("private_preshared_keys")]
    public List<PrivatePresharedKey>? PrivatePresharedKeys { get; set; }
}

/// <summary>
/// A Private Pre-Shared Key entry that maps a password to a network/VLAN.
/// </summary>
public class PrivatePresharedKey
{
    /// <summary>
    /// The network configuration ID this PPSK routes to.
    /// </summary>
    [JsonPropertyName("networkconf_id")]
    public string? NetworkConfId { get; set; }
}
