using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core.Helpers;

namespace NetworkOptimizer.Audit.Analyzers;

/// <summary>Wording and purpose rules the zone-based policy checks share.</summary>
internal static class FirewallPolicyText
{
    /// <summary>Purposes whose devices have no reason to reach management services or protected subnets.</summary>
    public static bool IsUntrusted(NetworkPurpose purpose) =>
        purpose is NetworkPurpose.IoT or NetworkPurpose.Guest or NetworkPurpose.Security
            or NetworkPurpose.Printer or NetworkPurpose.Media or NetworkPurpose.Dmz;

    /// <summary>The policy as findings name it: Allow policy "Name".</summary>
    public static string Policy(FirewallRule rule)
    {
        var action = rule.ActionType == FirewallAction.Reject ? "Reject" : rule.ActionType.IsBlockAction() ? "Block" : "Allow";
        return $"{action} policy \"{(string.IsNullOrWhiteSpace(rule.Name) ? rule.Id : rule.Name.Trim())}\"";
    }

    /// <summary>The names as a sentence lists them, past a few with how many more: "A and B", "A, B, C, D, E, and 4 more".</summary>
    public static string Names(IReadOnlyList<string> names, int max = 5)
    {
        return names.Count > max ? $"{string.Join(", ", names.Take(max))}, and {names.Count - max} more" : names.Count switch
        {
            0 => "",
            1 => names[0],
            2 => $"{names[0]} and {names[1]}",
            _ => $"{string.Join(", ", names.Take(names.Count - 1))}, and {names[^1]}",
        };
    }

    /// <summary>The zone's name, or its id when the zone list lacks it.</summary>
    public static string Zone(IReadOnlyDictionary<string, string>? names, string? zoneId) =>
        zoneId != null && names?.TryGetValue(zoneId, out var name) == true ? name : zoneId ?? "";

    /// <summary>
    /// The sentence that keeps monitoring working when a recommended block would cut off this server or an On-Site
    /// Agent; empty when none is on the blocked networks.
    /// </summary>
    public static string KeepMonitoring(IEnumerable<NetworkInfo> blocked, IReadOnlyList<ManagementHost> hosts)
    {
        var networks = blocked.ToList();
        var affected = hosts.Where(h => networks.Any(n => NetworkUtilities.IsIpInSubnet(h.Ip, n.Subnet)))
            .Select(h => $"{h.Name} ({h.Ip})").ToList();
        return affected.Count == 0 ? "" : $" Keep an Allow policy for {Names(affected)} above it, or monitoring stops.";
    }
}
