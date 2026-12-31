using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>
/// Builds a LAN Health report from stored link hours: each link's evidence over the window is the
/// sum of its hours, its baseline the hours before, and the detectors and scorer run over that.
/// Pure, so the background roll-up, the live view and the tests share one path.
/// </summary>
public static class LanHealthReportBuilder
{
    /// <summary>Hours of history before the window that count as a link's own normal.</summary>
    public const int BaselineDays = 14;

    /// <summary>Exclusions that apply to a link (lanh-44).</summary>
    public static ExclusionLevel? ExclusionFor(LinkRecord link, IReadOnlyList<LanHealthExclusion> exclusions, bool scoreFabricOnly)
    {
        ExclusionLevel? level = null;
        void Take(int l) { var e = (ExclusionLevel)l; if (level == null || e > level) level = e; }
        foreach (var x in exclusions)
            if (Applies(link, x)) Take(x.Level);
        if (scoreFabricOnly && link.Kind == LinkKind.Access) Take((int)ExclusionLevel.ExcludeFromScore);
        // Fabric links can be muted but never excluded: a fabric fault hits everyone behind it.
        if (link.IsFabric && level == ExclusionLevel.ExcludeFromScore) level = ExclusionLevel.MuteAlerts;
        return level;
    }

    /// <summary>How long after an upgrade a link's new trouble still points at it.</summary>
    public static readonly TimeSpan UpgradeSuspectWindow = TimeSpan.FromDays(7);

    /// <summary>Mesh findings whose own onset an upgrade can explain: the backhaul's PHY rate fell.</summary>
    public static readonly IReadOnlySet<string> MeshRateClasses = RadioRateText.Classes;

    /// <summary>
    /// The upgrade a link's trouble started after: a rollout step on either device of the link that came back
    /// before the link's current run of drops or errors began (or, failing those, its mesh rate drop), within
    /// <see cref="UpgradeSuspectWindow"/>, with the link clean for at least a day before the upgrade (the alert says so).
    /// </summary>
    public static UpgradeSuspect? UpgradeSuspectFor(LinkHealth l, IEnumerable<NetworkOptimizer.Storage.Models.FirmwareRolloutStep> steps)
    {
        var faults = l.Findings.Any(f => f.Detector is Detectors.LinkDrops or Detectors.StableLinkErrors or Detectors.ErrorAsymmetry);
        // A rate drop carries no score points, so the link's own onset never includes it: use the finding's.
        var meshRateOnset = l.Findings.Where(f => MeshRateClasses.Contains(f.Class) && f.ClearedAt == null).Select(f => f.Onset).OfType<DateTime>().DefaultIfEmpty().Min();
        if ((faults ? l.Onset : meshRateOnset == default ? null : meshRateOnset) is not DateTime onset) return null;
        var step = steps
            .Where(s => s.BackAt is DateTime back && back <= onset && onset - back <= UpgradeSuspectWindow
                // A rate drop's onset is the hour after its last normal one, so the rate was normal through the upgrade.
                && (!faults || l.CleanDaysBefore is int clean && clean >= (onset - back).TotalDays + 1)
                && (LanLinkBuilder.Mac(s.DeviceMac) == l.Link.Upstream.DeviceMac || LanLinkBuilder.Mac(s.DeviceMac) == l.Link.Downstream.DeviceMac))
            .OrderByDescending(s => s.BackAt).FirstOrDefault();
        return step == null ? null : new UpgradeSuspect(step.Id, step.DeviceName, step.FromVersion, step.ToVersion,
            DateTime.SpecifyKind(step.BackAt!.Value, DateTimeKind.Utc), LanLinkBuilder.Mac(step.DeviceMac));
    }

    /// <summary>How far back a wired link's speed history goes, as Config Optimizer's WAN check.</summary>
    public static readonly TimeSpan SpeedHistoryLookback = TimeSpan.FromDays(30);

    /// <summary>
    /// Each wired fabric link's speed history from its stored hours (the hour's slowest speed), run through
    /// Config Optimizer's WAN check: a drop is two or more hours below the usual speed in a row.
    /// </summary>
    public static Dictionary<string, NetworkOptimizer.Diagnostics.Models.WanLinkSpeedHistory> SpeedHistories(
        IReadOnlyList<LinkRecord> links, IEnumerable<(string LinkId, DateTime Hour, int MinMbps)> hours,
        IReadOnlyDictionary<string, List<DateTime>>? settingChanges = null)
    {
        var byLink = hours.GroupBy(h => h.LinkId).ToDictionary(g => g.Key, g => g.OrderBy(h => h.Hour).Select(h => (h.Hour, h.MinMbps)).ToList());
        var result = new Dictionary<string, NetworkOptimizer.Diagnostics.Models.WanLinkSpeedHistory>();
        foreach (var l in links.Where(l => l.Kind == LinkKind.FabricWired))
            if (byLink.TryGetValue(l.Id, out var all) && WithoutSetSpeedHours(l, all, settingChanges?.GetValueOrDefault(l.Id)) is var w
                && w.Count > 0 && WanLinkSpeedHistoryReader.Summarize(l.Upstream.DeviceMac, l.Upstream.IfName ?? "",
                    w, TimeSpan.FromHours(1), SpeedHistoryLookback, minWindowsPerEpisode: 2) is { } h)
                result[l.Id] = h;
        return result;
    }

