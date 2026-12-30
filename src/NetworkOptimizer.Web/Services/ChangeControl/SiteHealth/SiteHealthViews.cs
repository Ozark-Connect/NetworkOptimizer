using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.Monitoring;

namespace NetworkOptimizer.Web.Services.ChangeControl.SiteHealth;

/// <summary>One bucket of a health line (an hour, or several on long ranges), with its hover text.</summary>
public sealed record HealthPoint(DateTime Start, DateTime End, double? Health, double Isp, double Local, double Wifi, double Availability, double Lan, string? Tip);

/// <summary>A site's health over a range: the line, its average, the period before, and the top issue.</summary>
public sealed class SiteHealthSeries
{
    public List<HealthPoint> Points { get; init; } = [];
    public double? Average { get; init; }
    public double? PreviousAverage { get; init; }
    /// <summary>The most recent hour's health.</summary>
    public double? Latest { get; init; }
    /// <summary>"Wi-Fi: Back Yard 5 GHz (avg 9 health points)", or null when nothing impaired the range.</summary>
    public string? TopIssue { get; init; }
    /// <summary>"18% of client satisfaction under 80": the latest hour's measure behind a Wi-Fi <see cref="TopIssue"/>; null otherwise.</summary>
    public string? TopDetail { get; init; }
    /// <summary>The hour <see cref="TopDetail"/> was measured in.</summary>
    public DateTime? TopDetailAt { get; init; }
    /// <summary>The area of <see cref="TopIssue"/>, for a short label.</summary>
    public string? TopArea { get; init; }
    /// <summary>"Wi-Fi: Back Yard 5 GHz": the issue up to its first comma, for tiles.</summary>
    public string? TopShort { get; init; }
    /// <summary>Where to investigate <see cref="TopIssue"/>, as a site-relative URL; null when there is none.</summary>
    public string? TopHref { get; init; }
    /// <summary>The page <see cref="TopHref"/> opens, for its tooltip.</summary>
    public string? TopHrefLabel { get; init; }

    /// <summary>
    /// <see cref="TopIssue"/> with its latest-hour measure, for hovers: "Wi-Fi: Back Yard 5 GHz (avg 9 health
    /// points). Latest, Nov 4, 22:00: 18% of client satisfaction under 80". The two carry different scopes, so the
    /// measure names its hour.
    /// </summary>
    public string? Describe(TimeZoneInfo zone, DisplayFormat format) =>
        TopIssue == null ? null
        : TopDetail is { } d && TopDetailAt is { } at ? $"{TopIssue}. Latest, {TimeFormatHelper.FormatLocalDateTime(at, zone, format)}: {d}"
        : TopIssue;
}

/// <summary>A site on the Dashboard Sites panel and the Sites page.</summary>
public sealed class SiteHealthSummary
{
    public int SiteId { get; init; }
    public string Slug { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>When the site was added (UTC).</summary>
    public DateTime CreatedAt { get; init; }
    public bool Online { get; init; }
    public bool AgentOffline { get; init; }
    /// <summary>"Console up", "Agent online", "Agent offline", "Console unreachable".</summary>
    public string Connection { get; init; } = "";
    public DateTime? UnreachableSince { get; init; }
    public SiteHealthSeries Health { get; init; } = new();
    public int Incidents24h { get; init; }
    public int Changes24h { get; init; }
    public int Regressions24h { get; init; }
    public int PendingApprovals { get; init; }
    /// <summary>A rollout scheduled, running, paused, soaking, or reported in the last 24 hours; null when none.</summary>
    public Firmware.SiteRolloutStatus? Rollout { get; init; }
}

/// <summary>Turns stored hours into what pages draw.</summary>
public static class SiteHealthSeriesBuilder
{
    /// <summary>Most points a line gets; longer ranges average hours into buckets.</summary>
    private const int MaxPoints = 200;

    /// <summary>Healthy at or above this, degraded down to <see cref="DegradedFloor"/>, below that down.</summary>
    public const double HealthyFloor = 95;
    public const double DegradedFloor = 85;

