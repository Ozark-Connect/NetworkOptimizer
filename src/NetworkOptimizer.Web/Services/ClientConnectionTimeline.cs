using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// A client's connection events turned into the stretches it spent on each AP, for Client
/// Performance's Connection History: a bar per stretch, and a gap where the client was offline.
/// </summary>
public static class ClientConnectionTimeline
{
    /// <summary>One stretch on one AP (or switch / gateway for a wired client), on one band.</summary>
    /// <param name="Ap">The AP the client was on.</param>
    /// <param name="Band">UniFi's radio code (ng, na, 6e), or null for wired or unknown.</param>
    /// <param name="Start">When the stretch began, or the range start when it was already open.</param>
    /// <param name="End">When it ended, or the range end when it is still open.</param>
    /// <param name="Signal">The signal as the stretch began (dBm), when known.</param>
    /// <param name="EndSignal">The signal as it ended in a roam (dBm), when known.</param>
    /// <param name="EndedBy">How it ended: Roamed, Disconnected, or null when still open or ended by a band change.</param>
    /// <param name="ApMac">The AP's MAC, when the event named it.</param>
    /// <param name="BandChangedTo">The band the client moved to on the same AP, when that ended the stretch.</param>
    /// <param name="AvgTxKbps">The AP's average TX PHY rate to a Wi-Fi client over the stretch, when read.</param>
    /// <param name="AvgRxKbps">The AP's average RX PHY rate from it.</param>
    /// <param name="LinkMbps">A wired client's negotiated link speed, when known.</param>
    /// <param name="LinkChangedTo">The speed the link changed to, when that ended the stretch.</param>
    /// <param name="FromReadings">Drawn from readings, from before the console's events: its ends are only as close as they are.</param>
    public sealed record Segment(
        string Ap, string? Band, DateTime Start, DateTime End,
        int? Signal, int? EndSignal, ClientConnectionEventType? EndedBy,
        string? ApMac = null, string? BandChangedTo = null,
        long? AvgTxKbps = null, long? AvgRxKbps = null, int? LinkMbps = null, int? LinkChangedTo = null,
        bool FromReadings = false)
    {
        /// <summary>Whether the stretch runs to the end of the range, with nothing that ended it.</summary>
        public bool IsOpen => EndedBy == null && BandChangedTo == null && LinkChangedTo == null && !FromReadings;
    }

    /// <summary>
    /// A reading of the band a client was on: at <paramref name="At"/> (UTC), on the AP <paramref name="ApMac"/>.
    /// A PHY rate is the average over the <paramref name="Minutes"/> from <paramref name="At"/>, which weigh it.
    /// </summary>
    public sealed record BandSample(
        DateTime At, string? ApMac, string Band, long? TxKbps = null, long? RxKbps = null, int Minutes = 5,
        string? ApName = null);

    /// <summary>A stay of a wired client on one switch port, from <paramref name="From"/> until the next one.</summary>
    public sealed record PortStay(DateTime From, string SwitchMac, int Port, string? SwitchName = null);

    /// <summary>What Monitoring knows of a wired client's ports: its stays, its link speed, and the devices its traffic only passes through.</summary>
    public sealed record WiredHistory(IReadOnlyList<PortStay> Stays, IReadOnlyList<LinkStep> Links, IReadOnlySet<string> PassThrough)
    {
        public static readonly WiredHistory None = new([], [], new HashSet<string>());
    }

    /// <summary>
    /// A wired client's link speed from <paramref name="At"/> on. <paramref name="OtherPort"/> marks the first
    /// speed on a port it moved to, which is a new link and not a change of speed.
    /// </summary>
    public sealed record LinkStep(DateTime At, string SwitchMac, int Mbps, bool OtherPort);

    // The console reads a port about once a minute, so a new link's speed arrives up to this long after it.
    private static readonly TimeSpan LinkReadingLag = TimeSpan.FromMinutes(2);

    /// <summary>The stretches, and what the range adds up to.</summary>
    public sealed record Result(
        IReadOnlyList<Segment> Segments, int Disconnects, int Roams, TimeSpan? LongestOffline);

