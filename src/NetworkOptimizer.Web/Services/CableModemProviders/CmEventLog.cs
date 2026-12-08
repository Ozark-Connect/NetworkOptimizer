using System.Globalization;
using System.Text.RegularExpressions;
using NetworkOptimizer.Monitoring.Models;

namespace NetworkOptimizer.Web.Services.CableModemProviders;

/// <summary>
/// DOCSIS event log handling shared by every provider that reads one: level names, the CableLabs
/// message trailer, the events worth an alert, and turning modem wall-clock stamps into UTC.
/// </summary>
internal static partial class CmEventLog
{
    /// <summary>Anything logged before this is a pre-clock-sync stamp, not a real time.</summary>
    internal static readonly DateTime EarliestPlausible = new(2015, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Slack before an earlier stamp counts as out of order: covers the hour a DST fall-back
    /// repeats, never the months a pre-sync stamp sits behind.
    /// </summary>
    private static readonly TimeSpan OutOfOrderTolerance = TimeSpan.FromHours(2);

    /// <summary>A stamp later than the capture by more than this reads as the future.</summary>
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    /// <summary>The DOCSIS priority number (1-8) as the name modem web UIs show; "" for anything else.</summary>
    internal static string PriorityName(int priority) => priority switch
    {
        1 => "Emergency",
        2 => "Alert",
        3 => "Critical",
        4 => "Error",
        5 => "Warning",
        6 => "Notice",
        7 => "Information",
        8 => "Debug",
        _ => "",
    };

    /// <summary>The message without its ";CM-MAC=...;CMTS-MAC=...;CM-QOS=...;CM-VER=...;" trailer.</summary>
    internal static string StripTrailer(string text) =>
        TrailerRx().Replace(text, "").Trim().TrimEnd(';').Trim();

    /// <summary>
    /// Recognizes the DOCSIS events worth an alert. Logs rarely carry event IDs, so this goes by
    /// the standard CableLabs message text. T3/T4 come first: a ranging message can name them.
    /// </summary>
    public static string? Classify(string text)
    {
        if (T3Rx().IsMatch(text)) return CmEventKinds.T3Timeout;
        if (T4Rx().IsMatch(text)) return CmEventKinds.T4Timeout;
        if (text.Contains("Ranging Request Retries exhausted", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Unicast Ranging Received Abort Response", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Unicast Maintenance Ranging attempted - No response - Retries exhausted", StringComparison.OrdinalIgnoreCase))
            return CmEventKinds.RangingFailure;
        return null;
    }

    /// <summary>
    /// A log stamp as the modem wrote it, on its own clock. <see cref="Year"/> is null when the line
    /// carries none; <see cref="Utc"/> marks a stamp known to be UTC rather than wall-clock time.
    /// </summary>
    internal readonly record struct WallClock(int? Year, int Month, int Day, TimeSpan TimeOfDay, bool Utc = false);

    /// <summary>
    /// Stamps to UTC instants. Modems write the log on their own clock, set from the network with
    /// no zone marker: the site's zone is used unless it puts any stamp in the future, which only a
    /// UTC-written log does west of UTC. A null zone reads every stamp as UTC.
    /// </summary>
    internal static DateTime?[] Resolve(IReadOnlyList<WallClock?> stamps, DateTime capturedAt, TimeZoneInfo? zone)
    {
        capturedAt = capturedAt.ToUniversalTime();
        var utc = stamps.Select(s => Resolve(s, capturedAt, TimeZoneInfo.Utc)).ToArray();
        if (zone == null || zone == TimeZoneInfo.Utc || stamps.All(s => s == null))
            return utc;

        var local = stamps.Select(s => Resolve(s, capturedAt, zone)).ToArray();
        var limit = capturedAt + FutureTolerance;
        var localFuture = local.Count(t => t > limit);
        if (localFuture == 0) return local;
        return utc.Count(t => t > limit) < localFuture ? utc : local;
    }

    /// <summary>True when more neighboring timed entries step forward than back.</summary>
    internal static bool IsMostlyAscending(IReadOnlyList<DateTime?> times)
    {
        var timed = times.Where(t => t.HasValue).Select(t => t!.Value).ToList();
        int up = 0, down = 0;
        for (var i = 1; i < timed.Count; i++)
        {
            if (timed[i] > timed[i - 1]) up++;
            else if (timed[i] < timed[i - 1]) down++;
        }
        return up >= down;
    }

    /// <summary>
    /// Sets each entry's <see cref="CmEvent.Time"/> from its resolved stamp, leaving out stamps no
    /// alert should trust: anything before <see cref="EarliestPlausible"/>, and in a log written
    /// oldest first, a stamp well behind one before it (logged before the clock synced).
    /// </summary>
    internal static void AssignTimes(IReadOnlyList<CmEvent> events, IReadOnlyList<DateTime?> times)
    {
        var oldestFirst = IsMostlyAscending(times);
        DateTime? newest = null;
        for (var i = 0; i < events.Count; i++)
        {
            if (times[i] is not { } at || at < EarliestPlausible
                || (oldestFirst && newest is { } n && at < n - OutOfOrderTolerance))
                continue;
            events[i].Time = at;
            if (newest == null || at > newest) newest = at;
        }
    }

    /// <summary>
    /// Entries and their times oldest first, the order <see cref="CableModemStats.Events"/> carries.
    /// A log the modem lists newest first is reversed; ties and untimed entries keep their places.
    /// </summary>
    internal static (List<CmEvent> Events, DateTime?[] Times) OldestFirst(List<CmEvent> events, DateTime?[] times)
    {
        if (IsMostlyAscending(times))
            return (events, times);
        var reversedEvents = Enumerable.Reverse(events).ToList();
        var reversedTimes = times.Reverse().ToArray();
        return (reversedEvents, reversedTimes);
    }

    private static DateTime? Resolve(WallClock? stamp, DateTime capturedAt, TimeZoneInfo zone)
    {
        if (stamp is not { } s) return null;
        if (s.Utc)
            return s.Year is { } utcYear ? ToUtc(utcYear, s, TimeZoneInfo.Utc) : InferYear(s, capturedAt, TimeZoneInfo.Utc);
        if (s.Year is { } year)
            return ToUtc(year, s, zone);
        return InferYear(s, capturedAt, zone);
    }

    // No year: the latest year that does not put the stamp more than a day past the capture. The
    // day of slack is wider than any zone offset, so a wrong-zone reading still lands in the
    // capture's year and shows up as the future.
    private static DateTime? InferYear(WallClock s, DateTime capturedAt, TimeZoneInfo zone)
    {
        var limit = capturedAt.AddDays(1);
        for (var y = capturedAt.Year + 1; y >= capturedAt.Year - 1; y--)
        {
            if (ToUtc(y, s, zone) is { } at && at <= limit)
                return at;
        }
        return null;
    }

    private static DateTime? ToUtc(int year, WallClock s, TimeZoneInfo zone)
    {
        if (year < 1 || year > 9999 || s.Month is < 1 or > 12 || s.Day < 1 || s.Day > DateTime.DaysInMonth(year, s.Month)
            || s.TimeOfDay < TimeSpan.Zero || s.TimeOfDay >= TimeSpan.FromDays(1))
            return null;
        var wall = new DateTime(year, s.Month, s.Day, 0, 0, 0, DateTimeKind.Unspecified) + s.TimeOfDay;
        if (zone == TimeZoneInfo.Utc)
            return DateTime.SpecifyKind(wall, DateTimeKind.Utc);
        // A stamp in the hour a DST spring-forward skips cannot be converted; it is an hour later.
        if (zone.IsInvalidTime(wall))
            wall = wall.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(wall, zone);
    }

    /// <summary>
    /// A C ctime() stamp ("Fri Nov 27 23:47:28 2026", "Thu Nov  5 06:21:14 2026"), trailing newline
    /// and extra spaces allowed. Null for anything else.
    /// </summary>
    internal static WallClock? ParseCtime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = CtimeRx().Match(text.Trim());
        if (!match.Success) return null;
        var month = Array.IndexOf(Months, match.Groups[1].Value.ToLowerInvariant()) + 1;
        if (month == 0) return null;
        return new WallClock(
            int.Parse(match.Groups[6].Value, CultureInfo.InvariantCulture),
            month,
            int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
            new TimeSpan(
                int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[5].Value, CultureInfo.InvariantCulture)));
    }

    private static readonly string[] Months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];

    [GeneratedRegex(@"^(?:[A-Za-z]{3}\s+)?([A-Za-z]{3})\s+(\d{1,2})\s+(\d{1,2}):(\d{2}):(\d{2})\s+(\d{4})$")]
    private static partial Regex CtimeRx();

    [GeneratedRegex(@";?\s*CM-MAC=.*$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TrailerRx();

    [GeneratedRegex(@"\bT3\s*time[- ]?out", RegexOptions.IgnoreCase)]
    private static partial Regex T3Rx();

    [GeneratedRegex(@"\bT4\s*time[- ]?out", RegexOptions.IgnoreCase)]
    private static partial Regex T4Rx();
}
