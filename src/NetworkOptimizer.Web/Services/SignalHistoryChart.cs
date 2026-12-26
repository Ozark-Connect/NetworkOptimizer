using ApexCharts;
using NetworkOptimizer.Web.Models;

namespace NetworkOptimizer.Web.Services;

/// <summary>One plotted instant on a client's signal chart (Client Performance, and Wi-Fi Optimizer - Client Stats).</summary>
public sealed class SignalChartPoint
{
    public DateTime Timestamp { get; init; }
    public decimal Signal { get; init; }

    /// <summary>Radio code (ng, na, 6e), or null when no reading in the range names a band.</summary>
    public string? Band { get; init; }

    /// <summary>The band the client left at this point: its line is drawn up to here, so the two colors meet.</summary>
    public string? LeftBand { get; init; }

    public int? Channel { get; init; }
    public string? ApName { get; init; }
    public decimal? TxRetryPct { get; init; }

    public long X => new DateTimeOffset(Timestamp, TimeSpan.Zero).ToUnixTimeMilliseconds();

    /// <summary>The signal when this point belongs to the given band's line, otherwise null (a gap in it).</summary>
    public decimal? SignalOn(string? band) => Band == band || (LeftBand != null && LeftBand == band) ? Signal : null;
}

/// <summary>Picks the points and builds the options for a client's signal chart, its line colored by band.</summary>
public static class SignalHistoryChart
{
    // Slot widths for the "All" range, whose span grows: a rounded width keeps the slots still.
    private static readonly TimeSpan[] SlotSteps =
    [
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1), TimeSpan.FromHours(3), TimeSpan.FromHours(6), TimeSpan.FromHours(12),
        TimeSpan.FromDays(1), TimeSpan.FromDays(2), TimeSpan.FromDays(7)
    ];

    // Live readings land every 5 seconds; a longer pause than this is one the loaded rows fill.
    private static readonly TimeSpan LiveGap = TimeSpan.FromSeconds(30);

    /// <summary>The band lines, in series order after Signal, Channel, AP, Band, and TX Retries. Null is a client with no known band.</summary>
    public static readonly (string? Band, string Name, string Color)[] BandLines =
    [
        ("ng", "2.4 GHz", "#fbbf24"),
        ("na", "5 GHz", "#3b82f6"),
        ("6e", "6 GHz", "#a855f7"),
        (null, "Unknown band", "#9ca3af")
    ];

    /// <summary>
    /// The loaded rows with the readings polled since the page opened, oldest first. A loaded row that
    /// live readings surround is dropped: it averages its 5 minutes and is stamped at their start, so
    /// beside the readings it shows a roam before it happened.
    /// </summary>
    public static List<SignalHistoryEntry> Merge(IEnumerable<SignalHistoryEntry> loaded, IEnumerable<SignalHistoryEntry> live, DateTime from)
    {
        var readings = live.Where(l => l.Timestamp >= from).OrderBy(l => l.Timestamp).ToList();
        var times = readings.Select(l => l.Timestamp).ToList();
        return loaded.Where(l => !Covered(l.Timestamp)).Concat(readings).OrderBy(e => e.Timestamp).ToList();

        bool Covered(DateTime at)
        {
            var next = times.BinarySearch(at);
            if (next >= 0) return true;
            next = ~next;
            return next > 0 && next < times.Count && times[next] - times[next - 1] <= LiveGap;
        }
    }

    /// <summary>
    /// Gives each entry with no retry figure the newest earlier one, at most <paramref name="within"/> old
    /// and from the same access point and band: retries are counted over minutes, never per reading.
    /// </summary>
    public static void CarryRetries(IEnumerable<SignalHistoryEntry> entries, IEnumerable<SignalHistoryEntry> figures, TimeSpan within)
    {
        var known = figures.Where(f => f.TxRetryPct.HasValue).OrderBy(f => f.Timestamp).ToList();
        var next = 0;
        foreach (var entry in entries.OrderBy(e => e.Timestamp))
        {
            while (next < known.Count && known[next].Timestamp <= entry.Timestamp) next++;
            if (next == 0 || entry.TxRetryPct.HasValue) continue;
            var figure = known[next - 1];
            if (entry.Timestamp - figure.Timestamp < within && figure.Band == entry.Band
                && string.Equals(figure.ApMac, entry.ApMac, StringComparison.OrdinalIgnoreCase))
                entry.TxRetryPct = figure.TxRetryPct;
        }
    }

    /// <summary>
    /// About <paramref name="target"/> points for the range, one real reading per slot, plus both
    /// readings around every band switch and the newest one.
    ///
    /// Slots sit on the clock, and a slot's pick looks only at its neighbors. Never slots counted from
    /// the first reading (plain LTTB): the window slides on every refresh, so every pick moved with it
    /// and the whole line changed shape.
    /// </summary>
    /// <param name="hours">The selected range, or 0 for All.</param>
    public static List<SignalChartPoint> Pick(IEnumerable<SignalHistoryEntry> history, int hours, int target)
    {
        var data = history.Where(h => h.SignalDbm.HasValue).OrderBy(h => h.Timestamp).ToList();
        if (data.Count == 0) return [];

        var bands = Bands(data);
        var slot = SlotFor(hours > 0 ? TimeSpan.FromHours(hours) : data[^1].Timestamp - data[0].Timestamp, hours > 0, target);

        var slots = new List<(int Start, int End, double X, double Y)>();
        for (var i = 0; i < data.Count;)
        {
            var key = data[i].Timestamp.Ticks / slot.Ticks;
            var start = i;
            double x = 0, y = 0;
            for (; i < data.Count && data[i].Timestamp.Ticks / slot.Ticks == key; i++)
            {
                x += Seconds(data[i], data[0]);
                y += data[i].SignalDbm!.Value;
            }
            slots.Add((start, i, x / (i - start), y / (i - start)));
        }

        var keep = new SortedSet<int> { data.Count - 1 };
        for (var s = 0; s < slots.Count; s++)
        {
            var before = slots[Math.Max(0, s - 1)];
            var after = slots[Math.Min(slots.Count - 1, s + 1)];
            var best = slots[s].Start;
            var bestArea = -1d;
            for (var i = slots[s].Start; i < slots[s].End; i++)
            {
                var area = Math.Abs((before.X - after.X) * (data[i].SignalDbm!.Value - before.Y)
                    - (before.X - Seconds(data[i], data[0])) * (after.Y - before.Y));
                if (area <= bestArea) continue;
                bestArea = area;
                best = i;
            }
            keep.Add(best);
        }
        for (var i = 1; i < data.Count; i++)
        {
            if (bands[i] == bands[i - 1]) continue;
            keep.Add(i - 1);
            keep.Add(i);
        }

        return Plot(data, bands, keep.ToList());
    }

    /// <summary>Every reading as a point, for a chart whose rows are few enough to plot as they are.</summary>
    public static List<SignalChartPoint> All(IEnumerable<SignalHistoryEntry> history)
    {
        var data = history.Where(h => h.SignalDbm.HasValue).OrderBy(h => h.Timestamp).ToList();
        return Plot(data, Bands(data), Enumerable.Range(0, data.Count).ToList());
    }

    /// <summary>The kept readings as points, each switch joined to the band it left.</summary>
    private static List<SignalChartPoint> Plot(List<SignalHistoryEntry> data, string?[] bands, List<int> kept)
    {
        var points = new List<SignalChartPoint>(kept.Count);
        for (var k = 0; k < kept.Count; k++)
        {
            var i = kept[k];
            var left = k > 0 && bands[kept[k - 1]] != bands[i] ? bands[kept[k - 1]] : null;
            points.Add(Point(data[i], bands[i], left, TimeSpan.Zero));
            // A one-reading stay is plotted twice, a second apart. Without the second point the band on
            // both sides has no gap, and draws its own line over the stay.
            if (left != null && k + 1 < kept.Count && bands[kept[k + 1]] == left)
                points.Add(Point(data[i], bands[i], null, TimeSpan.FromSeconds(1)));
        }
        return points;
    }

    /// <summary>The Signal series' color. It is invisible: it carries the tooltip's value, and the band lines carry the color.</summary>
    public const string Hidden = "rgba(0,0,0,0)";

    /// <summary>One hidden axis per band line, on the signal axis's scale.</summary>
    public static IEnumerable<YAxis> BandAxes() =>
        BandLines.Select(b => new YAxis { Show = false, SeriesName = b.Name, Min = -100, Max = -20 });

    /// <summary>
    /// Shades above the line, since dBm is negative. Vertical, so every stretch of a band has the same
    /// tint: a horizontal fade starts over at each band switch.
    /// </summary>
    public static FillGradient BandShading() =>
        new() { Type = GradientType.Vertical, ShadeIntensity = 0, OpacityFrom = 0.04, OpacityTo = 0.22 };

    /// <summary>The chart's fixed options. Tooltip and annotations are set as data arrives.</summary>
    public static ApexChartOptions<SignalChartPoint> Options()
    {
        var colors = new List<string> { Hidden, Hidden, Hidden, Hidden, "#ef5858" };
        colors.AddRange(BandLines.Select(b => b.Color));
        var fills = new List<FillType> { FillType.Solid, FillType.Solid, FillType.Solid, FillType.Solid, FillType.Solid };
        fills.AddRange(BandLines.Select(_ => FillType.Gradient));
        var axes = new List<YAxis>
        {
            new()
            {
                SeriesName = "Signal",
                Min = -100,
                Max = -20,
                Labels = new YAxisLabels
                {
                    Style = new AxisLabelStyle { Colors = "#9ca3af" },
                    Formatter = "function(val) { return val + ' dBm'; }"
                }
            },
            new() { Show = false, SeriesName = "Channel" },
            new() { Show = false, SeriesName = "AP" },
            new() { Show = false, SeriesName = "Band" },
            new()
            {
                SeriesName = "TX Retries %",
                Opposite = true,
                Min = 0,
                Max = 100,
                Labels = new YAxisLabels
                {
                    Style = new AxisLabelStyle { Colors = "#ef5858" },
                    Formatter = "function(val) { return Math.round(val) + '%'; }"
                }
            }
        };
        axes.AddRange(BandAxes());

        return new ApexChartOptions<SignalChartPoint>
        {
            Chart = new Chart
            {
                Background = "transparent",
                Toolbar = new Toolbar { Show = false },
                Zoom = new Zoom { Enabled = false }
            },
            Theme = new Theme { Mode = Mode.Dark },
            Xaxis = new XAxis { Type = XAxisType.Datetime, Labels = new XAxisLabels() },
            Yaxis = axes,
            Colors = colors,
            Stroke = new Stroke { Width = 2, Curve = Curve.Smooth },
            Fill = new Fill { Type = fills, Gradient = BandShading() },
            Grid = new Grid { BorderColor = "#374151", StrokeDashArray = 3 },
            Tooltip = Tooltip(null),
            Legend = new Legend { Show = false }
        };
    }

    /// <summary>The tooltip over the first five series only: a band line would repeat the signal.</summary>
    public static Tooltip Tooltip(string? valueFormatter) => new()
    {
        Theme = Mode.Dark,
        EnabledOnSeries = [0, 1, 2, 3, 4],
        X = new TooltipX { Format = "MMM dd, HH:mm", Formatter = ChartTimeFormat.TooltipMinutes },
        Y = valueFormatter == null ? null : new TooltipY { Formatter = valueFormatter }
    };

    private static double Seconds(SignalHistoryEntry entry, SignalHistoryEntry first) =>
        (entry.Timestamp - first.Timestamp).TotalSeconds;

    private static TimeSpan SlotFor(TimeSpan span, bool fixedRange, int target)
    {
        var exact = TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling(span.TotalSeconds / target)));
        if (fixedRange) return exact;
        return SlotSteps.Cast<TimeSpan?>().FirstOrDefault(s => s >= exact) ?? TimeSpan.FromDays(Math.Ceiling(exact.TotalDays));
    }

    /// <summary>Each reading's band. One that names none takes the band before it, or the first known.</summary>
    private static string?[] Bands(List<SignalHistoryEntry> data)
    {
        var bands = data.Select(d => d.Band switch
        {
            "ng" or "2g" => "ng",
            "na" or "5g" => "na",
            "6e" or "6g" => "6e",
            _ => null
        }).ToArray();
        var last = bands.FirstOrDefault(b => b != null);
        for (var i = 0; i < bands.Length; i++) last = bands[i] ??= last;
        return bands;
    }

    private static SignalChartPoint Point(SignalHistoryEntry entry, string? band, string? left, TimeSpan shift) => new()
    {
        Timestamp = DateTime.SpecifyKind(entry.Timestamp + shift, DateTimeKind.Utc),
        Signal = entry.SignalDbm!.Value,
        Band = band,
        LeftBand = left,
        Channel = entry.Channel,
        ApName = entry.ApName,
        TxRetryPct = (decimal?)entry.TxRetryPct
    };
}
