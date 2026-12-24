using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Audit.Analyzers;

/// <summary>
/// Custom policies another policy with the same action already covers, so removing one changes no traffic. UniFi's
/// predefined policies count as covering, and are never the redundant one: a user cannot remove them.
/// </summary>
public static class RedundantPolicyAnalyzer
{
    /// <summary>One finding per redundant policy, naming the first policy that covers it.</summary>
    public static List<AuditIssue> Analyze(IReadOnlyList<FirewallRule>? rules, FirewallRuleCoverage coverage,
        IReadOnlyDictionary<string, string>? zoneNames)
    {
        var issues = new List<AuditIssue>();
        var zonePairs = (rules ?? [])
            .Where(r => r.Enabled && !string.IsNullOrEmpty(r.SourceZoneId) && !string.IsNullOrEmpty(r.DestinationZoneId)
                && !IsLegacyZone(r.SourceZoneId) && !IsLegacyZone(r.DestinationZoneId))
            .GroupBy(r => (r.SourceZoneId!.ToLowerInvariant(), r.DestinationZoneId!.ToLowerInvariant()));

        foreach (var pair in zonePairs)
        {
            var ordered = pair.OrderBy(r => r.Index).ToList();
            for (var x = 0; x < ordered.Count; x++)
            {
                var narrow = ordered[x];
                if (narrow.Predefined || !IsCandidate(narrow)) continue;
                for (var y = 0; y < ordered.Count; y++)
                {
                    var broad = ordered[y];
                    if (y == x || !IsCandidate(broad) || (broad.Predefined && !IsWhatItSays(broad)) || !SameAction(broad, narrow) || !KeepsSideEffects(broad, narrow)) continue;
                    if (coverage.Covers(broad, narrow) is not { } cover) continue;
                    // Of two policies that cover each other, only the later one is redundant.
                    if (y > x && !broad.Predefined && KeepsSideEffects(narrow, broad) && coverage.Covers(narrow, broad) != null) continue;
                    // The narrower policy ahead of a policy with the other action is what carves its traffic out.
                    if (y > x && ordered.Skip(x + 1).Take(y - x - 1).Any(b => !SameAction(b, narrow) && CarvesOut(narrow, b, coverage)))
                        continue;

                    issues.Add(BuildIssue(narrow, broad, cover, zoneNames));
                    break;
                }
            }
        }
        return issues;
    }

    /// <summary>
    /// Whether <paramref name="narrow"/> takes traffic ahead of <paramref name="other"/>. A block above a return-traffic
    /// allow also drops replies, on purpose for some, so it is only let go when its ports are never a reply's.
    /// </summary>
    private static bool CarvesOut(FirewallRule narrow, FirewallRule other, FirewallRuleCoverage coverage) =>
        coverage.MayOverlap(other, narrow)
        && !(other.ActionType.IsAllowAction() && !other.AllowsNewConnections() && !FirewallRuleCoverage.MayMatchReplies(narrow));

    /// <summary>
    /// Whether the gateway enforces the predefined policy as the API reports it. Several read as "everything" but carry a
    /// limit the API leaves out (Post-Authorization Restrictions: an address list; Block Non-Permitted Networks Out: one
    /// WAN). Never swap this list for "any predefined policy": it would call a block that is needed redundant.
    /// </summary>
    [VendorSpecific("UniFi", "Predefined policy names and origin_type; the API omits some policies' limits")]
    private static bool IsWhatItSays(FirewallRule rule) =>
        rule.Name is "Block All Traffic" or "Allow All Traffic"
        || (rule.OriginType == "network_config"
            && (rule.Name == "Isolated Networks" || rule.Name?.EndsWith(" Internet Access", StringComparison.Ordinal) == true));

    private static bool IsCandidate(FirewallRule rule) =>
        !ManagedFirewallPolicies.IsManaged(rule.Name)
        && (rule.ActionType.IsAllowAction() || rule.ActionType.IsBlockAction());

    /// <summary>Block drops silently and Reject answers, so removing one of the two is a change a device can see.</summary>
    private static bool SameAction(FirewallRule a, FirewallRule b) =>
        a.ActionType.IsAllowAction() == b.ActionType.IsAllowAction()
        && (a.ActionType == FirewallAction.Reject) == (b.ActionType == FirewallAction.Reject);

    /// <summary>Whether removing <paramref name="narrow"/> loses neither its return traffic nor its log entries.</summary>
    private static bool KeepsSideEffects(FirewallRule broad, FirewallRule narrow) =>
        (broad.CreateAllowRespond || !narrow.CreateAllowRespond || narrow.ActionType.IsBlockAction())
        && (broad.Logging || !narrow.Logging);

    private static bool IsLegacyZone(string zoneId) =>
        zoneId is FirewallRuleParser.LegacyExternalZoneId or FirewallRuleParser.LegacyInternalZoneId or FirewallRuleParser.LegacyGatewayZoneId;

    private static AuditIssue BuildIssue(FirewallRule narrow, FirewallRule broad, FirewallRuleCoverage.Result cover,
        IReadOnlyDictionary<string, string>? zoneNames)
    {
        var zones = $"{FirewallPolicyText.Zone(zoneNames, narrow.SourceZoneId)} to {FirewallPolicyText.Zone(zoneNames, narrow.DestinationZoneId)}";
        var message = $"{FirewallPolicyText.Policy(narrow)} ({zones}) is redundant: {(broad.Predefined ? "UniFi's built-in " : "")}{FirewallPolicyText.Policy(broad)} already covers all of its traffic";
        if (cover.ThroughFixedIps) message += " while its devices keep their fixed IPs";
        return new AuditIssue
        {
            Type = IssueTypes.RedundantRule,
            Severity = AuditSeverity.Informational,
            Message = message + ".",
            RecommendedAction = broad.Predefined
                ? $"Remove \"{narrow.Name}\", or keep it as a second layer in case \"{broad.Name}\" stops covering this traffic."
                : narrow.ActionType.IsAllowAction()
                ? $"Remove \"{narrow.Name}\". If you meant to limit this traffic, narrow \"{broad.Name}\" instead."
                : $"Remove \"{narrow.Name}\".",
            Metadata = new Dictionary<string, object>
            {
                ["rule_name"] = narrow.Name ?? narrow.Id,
                ["rule_index"] = narrow.Index,
                ["covering_rule_name"] = broad.Name ?? broad.Id,
                ["through_fixed_ips"] = cover.ThroughFixedIps,
            },
            RuleId = "FW-REDUNDANT-001",
            ScoreImpact = 0,
        };
    }
}
