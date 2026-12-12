using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;

namespace NetworkOptimizer.Web.Services;

/// <summary>Firmware changes read from the device reboot records, which note the firmware each boot came up on.</summary>
public static class DeviceFirmwareHistory
{
    /// <summary>How far back a boot's previous firmware is looked up.</summary>
    public static readonly TimeSpan PreviousLookback = TimeSpan.FromDays(90);

    /// <summary>
    /// Each boot in [<paramref name="from"/>, <paramref name="to"/>) on one of <paramref name="macs"/> that has an
    /// earlier boot to compare: when it booted, the device's previous firmware, and the one it booted. Points of one
    /// boot land within minutes of each other, so the previous boot is the latest point over ten minutes before.
    /// </summary>
    public static List<(string Mac, DateTime At, string Previous, string Current)> Changes(DateTime from, DateTime to,
        IReadOnlySet<string> macs, IEnumerable<MonitoringInfluxClient.DeviceRebootPoint> points)
    {
        var known = points.Where(p => !string.IsNullOrWhiteSpace(p.FirmwareVersion)).GroupBy(p => LanLinkBuilder.Mac(p.DeviceMac))
            .Where(g => macs.Contains(g.Key)).ToDictionary(g => g.Key, g => g.OrderBy(p => p.BootedAt).ToList());
        var result = new List<(string, DateTime, string, string)>();
        foreach (var (mac, list) in known)
            foreach (var boot in list.Where(p => p.BootedAt >= from && p.BootedAt < to))
                if (list.LastOrDefault(p => p.BootedAt < boot.BootedAt.AddMinutes(-10)) is { } prior)
                    result.Add((mac, boot.BootedAt, prior.FirmwareVersion!, boot.FirmwareVersion!));
        return result;
    }
}