    /// <summary>
    /// Builds the stretches from <paramref name="events"/> (any order) within
    /// [<paramref name="rangeStart"/>, <paramref name="rangeEnd"/>], all UTC. A stretch already open
    /// when the range starts begins there; one still open when it ends runs to the end, unless
    /// <paramref name="connectedNow"/> is false (its disconnect fell outside what the console kept).
    /// An event before the range only says where the client was when it started.
    /// <paramref name="bands"/> splits a stretch where the client changed band on the same AP, which
    /// the console logs no event for.
    /// </summary>
    public static Result Build(
        IEnumerable<ClientConnectionEvent> events, DateTime rangeStart, DateTime rangeEnd, bool connectedNow,
        IEnumerable<BandSample>? bands = null)
    {
        var segments = new List<Segment>();
        var offline = new List<TimeSpan>();
        var readings = (bands ?? Enumerable.Empty<BandSample>()).OrderBy(b => b.At).ToList();
        int disconnects = 0, roams = 0;

        string? ap = null, apMac = null, band = null;
        DateTime start = default;
        int? signal = null;
        // A stretch opened at the range start takes its band from the event that ends it, which
        // holds only at that end.
        var bandAtEnd = false;
        DateTime? offlineSince = null;
        var first = true;

        void Add(DateTime end, int? endSignal, ClientConnectionEventType? endedBy) =>
            segments.AddRange(SplitByBand(
                new Segment(ap!, band, start, end, signal, endSignal, endedBy, apMac), bandAtEnd, readings));

        void Close(DateTime at, int? endSignal, ClientConnectionEventType endedBy)
        {
            if (ap != null && at > start) Add(at, endSignal, endedBy);
            ap = null;
        }

        void Open(string? name, string? mac, string? radio, DateTime at, int? sig, bool fromRangeStart) =>
            (ap, apMac, band, start, signal, bandAtEnd) = (name ?? "Unknown", mac, radio, at, sig, fromRangeStart);

        foreach (var e in events.OrderBy(e => e.Timestamp))
        {
            var at = e.Timestamp.UtcDateTime;
            if (at > rangeEnd || e.Type == ClientConnectionEventType.LinkSpeedChanged) continue;
            if (at < rangeStart)
            {
                if (e.Type == ClientConnectionEventType.Unknown) continue;
                if (e.Type == ClientConnectionEventType.Disconnected) ap = null;
                else Open(e.ToApName ?? e.ApName, e.ToApMac ?? e.ApMac, e.RadioBand, rangeStart, null, false);
                first = false;
                continue;
            }
            switch (e.Type)
            {
                case ClientConnectionEventType.Connected:
                    if (offlineSince is { } since) offline.Add(at - since);
                    offlineSince = null;
                    Close(at, null, ClientConnectionEventType.Disconnected);
                    Open(e.ApName, e.ApMac, e.RadioBand, at, e.Signal, false);
                    break;

                case ClientConnectionEventType.Roamed:
                    roams++;
                    // The first event a roam: the client was already on the AP it roamed from.
                    if (first) Open(e.FromApName, e.FromApMac, e.PreviousRadioBand, rangeStart, null, true);
                    Close(at, e.PreviousSignal, ClientConnectionEventType.Roamed);
                    Open(e.ToApName ?? e.ApName, e.ToApMac ?? e.ApMac, e.RadioBand, at, e.Signal, false);
                    break;

                case ClientConnectionEventType.Disconnected:
                    disconnects++;
                    if (first) Open(e.ApName, e.ApMac, e.RadioBand, rangeStart, null, true);
                    Close(at, e.Signal, ClientConnectionEventType.Disconnected);
                    offlineSince = at;
                    break;

                default:
                    continue;
            }
            first = false;
        }

        if (ap != null && connectedNow && rangeEnd > start) Add(rangeEnd, null, null);
        // Offline to the end of the range only when it really still is.
        if (offlineSince is { } stillOffline && !connectedNow) offline.Add(rangeEnd - stillOffline);

        return new Result(segments, disconnects, roams, offline.Count > 0 ? offline.Max() : null);
    }

