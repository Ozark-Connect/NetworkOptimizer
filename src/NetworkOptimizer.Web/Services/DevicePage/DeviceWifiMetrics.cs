using NetworkOptimizer.Web.Services.Monitoring;
using NetworkOptimizer.WiFi;
using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.Web.Services.DevicePage;

/// <summary>One reading of a Wi-Fi line. A null value breaks the line there.</summary>
public sealed record WifiMetricPoint(DateTime Time, double? Value);

/// <summary>
/// One device's per-radio history, shaped for the Wi-Fi charts on Device Details: a metric (airtime, interference, retries,
/// clients) to a band ("2g", "5g", "6g") to its line. Clients come from monitoring data: the console's report has no count per band.
/// </summary>
public static class DeviceWifiMetrics
{
    private static readonly (string Key, Func<BandMetrics, double?> Read)[] Metrics =
    [
        ("airtime", b => b.ChannelUtilization),
        ("interference", b => b.Interference),
        // A radio that sent nothing has no retry rate: 0%, as Wi-Fi Optimizer's Metrics tab draws it. Never for a band with
        // no reading at all: that is a radio the device does not have, and it would get a line.
        ("retries", b => b.TxRetryPct ?? (b.ChannelUtilization != null ? 0 : null)),
    ];

    private static readonly (string Key, RadioBand Band)[] Bands =
        [("2g", RadioBand.Band2_4GHz), ("5g", RadioBand.Band5GHz), ("6g", RadioBand.Band6GHz)];

    /// <summary>
    /// The reports to try for a window, finest first, as Wi-Fi Optimizer's Metrics tab picks them for its ranges. The
    /// console keeps the fine ones for less time, so an old window can come back empty: the next one answers then, while
    /// its interval still puts several points in the window.
    /// </summary>
    public static IReadOnlyList<MetricGranularity> Granularities(TimeSpan window)
    {
        MetricGranularity[] all = [MetricGranularity.FiveMinutes, MetricGranularity.Hourly, MetricGranularity.Daily];
        var first = window <= TimeSpan.FromHours(25) ? 0 : window <= TimeSpan.FromDays(8) ? 1 : 2;
        return all.Skip(first).Where((g, i) => i == 0 || Step(g) * 4 <= window).ToList();
    }

    /// <summary>
    /// A device's MAC as the console's report takes it: lowercase, with colons. Never the bare form this page's monitoring
    /// queries match on: the console answers that one with no rows and no error.
    /// </summary>
    public static string ConsoleMac(string mac) =>
        string.Join(':', mac.Trim().ToLowerInvariant().Replace(":", "").Replace("-", "").Chunk(2).Select(p => new string(p)));

    /// <summary>The time between two points of a report.</summary>
    public static TimeSpan Step(MetricGranularity granularity) => granularity switch
    {
        MetricGranularity.Hourly => TimeSpan.FromHours(1),
        MetricGranularity.Daily => TimeSpan.FromDays(1),
        _ => TimeSpan.FromMinutes(5),
    };

    /// <summary>
    /// The lines inside the window, oldest first. A band with no reading at all is left out (the device has no such
    /// radio), and so is a metric no band has. Two missing intervals or more break a line.
    /// </summary>
    public static Dictionary<string, Dictionary<string, List<WifiMetricPoint>>> Build(
        IEnumerable<SiteWiFiMetrics> rows, DateTime fromUtc, DateTime toUtc, TimeSpan step)
    {
        var ordered = rows.Select(r => (At: r.Timestamp.UtcDateTime, r.ByBand))
            .Where(r => r.At >= fromUtc && r.At <= toUtc)
            .OrderBy(r => r.At).ToList();
        var result = new Dictionary<string, Dictionary<string, List<WifiMetricPoint>>>();
        foreach (var (key, read) in Metrics)
        {
            var byBand = new Dictionary<string, List<WifiMetricPoint>>();
            foreach (var (bandKey, band) in Bands)
            {
                var line = Line(ordered.Select(r => (r.At, r.ByBand.TryGetValue(band, out var b) ? read(b) : null)), step);
                if (line.Any(p => p.Value != null)) byBand[bandKey] = line;
            }
            if (byBand.Count > 0) result[key] = byBand;
        }
        return result;
    }

    /// <summary>How wide each client count point is: about 150 across the window, and never finer than two readings.</summary>
    public static TimeSpan ClientStep(TimeSpan window) => TimeSpan.FromSeconds(Math.Max(60, (int)(window.TotalSeconds / 150)));

    /// <summary>The Clients lines, from the stored count per band (<see cref="DeviceClientCounts.BandFields"/>), as whole clients.</summary>
    public static Dictionary<string, List<WifiMetricPoint>> Clients(
        IReadOnlyDictionary<string, List<(DateTime Time, double Value)>> fields, TimeSpan step) =>
        Bands.Select(b => (b.Key, Points: fields.GetValueOrDefault(DeviceClientCounts.BandFieldPrefix + b.Key)))
            .Where(b => b.Points is { Count: > 0 })
            .ToDictionary(b => b.Key, b => Line(b.Points!.OrderBy(p => p.Time).Select(p => (p.Time, (double?)Math.Round(p.Value))), step));

    private static List<WifiMetricPoint> Line(IEnumerable<(DateTime At, double? Value)> points, TimeSpan step)
    {
        var line = new List<WifiMetricPoint>();
        foreach (var (at, value) in points)
        {
            if (line.Count > 0 && at - line[^1].Time > step * 2.5) line.Add(new WifiMetricPoint(line[^1].Time + step, null));
            line.Add(new WifiMetricPoint(at, value));
        }
        return line;
    }
}
