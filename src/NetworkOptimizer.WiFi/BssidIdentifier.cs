namespace NetworkOptimizer.WiFi;

/// <summary>
/// Identifies hidden or unknown SSIDs based on BSSID patterns.
/// </summary>
public static class BssidIdentifier
{
    /// <summary>
    /// Known BSSID prefixes mapped to likely device/network types.
    /// Key is uppercase BSSID prefix (e.g., "62:45"), value is the friendly name.
    /// </summary>
    private static readonly Dictionary<string, string> KnownPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        // Xbox Wi-Fi Direct uses locally administered addresses starting with 62:45
        ["62:45"] = "Xbox Wi-Fi Direct",
        // Wi-Fi Aware (NAN) sends its Cluster ID, 50:6F:9A:01:xx:xx, in the BSSID field
        ["50:6F:9A:01"] = "Wi-Fi Aware",
    };

    /// <summary>
    /// Try to identify a hidden SSID based on its BSSID.
    /// </summary>
    /// <param name="bssid">The BSSID (MAC address) of the network</param>
    /// <returns>A friendly name if identified, null otherwise</returns>
    public static string? IdentifyByBssid(string? bssid)
    {
        if (string.IsNullOrEmpty(bssid))
            return null;

        // Normalize: uppercase, ensure colon separators
        var normalized = NormalizeBssid(bssid);
        if (normalized == null)
            return null;

        // Check prefixes from longest to shortest for most specific match
        foreach (var (prefix, name) in KnownPrefixes.OrderByDescending(kvp => kvp.Key.Length))
        {
            if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return name;
        }

        return null;
    }

    /// <summary>
    /// Get a display name for a network, using BSSID identification for hidden SSIDs.
    /// </summary>
    /// <param name="ssid">The SSID (may be null/empty for hidden networks)</param>
    /// <param name="bssid">The BSSID</param>
    /// <returns>SSID if available, identified name if hidden and known, or "(Hidden)" otherwise</returns>
    public static string GetDisplayName(string? ssid, string? bssid) => GetDisplayName(ssid, bssid, null);

    /// <summary>
    /// Get a display name for a network, also naming a hidden Wi-Fi Direct BSSID after the site client
    /// it derives from (see <see cref="WiFiDirectClientMac"/>).
    /// </summary>
    /// <param name="ssid">The SSID (may be null/empty for hidden networks)</param>
    /// <param name="bssid">The BSSID</param>
    /// <param name="clientNamesByMac">Site client names keyed by MAC in any common format; null skips the client match</param>
    public static string GetDisplayName(string? ssid, string? bssid, IReadOnlyDictionary<string, string>? clientNamesByMac)
    {
        if (!string.IsNullOrEmpty(ssid))
            return ssid;

        var identified = IdentifyByBssid(bssid);
        if (identified != null)
            return $"(Hidden: {identified})";

        if (clientNamesByMac is { Count: > 0 }
            && WiFiDirectClientMac(bssid) is { } clientMac
            && clientNamesByMac.TryGetValue(clientMac, out var clientName)
            && !string.IsNullOrWhiteSpace(clientName))
            return $"(Hidden: Wi-Fi Direct, {clientName})";

        return "(Hidden)";
    }

    /// <summary>
    /// Indexes client names by normalized MAC for <see cref="GetDisplayName(string?, string?, IReadOnlyDictionary{string, string}?)"/>.
    /// The first name for a MAC wins; entries without a parseable MAC or a name are skipped.
    /// </summary>
    public static Dictionary<string, string> IndexClientNames(IEnumerable<(string? Mac, string? Name)> clients)
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (mac, name) in clients)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(mac)) continue;
            if (NormalizeBssid(mac) is { } normalized)
                index.TryAdd(normalized, name);
        }
        return index;
    }

    /// <summary>
    /// The station MAC a Wi-Fi Direct device address derives from: the same address with the
    /// locally administered bit (0x02 of the first octet) cleared. Null when the BSSID is not a
    /// locally administered unicast address. Matched only against known clients, never an OUI
    /// lookup: neighbor APs derive their extra VAPs the same way and would read as Wi-Fi Direct.
    /// </summary>
    public static string? WiFiDirectClientMac(string? bssid)
    {
        if (string.IsNullOrEmpty(bssid) || NormalizeBssid(bssid) is not { } normalized)
            return null;
        if (!byte.TryParse(normalized.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber, null, out var first)
            || (first & 0x03) != 0x02)
            return null;
        return $"{first & ~0x02:X2}{normalized[2..]}";
    }

    /// <summary>
    /// Normalize a BSSID to uppercase with colon separators.
    /// </summary>
    private static string? NormalizeBssid(string bssid)
    {
        // Remove common separators and whitespace
        var clean = bssid.Replace("-", "").Replace(":", "").Replace(".", "").Trim();

        if (clean.Length != 12)
            return null;

        // Rebuild with colons
        return string.Join(":",
            Enumerable.Range(0, 6).Select(i => clean.Substring(i * 2, 2).ToUpperInvariant()));
    }
}