    /// <summary>
    /// The stays on switch ports behind <paramref name="placements"/> (any order): where two ports held the
    /// client in one window, the one with more rows. The first stay reaches back to the range start. A later
    /// one starts at the connect nearest its window, because a window is far coarser than the move.
    /// </summary>
    public static IReadOnlyList<PortStay> PortStays(
        IEnumerable<(DateTime WindowStart, string SwitchMac, int Port, long Rows)> placements, DateTime rangeStart,
        TimeSpan window, IEnumerable<(DateTime At, string? SwitchMac)> connects)
    {
        var stays = new List<PortStay>();
        var moves = connects.ToList();
        foreach (var group in placements.GroupBy(p => p.WindowStart).OrderBy(g => g.Key))
        {
            var at = group.MaxBy(p => p.Rows);
            if (stays.Count > 0 && stays[^1].Port == at.Port && SameAp(stays[^1].SwitchMac, at.SwitchMac)) continue;
            var from = stays.Count == 0 ? rangeStart : group.Key;
            if (stays.Count > 0)
            {
                var near = moves.Where(c => SameAp(c.SwitchMac, at.SwitchMac)).Select(c => c.At)
                    .Where(c => (c - group.Key).Duration() <= window && c > stays[^1].From).ToList();
                if (near.Count > 0) from = near.MinBy(c => (c - group.Key).Duration());
            }
            stays.Add(new PortStay(from, at.SwitchMac, at.Port));
        }
        return stays;
    }

    // Longest the console takes to list a client again when it moves it between its switch and a device upstream.
    private static readonly TimeSpan HandOff = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A wired client's events without the console's moves to a device its traffic only passes through. The
    /// console can list a client on the gateway port its switch hangs from, then back on the switch, many
    /// times a day; the client never moved. Such an event is put on the client's own switch, and a disconnect
    /// and connect that were only the move are left out. A client that really left still shows as gone.
    /// </summary>
    public static List<ClientConnectionEvent> WithoutPassThrough(IEnumerable<ClientConnectionEvent> events, WiredHistory wired)
    {
        var ordered = events.OrderBy(e => e.Timestamp).ToList();
        if (wired.PassThrough.Count == 0 || wired.Stays.Count == 0) return ordered;

        bool Passes(ClientConnectionEvent e) => e.ApMac != null && wired.PassThrough.Contains(e.ApMac.ToLowerInvariant());
        var kept = new List<ClientConnectionEvent>();
        ClientConnectionEvent? leaving = null, last = null;
        foreach (var e in ordered)
        {
            if (e.Type is not (ClientConnectionEventType.Connected or ClientConnectionEventType.Disconnected))
            {
                kept.Add(e);
                continue;
            }
            // Either side of the pair on the upstream device makes it the console's move, not the client's.
            var moved = last != null && (Passes(last) || Passes(e));
            if (e.Type == ClientConnectionEventType.Connected)
            {
                var online = last?.Type == ClientConnectionEventType.Connected;
                var handedOver = leaving != null && e.Timestamp - leaving.Timestamp <= HandOff;
                if (moved && (online || handedOver)) leaving = null;
                else
                {
                    Flush();
                    kept.Add(AtHome(e));
                }
            }
            else
            {
                // Dropped from the device it had already been moved off.
                if (last?.Type == ClientConnectionEventType.Connected && Passes(last) != Passes(e)) continue;
                if (moved && leaving != null) continue;
                Flush();
                leaving = e;
            }
            last = e;
        }
        Flush();
        return kept;

        void Flush()
        {
            if (leaving != null) kept.Add(AtHome(leaving));
            leaving = null;
        }

        ClientConnectionEvent AtHome(ClientConnectionEvent e)
        {
            if (!Passes(e)) return e;
            var home = wired.Stays.LastOrDefault(s => s.From <= e.Timestamp.UtcDateTime) ?? wired.Stays[0];
            return new ClientConnectionEvent
            {
                Id = e.Id, Key = e.Key, Type = e.Type, Timestamp = e.Timestamp, ClientMac = e.ClientMac, ClientName = e.ClientName,
                IpAddress = e.IpAddress, Duration = e.Duration, ApMac = home.SwitchMac,
                ApName = ordered.LastOrDefault(o => SameAp(o.ApMac ?? "", home.SwitchMac) && o.ApName != null)?.ApName ?? home.SwitchName,
            };
        }
    }

