using System.Globalization;
using System.Text.RegularExpressions;
using NetworkOptimizer.Core;
using NetworkOptimizer.Monitoring.Models;

namespace NetworkOptimizer.Web.Services.CableModemProviders.Uci;

/// <summary>
/// Maps a decoded UCI inform into the shared <see cref="CableModemStats"/> model, following the
/// conventions the other providers set: OFDM rows carry <c>Modulation = "OFDM"</c> and leave
/// their codeword counters out of the aggregates (they run to billions), OFDMA rows carry
/// <c>ChannelType = "OFDMA"</c>.
/// </summary>
[VendorSpecific("UniFi", "UCI inform payload to CableModemStats")]
public static partial class UciStatsMapper
{
    /// <summary>Anything logged before this is a pre-clock-sync stamp, not a real time.</summary>
    internal static readonly DateTime EarliestPlausible = new(2015, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Maps one decoded inform.</summary>
    /// <param name="payload">The decoded inform.</param>
    /// <param name="name">The cable modem config's name.</param>
    /// <param name="mac">The UCI's MAC.</param>
    /// <param name="capturedAt">When the inform was captured (UTC).</param>
    /// <param name="deviceZone">The site's time zone, which the UCI uses for its event log once set up; null reads the log as UTC.</param>
    public static CableModemStats Map(UciInformPayload payload, string name, string mac, DateTime capturedAt, TimeZoneInfo? deviceZone = null)
    {
        var stats = new CableModemStats
        {
            Timestamp = capturedAt,
            DeviceHost = mac,
            DeviceName = name,
            DeviceModel = string.IsNullOrWhiteSpace(payload.Model) ? "UCI" : payload.Model!,
            FirmwareVersion = string.IsNullOrWhiteSpace(payload.Version) ? null : payload.Version,
            UptimeSeconds = payload.Uptime > 0 ? payload.Uptime : null,
        };

        foreach (var row in Channels(payload.DsTable))
        {
            stats.DownstreamChannels.Add(new DsChannel
            {
                ChannelId = row.ChannelId ?? 0,
                LockStatus = LockStatus(row.State),
                Modulation = row.Modulation?.Trim() ?? "",
                Frequency = ParseFrequencyHz(row.Frequency),
                Power = row.Power,
                Snr = ReportedSnr(row.Snr),
                Correctables = row.Correctable,
                Uncorrectables = row.Uncorrectable,
                ReportedSpeedMbps = row.Speed,
            });
        }

        foreach (var row in Channels(payload.OfdmTable))
        {
            stats.DownstreamChannels.Add(new DsChannel
            {
                ChannelId = row.ChannelId ?? 0,
                LockStatus = LockStatus(row.State),
                Modulation = "OFDM",
                Frequency = ParseFrequencyHz(row.Frequency),
                Power = row.Power,
                Snr = ReportedSnr(row.Snr),
                ReportedSpeedMbps = row.Speed,
            });
        }

        foreach (var row in Channels(payload.UsTable))
        {
            stats.UpstreamChannels.Add(new UsChannel
            {
                ChannelId = row.ChannelId ?? 0,
                LockStatus = LockStatus(row.State),
                ChannelType = "SC-QAM",
                Modulation = string.IsNullOrWhiteSpace(row.Modulation) ? null : row.Modulation.Trim(),
                Frequency = ParseFrequencyHz(row.Frequency),
                Power = row.Power,
                ReportedSpeedMbps = row.Speed,
            });
        }

        foreach (var row in Channels(payload.OfdmaTable))
        {
            stats.UpstreamChannels.Add(new UsChannel
            {
                ChannelId = row.ChannelId ?? 0,
                LockStatus = LockStatus(row.State),
                ChannelType = "OFDMA",
                Modulation = string.IsNullOrWhiteSpace(row.Modulation) ? null : row.Modulation.Trim(),
                Frequency = ParseFrequencyHz(row.Frequency),
                Power = row.Power,
                ReportedSpeedMbps = row.Speed,
            });
        }

        if (payload.StateTable is { } state)
            stats.DocsisState = new CmDocsisState(state.Mode, state.State, state.ReinitReason);

        stats.Events = ParseEventLog(payload.EventLog, capturedAt, deviceZone);
        return stats;
    }

    /// <summary>
    /// A table's rows minus placeholder slots. The UCI reports an unused slot as Locked with zero
    /// frequency, power, and SNR, which would drag the averages toward 0: a row with all three at
    /// zero is dropped. An unused slot can also read Not Locked with filler values (0 MHz at
    /// -60 dBmV, or 10 MHz at 0 dBmV): a Not Locked row with no frequency or no power is dropped too.
    /// </summary>
    private static IEnumerable<UciChannelRow> Channels(List<UciChannelRow>? rows) =>
        (rows ?? []).Where(r => !IsPlaceholder(r));

    private static bool IsPlaceholder(UciChannelRow row)
    {
        var noFrequency = ParseFrequencyHz(row.Frequency) == 0;
        var noPower = (row.Power ?? 0) == 0;
        if (noFrequency && noPower && (row.Snr ?? 0) == 0) return true;
        var locked = string.Equals(row.State?.Trim(), "Locked", StringComparison.OrdinalIgnoreCase);
        return !locked && (noFrequency || noPower);
    }

    /// <summary>
    /// SNR in dB, or null when the row does not report one. SC-QAM rows report it negative (the
    /// magnitude is the value); an OFDM row can send 0 for "not reported", and no channel carries
    /// traffic at 0 dB, so 0 stays out of the SNR average.
    /// </summary>
    private static double? ReportedSnr(double? snr) =>
        snr is { } value && value != 0 ? Math.Abs(value) : null;

    /// <summary>"Locked" stays "Locked" (the aggregates match on it); anything else passes through.</summary>
    private static string LockStatus(string? state) =>
        string.IsNullOrWhiteSpace(state) ? "" : state.Trim();

    /// <summary>
    /// Frequency text to Hz. The UCI reports MHz; a bare value above 100,000 is already Hz. A unit
    /// suffix ("567 MHz", "36.2 GHz") is honored. Unreadable = 0, which the UI shows as blank.
    /// </summary>
    public static long ParseFrequencyHz(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        // The UCI pads values to a fixed width (" 623.6").
        text = text.Trim();
        var match = LeadingNumberRx().Match(text);
        if (!match.Success || !double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            return 0;
        var unit = text[(match.Index + match.Length)..].Trim().ToLowerInvariant();
        var hz = unit switch
        {
            var u when u.StartsWith("ghz") => value * 1e9,
            var u when u.StartsWith("mhz") => value * 1e6,
            var u when u.StartsWith("khz") => value * 1e3,
            var u when u.StartsWith("hz") => value,
            _ => value > 100_000 ? value : value * 1e6,
        };
        return (long)Math.Round(hz);
    }

    /// <summary>
    /// Splits the event log (oldest line first) into entries. A line reads
    /// "&lt;time&gt; [&lt;Level&gt;] &lt;text&gt;". The time is "Time Not Established" before the modem has
    /// synced its clock, and on current firmware "MM-dd HH:mm:ss :" with no year and no zone.
    /// </summary>
    /// <param name="log">The <c>ev_log_docsis</c> text.</param>
    /// <param name="capturedAt">When the inform was captured (UTC); a stamp with no year takes the year that puts it at or before this.</param>
    /// <param name="deviceZone">The site's time zone; null reads every stamp as UTC.</param>
    public static List<CmEvent> ParseEventLog(string? log, DateTime capturedAt, TimeZoneInfo? deviceZone = null)
    {
        var events = new List<CmEvent>();
        if (string.IsNullOrWhiteSpace(log)) return events;

        var stamps = new List<LogStamp?>();
        foreach (var rawLine in log.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            var entry = new CmEvent { Raw = line, Text = line };
            LogStamp? stamp = null;
            var level = LevelRx().Match(line);
            if (level.Success)
            {
                entry.Level = level.Groups[1].Value.Trim();
                entry.Text = line[(level.Index + level.Length)..].Trim();
                stamp = ParseStamp(line[..level.Index].Trim().TrimEnd(':').TrimEnd());
            }
            entry.Kind = Classify(entry.Text);
            events.Add(entry);
            stamps.Add(stamp);
        }

        var times = ResolveTimes(stamps, capturedAt.ToUniversalTime(), deviceZone);
        var oldestFirst = IsMostlyAscending(times);
        DateTime? newest = null;
        for (var i = 0; i < events.Count; i++)
        {
            // In a log written oldest first, a stamp well behind one before it was logged before the
            // clock synced (it reads as a date months back): no trustworthy time.
            if (times[i] is not { } at || at < EarliestPlausible
                || (oldestFirst && newest is { } n && at < n - OutOfOrderTolerance))
                continue;
            events[i].Time = at;
            if (newest == null || at > newest) newest = at;
        }
        return events;
    }

    /// <summary>True when more neighboring timed lines step forward than back.</summary>
    private static bool IsMostlyAscending(DateTime?[] times)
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
    /// Slack before an earlier stamp counts as out of order: covers the hour a DST fall-back
    /// repeats, never the months a pre-sync stamp sits behind.
    /// </summary>
    private static readonly TimeSpan OutOfOrderTolerance = TimeSpan.FromHours(2);

    /// <summary>A stamp later than the capture by more than this reads as the future.</summary>
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    /// <summary>A wall-clock log stamp. <see cref="Year"/> is null when the line carries none.</summary>
    private readonly record struct LogStamp(int? Year, int Month, int Day, TimeSpan TimeOfDay);

    /// <summary>
    /// Stamps to UTC instants. The UCI writes the log on its own clock: UTC for the first minutes
    /// after a boot, the site's zone once set up, with no marker either way. The site's zone is used
    /// unless it puts any stamp in the future, which only a UTC-written log does west of UTC.
    /// </summary>
    private static DateTime?[] ResolveTimes(List<LogStamp?> stamps, DateTime capturedAt, TimeZoneInfo? deviceZone)
    {
        var utc = stamps.Select(s => Resolve(s, capturedAt, TimeZoneInfo.Utc)).ToArray();
        if (deviceZone == null || deviceZone == TimeZoneInfo.Utc || stamps.All(s => s == null))
            return utc;

        var local = stamps.Select(s => Resolve(s, capturedAt, deviceZone)).ToArray();
        var limit = capturedAt + FutureTolerance;
        var localFuture = local.Count(t => t > limit);
        if (localFuture == 0) return local;
        return utc.Count(t => t > limit) < localFuture ? utc : local;
    }

    private static DateTime? Resolve(LogStamp? stamp, DateTime capturedAt, TimeZoneInfo zone)
    {
        if (stamp is not { } s) return null;
        // A stamp with a year comes from older firmware, read as UTC; the zone switch is seen only
        // on the no-year format.
        if (s.Year is { } year)
            return ToUtc(year, s, TimeZoneInfo.Utc);

        // No year: the latest year that does not put the stamp more than a day past the capture.
        // The day of slack is wider than any zone offset, so a wrong-zone reading still lands in
        // the capture's year and shows up as the future.
        var limit = capturedAt.AddDays(1);
        for (var y = capturedAt.Year + 1; y >= capturedAt.Year - 1; y--)
        {
            if (ToUtc(y, s, zone) is { } at && at <= limit)
                return at;
        }
        return null;
    }

    private static DateTime? ToUtc(int year, LogStamp s, TimeZoneInfo zone)
    {
        if (year < 1 || year > 9999 || s.Month is < 1 or > 12 || s.Day < 1 || s.Day > DateTime.DaysInMonth(year, s.Month))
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
    /// Recognises the DOCSIS events worth an alert. The log carries no event IDs, so this goes
    /// by the standard CableLabs message text. T3/T4 come first: a ranging message can name them.
    /// </summary>
    public static string? Classify(string text)
    {
        if (T3Rx().IsMatch(text)) return CmEventKinds.T3Timeout;
        if (T4Rx().IsMatch(text)) return CmEventKinds.T4Timeout;
        if (text.Contains("Ranging Request Retries exhausted", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Unicast Ranging Received Abort Response", StringComparison.OrdinalIgnoreCase))
            return CmEventKinds.RangingFailure;
        return null;
    }

    private static LogStamp? ParseStamp(string text)
    {
        if (text.Length == 0 || text.Contains("Not Established", StringComparison.OrdinalIgnoreCase))
            return null;

        var noYear = MonthDayTimeRx().Match(text);
        if (noYear.Success)
        {
            return new LogStamp(null,
                int.Parse(noYear.Groups[1].Value, CultureInfo.InvariantCulture),
                int.Parse(noYear.Groups[2].Value, CultureInfo.InvariantCulture),
                new TimeSpan(
                    int.Parse(noYear.Groups[3].Value, CultureInfo.InvariantCulture),
                    int.Parse(noYear.Groups[4].Value, CultureInfo.InvariantCulture),
                    int.Parse(noYear.Groups[5].Value, CultureInfo.InvariantCulture)));
        }

        // The weekday adds nothing the date does not say, and a mismatched one fails the whole parse.
        text = LeadingWeekdayRx().Replace(text, "");
        // Parsed as UTC only to keep the wall clock unchanged: the zone is decided per log.
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces,
                out var time)
            && !DateTime.TryParseExact(text, EventTimeFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces,
                out time))
            return null;
        return new LogStamp(time.Year, time.Month, time.Day, time.TimeOfDay);
    }

    private static readonly string[] EventTimeFormats =
    [
        "MMM d HH:mm:ss yyyy",
        "MMM dd HH:mm:ss yyyy",
        "MM/dd/yyyy HH:mm:ss",
        "yyyy-MM-dd HH:mm:ss",
    ];

    [GeneratedRegex(@"^(\d{1,2})-(\d{1,2})\s+(\d{1,2}):(\d{2}):(\d{2})$")]
    private static partial Regex MonthDayTimeRx();

    [GeneratedRegex(@"^(Mon|Tue|Wed|Thu|Fri|Sat|Sun)[a-z]*,?\s+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingWeekdayRx();

    [GeneratedRegex(@"^[-+]?\d+(\.\d+)?")]
    private static partial Regex LeadingNumberRx();

    [GeneratedRegex(@"\[(Emergency|Alert|Critical|Error|Warning|Notice|Information|Informational|Debug)\]", RegexOptions.IgnoreCase)]
    private static partial Regex LevelRx();

    [GeneratedRegex(@"\bT3\s*time[- ]?out", RegexOptions.IgnoreCase)]
    private static partial Regex T3Rx();

    [GeneratedRegex(@"\bT4\s*time[- ]?out", RegexOptions.IgnoreCase)]
    private static partial Regex T4Rx();
}
