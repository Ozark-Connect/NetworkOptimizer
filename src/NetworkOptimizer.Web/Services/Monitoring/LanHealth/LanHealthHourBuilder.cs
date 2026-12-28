using NetworkOptimizer.Storage.Services;
using static NetworkOptimizer.Web.Services.Monitoring.LanHealth.LanHealthEvidenceBuilder;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>
/// Builds a roll-up hour: every link's evidence, then the raw readings that place its drops and errors in time. One entry
/// point on purpose, so no caller can build an hour that skips the placing. Raw reads come in as a delegate, so tests
/// drive the whole hour without Influx.
/// </summary>
internal static class LanHealthHourBuilder
{
    /// <summary>Raw readings of a few fields on one device's ports, as <see cref="MonitoringInfluxClient.QueryLanPortRawAsync"/> returns them.</summary>
    internal delegate Task<IReadOnlyList<(DateTime Time, string IfName, string PortId, string Field, double Value)>> PortReader(
        string deviceMac, DateTime from, DateTime to, IReadOnlyList<string> fields, IReadOnlyCollection<string> portKeys);

    internal static async Task<List<LinkHour>> BuildAsync(IReadOnlyList<LinkRecord> links, HourInputs x, IReadOnlyDictionary<string, LinkRecord> downstreamToLink,
        IReadOnlyDictionary<string, HashSet<string>> subtreeAps, int version, PortReader read, ILogger logger, CancellationToken ct)
    {
        var to = x.Hour.AddHours(1);
        var hours = links.Select(l => BuildHour(l, x, downstreamToLink, subtreeAps, version)).ToList();
        // First: both can move errors out of a drop into their own Error burst, which the load read then times.
        await AttachDropStepsAsync(x, to, hours, read, logger, ct);
        await SplitDropErrorsAsync(x, to, hours, read, logger, ct);
        await AttachBurstLoadAsync(x, to, hours, read, logger, ct);
        return hours;
    }

    /// <summary>
    /// Times the unexplained drops on access ports (<see cref="LanHealthRestarts.AttachSteps"/>). One raw read per upstream
    /// device, on those ports only, so many clients restarting in one hour stay a few queries.
    /// </summary>
    private static async Task AttachDropStepsAsync(HourInputs x, DateTime to, List<LinkHour> hours, PortReader read, ILogger logger, CancellationToken ct)
    {
        var dropped = hours.Where(h => LanHealthRestarts.Eligible(h.Evidence.Link) && h.Incidents.Any(LanHealthRestarts.IsDrop));
        foreach (var device in dropped.GroupBy(h => h.Evidence.Link.Upstream.DeviceMac))
        {
            try
            {
                var keys = device.SelectMany(h => LanHealthEvidenceBuilder.PortKeys(h.Evidence.Link.Upstream, x.NameMap)).Distinct().ToList();
                if (device.Key.Length == 0 || keys.Count == 0) continue;
                // Past the hour at both ends: a drop on its first reading needs the one before, and one at its end the speed after.
                var raw = await read(device.Key, x.Hour - LanHealthRestarts.ReadBefore, to + LanHealthRestarts.SettleAfter, LanHealthRestarts.Fields, keys);
                var samples = raw.Select(r => LanHealthBurstLoad.Sample(r.Time, device.Key, r.IfName, r.PortId, r.Field, r.Value)).ToList();
                foreach (var h in device)
                {
                    if (!LanHealthRestarts.AttachSteps(h.Evidence.Link, h.Incidents, samples, x.NameMap, x.Hour, to)) continue;
                    h.Row.ErrorBursts = h.Incidents.Where(i => !i.IsExplained && i.Kind == IncidentKind.ErrorBurst).Sum(i => i.Count);
                    h.Row.IncidentsJson = LanHealthEvidenceBuilder.StoredIncidents(h.Incidents);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "LAN Health: drop times on {Device} failed", device.Key);
            }
        }
    }

