using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>What lan-health-charts.js draws for a link, for its LAN Health page.</summary>
public static class LinkCharts
{
    /// <summary>The link's Change Control changes and repairs as marker lines, one per bucket that holds a repair.</summary>
    public static List<object> Markers(LinkHealth l, Func<DateTime, long> bucketOf)
    {
        var items = l.AllChanges().Select(c => (At: c.At, Repair: false)).Concat(l.Repairs.Select(r => (At: r.At, Repair: true))).ToList();
        var markers = new List<object>();
        foreach (var g in items.GroupBy(i => bucketOf(i.At)).OrderBy(g => g.Key))
        {
            if (g.Any(i => i.Repair))
                markers.Add(new { t = Ms(g.Min(i => i.At)), label = g.Any(i => !i.Repair) ? "Change, Repaired" : "Repaired", repair = true });
            else
                markers.AddRange(g.Select(i => Ms(i.At)).Distinct().Select(t => (object)new { t, label = "Change", repair = false }));
        }
        return markers;
    }

    /// <summary>
    /// A mesh backhaul's lines over the window. The span is the Timeline's, whose columns are centered on their buckets,
    /// so it runs half a bucket past each end.
    /// </summary>
    public static object Mesh(LinkRecord link, IReadOnlyList<MeshBackhaulLine> lines, DateTime from, DateTime to, TimeSpan bucket)
    {
        static object Points(IReadOnlyList<MeshBackhaulPoint> points) => points.Select(p => new { t = Ms(p.At), v = p.Value }).ToList();
        var half = (long)bucket.TotalMilliseconds / 2;
        var buckets = (long)Math.Ceiling((to - from) / bucket);
        return new
        {
            parent = link.Upstream.DeviceName,
            child = link.Downstream.DeviceName,
            from = Ms(from) - half,
            to = Ms(from) - half + buckets * half * 2,
            lines = lines.Select(m => new
            {
                band = BandKey(m.Band),
                label = m.Band == RadioBand.Unknown ? "" : m.Band.ToDisplayString(),
                child = m.FromChild,
                speed = Points(m.SpeedBps),
                signal = Points(m.SignalDbm),
            }).ToList(),
        };
    }

    /// <summary>A band as the charts' scripts key it, null when unknown.</summary>
    public static string? BandKey(RadioBand band) => band switch { RadioBand.Band2_4GHz => "2g", RadioBand.Band5GHz => "5g", RadioBand.Band6GHz => "6g", _ => null };

    private static long Ms(DateTime at) => new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
}
