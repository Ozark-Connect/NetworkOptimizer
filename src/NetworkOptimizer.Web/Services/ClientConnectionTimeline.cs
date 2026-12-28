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
    public sealed record Segment(
        string Ap, string? Band, DateTime Start, DateTime End,
        int? Signal, int? EndSignal, ClientConnectionEventType? EndedBy,
        string? ApMac = null, string? BandChangedTo = null);

    /// <summary>A reading of the band a client was on: at <paramref name="At"/> (UTC), on the AP <paramref name="ApMac"/>.</summary>
    public sealed record BandSample(DateTime At, string? ApMac, string Band);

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
            if (at > rangeEnd) continue;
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