    /// <summary>
    /// Moves receive errors that came apart from a timed drop into their own Error burst (<see cref="LanHealthDropErrors"/>).
    /// Reads those links' own ports only, up to <see cref="LanHealthBurstLoad.MaxLinksPerHour"/> links an hour; past it, or
    /// when a read fails, the errors stay on the drop.
    /// </summary>
    private static async Task SplitDropErrorsAsync(HourInputs x, DateTime to, List<LinkHour> hours, PortReader read, ILogger logger, CancellationToken ct)
    {
        foreach (var h in hours.Where(h => LanHealthDropErrors.Hosts(h.Evidence.Link, h.Incidents).Count > 0).Take(LanHealthBurstLoad.MaxLinksPerHour))
        {
            var link = h.Evidence.Link;
            try
            {
                var samples = await ReadEndsAsync(read, link, x.Hour, to, LanHealthEvidenceBuilder.ReceiveErrorFields, x.NameMap);
                if (!LanHealthDropErrors.Split(link, h.Incidents, samples, x.Explain, x.NameMap, x.Hour, to)) continue;
                h.Row.ErrorBursts = h.Incidents.Where(i => !i.IsExplained && i.Kind == IncidentKind.ErrorBurst).Sum(i => i.Count);
                h.Row.IncidentsJson = LanHealthEvidenceBuilder.StoredIncidents(h.Incidents);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "LAN Health: error times around a drop on {Link} failed", link.Id);
            }
        }
    }

    /// <summary>
    /// Times each Error burst to the reading its counter rose at, with the link's load just before, from raw readings
    /// of that link's ports only. Up to <see cref="LanHealthBurstLoad.MaxLinksPerHour"/> links an hour.
    /// </summary>
    private static async Task AttachBurstLoadAsync(HourInputs x, DateTime to, List<LinkHour> hours, PortReader read, ILogger logger, CancellationToken ct)
    {
        var links = 0;
        foreach (var h in hours.Where(h => h.Incidents.Any(i => i.Kind == IncidentKind.ErrorBurst)))
        {
            if (++links > LanHealthBurstLoad.MaxLinksPerHour) break;
            var link = h.Evidence.Link;
            try
            {
                // From a little before the hour, so a rise at its first reading has the reading before it.
                var errors = await ReadEndsAsync(read, link, x.Hour - LanHealthBurstLoad.LeadIn, to, LanHealthEvidenceBuilder.ReceiveErrorFields, x.NameMap);
                var rises = new Dictionary<LinkSide, List<LanHealthBurstLoad.Rise>>();
                foreach (var side in h.Incidents.Where(i => i.Kind == IncidentKind.ErrorBurst).Select(LanHealthBurstLoad.SideOf).OfType<LinkSide>().Distinct())
                    rises[side] = LanHealthBurstLoad.Rises(link, side, errors, x.NameMap).Where(r => r.At >= x.Hour && r.At < to).ToList();
                var all = rises.Values.SelectMany(r => r).ToList();
                if (all.Count == 0) continue;
                var (from, until) = LanHealthBurstLoad.RateSpan(all);
                var rates = await ReadEndsAsync(read, link, from, until, LanHealthBurstLoad.RateFields, x.NameMap);
                if (LanHealthBurstLoad.Attach(link, h.Incidents, rises, rates, x.NameMap))
                    h.Row.IncidentsJson = LanHealthEvidenceBuilder.StoredIncidents(h.Incidents);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "LAN Health: Error burst load for {Link} failed", link.Id);
            }
        }
    }

    /// <summary>Raw readings of <paramref name="fields"/> on the link's own ports, as one-sample windows.</summary>
    private static async Task<List<MonitoringInfluxClient.PortFieldStats>> ReadEndsAsync(PortReader read, LinkRecord link,
        DateTime from, DateTime to, IReadOnlyList<string> fields, IReadOnlyDictionary<(string, string), int> nameMap)
    {
        var samples = new List<MonitoringInfluxClient.PortFieldStats>();
        var ends = new List<(LinkEnd End, string? Extra)> { (link.Upstream, null) };
        if (link.Kind == LinkKind.FabricWired) ends.Add((link.Downstream, LanHealthEvidenceBuilder.DownstreamExtraIfName(link)));
        foreach (var (end, extra) in ends)
        {
            if (!end.IsUniFi || end.DeviceMac.Length == 0) continue;
            var keys = LanHealthEvidenceBuilder.PortKeys(end, nameMap, extra);
            if (keys.Count == 0) continue;
            var raw = await read(end.DeviceMac, from, to, fields, keys);
            samples.AddRange(raw.Select(r => LanHealthBurstLoad.Sample(r.Time, end.DeviceMac, r.IfName, r.PortId, r.Field, r.Value)));
        }
        return samples;
    }
}
