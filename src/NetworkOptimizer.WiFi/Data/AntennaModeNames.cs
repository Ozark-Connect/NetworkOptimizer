using NetworkOptimizer.Core;

namespace NetworkOptimizer.WiFi.Data;

/// <summary>
/// The antenna mode names the rest of the app keys on ("OMNI", "Internal", "Panel", "Narrow", "Wide").
/// </summary>
[VendorSpecific("UniFi", "antenna_table names: older AP firmware reports OMNI / Internal; newer reports the Network app's labels")]
public static class AntennaModeNames
{
    // The Network app's own labels for antenna_table entries (11.1 web UI COMMON_*_ANTENNA), mapped to the older names.
    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["External - Omni"] = "OMNI",
        ["Built-in"] = "Internal",
        ["Panel Antenna"] = "Panel",
        ["Reflector (Narrow Angle) - High Gain"] = "Narrow",
        ["Reflector (Wide Angle) - Medium Gain"] = "Wide",
    };

    /// <summary>
    /// The app's name for an antenna_table entry's name. A name already in that form, or one with no mapping
    /// ("External - Custom", "Combined"), passes through unchanged.
    /// </summary>
    public static string? Canonical(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return name;
        return Labels.TryGetValue(name.Trim(), out var canonical) ? canonical : name;
    }
}
