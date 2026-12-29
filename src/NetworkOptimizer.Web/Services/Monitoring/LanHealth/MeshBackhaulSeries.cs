using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>One mean reading of a mesh line, null where the window has none, so the chart breaks the line there.</summary>
public sealed record MeshBackhaulPoint(DateTime At, double? Value);

/// <summary>
/// What one end of a mesh backhaul sends on one band: its link speed in bps, and its signal as the other end hears it.
/// </summary>
public sealed record MeshBackhaulLine(RadioBand Band, bool FromChild, IReadOnlyList<MeshBackhaulPoint> SpeedBps, IReadOnlyList<MeshBackhaulPoint> SignalDbm);

/// <summary>One of a device's mesh links with its lines: Uplink when the device is the child.</summary>
public sealed record DeviceMeshHistory(LinkRecord Link, bool Uplink, IReadOnlyList<MeshBackhaulLine> Lines);

/// <summary>A mesh backhaul's link speed and signal over time, for the charts on its LAN Health link page.</summary>
public static class MeshBackhaulSeries
{
    /// <summary>The window each point averages: an hour, or six on a 30-day range.</summary>
    public static TimeSpan Window(int hours) => TimeSpan.FromHours(hours <= 168 ? 1 : 6);

    /// <summary>
    /// The window each point averages on Device Details, whose ranges start at 15 minutes. Never under two minutes: a link is
    /// read about once a minute, so a shorter window is often empty.
    /// </summary>
    public static TimeSpan Window(TimeSpan span) => span.TotalHours switch
    {
        <= 3 => TimeSpan.FromMinutes(2),
        <= 12 => TimeSpan.FromMinutes(5),
        <= 48 => TimeSpan.FromMinutes(10),
        _ => Window((int)Math.Ceiling(span.TotalHours)),
    };

    /// <summary>
    /// Two lines per band, the parent's then the child's, highest band first. The child measures both rates, so its
    /// receive rate is the parent's line; each end's signal is read at the other end.
    /// </summary>
    public static IReadOnlyList<MeshBackhaulLine> Build(LinkRecord link, IReadOnlyList<MonitoringInfluxClient.MeshUplinkWindow> windows,
        DateTime from, DateTime to, TimeSpan every)
    {
        var ownBand = string.IsNullOrEmpty(link.MeshRadio)
            ? link.MeshChannel switch { >= 1 and <= 14 => RadioBand.Band2_4GHz, >= 36 and <= 177 => RadioBand.Band5GHz, _ => RadioBand.Unknown }
            : LanHealthDetectors.SignalBand(link.MeshRadio);
        var readings = new Dictionary<(RadioBand Band, DateTime At), (double? ParentBps, double? ChildBps, double? AtChild, double? AtParent)>();
        foreach (var window in windows.GroupBy(w => w.Start))
        {
            // An MLO uplink's own fields sum its links, so they are read only where no link reported.
            var members = window.Where(w => w.Member >= 0).ToList();
            var rows = members.Count > 0 || link.Kind == LinkKind.FabricMeshMlo
                // A link that changed band in the window mixes two bands in one mean: a gap is right there.
                ? members.Where(m => !m.Moved && m.Radio is { Length: > 0 }).Select(m => (Band: LanHealthDetectors.SignalBand(m.Radio!), Row: m))
                : window.Where(w => w.Member < 0).Select(w => (Band: ownBand, Row: w));
            foreach (var (band, row) in rows)
            {
                double? atParent = null;
                foreach (var (radio, dbm) in row.ParentSignals)
                    if (LanHealthDetectors.SignalBand(radio) == band) atParent = dbm;
                readings[(band, window.Key)] = (Bps(row.RxKbps), Bps(row.TxKbps), Dbm(row.SignalDbm), Dbm(atParent));
            }
        }

        var starts = new List<DateTime>();
        for (var t = from; t < to; t += every) starts.Add(t);
        var lines = new List<MeshBackhaulLine>();
        foreach (var band in readings.Keys.Select(k => k.Band).Distinct().OrderByDescending(b => b))
        {
            List<MeshBackhaulPoint> Points(Func<(double? ParentBps, double? ChildBps, double? AtChild, double? AtParent), double?> pick) =>
                starts.Select(t => new MeshBackhaulPoint(t, readings.TryGetValue((band, t), out var r) ? pick(r) : null)).ToList();
            lines.Add(new MeshBackhaulLine(band, false, Points(r => r.ParentBps), Points(r => r.AtChild)));
            lines.Add(new MeshBackhaulLine(band, true, Points(r => r.ChildBps), Points(r => r.AtParent)));
        }
        return lines.Where(l => l.SpeedBps.Any(p => p.Value != null) || l.SignalDbm.Any(p => p.Value != null)).ToList();
    }

    private static double? Bps(double? kbps) => kbps is > 0 ? kbps * 1000 : null;

    // Zero is a missing reading, never a signal.
    private static double? Dbm(double? dbm) => dbm is < 0 ? dbm : null;
}
