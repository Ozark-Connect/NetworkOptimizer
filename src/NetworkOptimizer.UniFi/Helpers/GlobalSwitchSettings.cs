using System.Text.Json;
using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.UniFi.Helpers;

/// <summary>
/// Resolved global switch settings with exclusion-aware device lookups.
/// Devices listed in switch_exclusions use their own device-level settings;
/// all other devices inherit from the global values.
/// </summary>
[VendorSpecific("UniFi", "Parses UniFi settings JSON 'data' array with 'key' discriminator (global_switch)")]
public class GlobalSwitchSettings
{
    public bool JumboFramesEnabled { get; init; }
    public bool FlowControlEnabled { get; init; }

    /// <summary>
    /// Network IDs with Device Isolation (ACL) enabled.
    /// Null means the setting was missing or unreadable; an empty collection means no networks are enabled.
    /// </summary>
    public IReadOnlyCollection<string>? DeviceIsolationNetworkIds { get; init; }

    /// <summary>
    /// Configured L3 Network Isolation pairs in source-to-destination order.
    /// Null means the setting was missing or unreadable.
    /// </summary>
    public IReadOnlyList<(string Source, string Destination)>? L3IsolationPairs { get; init; }

    private HashSet<string> ExcludedMacs { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Parse from settings JSON (the root response from GetSettingsRawAsync).
    /// Looks for the "global_switch" object in the data array.
    /// Returns null if settings unavailable.
    /// </summary>
    public static GlobalSwitchSettings? FromSettingsJson(JsonDocument? settingsData) =>
        settingsData == null ? null : FromSettingsJson(settingsData.RootElement);

    /// <summary>
    /// Parse the global switch settings from the root of a UniFi settings response.
    /// Returns null if the global switch settings are absent.
    /// </summary>
    public static GlobalSwitchSettings? FromSettingsJson(JsonElement settingsData)
    {
        foreach (var item in settingsData.UnwrapDataArray())
        {
            if (item.ValueKind != JsonValueKind.Object || item.GetStringOrNull("key") != "global_switch")
                continue;

            bool jumbo = item.TryGetProperty("jumboframe_enabled", out var jf) &&
                         jf.ValueKind == JsonValueKind.True;

            bool flowCtrl = item.TryGetProperty("flowctrl_enabled", out var fc) &&
                            fc.ValueKind == JsonValueKind.True;

            var excludedMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (item.TryGetProperty("switch_exclusions", out var exclusions) &&
                exclusions.ValueKind == JsonValueKind.Array)
            {
                foreach (var mac in exclusions.EnumerateArray())
                {
                    var macStr = mac.ValueKind == JsonValueKind.String ? mac.GetString() : null;
                    if (!string.IsNullOrEmpty(macStr))
                        excludedMacs.Add(macStr);
                }
            }

            return new GlobalSwitchSettings
            {
                JumboFramesEnabled = jumbo,
                FlowControlEnabled = flowCtrl,
                DeviceIsolationNetworkIds = item.GetPropertyOrNull("acl_device_isolation") is { ValueKind: JsonValueKind.Array } ids &&
                    ids.EnumerateArray().All(id => id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString()))
                        ? ids.EnumerateArray().Select(id => id.GetString()!).ToArray()
                        : null,
                L3IsolationPairs = ReadL3IsolationPairs(item),
                ExcludedMacs = excludedMacs
            };
        }

        return null;
    }

    private static IReadOnlyList<(string Source, string Destination)>? ReadL3IsolationPairs(JsonElement settings)
    {
        if (settings.GetPropertyOrNull("acl_l3_isolation") is not { ValueKind: JsonValueKind.Array } entries)
            return null;

        var pairs = new List<(string, string)>();
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || entry.GetStringOrNull("source_network") is not { } source ||
                string.IsNullOrWhiteSpace(source) ||
                entry.GetPropertyOrNull("destination_networks") is not { ValueKind: JsonValueKind.Array } destinations)
                return null;

            foreach (var destination in destinations.EnumerateArray())
            {
                if (destination.ValueKind != JsonValueKind.String || destination.GetString() is not { } id ||
                    string.IsNullOrWhiteSpace(id))
                    return null;
                pairs.Add((source, id));
            }
        }
        return pairs;
    }

    /// <summary>
    /// Get the effective jumbo frames setting for a specific device.
    /// If device MAC is excluded from global settings, uses device-level value.
    /// Otherwise uses the global value.
    /// </summary>
    public bool GetEffectiveJumboFrames(UniFiDeviceResponse device)
    {
        if (ExcludedMacs.Contains(device.Mac))
            return device.JumboFrameEnabled == true;
        return JumboFramesEnabled;
    }

    /// <summary>
    /// Get the effective flow control setting for a specific device.
    /// If device MAC is excluded from global settings, uses device-level value.
    /// Otherwise uses the global value.
    /// </summary>
    public bool GetEffectiveFlowControl(UniFiDeviceResponse device)
    {
        if (ExcludedMacs.Contains(device.Mac))
            return device.FlowControlEnabled == true;
        return FlowControlEnabled;
    }

    /// <summary>
    /// Whether a device MAC is in the exclusion list (uses device-specific settings).
    /// </summary>
    public bool IsExcluded(string mac) => ExcludedMacs.Contains(mac);

    /// <summary>
    /// Get all excluded MAC addresses.
    /// </summary>
    public IReadOnlyCollection<string> GetExcludedMacs() => ExcludedMacs;
}
