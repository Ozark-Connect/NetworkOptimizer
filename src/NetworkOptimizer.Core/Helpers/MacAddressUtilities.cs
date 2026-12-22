using System.Globalization;

namespace NetworkOptimizer.Core.Helpers;

/// <summary>Helpers for MAC addresses in the forms UniFi and other vendors store them.</summary>
public static class MacAddressUtilities
{
    /// <summary>The MAC in lower case with colons, for comparing: "AA-BB-CC-DD-EE-FF" gives "aa:bb:cc:dd:ee:ff".</summary>
    public static string Normalize(string mac) => mac.Trim().Replace('-', ':').ToLowerInvariant();

    /// <summary>The MAC's locally administered bit is set: a private (randomized) address, not the maker's.</summary>
    public static bool IsLocallyAdministered(string? mac) =>
        mac is { Length: >= 2 } && byte.TryParse(mac.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var first)
        && (first & 0x02) != 0;
}
