using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Diagnostics.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// Reads each gateway WAN port's recorded link speed history for the Config Optimizer, and
/// condenses it to how often the port dropped below its usual speed. <see cref="Summarize"/> is the one
/// place that decides what counts as a drop: LAN Health runs it on LAN links' hourly speeds too.
/// </summary>
public static class WanLinkSpeedHistoryReader
{
    /// <summary>How far back the Config Optimizer looks.</summary>
    public static readonly TimeSpan Lookback = TimeSpan.FromDays(30);

    /// <summary>Resolution the history is read at: the slowest speed in each window.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Consecutive degraded windows a drop must span to count. Drops of a minute or two (a
    /// renegotiation caught mid-way by one snapshot) are left out; the pattern is drops that hold.
    /// </summary>
    internal const int MinWindowsPerEpisode = 2;

    /// <summary>A drop a reboot explains is left out only when the port was back at its usual speed within this.</summary>
    internal static readonly TimeSpan RebootDropLimit = TimeSpan.FromMinutes(5);

    /// <summary>How long after a boot a drop can begin and still belong to it.</summary>
    internal static readonly TimeSpan AfterBoot = TimeSpan.FromMinutes(5);

    /// <summary>How long before a boot a drop can begin: the link falls before the uptime counter restarts.</summary>
    internal static readonly TimeSpan BeforeBoot = TimeSpan.FromMinutes(2);

    // SFP uptime is polled every few minutes, so the first reading after a boot can trail the drop.
    private static readonly TimeSpan UptimeReadAhead = TimeSpan.FromMinutes(15);

    // Bounds the extra reads. Past either limit a drop keeps its window estimate and still counts.
    private const int MaxMeasuredDrops = 20;
    private static readonly TimeSpan MaxMeasuredSpan = TimeSpan.FromHours(1);
    private static readonly TimeSpan MeasureBudget = TimeSpan.FromSeconds(8);

    /// <summary>Consecutive degraded windows: when they start and end, and how slow they got.</summary>
    internal readonly record struct SpeedDrop(DateTime From, DateTime To, int LowestMbps, int Windows);

    /// <summary>What the individual samples say about a drop. A null <paramref name="Time"/> keeps the window estimate.</summary>
    internal readonly record struct DropMeasure(TimeSpan? Time, bool ExplainedByReboot);

    /// <summary>The history of every gateway WAN port in <paramref name="devices"/>.</summary>
    public static async Task<List<WanLinkSpeedHistory>> ReadAsync(
        MonitoringInfluxClient influx, IEnumerable<UniFiDeviceResponse> devices, DateTime now, CancellationToken ct = default)
    {
        var results = new List<WanLinkSpeedHistory>();
        if (!influx.IsConfigured) return results;

        var ports = new List<(string Mac, SwitchPort Port, IReadOnlyList<(DateTime Time, int MinMbps)> Windows)>();
        foreach (var gateway in devices.Where(d => d.DeviceType == DeviceType.Gateway && !string.IsNullOrEmpty(d.Mac)))
        {
            foreach (var port in gateway.PortTable ?? new List<SwitchPort>())
            {
                if (string.IsNullOrWhiteSpace(port.IfName) || !WanLinkSpeedExpectations.IsWanPort(port.NetworkName, null))
                    continue;
                var windows = await influx.QueryLinkSpeedWindowsAsync(gateway.Mac, port.IfName, now - Lookback, now, Window, ct);
                ports.Add((gateway.Mac, port, windows));
            }
        }

        // Every port's history is in hand before any drop is timed, so slow reads here cannot cost a port its history.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(MeasureBudget);
        foreach (var (mac, port, windows) in ports)
        {
            var measures = await MeasureDropsAsync(influx, mac, port, windows, budget.Token);
            if (Summarize(mac.ToLowerInvariant(), port.IfName!, windows, Window, Lookback, measures: measures) is { } history)
                results.Add(history);
        }
        return results;
    }

    /// <summary>
    /// Reads the samples behind each short drop, and the gateway and SFP boots around it. A drop that
    /// cannot be read is absent from the result, so it counts in full.
    /// </summary>
    private static async Task<Dictionary<DateTime, DropMeasure>> MeasureDropsAsync(
        MonitoringInfluxClient influx, string gatewayMac, SwitchPort port,
        IReadOnlyList<(DateTime Time, int MinMbps)> windows, CancellationToken ct)
    {
        var measures = new Dictionary<DateTime, DropMeasure>();
        if (windows.Count == 0) return measures;
        var usual = windows.Max(w => w.MinMbps);
        var drops = FindDrops(windows, usual, Window, MinWindowsPerEpisode)
            .Where(d => d.To - d.From <= MaxMeasuredSpan)
            .TakeLast(MaxMeasuredDrops)
            .ToList();
        if (drops.Count == 0) return measures;

        try
        {
            // The recorded reboots, not the uptime samples: SNMP's uptime also restarts with its service.
            var gatewayBoots = (await influx.QueryDeviceRebootsInRangeAsync(
                    drops[0].From - Window, drops[^1].To + Window, ct))
                .Where(b => DeviceOfflineDeduplicator.NormalizeMac(b.DeviceMac) == DeviceOfflineDeduplicator.NormalizeMac(gatewayMac))
                .Select(b => b.BootedAt)
                .ToList();

            foreach (var drop in drops)
            {
                var samples = await influx.QueryLinkSpeedSamplesAsync(
                    gatewayMac, port.IfName!, drop.From - Window, drop.To + Window, ct);
                var measure = Measure(samples, usual, gatewayBoots);
                if (!measure.ExplainedByReboot && measure.Time < RebootDropLimit && port.PortIdx > 0)
                {
                    var sfpBoots = await influx.QuerySfpBootTimesAsync(
                        gatewayMac, port.PortIdx.ToString(), drop.From - Window, drop.To + UptimeReadAhead, ct);
                    measure = Measure(samples, usual, gatewayBoots.Concat(sfpBoots).ToList());
                }
                measures[drop.From] = measure;
            }
        }
        catch (Exception)
        {
            // The windows alone still answer the question, so a failed read never costs the history.
        }
        return measures;
    }

