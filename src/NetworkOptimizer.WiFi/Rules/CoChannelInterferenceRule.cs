using NetworkOptimizer.WiFi.Helpers;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Services;

namespace NetworkOptimizer.WiFi.Rules;

/// <summary>
/// Rule that detects co-channel interference where multiple non-mesh APs occupy overlapping
/// spectrum on the same band: the same primary channel, or bonded blocks that share channels
/// (two 320 MHz radios on primaries 5 and 69 share 33 to 61 while never matching on primary).
/// </summary>
public class CoChannelInterferenceRule : IWiFiOptimizerRule
{
    private readonly PropagationService _propagationService;

    public CoChannelInterferenceRule(PropagationService propagationService)
    {
        _propagationService = propagationService;
    }

    public string RuleId => "WIFI-COCHANNEL-001";

    /// <summary>Every radio in the group at or under this measured airtime: the overlap costs little today.</summary>
    private const int QuietAirtimePct = 15;

    /// <summary>Any radio in the group at or over this measured airtime: they are taking turns.</summary>
    private const int BusyAirtimePct = 40;

    /// <summary>Impact of a scored overlap group.</summary>
    private const int OverlapImpact = -5;

    /// <summary>One radio on the band, with the spectrum it occupies.</summary>
    private sealed record BandRadio(AccessPointSnapshot Ap, RadioSnapshot Radio, (int Low, int High) Span)
    {
        public int Channel => Radio.Channel!.Value;
        public int Width => Radio.ChannelWidth ?? 20;
    }