    /// <summary>
    /// The hours that say something about the link. A run below its usual speed that starts within an hour of a
    /// recorded speed setting change (the port's speed, autonegotiation, or profile, or its profile's speed) is the
    /// setting, not a drop: its hours at the run's own speed are left out like missing hours, and any below it stay.
    /// A port set by hand now leaves out a trailing run at its current speed, recorded or not.
    /// </summary>
    internal static List<(DateTime Hour, int MinMbps)> WithoutSetSpeedHours(LinkRecord link, List<(DateTime Hour, int MinMbps)> hours,
        IReadOnlyList<DateTime>? settingChanges)
    {
        if (hours.Count == 0) return hours;
        var usual = hours.Max(h => h.MinMbps);
        var keep = new List<(DateTime Hour, int MinMbps)>(hours.Count);
        var i = 0;
        while (i < hours.Count)
        {
            if (hours[i].MinMbps >= usual) { keep.Add(hours[i++]); continue; }
            var j = i;
            while (j < hours.Count && hours[j].MinMbps < usual) j++;
            var run = hours.GetRange(i, j - i);
            // The speed the run held most: what the setting gave it.
            var held = run.GroupBy(h => h.MinMbps).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).First().Key;
            var start = run[0].Hour;
            var set = settingChanges?.Any(t => t >= start.AddHours(-1) && t < start.AddHours(2)) == true
                || (j == hours.Count && link.Forced && link.SpeedMbps == held);
            keep.AddRange(set ? run.Where(h => h.MinMbps < held) : run);
            i = j;
        }
        return keep;
    }
    /// <summary>An SFP module on a link now: receive power, its best this week, and temperature.</summary>
    public sealed record SfpReading(double? RxDbm, double? RxBestDbm, double? TempC);

    /// <summary>
    /// The SFP reading for each link with a module at either end, from the live port tables and each module's best
    /// receive power this week (<paramref name="best"/>, keyed by device MAC and port index). Where both ends have
    /// one, the end receiving less light. A copper module (RJ45 or DAC) is no reading: it has no optics, and its
    /// DDM, where it reports any, is not light (an SFP-10G-T read 0 dBm unlinked and -4 dBm linked).
    /// </summary>
    public static Dictionary<string, SfpReading> SfpReadings(IReadOnlyList<LinkRecord> links, IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiDeviceResponse> devices,
        IReadOnlyDictionary<(string DeviceMac, string Port), double> best)
    {
        var ports = SfpPorts(devices);
        var result = new Dictionary<string, SfpReading>();
        foreach (var l in links.Where(l => l.Kind == LinkKind.FabricWired))
        {
            SfpReading? End(LinkEnd e)
            {
                if (e.PortIdx is not int idx || !ports.TryGetValue((e.DeviceMac, idx), out var p)) return null;
                if (NetworkOptimizer.Core.Helpers.NetworkFormatHelpers.IsCopperSfp(p.SfpPart, p.SfpCompliance)) return null;
                var key = (e.DeviceMac, idx.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return new SfpReading(p.SfpRxPower, best.TryGetValue(key, out var b) ? b : null, p.SfpTemperature);
            }
            var up = End(l.Upstream);
            var down = End(l.Downstream);
            var pick = up == null ? down : down == null ? up : (down.RxDbm ?? 0) < (up.RxDbm ?? 0) ? down : up;
            if (pick != null) result[l.Id] = pick;
        }
        return result;
    }

    /// <summary>Every port holding a module, by device MAC and port index.</summary>
    private static Dictionary<(string Mac, int PortIdx), NetworkOptimizer.UniFi.Models.SwitchPort> SfpPorts(IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiDeviceResponse> devices) =>
        devices.Where(d => !string.IsNullOrEmpty(d.Mac))
            .SelectMany(d => (d.PortTable ?? []).Where(p => p.SfpFound == true).Select(p => (Mac: LanLinkBuilder.Mac(d.Mac), Port: p)))
            .GroupBy(x => (x.Mac, x.Port.PortIdx)).ToDictionary(g => g.Key, g => g.First().Port);

    /// <summary>The SFP Stats key for a module: device MAC and port index, as the SFP series names it.</summary>
    public static string SfpModuleKey(string deviceMac, string portName) =>
        $"{deviceMac.Replace("-", ":").ToLowerInvariant()}:{portName}";

    /// <summary>
    /// The link each switch or gateway port is on, by <see cref="SfpModuleKey"/>, for SFP Stats' links to LAN Health: both
    /// ends of a wired fabric link and the port of an access link. A mesh link has no port.
    /// </summary>
    public static Dictionary<string, string> PortLinks(IReadOnlyList<LinkRecord> links)
    {
        var result = new Dictionary<string, string>();
        void Add(LinkEnd e, string id)
        {
            if (e.PortIdx is int idx && e.DeviceMac.Length > 0)
                result.TryAdd(SfpModuleKey(e.DeviceMac, idx.ToString(System.Globalization.CultureInfo.InvariantCulture)), id);
        }
        // Fabric first: a port that also reads as an access port belongs to its fabric link.
        foreach (var l in links.Where(l => l.Kind == LinkKind.FabricWired)) { Add(l.Upstream, l.Id); Add(l.Downstream, l.Id); }
        foreach (var l in links.Where(l => l.Kind == LinkKind.Access)) Add(l.Upstream, l.Id);
        return result;
    }

    /// <summary>
    /// The module at each end of each wired fabric or access link with one at either end, for the Both Ends card.
    /// <paramref name="monitored"/> holds the <see cref="SfpModuleKey"/> of every module marked Monitored on SFP Stats.
    /// </summary>
    public static Dictionary<string, (SfpEnd Up, SfpEnd Down)> SfpEnds(IReadOnlyList<LinkRecord> links,
        IReadOnlyList<NetworkOptimizer.UniFi.Models.UniFiDeviceResponse> devices, IReadOnlySet<string> monitored)
    {
        var ports = SfpPorts(devices);
        SfpEnd End(LinkEnd e)
        {
            if (e.PortIdx is not int idx || !ports.TryGetValue((e.DeviceMac, idx), out var p)) return SfpEnd.None;
            var key = SfpModuleKey(e.DeviceMac, idx.ToString(System.Globalization.CultureInfo.InvariantCulture));
            // Copper keeps its temperature, never its receive power: there is no light to read.
            return NetworkOptimizer.Core.Helpers.NetworkFormatHelpers.IsCopperSfp(p.SfpPart, p.SfpCompliance)
                ? new SfpEnd(SfpEndKind.Copper, null, p.SfpTemperature, key, monitored.Contains(key))
                : new SfpEnd(SfpEndKind.Optical, p.SfpRxPower, p.SfpTemperature, key, monitored.Contains(key));
        }
        var result = new Dictionary<string, (SfpEnd, SfpEnd)>();
        foreach (var l in links.Where(l => l.Kind is LinkKind.FabricWired or LinkKind.Access))
        {
            // An access link's far end is a client: no port of ours to read.
            var (up, down) = (End(l.Upstream), l.Kind == LinkKind.Access ? SfpEnd.None : End(l.Downstream));
            if (up.Kind != SfpEndKind.None || down.Kind != SfpEndKind.None) result[l.Id] = (up, down);
        }
        return result;
    }

    /// <summary>
    /// The Exclusion card's choices for a link, value then label: the link itself ("This link" on a mesh backhaul,
    /// which has no port), its port profile, each UniFi end by its name, and every access port.
    /// </summary>
    public static List<(string Value, string Label)> ExclusionChoices(LinkRecord link)
    {
        var choices = new List<(string, string)> { ("port", link.IsMesh ? "This link" : "This port") };
        if (!string.IsNullOrEmpty(link.UpstreamPort.PortProfileId))
            choices.Add(("profile", string.IsNullOrWhiteSpace(link.UpstreamPort.PortProfileName) ? "Its port profile" : $"Port profile: {link.UpstreamPort.PortProfileName}"));
        if (link.Upstream.IsUniFi && link.Upstream.DeviceMac.Length > 0) choices.Add(("device-up", link.Upstream.DeviceName));
        if (link.Downstream.IsUniFi && link.Downstream.DeviceMac.Length > 0) choices.Add(("device-down", link.Downstream.DeviceName));
        if (!link.IsFabric) choices.Add(("access-all", "All access ports on this site"));
        return choices;
    }

    /// <summary>The exclusion an <see cref="ExclusionChoices"/> value saves: its scope and key.</summary>
    public static (string Scope, string Key) ExclusionTarget(LinkRecord link, string choice) => choice switch
    {
        "profile" => ("profile", link.UpstreamPort.PortProfileId ?? ""),
        "device-up" => ("device", link.Upstream.DeviceMac),
        "device-down" => ("device", link.Downstream.DeviceMac),
        "access-all" => ("access-all", ""),
        _ => ("port", link.Id),
    };

    /// <summary>Whether an exclusion covers the link: its port, its port profile, either device, or every access port.</summary>
    public static bool Applies(LinkRecord link, LanHealthExclusion x) => x.Scope switch
    {
        "port" => x.Key == link.Id,
        "device" => string.Equals(x.Key, link.Upstream.DeviceMac, StringComparison.OrdinalIgnoreCase)
            || string.Equals(x.Key, link.Downstream.DeviceMac, StringComparison.OrdinalIgnoreCase),
        "profile" => !string.IsNullOrEmpty(link.UpstreamPort.PortProfileId) && x.Key == link.UpstreamPort.PortProfileId,
        "access-all" => link.Kind == LinkKind.Access,
        _ => false,
    };

    /// <summary>One link's evidence over a window, from its stored hours.</summary>
    public static LinkEvidence EvidenceFromRows(LinkRecord link, IReadOnlyList<LanHealthLinkHour> rows, IReadOnlyList<LanHealthLinkHour> baseline,
        DateTime from, DateTime to, int? historyDays, LinkRecord? parent = null,
        IReadOnlyList<LanHealthLinkHour>? parentRows = null, IReadOnlyList<LanHealthLinkHour>? parentBaseline = null, SfpReading? sfp = null,
        NetworkOptimizer.Diagnostics.Models.WanLinkSpeedHistory? speedHistory = null)
    {
        var parentLoss = parentRows?.Where(r => r.ProbeLossPct != null).Select(r => r.ProbeLossPct!.Value).ToList();
        var (retryPct, attempts) = RetryPct(rows);
        var (retryBase, baseAttempts) = RetryPct(baseline);
        var (childRetry, _) = RetryPct(rows, child: true);
        var (childBase, childBaseAttempts) = RetryPct(baseline, child: true);
        // The median hour by distance from weak, so one bad hour does not stand for the window.
        var worst = rows.Where(r => r.MeshWorstSignalDbm != null && r.MeshWorstSignalRadio != null)
            .OrderBy(r => r.MeshWorstSignalDbm!.Value - NetworkOptimizer.WiFi.Helpers.SignalClassification.WeakBelowDbm(LanHealthDetectors.SignalBand(r.MeshWorstSignalRadio!)))
            .ToList() is { Count: > 0 } ws ? ws[ws.Count / 2] : null;
        double? Sum(Func<LanHealthLinkHour, double?> f) => rows.Any(r => f(r) != null) ? rows.Sum(r => f(r) ?? 0) : null;
        var upBlind = rows.Count > 0 && rows.All(r => r.UpErrorsBlind);
        // A blind end's 0 proves nothing, but a count it reported is still errors.
        var upRx = Sum(r => r.UpRxErrors);
        var speeds = rows.Where(r => r.SpeedMinMbps is > 0)
            .SelectMany(r => new[] { new SpeedReading(r.HourStart, r.SpeedMinMbps!.Value, null, LinkSource.PortTableState),
                new SpeedReading(r.HourStart.AddMinutes(59), r.SpeedMaxMbps ?? r.SpeedMinMbps!.Value, null, LinkSource.PortTableState) })
            .ToList();
        var usual = UsualSpeed(link, baseline.Concat(rows));
        return new LinkEvidence
        {
            Link = link,
            From = from,
            To = to,
            Upstream = new EndCounters
            {
                RxErrors = upBlind && upRx is not > 0 ? null : upRx,
                TxErrors = Sum(r => r.UpTxErrors),
                TxDiscards = Sum(r => r.UpTxDiscards),
                RxPackets = Sum(r => r.UpRxPackets),
                TxPackets = Sum(r => r.UpTxPackets),
                LateCollisions = Sum(r => r.LateCollisions),
                StpChanges = Sum(r => r.StpChanges),
                ErrorsBlind = upBlind,
            },
            Downstream = new EndCounters
            {
                RxErrors = Sum(r => r.DownRxErrors),
                TxErrors = Sum(r => r.DownTxErrors),
                TxDiscards = Sum(r => r.DownTxDiscards),
                RxPackets = Sum(r => r.DownRxPackets),
                TxPackets = Sum(r => r.DownTxPackets),
            },
            Hours = rows.OrderBy(r => r.HourStart).Select(Sample).ToList(),
            BaselineHours = baseline.OrderBy(r => r.HourStart).Select(Sample).ToList(),
            Speeds = speeds,
            UsualSpeedMbps = usual > 0 ? usual : null,
            Mesh = rows.Where(r => r.MeshSignalDbm != null || r.MeshTxRateKbps != null)
                .Select(r => new MeshReading(r.HourStart, r.MeshSignalDbm, r.MeshTxRateKbps, r.MloMembers, r.ParentMac, MloRateJson.Deserialize(r.MloRatesJson), r.MeshWorstSignalDbm != null)).ToList(),
            MeshBaseline = baseline.Where(r => r.MeshSignalDbm != null || r.MeshTxRateKbps != null)
                .Select(r => new MeshReading(r.HourStart, r.MeshSignalDbm, r.MeshTxRateKbps, r.MloMembers, r.ParentMac, MloRateJson.Deserialize(r.MloRatesJson), r.MeshWorstSignalDbm != null)).ToList(),
            MeshSignalSince = link.IsMesh ? AfterLastBasisChange(rows.Concat(baseline)) : null,
            MeshRestart = link.IsMesh ? SignalRestart(rows.Concat(baseline)) : null,
            MeshSignalBasis = link.IsMesh ? rows.Concat(baseline).Where(r => r.MeshSignalBasis != null).MaxBy(r => r.HourStart)?.MeshSignalBasis : null,
            PoeDraw = rows.Where(r => r.PoeWattsMin != null).SelectMany(r => new[] { (r.HourStart, r.PoeWattsMin!.Value), (r.HourStart.AddMinutes(30), r.PoeWattsMax ?? r.PoeWattsMin!.Value) }).ToList(),
            ProbeLossPct = rows.Any(r => r.ProbeLossPct != null) ? rows.Where(r => r.ProbeLossPct != null).Average(r => r.ProbeLossPct!.Value) : null,
            ParentProbeLossPct = parentLoss is { Count: > 0 } ? parentLoss.Average() : null,
            ParentName = parent?.Downstream.DeviceName,
            RttGapMs = MedianGap(rows, parentRows, 1),
            RttGapBaselineMs = MedianGap(baseline, parentBaseline, 24),
            MeshRetryPct = retryPct,
            MeshTxAttempts = attempts,
            MeshRetryPctBaseline = baseAttempts >= MeshRetryMinAttempts * 4 ? retryBase : null,
            MeshTxDropped = rows.Sum(r => r.MeshTxDropped ?? 0),
            SpeedHistory = speedHistory,
            SfpRxPowerDbm = sfp?.RxDbm,
            SfpRxPowerBestDbm = sfp?.RxBestDbm,
            SfpTemperatureC = sfp?.TempC,
            MeshChildRetryPct = childRetry,
            MeshChildRetryPctBaseline = childBaseAttempts >= MeshRetryMinAttempts * 4 ? childBase : null,
            MeshChildTxDropped = rows.Sum(r => r.MeshChildTxDropped ?? 0),
            MeshWorstSignalDbm = worst?.MeshWorstSignalDbm,
            MeshWorstSignalRadio = worst?.MeshWorstSignalRadio,
            MeshWorstSignalAtParent = worst?.MeshWorstSignalAtParent == true,
            HistoryDays = historyDays,
        };
    }

    /// <summary>Hours with no measured signal after which a lower one is a new placement, not a drop. A reboot, an upgrade, or a short power cut stays under it.</summary>
    public const int MeshRestartGapHours = 6;
    /// <summary>The measured hours on each side of a gap that its levels are read from.</summary>
    private const int MeshRestartLevelHours = 24;

    /// <summary>
    /// The latest gap of <see cref="MeshRestartGapHours"/> or more that a mesh backhaul's signal came back from at least
    /// <see cref="LanHealthDetectors.MeshSignalDropDb"/> lower; null when none. Readings before a known basis change are left out.
    /// </summary>
    internal static MeshSignalRestart? SignalRestart(IEnumerable<LanHealthLinkHour> hours)
    {
        var all = hours.ToList();
        var basis = AfterLastBasisChange(all);
        // Only a measured hour counts: an hour with no telemetry stores the live signal.
        var measured = all.Where(r => r.MeshSignalDbm != null && r.MeshWorstSignalDbm != null && (basis == null || r.HourStart >= basis))
            .OrderBy(r => r.HourStart).ToList();
        MeshSignalRestart? latest = null;
        var start = 0;
        for (var i = 1; i < measured.Count; i++)
        {
            var gap = (int)Math.Round((measured[i].HourStart - measured[i - 1].HourStart).TotalHours) - 1;
            if (gap < MeshRestartGapHours) continue;
            double Level(IEnumerable<LanHealthLinkHour> side) => LanHealthDetectors.Median(side.Select(r => (double)r.MeshSignalDbm!.Value))!.Value;
            var before = Level(measured.Take(i).Skip(Math.Max(start, i - MeshRestartLevelHours)));
            var after = Level(measured.Skip(i).Take(MeshRestartLevelHours));
            if (before - after < LanHealthDetectors.MeshSignalDropDb) continue;
            latest = new MeshSignalRestart(measured[i].HourStart, gap, before, after);
            start = i;
        }
        return latest;
    }

    /// <summary>
    /// The first hour after the latest hour an end booted across a known basis change (<see cref="MeshSignalBasis"/>);
    /// null when none. Any other firmware change keeps the comparison.
    /// </summary>
    internal static DateTime? AfterLastBasisChange(IEnumerable<LanHealthLinkHour> hours) =>
        hours.Where(r => r.MeshSignalBasis != null).Select(r => (DateTime?)r.HourStart).Max()?.AddHours(1);

    /// <summary>
    /// The fastest speed the link reached over its hours: its usual speed. A wired fabric link's id names both devices,
    /// so a new device is a new link. An access port keeps its id, so only the current occupant's hours count: back
    /// from the latest until the client changes (by MAC, or by name on rows stored before the MAC was), less the
    /// first of them, the swap hour, whose speed is partly the previous client's.
    /// </summary>
    internal static int UsualSpeed(LinkRecord link, IEnumerable<LanHealthLinkHour> hours)
    {
        if (link.Kind != LinkKind.Access) return hours.Select(r => r.SpeedMaxMbps).OfType<int>().DefaultIfEmpty().Max();
        bool Same(LanHealthLinkHour r) => r.ClientMac != null && link.ClientMac != null
            ? string.Equals(r.ClientMac, link.ClientMac, StringComparison.OrdinalIgnoreCase)
            : r.Name == null || r.Name == link.Name;
        var ordered = hours.OrderByDescending(r => r.HourStart).ToList();
        var occupant = ordered.TakeWhile(Same).ToList();
        if (occupant.Count < ordered.Count && occupant.Count > 0) occupant.RemoveAt(occupant.Count - 1);
        return occupant.Select(r => r.SpeedMaxMbps).OfType<int>().DefaultIfEmpty().Max();
    }

    /// <summary>Transmit attempts below which a retry rate is noise.</summary>
    internal const double MeshRetryMinAttempts = 100_000;

    /// <summary>Retries over attempts across the hours, percent, with the attempts behind it: the parent's side, or the child's.</summary>
    internal static (double? Pct, double Attempts) RetryPct(IReadOnlyList<LanHealthLinkHour> rows, bool child = false)
    {
        var hours = rows.Select(r => child ? (Retries: r.MeshChildTxRetries, Attempts: r.MeshChildTxAttempts) : (Retries: r.MeshTxRetries, Attempts: r.MeshTxAttempts))
            .Where(h => h.Attempts is > 0 && h.Retries != null).ToList();
        var attempts = hours.Sum(h => h.Attempts!.Value);
        return (attempts >= MeshRetryMinAttempts ? 100 * hours.Sum(h => h.Retries!.Value) / attempts : null, attempts);
    }

    /// <summary>
    /// Median of each hour's probe RTT minus the parent's in the same hour, over hours that have both (or the link's own
    /// RTT when there is no parent probe). Null below <paramref name="minHours"/> such hours.
    /// </summary>
    internal static double? MedianGap(IReadOnlyList<LanHealthLinkHour> rows, IReadOnlyList<LanHealthLinkHour>? parentRows, int minHours)
    {
        var parentByHour = (parentRows ?? []).Where(r => r.ProbeRttMs != null).GroupBy(r => r.HourStart).ToDictionary(g => g.Key, g => g.First().ProbeRttMs!.Value);
        var gaps = rows.Where(r => r.ProbeRttMs != null)
            .Select(r => parentRows == null ? r.ProbeRttMs : parentByHour.TryGetValue(r.HourStart, out var p) ? r.ProbeRttMs - p : null)
            .OfType<double>().OrderBy(v => v).ToList();
        return gaps.Count >= minHours ? gaps[gaps.Count / 2] : null;
    }

    private static LinkHourSample Sample(LanHealthLinkHour r) => new(r.HourStart, r.MaxInBps, r.MaxOutBps, r.MeanInBps, r.MeanOutBps,
        r.BroadcastPps, r.MulticastPps, r.PacketsPps, (r.UpTxDiscards ?? 0) + (r.DownTxDiscards ?? 0), (r.UpRxErrors ?? 0) + (r.DownRxErrors ?? 0),
        (r.UpTxPackets ?? 0) + (r.DownTxPackets ?? 0));

    /// <summary>
    /// Clean days of history before the current run of trouble began (<see cref="TroubleSince"/>): how far
    /// back the stored hours go with none, so a finding can say "with none in the N days before".
    /// </summary>
    public static int? CleanDaysBefore(IReadOnlyList<LanHealthLinkHour> rows, IReadOnlyList<LanHealthLinkHour> baseline)
    {
        if (TroubleSince(rows, baseline) is not DateTime since || baseline.Count == 0) return null;
        var first = new DateTime(since.Year, since.Month, since.Day, since.Hour, 0, 0, DateTimeKind.Utc);
        var before = rows.Concat(baseline).Where(r => r.HourStart < first).OrderByDescending(r => r.HourStart).ToList();
        if (before.Count == 0) return null;
        var dirty = before.FirstOrDefault(InRun);
        var cleanFrom = dirty?.HourStart ?? before[^1].HourStart;
        var days = (int)Math.Floor((first - cleanFrom).TotalDays);
        return days >= 1 ? days : null;
    }

    /// <summary>
    /// Each scored finding's cost to the LAN Health Score: the score with that one finding removed,
    /// less the score now. Findings combine multiplicatively, so the costs do not sum to the total.
    /// </summary>
    internal static void ScoreImpacts(LanHealthReport report)
    {
        if (report.Score is not double now) return;
        foreach (var l in report.Links)
        {
            var saved = l.Score;
            foreach (var f in l.Findings.Where(f => f.Points > 0))
            {
                l.Score = l.Exclusion == ExclusionLevel.ExcludeFromScore ? 100 : LanHealthScorer.LinkScore(l.Findings.Where(o => !ReferenceEquals(o, f)));
                f.ScoreImpact = Math.Max(0, (LanHealthScorer.SiteScore(report.Links) ?? now) - now);
            }
            l.Score = saved;
        }
    }

    /// <summary>A gap this long without a drop or loss burst ends a chronic fault, for Link Flapping's duration weight.</summary>
    internal static readonly TimeSpan RunGap = TimeSpan.FromDays(3);

    /// <summary>Quiet hours that end the current run of trouble: the next incident starts a new one.</summary>
    internal static readonly TimeSpan QuietReset = TimeSpan.FromHours(24);

    private static bool Trouble(LanHealthLinkHour r) => r.Drops + r.Relinks + r.LossBursts > 0;

    private static bool InRun(LanHealthLinkHour r) => r.Drops + r.Relinks + r.LossBursts + r.ErrorBursts > 0;

    /// <summary>
    /// When the link's current run of trouble began: back from its latest unexplained drop, relink, loss or error
    /// burst in the window, through the stored history, until <see cref="QuietReset"/> of quiet hours.
    /// </summary>
    public static DateTime? TroubleSince(IReadOnlyList<LanHealthLinkHour> rows, IReadOnlyList<LanHealthLinkHour> baseline)
    {
        var start = rows.Where(InRun).OrderByDescending(r => r.HourStart).FirstOrDefault();
        if (start == null) return null;
        foreach (var r in rows.Concat(baseline).Where(r => InRun(r) && r.HourStart < start.HourStart).OrderByDescending(r => r.HourStart))
        {
            if (start.HourStart - r.HourStart - TimeSpan.FromHours(1) >= QuietReset) break;
            start = r;
        }
        return LanHealthIncidentJson.Deserialize(start.IncidentsJson)
            .Where(i => !i.IsExplained && i.Kind is IncidentKind.Drop or IncidentKind.Relink or IncidentKind.LossBurst or IncidentKind.ErrorBurst)
            .Select(i => (DateTime?)i.Start).Min() ?? start.HourStart;
    }

    /// <summary>
    /// When the link's chronic fault began: from the first unexplained drop or loss burst in the window, back
    /// through the stored history (14 days) until a gap of <see cref="RunGap"/> with none.
    /// </summary>
    public static DateTime? ChronicSince(IReadOnlyList<LanHealthLinkHour> rows, IReadOnlyList<LanHealthLinkHour> baseline)
    {
        var start = rows.Where(Trouble).OrderBy(r => r.HourStart).FirstOrDefault();
        if (start == null) return null;
        foreach (var r in baseline.Where(r => Trouble(r) && r.HourStart < start.HourStart).OrderByDescending(r => r.HourStart))
        {
            if (start.HourStart - r.HourStart > RunGap) break;
            start = r;
        }
        return LanHealthIncidentJson.Deserialize(start.IncidentsJson).Where(i => !i.IsExplained).Select(i => (DateTime?)i.Start).Min()
            ?? start.HourStart;
    }

    /// <summary>
    /// Whether an incident takes a speed test out of the norm comparison. A Discard burst never does: a test at line rate
    /// makes its own. An Error burst spans its whole hour, so it does only when the link counted errors during the test.
    /// </summary>
    internal static bool MarksSpeedTest(LinkIncident i, LinkSpeedTest t)
    {
        if (i.IsExplained) return false;
        return i.Kind switch
        {
            IncidentKind.DiscardBurst => false,
            IncidentKind.ErrorBurst => t.ErrorsDuring && t.Span.Start <= i.End && t.Span.End >= i.Start,
            _ => t.At >= i.Start.AddMinutes(-1) && t.At <= i.End.AddMinutes(1),
        };
    }

    /// <summary>The WAN tests an incident marks, each with the incident that marked it.</summary>
    internal static List<LinkSpeedTest> WanTestsDuring(IReadOnlyList<LinkSpeedTest>? tests, IReadOnlyList<LinkIncident> incidents) =>
        tests == null ? [] : tests.Select(t => t with { MarkedBy = incidents.FirstOrDefault(i => MarksSpeedTest(i, t)) })
            .Where(t => t.MarkedBy != null).OrderBy(t => t.At).ToList();

    /// <summary>Per-link findings judged on the link's speed or MAC table as it is now, so never raised over a past window.</summary>
    private static readonly HashSet<int> ReadsNow =
        [Detectors.SpeedDownshift, Detectors.BelowCapability, Detectors.AccessDegraded, Detectors.HiddenSwitch];

    /// <summary>The report over [from, to); <paramref name="past"/> when that ended before now.</summary>
    public static LanHealthReport Build(
        IReadOnlyList<LinkRecord> links,
        IReadOnlyDictionary<string, List<LanHealthLinkHour>> rows,
        IReadOnlyDictionary<string, List<LanHealthLinkHour>> baseline,
        IReadOnlyList<LanHealthExclusion> exclusions,
        bool scoreFabricOnly,
        Func<IReadOnlyList<LinkHealth>, IReadOnlyDictionary<string, LinkEvidence>, SiteEvidence>? site,
        FindingText text,
        DateTime from, DateTime to,
        IReadOnlyDictionary<string, List<LinkSpeedTest>>? speedTests = null,
        IReadOnlyDictionary<string, SfpReading>? sfp = null,
        IReadOnlyDictionary<string, NetworkOptimizer.Diagnostics.Models.WanLinkSpeedHistory>? speedHistory = null,
        IReadOnlyDictionary<string, (SfpEnd Up, SfpEnd Down)>? sfpEnds = null,
        IReadOnlyDictionary<string, List<LinkChange>>? changes = null,
        IReadOnlyList<RadioRateFinding>? radioRate = null,
        IReadOnlyDictionary<string, List<LinkSpeedTest>>? wanTests = null,
        IReadOnlyDictionary<string, List<LinkRepair>>? repairs = null,
        bool past = false)
    {
        var report = new LanHealthReport { From = from, To = to, Ready = rows.Count > 0 };
        var evidence = new Dictionary<string, LinkEvidence>();
        foreach (var link in links)
        {
            var linkRows = rows.GetValueOrDefault(link.Id) ?? [];
            var linkBase = baseline.GetValueOrDefault(link.Id) ?? [];
            var incidents = linkRows.SelectMany(r => LanHealthIncidentJson.Deserialize(r.IncidentsJson)).OrderBy(i => i.Start).ToList();
            // The fabric link into this link's upstream device: its probes separate this hop's loss and RTT from upstream.
            var parent = link.IsMesh ? links.FirstOrDefault(l => l.IsFabric && string.Equals(l.Downstream.DeviceMac, link.Upstream.DeviceMac, StringComparison.OrdinalIgnoreCase)) : null;
            var ev = EvidenceFromRows(link, linkRows, linkBase, from, to, CleanDaysBefore(linkRows, linkBase), parent,
                parent == null ? null : rows.GetValueOrDefault(parent.Id) ?? [], parent == null ? null : baseline.GetValueOrDefault(parent.Id) ?? [],
                sfp?.GetValueOrDefault(link.Id), speedHistory?.GetValueOrDefault(link.Id));
            ev.Changes = changes?.GetValueOrDefault(link.Id) ?? [];
            ev.Repairs = repairs?.GetValueOrDefault(link.Id) ?? [];
            ev.RadioRate = radioRate;
            ev.TroubleSince = TroubleSince(linkRows, linkBase);
            ev.ChronicSince = ChronicSince(linkRows, linkBase);
            // A test that ran during an incident on the link is kept on the link but out of the norm comparison.
            if (speedTests != null && speedTests.TryGetValue(link.Id, out var tests))
                ev.SpeedTests.AddRange(tests.Select(t =>
                {
                    var marker = incidents.FirstOrDefault(i => MarksSpeedTest(i, t));
                    return t with { DuringIncident = marker != null, MarkedBy = marker };
                }));
            evidence[link.Id] = ev;
            var findings = LanHealthDetectors.Run(ev, incidents, text);
            if (past) findings.RemoveAll(f => ReadsNow.Contains(f.Detector));
            var health = new LinkHealth
            {
                Link = link,
                Incidents = incidents,
                Findings = findings,
                Changes = ev.Changes,
                Repairs = ev.Repairs,
                Coverage = CoverageFromRows(linkRows),
                ErrorsUpstreamRx = ev.Upstream.RxErrors ?? 0,
                ErrorsDownstreamRx = ev.Downstream.RxErrors ?? 0,
                DiscardsUpstreamTx = ev.Upstream.TxDiscards ?? 0,
                DiscardsDownstreamTx = ev.Downstream.TxDiscards ?? 0,
                ProbeLossPct = ev.ProbeLossPct,
                Exclusion = ExclusionFor(link, exclusions, scoreFabricOnly),
                // Reaches back past the window to where the run of trouble began.
                // A signal drop dates the link only when nothing else does: the clean days and the upgrade suspect read from incidents.
                Onset = findings.Where(f => f.Points > 0 && f.Class != LanHealthDetectors.MeshSignalDropClass).Select(f => f.Onset).OfType<DateTime>().DefaultIfEmpty().Min() is var o && o != default
                    ? (ev.TroubleSince is DateTime ts && ts < o ? ts : o)
                    : findings.FirstOrDefault(f => f.Class == LanHealthDetectors.MeshSignalDropClass)?.Onset,
                CleanDaysBefore = ev.HistoryDays,
                UpLinkDownCount = linkRows.LastOrDefault(r => r.UpLinkDownCount != null)?.UpLinkDownCount,
                DownLinkDownCount = linkRows.LastOrDefault(r => r.DownLinkDownCount != null)?.DownLinkDownCount,
                DownCarrierChanges = linkRows.LastOrDefault(r => r.DownCarrierChanges != null)?.DownCarrierChanges,
                PoeWatts = (past ? null : link.UpstreamPort.PoePowerW) ?? linkRows.LastOrDefault(r => r.PoeWattsMax != null)?.PoeWattsMax,
                PoePeakWatts = linkRows.LastOrDefault(r => r.PoeWattsMax != null)?.PoeWattsMax,
                MeshRetryPct = ev.MeshRetryPct,
                MeshChildRetryPct = ev.MeshChildRetryPct,
                MeshTxDropped = link.IsMesh && linkRows.Any(r => r.MeshTxDropped != null) ? ev.MeshTxDropped : null,
                MeshChildTxDropped = link.IsMesh && linkRows.Any(r => r.MeshChildTxDropped != null) ? ev.MeshChildTxDropped : null,
                MeshReassociations = link.IsMesh && linkRows.Count > 0 ? linkRows.Sum(r => r.MeshReassociations) : null,
                MeshWorstSignalDbm = ev.MeshWorstSignalDbm,
                MeshWorstSignalRadio = ev.MeshWorstSignalRadio,
                MeshWorstSignalAtParent = ev.MeshWorstSignalAtParent,
                SpeedTests = ev.SpeedTests.OrderByDescending(t => t.At).ToList(),
                // Never in the evidence: a WAN test is Timeline context, never a reading of the link.
                WanTestsDuring = WanTestsDuring(wanTests?.GetValueOrDefault(link.Id), incidents),
                Sfp = sfpEnds != null && sfpEnds.TryGetValue(link.Id, out var ends) ? ends : null,
            };
            health.Score = health.Exclusion == ExclusionLevel.ExcludeFromScore ? 100 : LanHealthScorer.LinkScore(findings);
            report.Links.Add(health);
        }

        if (site != null)
        {
            var siteFindings = LanSiteDetectors.Run(site(report.Links, evidence));
            foreach (var f in siteFindings)
            {
                var owner = report.Links.FirstOrDefault(l => l.Link.Id == f.LinkId);
                if (owner != null)
                {
                    owner.Findings.Add(f);
                    if (f.Points > 0 && owner.Exclusion != ExclusionLevel.ExcludeFromScore) owner.Score = LanHealthScorer.LinkScore(owner.Findings);
                }
                else report.Findings.Add(f);
            }
        }

        foreach (var l in report.Links) l.Status = LanHealthScorer.Status(l);
        report.Findings.InsertRange(0, report.Links.Where(l => l.Exclusion != ExclusionLevel.ExcludeFromScore).SelectMany(l => l.Findings));
        report.Findings.Sort((a, b) => b.Points != a.Points ? b.Points.CompareTo(a.Points) : b.Severity.CompareTo(a.Severity));
        report.Score = LanHealthScorer.SiteScore(report.Links);
        ScoreImpacts(report);
        // Biggest cost to the LAN Health Score first: the order matches the numbers shown.
        report.Findings.Sort((a, b) => b.ScoreImpact != a.ScoreImpact ? b.ScoreImpact.CompareTo(a.ScoreImpact)
            : b.Points != a.Points ? b.Points.CompareTo(a.Points) : b.Severity.CompareTo(a.Severity));
        report.FabricLinks = report.Links.Count(l => l.Link.IsFabric);
        report.AccessPorts = report.Links.Count(l => !l.Link.IsFabric);
        report.Incidents = (int)report.Links.Sum(l => l.Incidents.Where(i => !i.IsExplained && i.Kind != IncidentKind.DiscardBurst).Sum(i => i.Count));
        report.Explained = (int)report.Links.Sum(l => l.Incidents.Where(i => i.IsExplained).Sum(i => i.Count));
        return report;
    }

    /// <summary>Coverage summed over the window's hours.</summary>
    public static List<SourceCoverage> CoverageFromRows(IReadOnlyList<LanHealthLinkHour> rows)
    {
        var bySource = new Dictionary<LinkSource, (int Caught, int Total, bool Observing, DateTime? Since)>();
        foreach (var r in rows.OrderBy(r => r.HourStart))
            foreach (var c in LanHealthIncidentJson.DeserializeCoverage(r.CoverageJson))
            {
                var s = (LinkSource)c.Source;
                var cur = bySource.GetValueOrDefault(s);
                bySource[s] = (cur.Caught + c.Caught, cur.Total + c.Total, cur.Observing || c.Observing,
                    cur.Since ?? (c.Observing ? r.HourStart : null));
            }
        return bySource.Select(kv => new SourceCoverage(kv.Key, kv.Value.Caught, kv.Value.Total, kv.Value.Observing, kv.Value.Since)).ToList();
    }

    /// <summary>Seconds a drop costs the clients behind it: an AP's clients reassociate and renew; a wired client relinks.</summary>
    internal const double ApDropDisruptionSeconds = 60, WiredDropDisruptionSeconds = 10;

    /// <summary>
    /// The hourly cost of an unstable link while its Link Flapping finding is open, by severity, before
    /// the client share. It is a condition, like Wi-Fi satisfaction: the link is unreliable between drops too.
    /// </summary>
    internal static double ConditionCost(FindingSeverity severity) => severity switch
    {
        FindingSeverity.Critical => 0.3,
        FindingSeverity.Warning => 0.15,
        _ => 0.05,
    };

    /// <summary>
    /// Findings that make a link unstable for every hour they are open: Link Flapping only. Link errors already
    /// cost every hour through the error rate, so a condition on them would count them twice.
    /// </summary>
    internal static bool IsUnstable(LinkFinding f) => f.Detector is Detectors.LinkDrops;

    /// <summary>
    /// Link Errors findings: their condition stands in for the error rate in an hour whose rate is under the floor (a rare
    /// burst that still marks a fault), and is never added to it.
    /// </summary>
    internal static bool IsErrorFinding(LinkFinding f) => f.Detector is Detectors.StableLinkErrors or Detectors.ErrorAsymmetry;

    /// <summary>Points at which a Link Flapping finding carries its full condition cost.</summary>
    internal const double ConditionFullPoints = 20;

    /// <summary>
    /// An open finding's hourly condition: <see cref="ConditionCost"/> scaled by its points, and decayed by the
    /// time since its latest incident (<see cref="LanHealthScorer.QuietFactor"/>).
    /// </summary>
    internal static double Condition(LinkFinding f, DateTime? at, FindingSeverity? asSeverity = null)
    {
        if (f.ClearedAt != null) return 0;
        var cost = ConditionCost(asSeverity ?? f.Severity) * Math.Min(1, Math.Max(0, f.FullPoints ?? f.Points) / ConditionFullPoints);
        if (at is DateTime now && f.LastIncidentAt is DateTime last)
            cost *= LanHealthScorer.QuietFactor((now - last).TotalHours);
        return cost;
    }

    /// <summary>
    /// The hour's own LAN impairment for Site Health: the share of user-time the LAN cost. Each link
    /// weighs by its clients' share of the site. A drop costs its seconds down or its clients' reconnect
    /// time, whichever is longer; a probe loss burst five seconds; a steady error rate ramps as Site
    /// Health's port error factor did. A link with an open unstable finding (<paramref name="open"/>,
    /// the trailing window's at this hour) also costs its <see cref="Condition"/> as of <paramref name="at"/>, the hour's end.
    /// </summary>
    public static (double Impairment, string? Worst) HourImpairment(IReadOnlyList<LanHealthLinkHour> hour, IReadOnlyList<LinkRecord> links,
        IReadOnlyList<LanHealthExclusion> exclusions, bool scoreFabricOnly, IReadOnlyList<LinkFinding>? open = null, DateTime? at = null)
    {
        var rowsById = hour.GroupBy(r => r.LinkId).ToDictionary(g => g.Key, g => g.First());
        var condition = (open ?? []).Where(IsUnstable).GroupBy(f => f.LinkId)
            .ToDictionary(g => g.Key, g => g.Max(f => Condition(f, at)));
        // At the Info rate whatever the finding's severity: a link erroring under the floor still passes traffic, so it
        // costs well under one that drops.
        var errorCondition = (open ?? []).Where(IsErrorFinding).GroupBy(f => f.LinkId)
            .ToDictionary(g => g.Key, g => g.Max(f => Condition(f, at, FindingSeverity.Info)));
        var byId = links.ToDictionary(l => l.Id);
        var total = LanHealthScorer.TotalClients(links);
        var floorShare = LanHealthScorer.FloorShare(links);
        double sum = 0;
        (string Name, double Part)? worst = null;
        foreach (var id in rowsById.Keys.Union(condition.Keys).Union(errorCondition.Keys))
        {
            if (!byId.TryGetValue(id, out var link)) continue;
            if (ExclusionFor(link, exclusions, scoreFabricOnly) == ExclusionLevel.ExcludeFromScore) continue;
            var share = LanHealthScorer.Share(link, total, floorShare);
            var r = rowsById.GetValueOrDefault(id);
            // A counter-seen relink costs its clients the same reconnect time as a precisely timed drop.
            var disruption = ((r?.Drops ?? 0) + (r?.Relinks ?? 0)) * (link.Downstream.IsAccessPoint ? ApDropDisruptionSeconds : WiredDropDisruptionSeconds);
            var down = r == null ? 0 : Math.Min(1, (Math.Max(r.DownSeconds, disruption) + r.LossBursts * 5) / 3600);
            var packets = (r?.UpRxPackets ?? 0) + (r?.DownRxPackets ?? 0);
            var errors = r?.ErrorBursts ?? 0;
            var errorPart = packets >= 10_000 ? ChangeControl.SiteHealth.SiteHealthScorer.Ramp(errors / packets, 0.0001, 0.01) : 0;
            // The larger of the two, never both: an error rate over the floor already prices the fault.
            errorPart = Math.Max(errorPart, errorCondition.GetValueOrDefault(id));
            var part = Math.Min(1, share) * Math.Clamp(down + errorPart + condition.GetValueOrDefault(id), 0, 1);
            if (part <= 0) continue;
            sum += part;
            if (worst == null || part > worst.Value.Part) worst = (link.Name, part);
        }
        return (Math.Clamp(sum, 0, 1), worst is { } w ? w.Name : null);
    }
}
