using NetworkOptimizer.Storage.Services;
using static NetworkOptimizer.Storage.Services.MonitoringInfluxClient;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>
/// Tells an end client restarting from its access link flapping. A restart relinks the port several times, often
/// at a lower speed first, so its drops count as one event. Access ports only, never a server or an always-on client.
/// Pure over raw readings and incidents, so tests drive it without Influx.
/// </summary>
public static class LanHealthRestarts
{
    /// <summary>Drops this close to the one before belong to the same burst.</summary>
    internal static readonly TimeSpan BurstGap = TimeSpan.FromMinutes(2);
    /// <summary>A burst longer than this is not a restart.</summary>
    internal static readonly TimeSpan BurstMax = TimeSpan.FromMinutes(5);
    /// <summary>How long after a drop the speed the link settles at is read.</summary>
    internal static readonly TimeSpan SettleAfter = TimeSpan.FromMinutes(2);
    /// <summary>How far before the hour the readings start, so a rise on its first reading has one to compare with.</summary>
    internal static readonly TimeSpan ReadBefore = TimeSpan.FromMinutes(2);
    /// <summary>Errors this close to a burst count against it.</summary>
    internal static readonly TimeSpan ErrorsNear = TimeSpan.FromMinutes(1);
    /// <summary>More restarts than this in 24 hours is a flapping link again, whatever each one looks like.</summary>
    internal const int MaxPerDay = 15;
    /// <summary>A link hour with more drops than this keeps none of their times: the stored incidents have a size limit.</summary>
    internal const int MaxSteps = 40;

    private static readonly string[] SpeedFields = [InfluxFieldNames.LinkSpeedMbps, InfluxFieldNames.ChipLinkSpeedMbps];

    /// <summary>The interface_counters fields <see cref="AttachSteps"/> reads.</summary>
    public static readonly string[] Fields =
    [
        InfluxFieldNames.LinkDownCount, InfluxFieldNames.LastChange, "oper_status", InfluxFieldNames.LinkSpeedMbps,
        .. LanHealthEvidenceBuilder.ReceiveErrorFields,
        "errors_out", InfluxFieldNames.PortTxErrors, InfluxFieldNames.ChipTxCrcErrors,
    ];

    /// <summary>Whether the link's client can restart without it being a fault.</summary>
    internal static bool Eligible(LinkRecord link) => link.Kind == LinkKind.Access && !link.ServerOnPort && !link.AlwaysOnClient;

    internal static bool IsDrop(LinkIncident i) => !i.IsExplained && i.Kind is IncidentKind.Drop or IncidentKind.Relink;

    // ---- Roll-up: when each drop in the hour happened ----