    /// <summary>
    /// Times one drop from its samples: each slow stretch runs from its first slow sample to the next
    /// sample at the usual speed. It is explained by a reboot only when the port recovered, the slow time
    /// stayed under <see cref="RebootDropLimit"/>, and every stretch began around a boot.
    /// </summary>
    internal static DropMeasure Measure(
        IReadOnlyList<(DateTime Time, int Mbps)> samples, int usualMbps, IReadOnlyCollection<DateTime> boots)
    {
        var total = TimeSpan.Zero;
        var allAtBoot = true;
        DateTime? slowSince = null;
        foreach (var (time, mbps) in samples)
        {
            if (mbps < usualMbps)
            {
                slowSince ??= time;
            }
            else if (slowSince is { } since)
            {
                total += time - since;
                allAtBoot &= boots.Any(b => since >= b - BeforeBoot && since <= b + AfterBoot);
                slowSince = null;
            }
        }
        // No slow sample, or no recovery on record: the samples cannot time this drop.
        if (total == TimeSpan.Zero || slowSince != null) return new DropMeasure(null, false);
        return new DropMeasure(total, allAtBoot && total < RebootDropLimit);
    }

    /// <summary>The runs of consecutive windows below <paramref name="usual"/>, oldest first.</summary>
    private static List<SpeedDrop> FindDrops(
        IReadOnlyList<(DateTime Time, int MinMbps)> windows, int usual, TimeSpan window, int minWindows)
    {
        var drops = new List<SpeedDrop>();
        SpeedDrop? run = null;

        // Missing windows (no snapshot: console unreachable, server restarting) are skipped, not
        // treated as recoveries. Splitting a run at every gap would count one long drop as many.
        foreach (var (time, minMbps) in windows)
        {
            if (minMbps < usual)
            {
                // A window is stamped with its end.
                run = run is { } r
                    ? r with { To = time, LowestMbps = Math.Min(r.LowestMbps, minMbps), Windows = r.Windows + 1 }
                    : new SpeedDrop(time - window, time, minMbps, 1);
            }
            else
            {
                Close();
            }
        }
        Close();
        return drops;

        void Close()
        {
            if (run is { } r && r.Windows >= minWindows) drops.Add(r);
            run = null;
        }
    }

    /// <summary>
    /// Condenses windowed minimum speeds into drops below the port's usual speed (the fastest
    /// window minimum). Null when there is no history. <paramref name="measures"/>, keyed by the start
    /// of each drop, leaves out drops a reboot explains and replaces the window estimate of their length.
    /// </summary>
    internal static WanLinkSpeedHistory? Summarize(
        string deviceMac, string ifName, IReadOnlyList<(DateTime Time, int MinMbps)> windows, TimeSpan window, TimeSpan lookback,
        int minWindowsPerEpisode = MinWindowsPerEpisode, IReadOnlyDictionary<DateTime, DropMeasure>? measures = null)
    {
        if (windows.Count == 0) return null;
        var usual = windows.Max(w => w.MinMbps);

        int episodes = 0, lowest = usual;
        var degraded = TimeSpan.Zero;
        foreach (var drop in FindDrops(windows, usual, window, minWindowsPerEpisode))
        {
            var measure = measures?.GetValueOrDefault(drop.From) ?? default;
            if (measure.ExplainedByReboot) continue;
            episodes++;
            lowest = Math.Min(lowest, drop.LowestMbps);
            var estimate = window * drop.Windows;
            // Never above the estimate: samples either side of a recording gap would count the gap.
            degraded += measure.Time is { } time && time < estimate ? time : estimate;
        }

        return new WanLinkSpeedHistory
        {
            DeviceMac = deviceMac,
            IfName = ifName,
            UsualMbps = usual,
            LowestMbps = lowest,
            DegradedEpisodes = episodes,
            DegradedTime = degraded,
            // What the history actually covers, which is less than the lookback while it fills.
            Lookback = TimeSpan.FromTicks(Math.Min(lookback.Ticks, (windows[^1].Time - windows[0].Time + window).Ticks)),
        };
    }
}
