using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Monitoring.RebootReason;

namespace NetworkOptimizer.Web.Services.Monitoring.IspHealth;

/// <summary>One firmware rollout step on the scored WAN's modem, as the attribution reads it.</summary>
public sealed record ModemRolloutStep(DateTime CommandedAt, DateTime? WentDownAt, DateTime? BackAt, string? FromVersion, string? ToVersion);

/// <summary>
/// Attributes ISP Health outages to a restart of the modem that carries the scored WAN, so a
/// firmware upgrade, a restart, a power loss, or a modem crash does not count against the ISP.
/// Evidence is the modem's firmware rollout steps (exact down span) and its recorded reboots
/// (boot time only, so a window around it). An outage is the modem's when it begins inside one.
/// </summary>
public static class ModemRestartAttribution
{
    /// <summary>How long before a recorded boot the modem may have gone down (shutdown, flash, POST).</summary>
    public static readonly TimeSpan BeforeBoot = TimeSpan.FromMinutes(10);

    /// <summary>How long after the modem is back the carrier attach may still take.</summary>
    public static readonly TimeSpan AttachGrace = TimeSpan.FromMinutes(3);

    /// <summary>A rollout step with no recorded return is trusted this long after its command, no longer.</summary>
    public static readonly TimeSpan UnfinishedStepLimit = TimeSpan.FromMinutes(30);

    private sealed record Span(DateTime Start, DateTime End, OutageModemRestart Restart);

    /// <summary>
    /// The restart kind a recorded reboot reason excuses, or null. A watchdog reset, an abrupt
    /// stop, or an unknown reason is never excused: a modem resets itself when the carrier drops
    /// it, so those can be the ISP's outage.
    /// </summary>
    public static ModemRestartKind? KindFor(string? rebootCategory) =>
        Enum.TryParse<RebootCategory>(rebootCategory, ignoreCase: true, out var category)
            ? category switch
            {
                RebootCategory.FirmwareUpgrade => ModemRestartKind.FirmwareUpgrade,
                RebootCategory.CommandedReboot => ModemRestartKind.Restart,
                RebootCategory.PowerLoss or RebootCategory.PowerCycle => ModemRestartKind.PowerLoss,
                RebootCategory.KernelPanic or RebootCategory.HardwareHang => ModemRestartKind.Crash,
                _ => null
            }
            : null;

    /// <summary>
    /// Stamps <see cref="OutageEvent.ModemRestart"/> on every non-Local outage that begins inside a
    /// modem down span. Rollout steps are checked first, since they carry the exact span and versions.
    /// </summary>
    /// <returns>How many outages were attributed.</returns>
    public static int Apply(
        IReadOnlyList<OutageEvent> outages,
        string modemName,
        IEnumerable<ModemRolloutStep> rolloutSteps,
        IEnumerable<MonitoringInfluxClient.DeviceRebootPoint> reboots)
    {
        var spans = new List<Span>();
        foreach (var step in rolloutSteps)
        {
            // A step the modem never went down for (refused, failed) took nothing offline.
            if (step.WentDownAt == null) continue;
            var back = step.BackAt ?? step.CommandedAt + UnfinishedStepLimit;
            spans.Add(new Span(step.CommandedAt, back + AttachGrace,
                new OutageModemRestart(modemName, ModemRestartKind.FirmwareUpgrade, step.FromVersion, step.ToVersion)));
        }
        foreach (var reboot in reboots)
        {
            if (KindFor(reboot.Category) is not { } kind) continue;
            spans.Add(new Span(reboot.BootedAt - BeforeBoot, reboot.BootedAt + AttachGrace,
                new OutageModemRestart(modemName, kind)));
        }
        if (spans.Count == 0) return 0;

        var attributed = 0;
        foreach (var outage in outages)
        {
            if (outage.Scope == OutageScope.Local) continue;
            var span = spans.FirstOrDefault(s => outage.Start >= s.Start && outage.Start <= s.End);
            if (span == null) continue;
            outage.ModemRestart = span.Restart;
            attributed++;
        }
        return attributed;
    }
}