    /// <summary>
    /// Sets <see cref="LinkIncident.Steps"/> on the hour's unexplained drops from the port's raw readings, and moves the
    /// hour's receive errors that came at another time into their own Error burst. Returns whether anything changed.
    /// </summary>
    internal static bool AttachSteps(LinkRecord link, List<LinkIncident> incidents, IReadOnlyList<PortFieldStats> samples,
        IReadOnlyDictionary<(string, string), int> nameMap, DateTime from, DateTime to)
    {
        if (!Eligible(link)) return false;
        var drops = incidents.Where(IsDrop).ToList();
        if (drops.Count == 0 || drops.Sum(i => i.Count) > MaxSteps) return false;
        var up = LanHealthEvidenceBuilder.Ends(link, samples, nameMap).Up;

        var times = new Dictionary<LinkIncident, List<(DateTime After, DateTime At, double Count)>>();
        foreach (var i in drops.Where(i => i.Kind == IncidentKind.Drop)) times[i] = [(i.Start, i.End, i.Count)];
        var relinks = drops.Where(i => i.Kind == IncidentKind.Relink).ToList();
        // Two counter-only relinks in one hour cannot be told apart by time.
        if (relinks.Count == 1 && RelinkTimes(up, relinks[0], times.Keys.ToList(), from, to) is { } t) times[relinks[0]] = t;
        if (times.Count == 0) return false;

        var speeds = up.Rows.Where(r => SpeedFields.Contains(r.Field) && r.Last is > 0).OrderBy(r => r.WindowStart).ToList();
        var all = times.Values.SelectMany(v => v).Select(v => v.At).ToList();
        int? Settled(DateTime at)
        {
            var until = all.Where(x => x > at).Append(at + SettleAfter).Min();
            return speeds.LastOrDefault(r => r.WindowStart >= at && r.WindowStart < until) is { } r ? (int)r.Last!.Value : null;
        }

        var errors = times.ToDictionary(kv => kv.Key, kv => new double[kv.Value.Count]);
        bool Near((DateTime After, DateTime At, double Count) drop, LanHealthBurstLoad.Rise rise) =>
            rise.At >= drop.After - ErrorsNear && rise.After <= drop.At + ErrorsNear;
        void Place(LanHealthBurstLoad.Rise rise, bool attach)
        {
            foreach (var (incident, list) in times)
                for (var n = 0; n < list.Count; n++)
                    if (Near(list[n], rise))
                    {
                        errors[incident][n] += rise.Count;
                        if (attach) incident.AttachedErrors += rise.Count;
                        return;
                    }
        }

        // The aligner attaches an hour's receive errors to a drop in that hour, whenever in it they came.
        foreach (var host in drops)
            foreach (var e in host.Events.Where(e => e.Type == LinkEventType.ErrorBurst).ToList())
            {
                var rises = Rises(up, LanHealthBurstLoad.ErrorFields(link.Upstream), from, to);
                if (rises.Count == 0)
                {
                    // Not placed in time: they count against every drop of the incident.
                    if (errors.TryGetValue(host, out var own)) for (var n = 0; n < own.Length; n++) own[n] += e.Count;
                    continue;
                }
                host.Events.Remove(e);
                host.AttachedErrors = Math.Max(0, host.AttachedErrors - e.Count);
                foreach (var r in rises.Where(r => times.Values.Any(l => l.Any(x => Near(x, r))))) Place(r, attach: true);
                var apart = rises.Where(r => !times.Values.Any(l => l.Any(x => Near(x, r)))).ToList();
                if (apart.Count == 0) continue;
                var burst = new LinkIncident
                {
                    Start = e.Start, End = e.End, Kind = IncidentKind.ErrorBurst, Count = apart.Sum(r => r.Count), ErrorsAt = apart[0].At,
                };
                burst.Events.Add(e with { Count = burst.Count });
                burst.SeenBy.Add(e.Source);
                incidents.Add(burst);
            }
        // Transmit errors are in no incident, but beside a drop they are not a clean restart.
        foreach (var r in Rises(up, TransmitErrorFields(link.Upstream), from - ReadBefore, to)) Place(r, attach: false);

        foreach (var (incident, list) in times)
            incident.Steps = list.Select((x, n) => new DropStep(x.At, x.Count, Settled(x.At), errors[incident][n])).ToList();
        incidents.Sort((a, b) => a.Start.CompareTo(b.Start));
        return true;
    }

    /// <summary>
    /// When a counter-only relink's drops happened: each reading of link_down_count that rose, or else each change of
    /// ifLastChange, or each return to up. Null when the readings do not add up to the incident's count.
    /// </summary>
    private static List<(DateTime After, DateTime At, double Count)>? RelinkTimes(LanHealthEvidenceBuilder.EndSeries up, LinkIncident relink,
        List<LinkIncident> timed, DateTime from, DateTime to)
    {
        // A drop another source already timed is its own incident, and the relink holds only what is left.
        var rises = Rises(up, [InfluxFieldNames.LinkDownCount], from - ReadBefore, to)
            .Where(r => r.At >= from && !timed.Any(d => d.Start <= r.At && d.End >= r.After)).Select(r => (r.After, r.At, r.Count)).ToList();
        // The hour's own count can miss a rise on its first reading, so the readings may add up with it or without it.
        foreach (var some in new[] { rises, rises.Where(r => r.After >= from).ToList() })
            if (some.Count > 0 && Math.Abs(some.Sum(r => r.Count) - relink.Count) < 0.5) return some;
        if (rises.Count > 0) return null;
        if (timed.Count > 0) return null;
        var changes = Changes(up, InfluxFieldNames.LastChange, (_, _) => true, from, to);
        if (changes.Count == 0) changes = Changes(up, "oper_status", (before, now) => before >= 2 && now < 2, from, to);
        if (changes.Count is 0 or > MaxSteps) return null;
        // These sources count one relink an hour however many there were, so the first change carries the count.
        return changes.Select((c, n) => (c.After, c.At, n == 0 ? relink.Count : 0)).ToList();
    }