    public IEnumerable<HealthIssue> EvaluateAll(WiFiOptimizerContext ctx)
    {
        var bands = new[] { RadioBand.Band2_4GHz, RadioBand.Band5GHz, RadioBand.Band6GHz };

        foreach (var band in bands)
        {
            var radiosInBand = ctx.AccessPoints
                .SelectMany(ap => ap.Radios
                    .Where(r => r.Band == band && r.Channel.HasValue)
                    .Select(r => new BandRadio(ap, r,
                        ChannelSpanHelper.GetChannelSpan(band, r.Channel!.Value, r.ChannelWidth ?? 20, r.CenterChannel))))
                .ToList();

            var nonOverlappingChannels = band switch
            {
                RadioBand.Band2_4GHz => 3,   // Channels 1, 6, 11
                RadioBand.Band5GHz => 9,     // UNII-1 + UNII-3 without DFS
                RadioBand.Band6GHz => 14,    // 80 MHz non-overlapping channels in 6 GHz
                _ => 3
            };
            // More radios than channels makes some overlap structurally unavoidable. On 2.4 GHz that
            // holds whether or not the APs are placed; elsewhere it stays the floor plan's density signal.
            var isDenseDeployment = radiosInBand.Count > nonOverlappingChannels
                && (band == RadioBand.Band2_4GHz || ctx.PropagationContext != null);

            var bandIssues = new List<(HealthIssue Issue, int Pairs)>();
            foreach (var group in GroupByOverlap(radiosInBand))
            {
                // An AP normally has one radio per band; one with two takes its first radio's
                // primary for the mesh and propagation checks and is listed once.
                var channelByMac = new Dictionary<string, int>();
                foreach (var r in group)
                    channelByMac.TryAdd(r.Ap.Mac.ToLowerInvariant(), r.Channel);
                int ChannelOf(AccessPointSnapshot ap) => channelByMac[ap.Mac.ToLowerInvariant()];
                var apsInGroup = group.Select(r => r.Ap).Distinct().ToList();

                // Mesh pairs MUST share a channel, so a group that is nothing but mesh pairs is
                // not an issue. One outsider in the group contends with the pair as much as the
                // pair contends with each other, so then the whole group is reported.
                if (WiFiAnalysisHelpers.FilterOutMeshPairs(apsInGroup, band, ChannelOf).Count == 0) continue;
                var interferingAps = apsInGroup;

                // Spatial filter: remove APs that don't actually interfere with any other AP in the group
                if (ctx.PropagationContext != null && interferingAps.Count > 1)
                {
                    interferingAps = WiFiAnalysisHelpers.FilterByPropagation(
                        interferingAps, band, ChannelOf, ctx.PropagationContext, _propagationService);

                    // The outsider that kept the group can be the AP too far away to interfere.
                    // What is left is then a mesh pair alone, which is not an issue.
                    if (WiFiAnalysisHelpers.FilterOutMeshPairs(interferingAps, band, ChannelOf).Count == 0) continue;
                }

                // Only report co-channel if there are 2+ APs left contending
                if (interferingAps.Count <= 1) continue;

                var reported = interferingAps
                    .Select(ap => group.First(r => ReferenceEquals(r.Ap, ap)))
                    .ToList();
                var apNames = reported.Select(r => r.Ap.Name).ToList();
                var primaries = reported.Select(r => r.Channel).Distinct().OrderBy(c => c).ToList();
                var samePrimary = primaries.Count == 1;

                var recommendation = "Move one of these APs to another channel: the Channel Recommendation on Channels picks one.";

                // If any APs aren't placed on the map, hint that placing them enables spatial filtering
                var hasUnplacedAps = ctx.PropagationContext == null ||
                    interferingAps.Any(ap => !ctx.PropagationContext.ApsByMac.ContainsKey(ap.Mac.ToLowerInvariant()));
                const string mapHint = " Place your APs on the Signal Map, so this check can account for the distance and walls between them.";
                if (hasUnplacedAps)
                    recommendation += mapHint;

                var denseNote = $" With {radiosInBand.Count} APs on {band.ToDisplayString()} and only {nonOverlappingChannels} non-overlapping channels, some overlap is unavoidable.";

                string title, description;
                if (samePrimary)
                {
                    title = $"Co-Channel Interference on {band.ToDisplayString()} Channel {primaries[0]}";
                    description = $"{interferingAps.Count} APs ({string.Join(", ", apNames)}) are using the same channel.";
                }
                else
                {
                    title = $"Co-Channel Interference on {band.ToDisplayString()} Channels {JoinChannels(primaries)}";
                    description = $"{interferingAps.Count} APs are using overlapping spectrum: {DescribeBlocks(reported)}.";
                    var shared = SharedChannels(reported);
                    if (shared != null)
                        description += $" They share channels {shared.Value.Low}-{shared.Value.High}.";
                }
                if (isDenseDeployment)
                    description += denseNote;

                // Graded by measured airtime when every radio in the group has a reading: an
                // overlap nobody is using costs little, one both sides are busy on is the warning.
                // A group with an unmeasured radio is not graded, because "quiet" cannot be
                // asserted for a radio nobody measured.
                // 2.4 GHz scores only the overlap beyond the structural minimum, across the band below.
                var scoresExcess = isDenseDeployment && band == RadioBand.Band2_4GHz;
                var severity = isDenseDeployment && !scoresExcess ? HealthIssueSeverity.Info : HealthIssueSeverity.Warning;
                var impact = isDenseDeployment && !scoresExcess ? -1 : OverlapImpact;
                var measured = reported.Select(r => r.Radio.MeasuredUtilization).ToList();
                if (measured.All(m => m.HasValue))
                {
                    var values = measured.Select(m => m!.Value).ToList();
                    if (values.All(v => v <= QuietAirtimePct))
                    {
                        severity = HealthIssueSeverity.Info;
                        impact = -1;
                        var which = values.Count == 2 ? "Both radios" : $"All {values.Count} radios";
                        description += $" {which} are lightly used right now ({values.Min()}% to {values.Max()}% of airtime busy), so this overlap costs little today.";
                        // The overlap costs little, so the advice is to watch it, not to move a channel now.
                        recommendation = "No change needed while these radios stay this quiet. If they get busy, move one to another channel." +
                            (hasUnplacedAps ? mapHint : "");
                    }
                    else if (values.Any(v => v >= BusyAirtimePct))
                    {
                        var busyList = string.Join(", ", reported.Select(r => $"{r.Ap.Name} at {r.Radio.MeasuredUtilization}%"));
                        description += $" The shared channel is busy: {busyList}. These APs have to take turns using it.";
                    }
                }

                var issue = new HealthIssue
                {
                    Severity = severity,
                    Dimensions = { HealthDimension.ChannelHealth },
                    Class = HealthIssueClass.Measured,
                    Key = HealthIssueKeys.For(RuleId, band.ToUniFiCode(), HealthIssueKeys.Macs(reported.Select(r => r.Ap.Mac))),
                    Title = title,
                    Description = description,
                    Recommendation = recommendation,
                    ScoreImpact = impact,
                    AffectedChannels = primaries.ToHashSet()
                }.WithLinks(reported.Select(r => new IssueLink(r.Ap.Name, IssueLinks.Channel(band, r.Channel))));
                // Measured overlap keeps its severity; the hint only says whose choice the channels were.
                if (reported.All(r => r.Radio.ChannelIsFixed))
                    RadioIntent.AppendHint(issue, RadioIntent.ChannelHint);
                bandIssues.Add((issue, OverlappingPairs(reported)));
            }

            // With more radios than channels, radios minus channels co-channel pairs are free. Each
            // group keeps its share of the excess, so a band at its structural minimum costs nothing.
            if (isDenseDeployment && band == RadioBand.Band2_4GHz)
            {
                var pairs = bandIssues.Sum(b => b.Pairs);
                var excess = Math.Max(0, pairs - (radiosInBand.Count - nonOverlappingChannels));
                foreach (var (issue, _) in bandIssues)
                {
                    issue.ScoreImpact = pairs > 0 ? (int)Math.Round((double)issue.ScoreImpact * excess / pairs) : 0;
                    if (issue.ScoreImpact == 0) issue.Severity = HealthIssueSeverity.Info;
                }
            }

            foreach (var (issue, _) in bandIssues)
                yield return issue;
        }
    }