    /// <param name="nowUtc">The present, for naming the current hour's cost; without it, or for a range that ends in the past, the range's top issue stands.</param>
    public static SiteHealthSeries Build(IReadOnlyList<SiteHealthHour> hours, DateTime from, DateTime to, IReadOnlyList<SiteHealthHour>? previous = null,
        DateTime? nowUtc = null)
    {
        var inRange = hours.Where(h => h.HourStart >= from && h.HourStart < to).OrderBy(h => h.HourStart).ToList();
        var span = Math.Max(1, (int)Math.Ceiling((to - from).TotalHours / MaxPoints));
        var points = new List<HealthPoint>();
        foreach (var bucket in inRange.GroupBy(h => (int)((h.HourStart - from).TotalHours / span)))
        {
            var list = bucket.ToList();
            var start = from.AddHours(bucket.Key * span);
            var worst = list.Where(h => h.Health != null).OrderBy(h => h.Health).FirstOrDefault();
            // Clamped to the range end: the provisional current hour ends at now, not at the top of the next hour.
            var full = start.AddHours(span);
            var end = full > to ? to : full;
            points.Add(new HealthPoint(start, end, Mean(list.Select(h => h.Health)),
                Mean(list.Select(h => (double?)Isp(h))) ?? 0, Mean(list.Select(h => (double?)Local(h))) ?? 0,
                Mean(list.Select(h => (double?)WifiWeighted(h))) ?? 0, Mean(list.Select(h => h.Availability)) ?? 0,
                Mean(list.Select(h => h.Lan)) ?? 0, worst == null ? null : Tip(worst)));
        }

        var average = Mean(inRange.Select(h => h.Health));
        var latest = inRange.LastOrDefault(h => h.Health != null);
        // The card shows the latest hour's health beside the top issue, so when that hour is clearly worse than the
        // range, its own top cost is the issue: a range leader averaging under a point cannot explain a score of 93.
        var current = nowUtc is { } n && to >= n.AddMinutes(-5) && latest != null && latest.HourStart >= n.AddHours(-2);
        var now = current && latest!.Health is { } lh && average is { } avg && avg - lh >= NowGapPoints
            ? SiteHealthScorer.Contributors(latest).OrderByDescending(c => c.Impairment).FirstOrDefault()
            : null;
        var (area, text, cost, at, href) = now != null
            ? (now.Area, now.Text, now.Impairment * 100, latest!.HourStart, now.Href)
            : TopIssue(inRange);
        // Wi-Fi text is "radio, measure": the card names the radio, the hover gives the measure. Other areas'
        // text is one phrase ("WAN outage, 12 min (ISP)") and is not split.
        var comma = area == "Wi-Fi" && text != null ? text.IndexOf(',') : -1;
        var subject = comma > 0 ? text![..comma] : text;
        // "Now:" leads, so a long name the row ellipsizes cannot cut off what ties the issue to the score beside it.
        var lead = now != null ? "Now: " : "";
        var issue = now != null ? $"{area}: {subject}, {Points("", cost).Trim()}" : $"{area}: {subject} ({Points("avg", cost)})";
        return new SiteHealthSeries
        {
            Points = points,
            Average = Round(average),
            PreviousAverage = previous == null ? null : Round(Mean(previous.Select(h => h.Health))),
            Latest = latest?.Health,
            TopIssue = text == null ? null : lead + issue,
            TopDetail = comma > 0 ? text![(comma + 1)..].Trim() : null,
            TopDetailAt = comma > 0 ? at : null,
            TopArea = area,
            TopHref = href ?? IssueHref(area, text, at),
            TopHrefLabel = IssueHrefLabel(area, ownPage: href != null),
            TopShort = text == null ? null : $"{lead}{area}: {text.Split(',')[0]}",
        };
    }

    /// <summary>
    /// The page that shows an issue's detail, framed on the hour it was measured in, for a contributor that stored no
    /// page of its own: Network Performance on the primary WAN for Internet, Device Stats for devices offline, Network
    /// Performance on the LAN scope for LAN loss and port errors. The Wi-Fi Optimizer takes no moment. Null for an
    /// unknown area.
    /// </summary>
    internal static string? IssueHref(string? area, string? text, DateTime hour) => area switch
    {
        // Never ISP Health: it scores days and cannot open on an hour. Latency is measured at the access hop; loss and
        // outages anywhere on the path show on the Internet targets.
        "Internet" => MonitoringLinks.Analysis(
            text?.StartsWith("latency", StringComparison.Ordinal) == true ? MonitoringLinks.AccessIspCategory : MonitoringLinks.InternetServiceCategory,
            HourCenterMs(hour), HourMs, LiveWanScope.PrimaryWanToken) + "&via=dashboard",
        "Wi-Fi" => "/wifi-optimizer",
        "Availability" => DeviceHref(null, hour),
        "LAN" => MonitoringLinks.FabricTargetWindow(null, HourCenterMs(hour), HourMs, "dashboard"),
        _ => null,
    };

    /// <param name="ownPage">The contributor stored its own page (a LAN Health link, a radio's Metrics).</param>
    internal static string? IssueHrefLabel(string? area, bool ownPage) => area switch
    {
        "Internet" => "Monitoring - Network Performance",
        "Wi-Fi" => ownPage ? "Wi-Fi Optimizer - Metrics" : "Wi-Fi Optimizer",
        "Availability" => ownPage ? MonitoringLinks.DevicePageName : "Monitoring - Device Stats",
        "LAN" => ownPage ? "Monitoring - LAN Health" : "Monitoring - Network Performance",
        _ => null,
    };

    private const long HourMs = 60 * 60 * 1000;

