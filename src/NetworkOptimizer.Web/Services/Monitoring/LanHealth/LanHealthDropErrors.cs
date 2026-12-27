using static NetworkOptimizer.Storage.Services.MonitoringInfluxClient;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>
/// Moves receive errors that came at another time in the hour out of a timed drop and into their own Error burst, so
/// one drop never hides an hour of Link Errors. The aligner sees one error count per hour, so it attaches all of it.
/// Pure over raw readings, so tests drive it without Influx.
/// </summary>
public static class LanHealthDropErrors
{
    /// <summary>Errors in the last minute before a drop belong to it: a failing link errors as it goes down.</summary>
    internal static readonly TimeSpan Before = LanHealthRestarts.ErrorsNear;

    /// <summary>
    /// How long after a drop its own errors can still show: the minute they arrive in, plus the ~90 s the UniFi port
    /// table lags. Never shorten it to the minute alone: a drop's own errors would then score again as Link Errors.
    /// </summary>
    internal static readonly TimeSpan After = LinkEventAligner.ErrorAttachWindow + TimeSpan.FromSeconds(90);

    /// <summary>
    /// The incidents whose errors can be placed. Never a relink: its time is only known to the hour. Never an end
    /// client's access port: <see cref="LanHealthRestarts.AttachSteps"/> places those with its drops.
    /// </summary>
    internal static List<LinkIncident> Hosts(LinkRecord link, IEnumerable<LinkIncident> incidents) =>
        link.IsMesh || LanHealthRestarts.Eligible(link) ? []
            : incidents.Where(i => i.Kind is IncidentKind.Drop or IncidentKind.Outage && i.Explained != ExplainReason.DeviceAsleep
                && i.Events.Any(e => e.Precise && e.Type != LinkEventType.ErrorBurst)
                && i.Events.Any(e => e.Type == LinkEventType.ErrorBurst && !e.Precise)).ToList();

    /// <summary>
    /// Splits each host's hourly error counts by the readings that rose. Errors with no reading, or with a gap between
    /// readings that touches a drop or an explained span, stay on the drop. Returns whether anything moved.
    /// </summary>
    internal static bool Split(LinkRecord link, List<LinkIncident> incidents, IReadOnlyList<PortFieldStats> samples,
        IReadOnlyList<ExplainWindow> explain, IReadOnlyDictionary<(string, string), int> nameMap, DateTime from, DateTime to)
    {
        var hosts = Hosts(link, incidents);
        if (hosts.Count == 0) return false;
        var (up, down, _, _, _) = LanHealthEvidenceBuilder.Ends(link, samples, nameMap);
        // Every drop of the hour holds its errors, not only the one the aligner attached them to.
        var spans = incidents.Where(i => i.Kind is IncidentKind.Drop or IncidentKind.Relink or IncidentKind.Outage).Select(i => (i.Start, i.End))
            .Concat(explain.Where(w => w.Reason != ExplainReason.ConsoleCutOff && (w.DeviceMac == link.Upstream.DeviceMac || w.DeviceMac == link.Downstream.DeviceMac))
                .Select(w => (w.Start, w.End))).ToList();
        bool Near(LanHealthBurstLoad.Rise r) => spans.Any(s => r.At >= s.Start - Before && r.After <= s.End + After);

        var moved = false;
        foreach (var host in hosts)
            foreach (var e in host.Events.Where(e => e.Type == LinkEventType.ErrorBurst && !e.Precise).ToList())
            {
                var (end, series) = e.Side == LinkSide.Upstream ? (link.Upstream, up) : (link.Downstream, down);
                var rises = LanHealthRestarts.Rises(series, LanHealthBurstLoad.ErrorFields(end), from, to);
                var apart = rises.Where(r => !Near(r)).ToList();
                // The drop keeps its share first: a counter reset in the hour leaves its count below what the readings add up to.
                var count = Math.Min(apart.Sum(r => r.Count), e.Count - rises.Where(Near).Sum(r => r.Count));
                if (count <= 0) continue;
                host.Events.Remove(e);
                if (e.Count > count) host.Events.Add(e with { Count = e.Count - count });
                host.AttachedErrors = Math.Max(0, host.AttachedErrors - count);
                var burst = new LinkIncident { Start = e.Start, End = e.End, Kind = IncidentKind.ErrorBurst, Count = count, ErrorsAt = apart[0].At };
                burst.Events.Add(e with { Count = count });
                burst.SeenBy.Add(e.Source);
                incidents.Add(burst);
                moved = true;
            }
        if (moved) incidents.Sort((a, b) => a.Start.CompareTo(b.Start));
        return moved;
    }
}
