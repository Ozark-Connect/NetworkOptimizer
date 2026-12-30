namespace NetworkOptimizer.Core.Helpers;

/// <summary>
/// Shared display formatting utilities used by both web UI and PDF reports.
/// Centralizes formatting logic to ensure consistency between Audit.razor and PDF generation.
/// </summary>
public static class DisplayFormatters
{
    /// <summary>
    /// Collapses consecutive numbers into ranges: "2-5, 8". Order and duplicates do not matter; empty gives "".
    /// </summary>
    public static string FormatNumberRanges(IEnumerable<int> numbers) =>
        string.Join(", ", numbers.Distinct().Order()
            .Select((n, i) => (Number: n, Run: n - i))
            .GroupBy(x => x.Run, x => x.Number)
            .Select(g => g.First() == g.Last() ? $"{g.First()}" : $"{g.First()}-{g.Last()}"));

    /// <summary>A negotiated link rate as the app shows it: "1000 Mbps" below 1 Gbps steps, "2.5 Gbps" above.</summary>
    public static string FormatLinkSpeed(int mbps) =>
        mbps >= 1000
            ? (mbps / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " Gbps"
            : mbps.ToString(System.Globalization.CultureInfo.InvariantCulture) + " Mbps";

    /// <summary>
    /// A measured throughput as a bare number for compact spots (table cells, cards, map tooltips):
    /// at least two digits: whole Mbps from 10 up ("942", "12"), one decimal below ("2.5", "0.4"),
    /// "&lt;0.1" for a nonzero value that would round to zero, and "0" only for a true zero.
    /// </summary>
    public static string FormatMbpsCompact(double mbps) => mbps switch
    {
        <= 0 => "0",
        < 0.05 => "<0.1",
        < 9.95 => mbps.ToString("F1"),
        _ => mbps.ToString("F0")
    };

    /// <summary>A link rate for tight spots (chips, labels): "2.5G", "100M".</summary>
    public static string FormatLinkSpeedShort(int mbps) =>
        mbps >= 1000
            ? (mbps / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "G"
            : mbps.ToString(System.Globalization.CultureInfo.InvariantCulture) + "M";

    #region Device Name Formatting

    // Known network device type keywords for prefix/suffix stripping
    // Note: Avoided "SW" as it commonly means "Southwest" in location names
    private static readonly string[] DeviceTypeKeywords = { "Gateway", "Switch", "AP", "Router", "RTR", "Firewall" };

    /// <summary>
    /// Strip any existing device type prefix or suffix from a name.
    /// Handles various formats:
    /// Prefixes:
    /// - "[Switch] Office" → "Office"
    /// - "(Switch) Office" → "Office"
    /// - "{AP} Office" → "Office"
    /// - "Switch - Office" → "Office"
    /// - "Switch: Office" → "Office"
    /// Suffixes:
    /// - "Office AP" → "Office"
    /// - "Office Switch" → "Office"
    /// - "Office (AP)" → "Office"
    /// - "Office [AP]" → "Office"
    /// - "Office {AP}" → "Office"
    /// </summary>
    public static string StripDevicePrefix(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
            return deviceName ?? string.Empty;

        var name = deviceName.Trim();

        // Pattern 1: Bracketed prefix like [Gateway], [Switch], [AP]
        if (name.StartsWith("["))
        {
            var closeBracket = name.IndexOf(']');
            if (closeBracket > 0 && closeBracket < name.Length - 1)
            {
                name = name[(closeBracket + 1)..].TrimStart();
            }
        }
        // Pattern 2: Parenthetical prefix like (Switch), (AP)
        else if (name.StartsWith("("))
        {
            var closeParen = name.IndexOf(')');
            if (closeParen > 0 && closeParen < name.Length - 1)
            {
                var prefix = name[1..closeParen];
                if (IsDeviceTypeKeyword(prefix))
                {
                    name = name[(closeParen + 1)..].TrimStart();
                }
            }
        }
        // Pattern 3: Curly brace prefix like {AP}, {Switch}
        else if (name.StartsWith("{"))
        {
            var closeBrace = name.IndexOf('}');
            if (closeBrace > 0 && closeBrace < name.Length - 1)
            {
                var prefix = name[1..closeBrace];
                if (IsDeviceTypeKeyword(prefix))
                {
                    name = name[(closeBrace + 1)..].TrimStart();
                }
            }
        }
        else
        {
            // Pattern 4: Keyword followed by separator like "Switch - ", "AP: "
            foreach (var keyword in DeviceTypeKeywords)
            {
                // "Switch - Name" or "Switch: Name"
                var dashPattern = $"{keyword} - ";
                if (name.StartsWith(dashPattern, StringComparison.OrdinalIgnoreCase))
                {
                    name = name[dashPattern.Length..].TrimStart();
                    break;
                }

                var colonPattern = $"{keyword}: ";
                if (name.StartsWith(colonPattern, StringComparison.OrdinalIgnoreCase))
                {
                    name = name[colonPattern.Length..].TrimStart();
                    break;
                }
            }
        }

        // Now check for suffixes
        // Pattern 5: Bracketed suffix like "Office [AP]"
        if (name.EndsWith("]"))
        {
            var openBracket = name.LastIndexOf('[');
            if (openBracket > 0)
            {
                var suffix = name[(openBracket + 1)..^1];
                if (IsDeviceTypeKeyword(suffix))
                {
                    name = name[..openBracket].TrimEnd();
                }
            }
        }
        // Pattern 6: Parenthetical suffix like "Office (AP)"
        else if (name.EndsWith(")"))
        {
            var openParen = name.LastIndexOf('(');
            if (openParen > 0)
            {
                var suffix = name[(openParen + 1)..^1];
                if (IsDeviceTypeKeyword(suffix))
                {
                    name = name[..openParen].TrimEnd();
                }
            }
        }
        // Pattern 7: Curly brace suffix like "Office {AP}"
        else if (name.EndsWith("}"))
        {
            var openBrace = name.LastIndexOf('{');
            if (openBrace > 0)
            {
                var suffix = name[(openBrace + 1)..^1];
                if (IsDeviceTypeKeyword(suffix))
                {
                    name = name[..openBrace].TrimEnd();
                }
            }
        }
        else
        {
            // Pattern 8: Plain suffix like "Office AP", "Office Switch"
            foreach (var keyword in DeviceTypeKeywords)
            {
                var suffix = $" {keyword}";
                if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    name = name[..^suffix.Length].TrimEnd();
                    break;
                }
            }
        }

        return name;
    }

    /// <summary>
    /// Check if a string is a known device type keyword.
    /// </summary>
    private static bool IsDeviceTypeKeyword(string value)
    {
        return DeviceTypeKeywords.Any(k => k.Equals(value, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Extract a clean network name from a device name for report titles.
    /// Strips prefixes like [Gateway], [Switch] and parenthetical suffixes like (UCG-Fiber).
    /// Example: "[Gateway] Home Network" → "Home Network"
    /// </summary>
    public static string ExtractNetworkName(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
            return "Network";

        var name = StripDevicePrefix(deviceName);

        // Strip parenthetical suffix like (UCG-Fiber), (UDM Pro), etc.
        var openParen = name.LastIndexOf('(');
        if (openParen > 0 && name.EndsWith(")"))
        {
            name = name[..openParen].TrimEnd();
        }

        return string.IsNullOrWhiteSpace(name) ? "Network" : name;
    }

    /// <summary>
    /// Format a device name with consistent prefix.
    /// Strips any existing prefix and adds the correct one.
    /// Example: "Office Switch" with isGateway=false → "[Switch] Office Switch"
    /// </summary>
    public static string FormatDeviceName(string? deviceName, bool isGateway)
    {
        return FormatDeviceName(deviceName, isGateway, isAccessPoint: false);
    }

    /// <summary>
    /// Format a device name with consistent prefix, supporting Gateway, AP, and Switch types.
    /// Strips any existing prefix and adds the correct one.
    /// Priority: Gateway > AccessPoint > Switch
    /// </summary>
    public static string FormatDeviceName(string? deviceName, bool isGateway, bool isAccessPoint)
    {
        var cleanName = StripDevicePrefix(deviceName);
        var prefix = isGateway ? "[Gateway]" : isAccessPoint ? "[AP]" : "[Switch]";
        return $"{prefix} {cleanName}";
    }

    /// <summary>
    /// Parse a device name that may contain "on [Type] NetworkDevice" pattern.
    /// Returns the client portion and the network device portion.
    /// Example: "[IoT] Thermostat on [Switch] Office" → ("[IoT] Thermostat", "Switch", "Office")
    /// </summary>
    public static (string ClientName, string? DeviceType, string? NetworkDeviceName) ParseDeviceOnNetworkDevice(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
            return (deviceName ?? string.Empty, null, null);

        // Look for " on [" pattern that separates client from network device
        var onIndex = deviceName.IndexOf(" on [", StringComparison.OrdinalIgnoreCase);
        if (onIndex < 0)
            return (deviceName, null, null);

        var clientPart = deviceName[..onIndex].Trim();
        var remainingPart = deviceName[(onIndex + 5)..]; // Skip " on ["

        // Extract the device type and name from "[Type] Name" or "[Type] Name (band)"
        var closeBracket = remainingPart.IndexOf(']');
        if (closeBracket < 0)
            return (clientPart, null, null);

        var deviceType = remainingPart[..closeBracket];
        var networkDeviceName = remainingPart[(closeBracket + 1)..].Trim();

        // Strip any trailing band suffix like "(2.4 GHz)" from network device name
        var bandSuffixStart = networkDeviceName.LastIndexOf(" (");
        if (bandSuffixStart > 0 && networkDeviceName.EndsWith(")"))
        {
            var potentialBand = networkDeviceName[(bandSuffixStart + 2)..^1];
            if (potentialBand.Contains("GHz", StringComparison.OrdinalIgnoreCase))
            {
                networkDeviceName = networkDeviceName[..bandSuffixStart].Trim();
            }
        }

        return (clientPart, deviceType, networkDeviceName);
    }

    /// <summary>
    /// Get the display label for a network device type.
    /// Example: "Switch" → "Switch:", "AP" → "AP:", "Gateway" → "Gateway:"
    /// </summary>
    public static string GetNetworkDeviceLabel(string? deviceType)
    {
        if (string.IsNullOrWhiteSpace(deviceType))
            return "Device:";

        return deviceType.ToUpperInvariant() switch
        {
            "AP" => "AP:",
            "SWITCH" => "Switch:",
            "GATEWAY" => "Gateway:",
            _ => $"{deviceType}:"
        };
    }

    #endregion

    #region Network/VLAN Display

    /// <summary>
    /// Format network name with VLAN ID.
    /// Example: ("Main Network", 10) → "Main Network (10)"
    /// </summary>
    public static string FormatNetworkWithVlan(string? networkName, int? vlanId)
    {
        if (vlanId.HasValue)
            return $"{networkName ?? "Unknown"} ({vlanId})";
        return networkName ?? "Unknown";
    }

    /// <summary>
    /// Format VLAN display with native indicator.
    /// Example: (1) → "1 (native)", (10) → "10"
    /// </summary>
    public static string FormatVlanDisplay(int vlanId)
    {
        return vlanId == 1 ? $"{vlanId} (native)" : vlanId.ToString();
    }

    #endregion

    #region Port Status Display

    /// <summary>
    /// Format a bit rate with the unit it is normally quoted in. Suits a live throughput reading or
    /// a negotiated link speed. Sub-1 bps reads "-" rather than zero, so an idle port shows nothing
    /// to read instead of a number.
    /// </summary>
    /// <summary>A byte count as a data size (1024-based, as Data Usage reads): "1.2 GB", "350 MB".</summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        const double k = 1024;
        if (bytes >= k * k * k * k) return $"{bytes / (k * k * k * k):0.##} TB";
        if (bytes >= k * k * k) return $"{bytes / (k * k * k):0.##} GB";
        if (bytes >= k * k) return $"{bytes / (k * k):0.#} MB";
        if (bytes >= k) return $"{bytes / k:0} KB";
        return $"{bytes} B";
    }

    /// <summary>A share as a percentage to two significant digits, without the sign: "0.5", "1.2", "25", "94".</summary>
    public static string FormatShare(double percent)
    {
        if (percent < 0) percent = 0;
        return percent.ToString(percent < 10 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A response time with at least two digits: one decimal under 10 ms ("0.5 ms", "1.5 ms"), whole
    /// above ("22 ms"). Never "0 ms": under 0.1 ms reads "&lt;0.1 ms".
    /// </summary>
    public static string FormatResponseMs(double ms)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (ms < 0.05) return "<0.1 ms";
        return Math.Round(ms, 1) < 10 ? $"{ms.ToString("0.0", inv)} ms" : $"{ms.ToString("0", inv)} ms";
    }

    public static string FormatRate(double? bps)
    {
        if (!bps.HasValue || bps.Value < 1) return "-";
        var v = bps.Value;
        if (v >= 1_000_000_000) return $"{v / 1_000_000_000:0.#} Gbps";
        if (v >= 1_000_000) return $"{v / 1_000_000:0.#} Mbps";
        if (v >= 1_000) return $"{v / 1_000:0.#} Kbps";
        return $"{v:0} bps";
    }

    /// <summary><see cref="FormatRate"/> as its value and its unit, so the unit can be styled separately. No unit for a dash.</summary>
    public static (string Value, string? Unit) FormatRateParts(double? bps)
    {
        var text = FormatRate(bps);
        var space = text.IndexOf(' ');
        return space < 0 ? (text, null) : (text[..space], text[(space + 1)..]);
    }

    /// <summary>
    /// Get link status display string for a port.
    /// </summary>
    public static string GetLinkStatus(bool isUp, int speed)
    {
        if (!isUp) return "Down";
        if (speed >= 1000)
        {
            var gbe = speed / 1000.0;
            return gbe % 1 == 0 ? $"Up {(int)gbe} GbE" : $"Up {gbe:0.#} GbE";
        }
        if (speed > 0) return $"Up {speed} MbE";
        return "Down";
    }

    /// <summary>
    /// Get PoE status display string for a port.
    /// </summary>
    public static string GetPoeStatus(double poePower, string? poeMode, bool poeEnabled)
    {
        if (poePower > 0) return $"{poePower:F1} W";
        if (poeMode == "off") return "off";
        if (poeEnabled) return "off";
        return "N/A";
    }

    /// <summary>
    /// Get port security status display string.
    /// </summary>
    public static string GetPortSecurityStatus(int macCount, bool portSecurityEnabled, string? dot1xCtrl = null, bool lockedToDevice = false)
    {
        if (macCount > 1) return $"{macCount} MAC";
        if (macCount == 1) return "1 MAC";
        if (dot1xCtrl is "auto" or "mac_based" or "multi_host") return "802.1X";
        if (lockedToDevice) return "Locked";
        if (portSecurityEnabled) return "Yes";
        return "-";
    }

    /// <summary>
    /// Get isolation status display string.
    /// </summary>
    public static string GetIsolationStatus(bool isolation)
    {
        return isolation ? "Yes" : "-";
    }

    #endregion

    #region DNS Display

    /// <summary>
    /// Get WAN DNS display string with Correct/Incorrect prefixes.
    /// Used by both web UI and PDF reports.
    /// </summary>
    public static string GetWanDnsDisplay(
        List<string> wanDnsServers,
        List<string?> wanDnsPtrResults,
        List<string> matchedDnsServers,
        List<string> mismatchedDnsServers,
        List<string> interfacesWithMismatch,
        List<string> interfacesWithoutDns,
        string? wanDnsProvider,
        string? expectedDnsProvider,
        bool wanDnsMatchesDoH,
        bool wanDnsOrderCorrect)
    {
        var parts = new List<string>();
        var providerInfo = expectedDnsProvider ?? wanDnsProvider ?? "matches DoH";

        // Always show matched servers first (if any)
        if (matchedDnsServers.Any())
        {
            var servers = string.Join(", ", matchedDnsServers);
            // Add "Correct to:" prefix only for Wrong Order case
            if (wanDnsMatchesDoH && !wanDnsOrderCorrect)
                parts.Add($"Correct to: {servers} ({providerInfo})");
            else
                parts.Add($"{servers} ({providerInfo})");
        }

        // Show mismatched interfaces
        if (interfacesWithMismatch.Any() && mismatchedDnsServers.Any())
        {
            var mismatchedIps = string.Join(", ", mismatchedDnsServers);
            parts.Add($"Incorrect: {mismatchedIps} on {string.Join(", ", interfacesWithMismatch)}");
        }

        // Show interfaces with no DNS configured
        if (interfacesWithoutDns.Any())
        {
            parts.Add($"Incorrect: No DNS on {string.Join(", ", interfacesWithoutDns)}");
        }

        // If no parts yet but we have WAN DNS servers, show them
        if (!parts.Any() && wanDnsServers.Any())
        {
            var provider = wanDnsProvider ?? expectedDnsProvider ?? "matches DoH";

            // If wrong order, show the correct order with "Should be" prefix
            if (wanDnsMatchesDoH && !wanDnsOrderCorrect && wanDnsServers.Count >= 2)
            {
                var correctOrder = GetCorrectDnsOrder(wanDnsServers, wanDnsPtrResults);
                parts.Add($"Should be {correctOrder} ({provider})");
            }
            else
            {
                var servers = string.Join(", ", wanDnsServers);
                parts.Add($"{servers} ({provider})");
            }
        }

        if (!parts.Any())
            return "Not Configured";

        return string.Join(" | ", parts);
    }

    /// <summary>
    /// The DoH Bypass Prevention detail, with what a partial block leaves open when that is known.
    /// </summary>
    /// <param name="gap">The gap, such as "missing OpenDNS over IPv6".</param>
    public static string GetDohBypassDisplay(bool blocked, bool fullCoverage, bool doh3Blocked, string? gap)
    {
        if (!blocked) return "Devices can use external DoH";
        if (!fullCoverage) return "Public DoH providers partially blocked" + (string.IsNullOrEmpty(gap) ? "" : $" ({gap})");
        return doh3Blocked ? "Public DoH + DoH3 providers blocked" : "Public DoH providers blocked";
    }

    /// <summary>
    /// Get correct DNS order by sorting dns1 before dns2.
    /// </summary>
    public static string GetCorrectDnsOrder(List<string> servers, List<string?> ptrResults)
    {
        // Pair IPs with their PTR results and sort by dns1 first, dns2 second
        var paired = servers.Zip(ptrResults, (ip, ptr) => (Ip: ip, Ptr: ptr ?? "")).ToList();

        // Sort: dns1 should come before dns2
        var sorted = paired
            .OrderBy(p => p.Ptr.Contains("dns2", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .Select(p => p.Ip)
            .ToList();

        return string.Join(", ", sorted);
    }

    /// <summary>
    /// Get WAN DNS status text.
    /// </summary>
    public static string GetWanDnsStatus(List<string> wanDnsServers, bool wanDnsMatchesDoH, bool wanDnsOrderCorrect)
    {
        if (!wanDnsServers.Any()) return "Not Configured";
        if (wanDnsMatchesDoH && !wanDnsOrderCorrect) return "Wrong Order";
        if (wanDnsMatchesDoH) return "Matched";
        return "Mismatched";
    }

    /// <summary>
    /// Get device DNS display string.
    /// </summary>
    public static string GetDeviceDnsDisplay(
        int totalDevicesChecked,
        int devicesWithCorrectDns,
        int dhcpDeviceCount,
        bool deviceDnsPointsToGateway)
    {
        if (totalDevicesChecked == 0 && dhcpDeviceCount == 0)
            return "No infrastructure devices to check";

        var parts = new List<string>();

        if (totalDevicesChecked > 0)
        {
            if (deviceDnsPointsToGateway)
                parts.Add($"{totalDevicesChecked} static IP device(s) point to configured DNS");
            else
            {
                var misconfigured = totalDevicesChecked - devicesWithCorrectDns;
                parts.Add($"{misconfigured} of {totalDevicesChecked} have unexpected DNS");
            }
        }

        if (dhcpDeviceCount > 0)
            parts.Add($"{dhcpDeviceCount} use DHCP");

        return string.Join(", ", parts);
    }

    /// <summary>
    /// Get device DNS status text.
    /// </summary>
    public static string GetDeviceDnsStatus(int totalDevicesChecked, int dhcpDeviceCount, bool deviceDnsPointsToGateway)
    {
        if (totalDevicesChecked == 0 && dhcpDeviceCount == 0) return "No Devices";
        if (deviceDnsPointsToGateway) return "Correct";
        return "Misconfigured";
    }

    /// <summary>
    /// Get DoH status display string.
    /// </summary>
    public static string GetDohStatusDisplay(
        bool dohEnabled,
        string dohState,
        List<string> dohProviders,
        List<string>? dohConfigNames = null)
    {
        if (!dohEnabled) return "Not Configured";

        // Show provider names with config names (e.g., "NextDNS (NextDNS-fcdba9)")
        if (dohProviders.Any())
        {
            var providers = string.Join(", ", dohProviders);
            var configNames = dohConfigNames?.Any() == true ? string.Join(", ", dohConfigNames) : null;

            // Only show config name if it differs from provider name
            var display = configNames != null && configNames != providers
                ? $"{providers} ({configNames})"
                : providers;

            if (dohState == "auto") return $"{display} (auto mode)";
            return display;
        }

        if (dohState == "auto") return "Auto (default providers)";
        return "Enabled";
    }

    /// <summary>
    /// Get protection status display string.
    /// </summary>
    public static string GetProtectionStatusDisplay(
        bool fullyProtected,
        bool dnsLeakProtection,
        bool dotBlocked,
        bool dohBypassBlocked,
        bool wanDnsMatchesDoH,
        bool dohEnabled)
    {
        if (fullyProtected) return "Full Protection";

        var protections = new List<string>();
        if (dnsLeakProtection) protections.Add("DNS53");
        if (dotBlocked) protections.Add("DoT");
        if (dohBypassBlocked) protections.Add("DoH Bypass");
        if (wanDnsMatchesDoH) protections.Add("WAN DNS");

        if (protections.Any())
            return string.Join(" + ", protections);

        // No leak prevention but DoH is enabled
        if (dohEnabled)
            return "DoH Only - No Leak Prevention";

        return "Not Protected";
    }

    #endregion

    #region Ordinal Formatting

    /// <summary>
    /// Formats an integer with its ordinal suffix (e.g., 1 → "1st", 2 → "2nd", 21 → "21st").
    /// </summary>
    public static string FormatOrdinal(int number)
    {
        // Use Math.Abs for modulo so negative numbers work correctly (-11th not -11st)
        var abs = Math.Abs(number);
        var lastTwoDigits = abs % 100;
        if (lastTwoDigits is >= 11 and <= 13)
            return $"{number}th";

        return (abs % 10) switch
        {
            1 => $"{number}st",
            2 => $"{number}nd",
            3 => $"{number}rd",
            _ => $"{number}th"
        };
    }

    #endregion

    #region WAN Display

    /// <summary>
    /// Normalizes a WAN network group for display: "WAN" becomes "WAN1" for consistency.
    /// "WAN2", "WAN3" etc. are returned unchanged.
    /// </summary>
    public static string NormalizeWanDisplay(string value)
        => string.Equals(value, "WAN", StringComparison.OrdinalIgnoreCase) ? "WAN1" : value;

    /// <summary>
    /// Sort key for a WAN network group: "WAN" is 1, "WAN2" is 2, "WAN10" is 10.
    /// Anything else sorts last (int.MaxValue). Use it so WAN10 does not sort before WAN2.
    /// </summary>
    public static int WanOrder(string? wanGroup)
    {
        if (string.IsNullOrEmpty(wanGroup)
            || !wanGroup.StartsWith("WAN", StringComparison.OrdinalIgnoreCase))
            return int.MaxValue;
        if (wanGroup.Length == 3)
            return 1;
        return int.TryParse(wanGroup.AsSpan(3), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue;
    }

    /// <summary>
    /// Returns true if the WAN name is generic (e.g., "WAN", "WAN2", "Internet", "Internet 1")
    /// rather than a custom user-provided name (e.g., "Fiber Link", "Starlink").
    /// Used for chart grouping: custom names group by name alone, generic names include the WAN group.
    /// </summary>
    public static bool IsGenericWanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return true;

        var trimmed = name.Trim();

        // Match "WAN", "WAN1", "WAN 2", "WAN3", etc. (case-insensitive)
        if (System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^WAN\s*\d*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return true;

        // Match "Internet", "Internet 1", "Internet2", etc. (case-insensitive)
        if (System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^Internet\s*\d*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return true;

        return false;
    }

    #endregion

    #region PON

    /// <summary>
    /// The OLT an ONT reports, as "Nokia (ALCL)" or "Calix E7 (CALX)". The raw ID stays visible
    /// because it is what the ONT and the ISP's tooling show. Null when neither part is known.
    /// </summary>
    public static string? FormatOltVendor(string? vendorId, string? model = null)
    {
        var id = vendorId?.Trim();
        var mdl = model?.Trim();
        if (string.IsNullOrEmpty(id))
            return string.IsNullOrEmpty(mdl) ? null : mdl;

        var name = NetworkFormatHelpers.PonVendorName(id);
        var head = name ?? id;
        if (!string.IsNullOrEmpty(mdl)) head = $"{head} {mdl}";
        return name != null ? $"{head} ({id.ToUpperInvariant()})" : head;
    }

    /// <summary>
    /// ONT registration with the OLT plus its key exchange, as "Yes · key OK". Values the device
    /// words some other way are shown as it words them. Null when the device reports neither.
    /// </summary>
    public static string? FormatPonRegistration(string? registration, string? keyExchange)
    {
        var reg = registration?.Trim();
        var key = keyExchange?.Trim();
        var parts = new List<string>(2);
        if (!string.IsNullOrEmpty(reg))
            parts.Add(reg.Equals("Registered", StringComparison.OrdinalIgnoreCase) ? "Yes" : reg);
        if (!string.IsNullOrEmpty(key))
            parts.Add(key.Equals("success", StringComparison.OrdinalIgnoreCase) ? "key OK" : $"key {key}");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    #endregion
}
