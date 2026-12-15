using NetworkOptimizer.Web.Services.Monitoring;
using NetworkOptimizer.Web.Services.Monitoring.IspHealth;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// The Dashboard Threat Trends sparkline: hourly event counts over the window, colored by how far each hour
/// runs above the window's normal (the median complete hour). The colors are a vertical gradient on the
/// chart's own scale, so the line blends from hour to hour as it climbs.
/// </summary>
public static class ThreatTrendSpark
{
    /// <summary>The card's own color, for hours near normal.</summary>
    public const string NormalColor = "#2ba89a";

    /// <summary>Up to this multiple of normal the line keeps <see cref="NormalColor"/>.</summary>
    public const double CalmUpTo = 2;

    /// <summary>At this multiple of normal the line is fully the warning color.</summary>
    public const double ElevatedAt = 3;

    /// <summary>At this multiple of normal the line is fully the danger color.</summary>
    public const double HighAt = 6;

    /// <summary>The least normal, in events an hour, so a quiet site's handful of events does not read as a spike.</summary>
    public const double MinNormal = 5;

    /// <summary>The chart's input: every hour as a point, the current (still filling) hour last; <c>Current</c> is its count.</summary>
    public sealed record Result(
        IReadOnlyList<SparkPoint> Points, double Current, double Normal, double DomainHigh, IReadOnlyList<GaugeStop> Stops);

    /// <summary>
    /// Fills the hours the timeline skips with zero, over <paramref name="window"/> ending at the hour holding
    /// <paramref name="nowUtc"/>. Null when there are no events at all.
    /// </summary>
    public static Result? Build(IReadOnlyList<ThreatTrendPoint> buckets, DateTime nowUtc, TimeSpan window)
    {
        if (buckets.Count == 0) return null;
        var hour = TimeSpan.FromHours(1);
        var lastHour = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, 0, 0, DateTimeKind.Utc);
        var firstHour = lastHour - window + hour;
        var byHour = buckets
            .GroupBy(b => new DateTime(b.Hour.Year, b.Hour.Month, b.Hour.Day, b.Hour.Hour, 0, 0, DateTimeKind.Utc))
            .ToDictionary(g => g.Key, g => g.Sum(b => b.Count));

        var points = new List<SparkPoint>();
        for (var h = firstHour; h <= lastHour; h += hour)
            points.Add(new SparkPoint(h, byHour.GetValueOrDefault(h)));
        var current = points[^1].Value;

        // Normal from complete hours: the current one is still filling.
        var normal = Math.Max(SeriesStats.Median(points.SkipLast(1).Select(p => p.Value).ToList()) ?? 0, MinNormal);
        // The scale reaches at least the warning band, so a calm day sits low instead of filling the card.
        var (_, high) = SparklinePath.AutoDomain(points, null, minSpan: normal * ElevatedAt, floorZero: true);
        return new Result(points, current, normal, high, Stops(normal, high));
    }

    /// <summary>The gradient stops on the chart's 0-100 scale, in order, clamped to the scale.</summary>
    public static IReadOnlyList<GaugeStop> Stops(double normal, double domainHigh)
    {
        double At(double multiple) => Math.Clamp(normal * multiple / domainHigh * 100, 0, 100);
        return
        [
            new(0, NormalColor),
            new(At(CalmUpTo), NormalColor),
            new(At(ElevatedAt), "var(--warning-color)"),
            new(At(HighAt), "var(--danger-color)"),
            new(100, "var(--danger-color)"),
        ];
    }

    /// <summary>The color for a count, by the same bands as the line, for the end dot and the wash.</summary>
    public static string ColorFor(double count, double normal) =>
        count >= normal * HighAt ? "var(--danger-color)"
        : count >= normal * ElevatedAt ? "var(--warning-color)"
        : NormalColor;
}
