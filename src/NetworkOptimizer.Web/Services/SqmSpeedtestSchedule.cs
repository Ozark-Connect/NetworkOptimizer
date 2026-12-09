using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// When Adaptive SQM's calibration speed test runs. Each test moves a few hundred MB, so the evening test is off
/// by default on a WAN with a data cap set in Data Usage; the user's own choice for it wins over the cap.
/// </summary>
public static class SqmSpeedtestSchedule
{
    /// <summary>Whether the evening test runs: the user's choice, else off on a WAN with a data cap.</summary>
    public static bool EveningRuns(bool? choice, bool capped) => choice ?? !capped;

    /// <summary>The cron entries to deploy, one per test that runs. Empty when both are off.</summary>
    public static List<string> Cron(int morningHour, int morningMinute, bool morning, int eveningHour, int eveningMinute, bool evening)
    {
        var schedule = new List<string>();
        if (morning) schedule.Add($"{morningMinute} {morningHour} * * *");
        if (evening) schedule.Add($"{eveningMinute} {eveningHour} * * *");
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