    /// <summary>
    /// The client's link speed over its <paramref name="stays"/>, from each port's own steps (oldest first).
    /// A port's speed counts only while the client was on it.
    /// </summary>
    public static IReadOnlyList<LinkStep> LinkSteps(
        IReadOnlyList<PortStay> stays, Func<PortStay, IReadOnlyList<(DateTime At, int Mbps)>> speedsOf)
    {
        var steps = new List<LinkStep>();
        for (var i = 0; i < stays.Count; i++)
        {
            var stay = stays[i];
            var until = i + 1 < stays.Count ? stays[i + 1].From : DateTime.MaxValue;
            var speeds = speedsOf(stay);
            var first = true;
            if (speeds.LastOrDefault(s => s.At <= stay.From) is { Mbps: > 0 } held)
            {
                steps.Add(new LinkStep(stay.From, stay.SwitchMac, held.Mbps, OtherPort: i > 0));
                first = false;
            }
            foreach (var s in speeds.Where(s => s.At > stay.From && s.At < until))
            {
                steps.Add(new LinkStep(s.At, stay.SwitchMac, s.Mbps, OtherPort: first && i > 0));
                first = false;
            }
        }
        return steps;
    }

    /// <summary>A link speed change as an event for the list, one per step to another speed on the same port.</summary>
    public static IEnumerable<ClientConnectionEvent> LinkSpeedEvents(
        IReadOnlyList<LinkStep> steps, Func<string, string?> switchName)
    {
        for (var i = 1; i < steps.Count; i++)
        {
            if (steps[i].OtherPort || steps[i].Mbps == steps[i - 1].Mbps) continue;
            yield return new ClientConnectionEvent
            {
                Type = ClientConnectionEventType.LinkSpeedChanged,
                Timestamp = new DateTimeOffset(DateTime.SpecifyKind(steps[i].At, DateTimeKind.Utc)),
                ApMac = steps[i].SwitchMac,
                ApName = switchName(steps[i].SwitchMac),
                PreviousLinkSpeedMbps = steps[i - 1].Mbps,
                LinkSpeedMbps = steps[i].Mbps,
            };
        }
    }

    /// <summary>
    /// The stretches with a wired client's link speed on each, split where it changed. A stretch takes its first
    /// speed from its start: that reading lags the link by up to <see cref="LinkReadingLag"/>. Time before the
    /// first known speed keeps none.
    /// </summary>
    public static Result WithLinkSpeeds(Result result, IReadOnlyList<LinkStep> steps)
    {
        if (steps.Count == 0) return result;
        return result with { Segments = result.Segments.SelectMany(Split).ToList() };

        IEnumerable<Segment> Split(Segment seg)
        {
            var own = steps.Where(s => SameAp(s.SwitchMac, seg.ApMac)).ToList();
            var marks = new List<(DateTime At, int? Mbps)>();
            if (own.LastOrDefault(s => s.At <= seg.Start + LinkReadingLag) is { } held) marks.Add((seg.Start, held.Mbps));
            foreach (var s in own.Where(s => s.At > seg.Start + LinkReadingLag && s.At < seg.End))
            {
                if (marks.Count == 0) marks.Add((seg.Start, null));
                if (s.Mbps != marks[^1].Mbps) marks.Add((s.At, s.Mbps));
            }
            if (marks.Count == 0) { yield return seg; yield break; }
            for (var i = 0; i < marks.Count; i++)
            {
                var last = i == marks.Count - 1;
                yield return seg with
                {
                    Start = marks[i].At,
                    End = last ? seg.End : marks[i + 1].At,
                    LinkMbps = marks[i].Mbps,
                    EndedBy = last ? seg.EndedBy : null,
                    LinkChangedTo = last ? null : marks[i + 1].Mbps,
                };
            }
        }
    }

    // One missing hourly reading is not a visit's end.
    private static readonly TimeSpan ReadingGap = TimeSpan.FromHours(1);

