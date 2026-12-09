using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// When Adaptive SQM's calibration speed test runs. Each test moves a few hundred MB, so a WAN with a data cap
/// set in Data Usage runs the morning test only; the saved evening time is kept for when the cap is removed.
/// </summary>
public static class SqmSpeedtestSchedule
{
    /// <summary>The cron entries to deploy: morning, and evening unless the WAN has a data cap.</summary>
    public static List<string> Cron(int morningHour, int morningMinute, int eveningHour, int eveningMinute, bool capped)
    {
        var schedule = new List<string> { $"{morningMinute} {morningHour} * * *" };
        if (!capped) schedule.Add($"{eveningMinute} {eveningHour} * * *");
        return schedule;
    }

    /// <summary>
    /// The data cap in GB set in Data Usage for the WAN on <paramref name="iface"/>, matched through the WAN's
    /// network group (Data Usage keys a WAN by it). Null without a cap.
    /// </summary>
    public static double? CapGb(string? iface, IEnumerable<WanInterfaceInfo> wans, IEnumerable<WanDataUsageConfig> configs)
    {
        if (string.IsNullOrEmpty(iface)) return null;
        var group = wans.FirstOrDefault(w => string.Equals(w.Interface, iface, StringComparison.OrdinalIgnoreCase))?.NetworkGroup;
        if (string.IsNullOrEmpty(group)) return null;
        return configs.FirstOrDefault(c => c.DataCapGb > 0 && string.Equals(c.WanKey, group, StringComparison.OrdinalIgnoreCase))?.DataCapGb;
    }
}
