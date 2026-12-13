using NetworkOptimizer.WiFi;
using NetworkOptimizer.WiFi.Helpers;
using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>
/// The LAN Health mesh findings Wi-Fi Optimizer shows: the ones about the radio or the air. LAN Health detects them;
/// Wi-Fi Optimizer lists the same finding, word for word, with a link back to the link page, and LAN Health links to
/// Wi-Fi Optimizer from each. Wi-Fi Optimizer runs no detection of its own for these.
/// </summary>
public static class LanHealthWifiFindings
{
    /// <summary>Rule id the Wi-Fi Optimizer issues carry, so acknowledgments key on the finding.</summary>
    public const string RuleId = "LANH-MESH";

    /// <summary>Each shown class and the Wi-Fi Optimizer dimension it bears on.</summary>
    private static readonly Dictionary<string, HealthDimension> Shown = new(StringComparer.Ordinal)
    {
        ["Weak Mesh Signal"] = HealthDimension.SignalQuality,
        ["Mesh Signal Drop"] = HealthDimension.SignalQuality,
        ["MLO Signal Mismatch"] = HealthDimension.SignalQuality,
        ["Mesh Retries"] = HealthDimension.AirtimeEfficiency,
        ["Mesh Backhaul Saturated"] = HealthDimension.AirtimeEfficiency,
        ["Mesh Depth"] = HealthDimension.AirtimeEfficiency,
        [RadioRateText.MeshClass] = HealthDimension.AirtimeEfficiency,
        [RadioRateText.MloClass] = HealthDimension.AirtimeEfficiency,
        [RadioRateText.ApClass] = HealthDimension.AirtimeEfficiency,
        ["Backhaul Channel Changes"] = HealthDimension.ChannelHealth,
        ["MLO Member Lost"] = HealthDimension.ChannelHealth,
    };

    /// <summary>Whether Wi-Fi Optimizer lists this finding too.</summary>
    public static bool IsShown(LinkFinding f) => Shown.ContainsKey(f.Class);

    /// <summary>
    /// The report's shown findings as Wi-Fi Optimizer issues: a mesh link's link to its LAN Health link page, and a
    /// AP Rate Drop on a wired AP (which LAN Health has no link to show on) to that radio's clients.
    /// </summary>
    public static List<HealthIssue> ToIssues(LanHealthReport report)
    {
        var links = report.Links.GroupBy(l => l.Link.Id).ToDictionary(g => g.Key, g => g.First().Link);
        var issues = new List<HealthIssue>();
        foreach (var f in report.Findings)
        {
            if (!Shown.TryGetValue(f.Class, out var dimension) || !links.TryGetValue(f.LinkId, out var link) || !link.IsMesh) continue;
            var key = f.Radio is { } r ? HealthIssueKeys.For(RuleId, f.LinkId, f.Class, HealthIssueKeys.Radio(r.ApMac, r.Band)) : HealthIssueKeys.For(RuleId, f.LinkId, f.Class);
            issues.Add(Issue(f, dimension, key, new IssueLink("View in LAN Health", LanHealthLinks.Link(f.LinkId)))
                .WithLinks([new IssueLink(link.Name, LanHealthLinks.Link(f.LinkId))]));
        }
        foreach (var f in report.RadioFindings)
        {
            if (f.Radio is not { } r) continue;
            issues.Add(Issue(f, Shown[f.Class], HealthIssueKeys.For(RuleId, HealthIssueKeys.Radio(r.ApMac, r.Band), f.Class), null)
                .WithLinks([new IssueLink($"{f.Title[(f.Title.IndexOf(": ", StringComparison.Ordinal) + 2)..]} {r.Band.ToDisplayString()}", IssueLinks.Clients(r.ApMac, r.Band))]));
        }
        return issues;
    }

    private static HealthIssue Issue(LinkFinding f, HealthDimension dimension, string key, IssueLink? owner) => new()
    {
        RuleId = RuleId,
        Key = key,
        Class = HealthIssueClass.Measured,
        // Mesh Depth is advice about the topology, not a fault; a cleared finding is history.
        Severity = f.Class == "Mesh Depth" || f.ClearedAt != null ? HealthIssueSeverity.Info : f.Severity switch
        {
            FindingSeverity.Critical => HealthIssueSeverity.Critical,
            FindingSeverity.Warning => HealthIssueSeverity.Warning,
            _ => HealthIssueSeverity.Info,
        },
        Dimensions = { dimension },
        Title = f.Title,
        Description = f.Body,
        StartedAt = f.Onset,
        ResolvedAt = f.ClearedAt,
        OwnerLink = owner,
    };
}