    /// <summary>
    /// The stretches with the stays from before <paramref name="eventsFrom"/> added, out of the readings: the
    /// console keeps a client's events for about a week, and its readings for longer. A stretch the events
    /// only assume back to <paramref name="rangeStart"/> stays whole unless the readings show otherwise.
    /// </summary>
    /// <param name="offlineUntil">The range's end when the client is offline now, which counts its time away since its last stay.</param>
    public static Result WithOlderStays(
        Result result, IReadOnlyList<BandSample> readings, DateTime rangeStart, DateTime eventsFrom, DateTime? offlineUntil = null)
    {
        var stays = new List<(DateTime Start, DateTime End, string ApMac, List<BandSample> Readings)>();
        foreach (var reading in readings.Where(s => s.ApMac != null && s.At >= rangeStart && s.At < eventsFrom).OrderBy(s => s.At))
        {
            var end = reading.At.AddMinutes(reading.Minutes);
            if (end > eventsFrom) end = eventsFrom;
            if (stays.Count > 0 && stays[^1] is var last && SameAp(last.ApMac, reading.ApMac) && reading.At - last.End <= ReadingGap)
            {
                last.Readings.Add(reading);
                stays[^1] = last with { End = end > last.End ? end : last.End };
            }
            else stays.Add((reading.At, end, reading.ApMac!, [reading]));
        }
        if (stays.Count == 0) return result;

        var segments = result.Segments.ToList();
        var newest = stays[^1];
        // Whether the stretch the events begin in is the newest stay, still going. One that starts right at the
        // first event is its own: the stay before it is kept.
        var joins = segments.FirstOrDefault(s => s.End > eventsFrom) is { } open && open.Start < eventsFrom
            && SameAp(open.ApMac, newest.ApMac) && eventsFrom - newest.End <= ReadingGap;
        if (joins && stays.Count == 1) return result;

        var knownFrom = joins ? newest.Start : eventsFrom;
        if (joins) stays.RemoveAt(stays.Count - 1);
        segments = segments.Where(s => s.End > knownFrom).Select(s => s.Start < knownFrom ? s with { Start = knownFrom } : s).ToList();

        string NameOf(string mac, List<BandSample> own) =>
            result.Segments.FirstOrDefault(s => s.ApMac != null && SameAp(s.ApMac, mac))?.Ap
            ?? own.Select(s => s.ApName).LastOrDefault(n => !string.IsNullOrEmpty(n)) ?? mac;
        var older = stays.SelectMany(s => SplitByBand(
            new Segment(NameOf(s.ApMac, s.Readings), null, s.Start, s.End, null, null, null, s.ApMac, FromReadings: true), false, s.Readings));
        var all = older.Concat(segments).ToList();
        return result with { Segments = all, LongestOffline = LongestWithOlder(result.LongestOffline, all, offlineUntil) };
    }

    /// <summary>
    /// The longest offline time with the gaps after the older stays counted too. Only those: a later gap is
    /// the events' own. One within <see cref="ReadingGap"/> can be a missing reading, so it is not counted.
    /// </summary>
    private static TimeSpan? LongestWithOlder(TimeSpan? longest, IReadOnlyList<Segment> segments, DateTime? offlineUntil)
    {
        for (var i = 0; i < segments.Count; i++)
        {
            if (!segments[i].FromReadings) continue;
            var next = i + 1 < segments.Count ? segments[i + 1].Start : offlineUntil;
            if (next - segments[i].End is { } gap && gap > ReadingGap && (longest == null || gap > longest)) longest = gap;
        }
        return longest;
    }

    /// <summary>
    /// The stretches with a Wi-Fi client's average PHY rates on each, from the readings on its own AP and band.
    /// A stretch too short to hold a reading keeps none.
    /// </summary>
    public static Result WithPhyRates(Result result, IReadOnlyList<BandSample> readings)
    {
        static long? Mean(List<BandSample> own, Func<BandSample, long?> rate)
        {
            var rated = own.Where(r => rate(r) > 0).ToList();
            return rated.Count == 0 ? null
                : (long)Math.Round(rated.Sum(r => (double)rate(r)!.Value * r.Minutes) / rated.Sum(r => r.Minutes));
        }

        return result with
        {
            Segments = result.Segments.Select(seg =>
            {
                var own = readings.Where(r => r.At >= seg.Start && r.At <= seg.End && SameAp(r.ApMac, seg.ApMac) && r.Band == seg.Band).ToList();
                return seg with { AvgTxKbps = Mean(own, r => r.TxKbps), AvgRxKbps = Mean(own, r => r.RxKbps) };
            }).ToList()
        };
    }