    private static List<(DateTime After, DateTime At)> Changes(LanHealthEvidenceBuilder.EndSeries up, string field, Func<double, double, bool> counts,
        DateTime from, DateTime to)
    {
        var changes = new List<(DateTime, DateTime)>();
        foreach (var g in up.Rows.Where(r => r.Field == field && r.Last != null && r.WindowStart >= from - ReadBefore && r.WindowStart < to).GroupBy(r => (r.PortId, r.IfName)))
        {
            var rows = g.OrderBy(r => r.WindowStart).ToList();
            for (var n = 1; n < rows.Count; n++)
                if (rows[n].WindowStart >= from && rows[n].Last != rows[n - 1].Last && counts(rows[n - 1].Last!.Value, rows[n].Last!.Value))
                    changes.Add((rows[n - 1].WindowStart, rows[n].WindowStart));
        }
        return changes.OrderBy(c => c.Item2).ToList();
    }

    /// <summary>The readings that rose in the hour, from the one series among <paramref name="fields"/> that rose the most: two sources count the same event.</summary>
    internal static List<LanHealthBurstLoad.Rise> Rises(LanHealthEvidenceBuilder.EndSeries up, string[] fields, DateTime from, DateTime to)
    {
        List<LanHealthBurstLoad.Rise> best = [];
        foreach (var g in up.Rows.Where(r => fields.Contains(r.Field) && r.Last != null && r.WindowStart >= from && r.WindowStart < to)
                     .GroupBy(r => (r.Field, r.PortId, r.IfName)))
        {
            var rows = g.OrderBy(r => r.WindowStart).ToList();
            var rises = new List<LanHealthBurstLoad.Rise>();
            for (var n = 1; n < rows.Count; n++)
                if (rows[n].Last > rows[n - 1].Last)
                    rises.Add(new(rows[n - 1].WindowStart, rows[n].WindowStart, rows[n].Last!.Value - rows[n - 1].Last!.Value));
            if (rises.Sum(r => r.Count) > best.Sum(r => r.Count)) best = rises;
        }
        return best;
    }

    /// <summary>Never a gateway's SNMP count, which reads 0 for a few seconds each time the gateway applies a config.</summary>
    private static string[] TransmitErrorFields(LinkEnd end) =>
        end.IsGateway ? [InfluxFieldNames.ChipTxCrcErrors, InfluxFieldNames.PortTxErrors] : ["errors_out", InfluxFieldNames.PortTxErrors];

    // ---- Report: which drops are restarts ----

    /// <summary>
    /// The link's drops as Link Flapping counts them. <paramref name="Units"/>: one per restart, and every drop of a burst
    /// that is not one. <paramref name="Speed"/>: what the link came back at, when the whole current run is restarts.
    /// </summary>
    internal sealed record Tally(IReadOnlyList<(DateTime At, double Count)> Units, int? Speed)
    {
        public double Count => Units.Sum(u => u.Count);
    }

    private sealed record Anchor(DateTime Start, DateTime End, double Count, int? Speed, double Errors, double? DownSeconds, bool Probe);

    /// <summary>Tallies <paramref name="drops"/>, the link's unexplained drops and relinks in the window.</summary>
    internal static Tally Count(LinkEvidence ev, IReadOnlyList<LinkIncident> incidents, IReadOnlyList<LinkIncident> drops)
    {
        var every = new Tally(drops.Select(i => (i.Start, i.Count)).ToList(), null);
        if (!Eligible(ev.Link) || drops.Count == 0) return every;
        var since = LanHealthDetectors.InCurrentRun(ev, drops.ToList()).Min(i => i.Start);
        if (incidents.Any(i => !i.IsExplained && i.Kind == IncidentKind.LossBurst && i.End >= since)) return every;

        var units = new List<(DateTime At, double Count)>();
        var restarts = new List<DateTime>();
        var runIsRestarts = true;
        int? speed = null;
        void Add(DateTime start, DateTime end, double count, int? settled, bool restart, IEnumerable<(DateTime, double)> each)
        {
            if (count <= 0) return;
            if (restart) restarts.Add(start);
            else if (end >= since) runIsRestarts = false;
            if (restart && end >= since) speed = settled ?? speed;
            units.AddRange(restart ? [(start, 1)] : each);
        }

        foreach (var burst in Bursts(drops))
        {
            var settled = Settled(ev, burst);
            Add(burst[0].Start, burst[^1].End, burst.Sum(a => a.Count), settled, IsRestart(ev, incidents, burst, settled), burst.Select(a => (a.Start, a.Count)));
        }
        foreach (var i in drops.Where(i => i.Steps == null))
        {
            // With no times its drops cannot be grouped, so each still counts even where the hour reads as restarts.
            var settled = UntimedSpeed(ev, incidents, i, since);
            if (settled != null) { restarts.Add(i.Start); if (i.End >= since) speed = settled; }
            else if (i.End >= since) runIsRestarts = false;
            units.Add((i.Start, i.Count));
        }
        if (TooMany(restarts)) return every;
        return new Tally(units, runIsRestarts ? speed : null);
    }

