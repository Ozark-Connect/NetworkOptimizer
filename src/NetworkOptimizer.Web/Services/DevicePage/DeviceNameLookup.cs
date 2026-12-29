using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services.DevicePage;

/// <summary>Which UniFi device a stored or displayed name stands for, so the name can link to its page.</summary>
public static class DeviceNameLookup
{
    /// <summary>
    /// The device by MAC, else by name when exactly one device has it: a finding stored before a replacement names the
    /// device that took the name over. The [AP], [Switch], or [Gateway] a page puts before a name does not count.
    /// </summary>
    public static DiscoveredDevice? Find(IReadOnlyList<DiscoveredDevice> devices, string? mac, string? name)
    {
        if (Normalize(mac) is { Length: > 0 } m && devices.FirstOrDefault(d => Normalize(d.Mac) == m) is { } byMac) return byMac;
        var plain = DisplayFormatters.StripDevicePrefix(name).Trim();
        if (plain.Length == 0) return null;
        // Two devices with one name: no link, never a guess.
        var named = devices.Where(d => string.Equals(DisplayFormatters.StripDevicePrefix(d.Name).Trim(), plain, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return named.Count == 1 ? named[0] : null;
    }

    private static string Normalize(string? mac) => (mac ?? "").Replace(":", "").Replace("-", "").Trim().ToLowerInvariant();
}