    /// <summary>
    /// The events to list for a range, newest first. A connected client with none in it gets its latest one from
    /// before: that is how it came to be connected.
    /// </summary>
    public static List<ClientConnectionEvent> Listed(
        IReadOnlyCollection<ClientConnectionEvent> events, DateTime from, DateTime to, bool connectedNow)
    {
        var newest = events.OrderByDescending(e => e.Timestamp).ToList();
        var listed = newest.Where(e => e.Timestamp >= from && e.Timestamp <= to).ToList();
        return listed.Count == 0 && connectedNow ? newest.Take(1).ToList() : listed;
    }

    /// <summary>Most events the console is asked for, and so the count at which older ones may be missing.</summary>
    public const int EventLimit = 200;

    // Consoles drop a client's events after a little over a week.
    private static readonly TimeSpan EventsKept = TimeSpan.FromDays(7);

    /// <summary>
    /// How far back <paramref name="events"/>, as the console returned them, tell the whole story. Before
    /// it a disconnect may have gone unlisted.
    /// </summary>
    public static DateTime EventsFrom(IReadOnlyCollection<ClientConnectionEvent> events, DateTime nowUtc)
    {
        var kept = nowUtc - EventsKept;
        if (events.Count == 0) return kept;
        var oldest = events.Min(e => e.Timestamp).UtcDateTime;
        return events.Count >= EventLimit || oldest < kept ? oldest : kept;
    }

    /// <summary>
    /// Each stretch the client was offline, from its disconnect to the connect or roam after it. One with
    /// no logged disconnect, or not over yet, is left out.
    /// </summary>
    public static IReadOnlyList<(DateTime From, DateTime To)> OfflineStretches(IEnumerable<ClientConnectionEvent> events)
    {
        var stretches = new List<(DateTime, DateTime)>();
        DateTime? since = null;
        foreach (var e in events.OrderBy(e => e.Timestamp))
        {
            var at = e.Timestamp.UtcDateTime;
            if (e.Type == ClientConnectionEventType.Disconnected) since ??= at;
            else if (e.Type is ClientConnectionEventType.Connected or ClientConnectionEventType.Roamed)
            {
                if (since is { } from) stretches.Add((from, at));
                since = null;
            }
        }
        return stretches;
    }

    /// <summary>
    /// Splits <paramref name="seg"/> where the readings on its AP change band. The event's own band
    /// counts as a reading at the stretch's start, or at its end when <paramref name="bandAtEnd"/>.
    /// Before the first reading the stretch takes that reading's band.
    /// </summary>
    private static IEnumerable<Segment> SplitByBand(Segment seg, bool bandAtEnd, IReadOnlyList<BandSample> readings)
    {
        var points = readings
            .Where(r => r.At >= seg.Start && r.At <= seg.End && SameAp(r.ApMac, seg.ApMac))
            .ToList();
        if (seg.Band != null)
            points.Add(new BandSample(bandAtEnd ? seg.End : seg.Start, seg.ApMac, seg.Band));
        if (points.Count == 0) return new[] { seg };
        // Stable: at a tie the event's band sorts after the reading, and wins.
        points = points.OrderBy(p => p.At).ToList();

        // Where each band begins; a change at the stretch's very end has no length.
        var marks = new List<(DateTime At, string Band)> { (seg.Start, points[0].Band) };
        foreach (var p in points.Skip(1))
        {
            if (p.Band == marks[^1].Band) continue;
            if (p.At >= seg.End) break;
            if (p.At <= marks[^1].At) marks[^1] = (marks[^1].At, p.Band);
            else marks.Add((p.At, p.Band));
        }
        if (marks.Count == 1) return new[] { seg with { Band = marks[0].Band } };

        var pieces = new List<Segment>();
        for (var i = 0; i < marks.Count; i++)
        {
            var last = i == marks.Count - 1;
            pieces.Add(seg with
            {
                Band = marks[i].Band,
                Start = marks[i].At,
                End = last ? seg.End : marks[i + 1].At,
                Signal = i == 0 ? seg.Signal : null,
                EndSignal = last ? seg.EndSignal : null,
                EndedBy = last ? seg.EndedBy : null,
                BandChangedTo = last ? null : marks[i + 1].Band,
            });
        }
        return pieces;
    }

    private static bool SameAp(string? a, string? b) =>
        a == null || b == null || string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
