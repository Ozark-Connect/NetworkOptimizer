using System.Globalization;
using System.Text.RegularExpressions;
using NetworkOptimizer.Core;
using NetworkOptimizer.Monitoring.Models;

namespace NetworkOptimizer.Web.Services.CableModemProviders.Uci;

/// <summary>
/// Maps a decoded UCI inform into the shared <see cref="CableModemStats"/> model, following the
/// conventions the other providers set: OFDM rows carry <c>Modulation = "OFDM"</c>, OFDMA rows carry
/// <c>ChannelType = "OFDMA"</c>. OFDM rows carry their codeword counters, which ISP Health judges
/// apart from SC-QAM.
/// </summary>
[VendorSpecific("UniFi", "UCI inform payload to CableModemStats")]
public static partial class UciStatsMapper
{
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
                Frequency = CmValues.ParseFrequencyHz(row.Frequency),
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
                Frequency = CmValues.ParseFrequencyHz(row.Frequency),
                Power = row.Power,
                Snr = ReportedSnr(row.Snr),
                Correctables = row.Correctable,
                Uncorrectables = row.Uncorrectable,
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
                Frequency = CmValues.ParseFrequencyHz(row.Frequency),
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
                Frequency = CmValues.ParseFrequencyHz(row.Frequency),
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
        var noFrequency = CmValues.ParseFrequencyHz(row.Frequency) == 0;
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

        var stamps = new List<CmEventLog.WallClock?>();
        foreach (var rawLine in log.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            var entry = new CmEvent { Raw = line, Text = line };
            CmEventLog.WallClock? stamp = null;
            var level = LevelRx().Match(line);
            if (level.Success)
            {
                entry.Level = level.Groups[1].Value.Trim();
                entry.Text = line[(level.Index + level.Length)..].Trim();
                stamp = ParseStamp(line[..level.Index].Trim().TrimEnd(':').TrimEnd());
            }
            entry.Kind = CmEventLog.Classify(entry.Text);
            events.Add(entry);
            stamps.Add(stamp);
        }

        // A stamp with a year comes from older firmware, read as UTC; the zone switch is seen only
        // on the no-year format.
        CmEventLog.AssignTimes(events, CmEventLog.Resolve(stamps, capturedAt, deviceZone));
        return events;
    }

    private static CmEventLog.WallClock? ParseStamp(string text)
    {
        if (text.Length == 0 || text.Contains("Not Established", StringComparison.OrdinalIgnoreCase))
            return null;

        var noYear = MonthDayTimeRx().Match(text);
        if (noYear.Success)
        {
            return new CmEventLog.WallClock(null,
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
        return new CmEventLog.WallClock(time.Year, time.Month, time.Day, time.TimeOfDay, Utc: true);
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


    [GeneratedRegex(@"\[(Emergency|Alert|Critical|Error|Warning|Notice|Information|Informational|Debug)\]", RegexOptions.IgnoreCase)]
    private static partial Regex LevelRx();
}
