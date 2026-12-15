using System.Globalization;
using NetworkOptimizer.Web.Services.Monitoring;
using NetworkOptimizer.Web.Services.Monitoring.IspHealth;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// The Dashboard Threat Trends sparkline: hourly event counts over the window. Each hour takes a color from the
/// worse of two readings, how far its count runs above the window's normal (the median complete hour) and how
/// severe its events are, and the line's gradient runs through those colors left to right, blending hour to hour.
/// </summary>
public static class ThreatTrendSpark
{
    /// <summary>The card's own color, for hours near normal. The three colors are app.css's chart teal,
    /// --warning-color, and --danger-color, as hex so hours between bands can blend.</summary>
    public const string NormalColor = "#2ba89a";

    /// <summary>The warning color (--warning-color).</summary>
    public const string ElevatedColor = "#e79613";

    /// <summary>The danger color (--danger-color).</summary>
    public const string HighColor = "#ee6368";

    /// <summary>Up to this multiple of normal an hour keeps <see cref="NormalColor"/>.</summary>
    public const double CalmUpTo = 2;

    /// <summary>At this multiple of normal an hour is fully <see cref="ElevatedColor"/>.</summary>
    public const double ElevatedAt = 3;

    /// <summary>At this multiple of normal an hour is fully <see cref="HighColor"/>.</summary>
    public const double HighAt = 6;

    /// <summary>The least normal, in events an hour, so a quiet site's handful of events does not read as a spike.</summary>
    public const double MinNormal = 5;

    /// <summary>High (severity 4) events in an hour that make it at least <see cref="ElevatedColor"/>.</summary>
    public const int HighEventsElevated = 5;

    /// <summary>High (severity 4) events in an hour that make it <see cref="HighColor"/>. Any Critical event does.</summary>
    public const int HighEventsHigh = 25;

    /// <summary>Gradient steps between two neighboring hours.</summary>
    private const int BlendSteps = 4;

    /// <summary>One hour on the chart.</summary>
    public sealed record Hour(DateTime Time, int Count, int High, int Critical, double Heat, string Color);

    /// <summary>The chart's input: every hour, oldest first, the current (still filling) hour last.</summary>
    public sealed record Result(IReadOnlyList<Hour> Hours, double Normal, double DomainHigh, IReadOnlyList<GaugeStop> Stops)
    {
        /// <summary>Where the chart starts and ends: the first and last hours' points, so the line runs edge to edge.</summary>
        public DateTime Start => Hours[0].Time;

        /// <summary>The chart's end: one second past the current hour's point, as a sparkline draws only points before its end.</summary>
        public DateTime End => Hours[^1].Time.AddSeconds(1);

        /// <summary>The hours as sparkline points.</summary>
        public IReadOnlyList<SparkPoint> Points => Hours.Select(h => new SparkPoint(h.Time, h.Count)).ToList();
    }

    /// <summary>
    /// Fills the hours the timeline skips with zero, over <paramref name="window"/> ending at the hour holding
    /// <paramref name="nowUtc"/>. The chart spans the first hour's point to the last. Null when there are no events.
    /// </summary>
    public static Result? Build(IReadOnlyList<ThreatTrendPoint> buckets, DateTime nowUtc, TimeSpan window)
    {
        if (buckets.Count == 0) return null;
        var hour = TimeSpan.FromHours(1);
        var lastHour = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, 0, 0, DateTimeKind.Utc);
        var firstHour = lastHour - window + hour;
        var byHour = buckets
            .GroupBy(b => new DateTime(b.Hour.Year, b.Hour.Month, b.Hour.Day, b.Hour.Hour, 0, 0, DateTimeKind.Utc))
            .ToDictionary(g => g.Key, g => (Count: g.Sum(b => b.Count), High: g.Sum(b => b.High), Critical: g.Sum(b => b.Critical)));

        var raw = new List<(DateTime Time, int Count, int High, int Critical)>();
        for (var h = firstHour; h <= lastHour; h += hour)
        {
            var b = byHour.GetValueOrDefault(h);
            raw.Add((h, b.Count, b.High, b.Critical));
        }

        // Normal from complete hours: the current one is still filling.
        var normal = Math.Max(SeriesStats.Median(raw.SkipLast(1).Select(r => (double)r.Count).ToList()) ?? 0, MinNormal);
        var hours = raw.Select(r =>
        {
            var heat = Heat(r.Count, r.High, r.Critical, normal);
            return new Hour(r.Time, r.Count, r.High, r.Critical, heat, ColorAt(heat));
        }).ToList();

        // The scale reaches at least the warning band, so a calm day sits low instead of filling the card.
        var points = hours.Select(h => new SparkPoint(h.Time, h.Count)).ToList();
        var (_, high) = SparklinePath.AutoDomain(points, null, minSpan: normal * ElevatedAt, floorZero: true);

        // A stop per hour, and steps between neighbors along the heat scale: SVG blends two stops straight
        // through RGB, so teal next to red would pass through gray instead of amber.
        double X(DateTime t) => Math.Clamp((t - firstHour).TotalSeconds / (lastHour - firstHour).TotalSeconds * 100, 0, 100);
        var stops = new List<GaugeStop>();
        for (var i = 0; i < hours.Count; i++)
        {
            stops.Add(new GaugeStop(X(hours[i].Time), hours[i].Color));
            if (i == hours.Count - 1) break;
            for (var k = 1; k < BlendSteps; k++)
            {
                var f = (double)k / BlendSteps;
                var t = hours[i].Time + (hours[i + 1].Time - hours[i].Time) * f;
                stops.Add(new GaugeStop(X(t), ColorAt(hours[i].Heat + (hours[i + 1].Heat - hours[i].Heat) * f)));
            }
        }
        return new Result(hours, normal, high, stops);
    }

    /// <summary>
    /// How alarming an hour is, 0 (normal) to 2 (fully <see cref="HighColor"/>), 1 being fully
    /// <see cref="ElevatedColor"/>: the worse of its volume against normal and its severity.
    /// </summary>
    public static double Heat(int count, int high, int critical, double normal)
    {
        var multiple = count / normal;
        var volume = multiple <= CalmUpTo ? 0
            : multiple <= ElevatedAt ? (multiple - CalmUpTo) / (ElevatedAt - CalmUpTo)
            : 1 + Math.Min(1, (multiple - ElevatedAt) / (HighAt - ElevatedAt));
        var severity = critical > 0 || high >= HighEventsHigh ? 2
            : high >= HighEventsElevated ? 1
            : 0;
        return Math.Max(volume, severity);
    }

    /// <summary>The color for a heat (see <see cref="Heat"/>), blended between the bands.</summary>
    public static string ColorAt(double heat) =>
        heat <= 1 ? Mix(NormalColor, ElevatedColor, heat) : Mix(ElevatedColor, HighColor, Math.Min(heat, 2) - 1);

    private static string Mix(string from, string to, double t)
    {
        t = Math.Clamp(t, 0, 1);
        int Channel(string hex, int i) => int.Parse(hex.AsSpan(1 + i * 2, 2), NumberStyles.HexNumber);
        var rgb = Enumerable.Range(0, 3).Select(i => (int)Math.Round(Channel(from, i) + (Channel(to, i) - Channel(from, i)) * t));
        return "#" + string.Concat(rgb.Select(c => c.ToString("x2")));
    }
}