    /// <summary>The middle of an hour, since the pages an <c>at</c> link opens center their window on it.</summary>
    private static long HourCenterMs(DateTime hour) =>
        new DateTimeOffset(DateTime.SpecifyKind(hour, DateTimeKind.Utc)).ToUnixTimeMilliseconds() + HourMs / 2;

    /// <summary>The device's page over the hour, or Device Stats on every device when there is none.</summary>
    internal static string DeviceHref(string? mac, DateTime hour)
    {
        var at = HourCenterMs(hour).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(mac) ? MonitoringLinks.DeviceStats(null, at) : MonitoringLinks.Device(mac, at);
    }

    /// <summary>
    /// Wi-Fi Optimizer - Metrics on one radio over the last day, which holds any hour the Sites card names.
    /// <paramref name="band"/> is the stored tag ("2.4ghz").
    /// </summary>
    internal static string RadioHref(string mac, string band) =>
        $"/wifi-optimizer?tab=metrics&ap={Uri.EscapeDataString(mac)}&band={Uri.EscapeDataString(band.Replace("ghz", "", StringComparison.OrdinalIgnoreCase))}&range=24h";

    /// <summary>"costs 9 health points", "costs &lt; 1 health point": the health an issue took in one hour.</summary>
    internal static string Costs(double points) => Points("costs", points);

    /// <summary>"<paramref name="verb"/> 9 health points", or "&lt; 1 health point" under one.</summary>
    internal static string Points(string verb, double points) =>
        points < 1 ? $"{verb} < 1 health point" : $"{verb} {points:0} health point{(Math.Round(points) == 1 ? "" : "s")}";

    /// <summary>An area is an issue when it averages this many points over the range...</summary>
    private const double IssueAveragePoints = 0.5;

    /// <summary>...or costs this many in any one hour, so a short sharp event (a WAN outage) is not averaged away.</summary>
    private const double IssuePeakHourPoints = 2;

    /// <summary>The latest hour this many points under the range average names its own top cost as the issue.</summary>
    internal const double NowGapPoints = 2;

    /// <summary>
    /// Of the areas that qualify as an issue, the one that cost the most over the range: its latest
    /// description, the average points it cost, and the hour of that description.
    /// </summary>
    internal static (string? Area, string? Text, double Points, DateTime At, string? Href) TopIssue(IReadOnlyList<SiteHealthHour> hours)
    {
        var byArea = new Dictionary<string, (double Sum, double Peak, string Text, DateTime At, string? Href)>();
        foreach (var h in hours)
            foreach (var c in SiteHealthScorer.Contributors(h))
            {
                var cur = byArea.GetValueOrDefault(c.Area);
                var newer = h.HourStart >= cur.At;
                byArea[c.Area] = (cur.Sum + c.Impairment, Math.Max(cur.Peak, c.Impairment),
                    newer ? c.Text : cur.Text, newer ? h.HourStart : cur.At, newer ? c.Href : cur.Href);
            }
        if (byArea.Count == 0 || hours.Count == 0) return (null, null, 0, default, null);
        var top = byArea
            .Where(kv => kv.Value.Sum / hours.Count * 100 >= IssueAveragePoints || kv.Value.Peak * 100 >= IssuePeakHourPoints)
            .OrderByDescending(kv => kv.Value.Sum)
            .FirstOrDefault();
        return top.Key == null ? (null, null, 0, default, null) : (top.Key, top.Value.Text, top.Value.Sum / hours.Count * 100, top.Value.At, top.Value.Href);
    }

    /// <summary>"Health 86. Wi-Fi: Back Yard 5 GHz, 18% of client satisfaction under 80 (costs 9 health points)" for one hour.</summary>
    public static string Tip(SiteHealthHour h)
    {
        var parts = SiteHealthScorer.Contributors(h).Select(c => $"{c.Area}: {c.Text} ({Costs(c.Impairment * 100)})");
        var head = h.Health is { } v ? $"Health {v:0.#}" : "No data";
        return string.Join(". ", new[] { head }.Concat(parts));
    }

    /// <summary>Health-point losses by area for the stacked lane.</summary>
    public static double Isp(SiteHealthHour h) => h.InternetIsp ?? 0;

    public static double Local(SiteHealthHour h) =>
        h.Internet is { } i ? Math.Max(0, 1 - (1 - i) / Math.Max(0.0001, 1 - (h.InternetIsp ?? 0))) : 0;

    public static double WifiWeighted(SiteHealthHour h) => (h.Wifi ?? 0) * (h.WirelessShare ?? 1);

    /// <summary>"healthy", "degraded", "down", or "unknown", for color.</summary>
    public static string Level(double? health) => health switch
    {
        null => "unknown",
        >= HealthyFloor => "healthy",
        >= DegradedFloor => "degraded",
        _ => "down",
    };

    private static double? Mean(IEnumerable<double?> values)
    {
        var list = values.OfType<double>().ToList();
        return list.Count > 0 ? list.Average() : null;
    }

    private static double? Round(double? v) => v is { } x ? Math.Round(x, 1) : null;
}