    /// <summary>Whether any 24 hours hold more than <see cref="MaxPerDay"/> restarts.</summary>
    internal static bool TooMany(IEnumerable<DateTime> restarts)
    {
        var at = restarts.OrderBy(t => t).ToList();
        for (var n = MaxPerDay; n < at.Count; n++)
            if (at[n] - at[n - MaxPerDay] < TimeSpan.FromHours(24)) return true;
        return false;
    }

    private static List<List<Anchor>> Bursts(IReadOnlyList<LinkIncident> drops)
    {
        var anchors = drops.Where(i => i.Steps != null).SelectMany(i => i.Kind == IncidentKind.Drop
                ? [new Anchor(i.Start, i.End, i.Count, i.SpeedAfterMbps ?? i.Steps![0].SettledMbps, i.Steps!.Sum(s => s.Errors), i.DownSeconds, i.SeenBy.Contains(LinkSource.FabricProbe))]
                : i.Steps!.Select(s => new Anchor(s.At, s.At, s.Count, s.SettledMbps, s.Errors, null, i.SeenBy.Contains(LinkSource.FabricProbe))))
            .OrderBy(a => a.Start).ToList();
        var bursts = new List<List<Anchor>>();
        foreach (var a in anchors)
            if (bursts.Count > 0 && a.Start - bursts[^1][^1].End <= BurstGap) bursts[^1].Add(a);
            else bursts.Add([a]);
        return bursts;
    }

    /// <summary>The speed the link settled at after a burst, or the one speed its hour read when no reading followed it.</summary>
    private static int? Settled(LinkEvidence ev, List<Anchor> burst) => burst[^1].Speed ?? OneSpeed(ev, burst[^1].End);

    private static bool IsRestart(LinkEvidence ev, IReadOnlyList<LinkIncident> incidents, List<Anchor> burst, int? settled)
    {
        if (settled is not int speed || speed < (ev.UsualSpeedMbps ?? 0)) return false;
        var (start, end) = (burst[0].Start, burst[^1].End);
        if (end - start > BurstMax || burst.Any(a => a.Probe || a.Errors > 0)) return false;
        // An Error burst spans its hour, so its first rising reading places it; without one, the whole hour does.
        if (incidents.Any(i => !i.IsExplained && i.Kind == IncidentKind.ErrorBurst
                && (i.ErrorsAt ?? i.End) >= start - ErrorsNear && (i.ErrorsAt ?? i.Start) <= end + ErrorsNear))
            return false;
        // Short drops are a flap's shape too. Only a burst that starts slow and climbs to full speed is a client booting.
        var isShort = burst.Any(a => a.DownSeconds is < LanHealthDetectors.RestartMinDownSeconds);
        return !isShort || burst.Sum(a => a.Count) >= 2 && burst[0].Speed < speed;
    }

    /// <summary>
    /// The speed an incident with no drop times came back at when it reads as the client restarting: no errors at either
    /// end in the window, no speed change, no short drop, and one speed in its hour, the usual one. Null otherwise.
    /// </summary>
    private static int? UntimedSpeed(LinkEvidence ev, IReadOnlyList<LinkIncident> incidents, LinkIncident i, DateTime since)
    {
        if ((ev.Upstream.RxErrors ?? 0) + (ev.Downstream.RxErrors ?? 0) + (ev.Upstream.TxErrors ?? 0) + (ev.Downstream.TxErrors ?? 0) > 0) return null;
        if (incidents.Any(x => x.End >= since && (x.Kind == IncidentKind.SpeedChange || !x.IsExplained && x.Kind == IncidentKind.ErrorBurst))) return null;
        if (i.AttachedErrors > 0 || i.SeenBy.Contains(LinkSource.FabricProbe) || i.DownSeconds is < LanHealthDetectors.RestartMinDownSeconds) return null;
        var speed = OneSpeed(ev, i.Start, i.SpeedAfterMbps);
        return speed >= (ev.UsualSpeedMbps ?? 0) ? speed : null;
    }

    /// <summary>The hour's speed when every reading in it, and <paramref name="also"/>, is the same one.</summary>
    private static int? OneSpeed(LinkEvidence ev, DateTime at, int? also = null)
    {
        static DateTime Hour(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, 0, 0, t.Kind);
        var speeds = ev.Speeds.Where(s => Hour(s.At) == Hour(at)).Select(s => s.SpeedMbps).ToList();
        if (also is int a) speeds.Add(a);
        return speeds.Distinct().Count() == 1 ? speeds[0] : null;
    }
}