    /// <summary>Co-channel pairs in a reported group: radio pairs whose spans overlap.</summary>
    private static int OverlappingPairs(List<BandRadio> radios)
    {
        var pairs = 0;
        for (var i = 0; i < radios.Count; i++)
            for (var j = i + 1; j < radios.Count; j++)
                if (ChannelSpanHelper.SpansOverlap(radios[i].Span, radios[j].Span))
                    pairs++;
        return pairs;
    }

    /// <summary>
    /// Connected groups of radios whose spans overlap, so a chain of partial overlaps is one
    /// issue rather than several naming the same APs. Only groups of two or more are returned.
    /// </summary>
    private static IEnumerable<List<BandRadio>> GroupByOverlap(List<BandRadio> radios)
    {
        var parent = Enumerable.Range(0, radios.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);

        for (int i = 0; i < radios.Count; i++)
            for (int j = i + 1; j < radios.Count; j++)
                if (ChannelSpanHelper.SpansOverlap(radios[i].Span, radios[j].Span))
                    parent[Find(i)] = Find(j);

        return radios
            .Select((r, i) => (Radio: r, Root: Find(i)))
            .GroupBy(x => x.Root)
            .Where(g => g.Count() > 1)
            .Select(g => g.Select(x => x.Radio).OrderBy(r => r.Channel).ThenBy(r => r.Ap.Name).ToList());
    }

    /// <summary>The channels every radio in the group occupies, or null when a chain shares none.</summary>
    private static (int Low, int High)? SharedChannels(List<BandRadio> radios)
    {
        var low = radios.Max(r => r.Span.Low);
        var high = radios.Min(r => r.Span.High);
        return low <= high ? (low, high) : null;
    }

    private static string DescribeBlocks(List<BandRadio> radios) =>
        string.Join(", ", radios.Select(r => r.Width > 20
            ? $"{r.Ap.Name} on channel {r.Channel} at {r.Width} MHz ({r.Span.Low}-{r.Span.High})"
            : $"{r.Ap.Name} on channel {r.Channel}"));

    private static string JoinChannels(List<int> channels) => channels.Count switch
    {
        1 => channels[0].ToString(),
        2 => $"{channels[0]} and {channels[1]}",
        _ => string.Join(", ", channels.Take(channels.Count - 1)) + $", and {channels[^1]}"
    };

    public HealthIssue? Evaluate(WiFiOptimizerContext ctx)
    {
        // Use EvaluateAll for multi-issue rules
        return null;
    }
}
