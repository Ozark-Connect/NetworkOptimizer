using System.Text.RegularExpressions;
using NetworkOptimizer.Core.Enums;

namespace NetworkOptimizer.Audit.Services;

/// <summary>
/// Vendors whose cameras and security systems need the internet to work, so the audit places them on an
/// IoT VLAN instead of a Security VLAN. A site can add its own on top of the built-in ones.
/// </summary>
public static class CloudSecurityVendors
{
    // Whole words, so "Springfield" does not match "ring".
    private static readonly Regex CamerasAndSystems = new(
        @"\b(ring|nest|google|wyze|blink|arlo|simplisafe|tp-link|canary|furbo|liftmaster|chamberlain|myq)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Never move these to the list above: they also sell local IP cameras, which belong on a Security VLAN.
    private static readonly Regex SystemsOnly = new(
        @"\b(honeywell|resideo|ademco)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Whether the built-in list covers this vendor for a camera or a security system.</summary>
    public static bool IsBuiltIn(string vendor, ClientDeviceCategory category) =>
        CamerasAndSystems.IsMatch(vendor)
        || (category == ClientDeviceCategory.SecuritySystem && SystemsOnly.IsMatch(vendor));

    /// <summary>
    /// Whether a vendor name, from UniFi's fingerprint or the MAC OUI, is one the site added. Matches whole
    /// words, so the fingerprint's "Lorex" also covers the OUI's "Lorex Technology Inc.".
    /// </summary>
    public static bool IsAdded(string vendor, IEnumerable<string> added) =>
        added.Any(a => !string.IsNullOrWhiteSpace(a)
            // Lookarounds, not \b: a name can start or end with a symbol, where \b does not match.
            && Regex.IsMatch(vendor, $@"(?<!\w){Regex.Escape(a.Trim())}(?!\w)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
}
