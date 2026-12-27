using NetworkOptimizer.Storage.Services;
using static NetworkOptimizer.Storage.Services.MonitoringInfluxClient;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>
/// Where in its hour an Error burst's receive counter rose, and the link's peak load in each direction just before:
/// context for the Timeline. A burst under load is still a fault; this never explains it. Pure over raw readings,
/// so tests drive it without Influx.
/// </summary>
public static class LanHealthBurstLoad
{
    /// <summary>
    /// How far before the reading ahead of a rise the load is read. The UniFi port table shows errors up to ~90 s after
    /// the traffic that caused them, so that traffic can sit before the previous reading.
    /// </summary>
    internal static readonly TimeSpan LeadIn = TimeSpan.FromMinutes(2);

    /// <summary>Links one roll-up hour reads raw counters for; past it a burst keeps its hour with no load.</summary>
    internal const int MaxLinksPerHour = 20;

    /// <summary>The interface_counters fields the load is read from.</summary>
    public static readonly string[] RateFields = ["rate_in_bps", "rate_out_bps"];

    /// <summary>A receive counter reading that rose: the reading before it, the reading itself, and by how much.</summary>
    public sealed record Rise(DateTime After, DateTime At, double Count);

    /// <summary>One raw reading as the end series read it: a one-sample window whose first, last, min and max are the value.</summary>
    public static PortFieldStats Sample(DateTime time, string deviceMac, string ifName, string portId, string field, double value) =>
        new(time, deviceMac, ifName, portId, field, value, value, value, value, null);

    /// <summary>The receive error counters one end's Error burst comes from (BestRx's sources); never a gateway's SNMP count.</summary>
    internal static string[] ErrorFields(LinkEnd end) =>
        end.IsGateway ? [InfluxFieldNames.ChipRxCrcErrors, InfluxFieldNames.PortRxErrors]
        : end.IsAccessPoint ? [InfluxFieldNames.UplinkRxCrcErrors, "errors_in", InfluxFieldNames.PortRxErrors]
        : ["errors_in", InfluxFieldNames.PortRxErrors];

    /// <summary>Each reading of <paramref name="side"/>'s receive error counters that rose over the one before it, oldest first.</summary>
    internal static List<Rise> Rises(LinkRecord link, LinkSide side, IReadOnlyList<PortFieldStats> samples, IReadOnlyDictionary<(string, string), int> nameMap)
    {
        var (up, down, _, _, _) = LanHealthEvidenceBuilder.Ends(link, samples, nameMap);
        var (end, series) = side == LinkSide.Upstream ? (link.Upstream, up) : (link.Downstream, down);
        var fields = ErrorFields(end);
        var rises = new List<Rise>();
        foreach (var g in series.Rows.Where(r => fields.Contains(r.Field)).GroupBy(r => (r.Field, r.PortId, r.IfName)))
        {
            PortFieldStats? prev = null;
            foreach (var r in g.OrderBy(r => r.WindowStart))
            {
                // A lower reading is a counter reset, never errors.
                if (prev?.Last is double p && r.Last is double v && v > p) rises.Add(new Rise(prev.WindowStart, r.WindowStart, v - p));
                prev = r;
            }
        }
        return rises.OrderBy(r => r.At).ToList();
    }

    /// <summary>
    /// The link's peak rate in each direction across the rises' windows, down being upstream toward downstream, from the
    /// upstream end or else the downstream one. Capped at the link speed: a rate from two counter reads can overshoot it.
    /// </summary>
    internal static (double? DownBps, double? UpBps) Load(LinkRecord link, IReadOnlyList<Rise> rises, IReadOnlyList<PortFieldStats> samples,
        IReadOnlyDictionary<(string, string), int> nameMap)
    {
        if (rises.Count == 0) return (null, null);
        var (up, down, _, _, _) = LanHealthEvidenceBuilder.Ends(link, samples, nameMap);
        double? Peak(LanHealthEvidenceBuilder.EndSeries s, string field)
        {
            double? best = null;
            foreach (var r in s.Rows.Where(r => r.Field == field))
                if (r.Last is double v && rises.Any(x => r.WindowStart >= x.After - LeadIn && r.WindowStart <= x.At) && (best == null || v > best))
                    best = v;
            return best;
        }
        var cap = link.SpeedMbps is int m && m > 0 ? m * 1e6 : double.MaxValue;
        double? Cap(double? v) => v is double d ? Math.Min(d, cap) : null;
        return (Cap(Peak(up, "rate_out_bps") ?? Peak(down, "rate_in_bps")), Cap(Peak(up, "rate_in_bps") ?? Peak(down, "rate_out_bps")));
    }

    /// <summary>The span the rate readings for <paramref name="rises"/> must cover.</summary>
    internal static (DateTime From, DateTime To) RateSpan(IReadOnlyList<Rise> rises) =>
        (rises.Min(r => r.After) - LeadIn, rises.Max(r => r.At).AddSeconds(1));

    /// <summary>
    /// Sets <see cref="LinkIncident.ErrorsAt"/> and the load on each Error burst in [<paramref name="from"/>,
    /// <paramref name="to"/>), from its own end's rises. Returns whether any burst changed.
    /// </summary>
    internal static bool Attach(LinkRecord link, IReadOnlyList<LinkIncident> incidents, IReadOnlyDictionary<LinkSide, List<Rise>> risesBySide,
        IReadOnlyList<PortFieldStats> rateSamples, IReadOnlyDictionary<(string, string), int> nameMap)
    {
        var changed = false;
        foreach (var i in incidents.Where(i => i.Kind == IncidentKind.ErrorBurst))
        {
            if (SideOf(i) is not LinkSide side || !risesBySide.TryGetValue(side, out var all)) continue;
            // A burst split from a drop already has its first reading: earlier ones in the hour are the drop's.
            var rises = all.Where(r => r.At >= (i.ErrorsAt ?? i.Start) && r.At < i.End).ToList();
            if (rises.Count == 0) continue;
            i.ErrorsAt = rises[0].At;
            (i.LoadDownBps, i.LoadUpBps) = Load(link, rises, rateSamples, nameMap);
            changed = true;
        }
        return changed;
    }

    /// <summary>The end an Error burst was counted on.</summary>
    internal static LinkSide? SideOf(LinkIncident i) =>
        i.Events.FirstOrDefault(e => e.Type == LinkEventType.ErrorBurst) is { } e ? e.Side : null;
}
