using NetworkOptimizer.Sqm;
using NetworkOptimizer.Sqm.Models;
using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// When Adaptive SQM's calibration speed test runs, and how much data it may use. A metered WAN (Fixed LTE/5G, or
/// a Data Usage cap under 1 TB) gets the lean run, held to a byte budget, and its evening test is off by default;
/// the user's own choice for the evening test wins.
/// </summary>
public static class SqmSpeedtestSchedule
{
    /// <summary>Whether the evening test runs: the user's choice, else off on a metered WAN.</summary>
    public static bool EveningRuns(bool? choice, bool metered) => choice ?? !metered;

    /// <summary>
    /// Whether calibration on this WAN holds back on data: a Fixed LTE/5G connection, or a metered cap in Data Usage
    /// (<paramref name="capGb"/> from <see cref="CapGb"/>).
    /// </summary>
    public static bool IsMetered(ConnectionType type, double? capGb) => type == ConnectionType.CellularHome || capGb != null;

    /// <summary>The cron entries to deploy, one per test that runs. Empty when both are off.</summary>
    public static List<string> Cron(int morningHour, int morningMinute, bool morning, int eveningHour, int eveningMinute, bool evening)
    {
        var schedule = new List<string>();
        if (morning) schedule.Add($"{morningMinute} {morningHour} * * *");
        if (evening) schedule.Add($"{eveningMinute} {eveningHour} * * *");
        return schedule;
    }

    /// <summary>
    /// The metered data cap in GB (<see cref="WanDataUsageConfig.IsMetered"/>) set in Data Usage for the WAN on
    /// <paramref name="iface"/>, matched through the WAN's network group (Data Usage keys a WAN by it). Null without one.
    /// </summary>
    public static double? CapGb(string? iface, IEnumerable<WanInterfaceInfo> wans, IEnumerable<WanDataUsageConfig> configs)
    {
        if (string.IsNullOrEmpty(iface)) return null;
        var group = wans.FirstOrDefault(w => string.Equals(w.Interface, iface, StringComparison.OrdinalIgnoreCase))?.NetworkGroup;
        if (string.IsNullOrEmpty(group)) return null;
        return configs.FirstOrDefault(c => c.IsMetered && string.Equals(c.WanKey, group, StringComparison.OrdinalIgnoreCase))?.DataCapGb;
    }

    /// <summary>
    /// The most a month of scheduled lean runs can use, in GB: the byte budget per run, 30 days. Deploy and boot
    /// calibrations are not counted.
    /// </summary>
    public static double MonthlyCalibrationGb(int testsPerDay) => testsPerDay * 30 * ScriptGenerator.LeanCalibrationMaxBytes / 1e9;

    /// <summary><paramref name="gb"/> as a percentage of <paramref name="capGb"/>.</summary>
    public static double ShareOfCap(double gb, double capGb) => capGb > 0 ? gb / capGb * 100 : 0;
}
