using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Audit.Analyzers;

/// <summary>
/// Firewall policies and port forwards that name one device's address while DHCP is free to give it to another
/// device. Raised only for an address a known client holds: a reservation of a device the audit has not seen, or an
/// address set on the device itself, does not show in the data.
/// </summary>
[VendorSpecific("UniFi", "networkconf dhcpd_start/dhcpd_stop and client use_fixedip")]
public static class FixedIpReferenceAnalyzer
{
    /// <summary>One finding per address, listing what names it.</summary>
    /// <param name="infrastructure">Addresses of the site's UniFi devices, which are not DHCP clients to reserve here.</param>
    public static List<AuditIssue> Analyze(IReadOnlyList<FirewallRule>? rules, IReadOnlyList<UniFiPortForwardRule>? forwards,
        IReadOnlyList<UniFiNetworkConfig>? configs, IReadOnlyDictionary<string, KnownClient> clients, IReadOnlySet<string> infrastructure)
    {
        var pools = (configs ?? [])
            .Where(n => n.Enabled && n.DhcpdEnabled && !string.IsNullOrEmpty(n.DhcpdStart) && !string.IsNullOrEmpty(n.DhcpdStop))
            .Select(n => $"{n.DhcpdStart}-{n.DhcpdStop}").ToList();
        var references = References(rules ?? [], forwards ?? []).GroupBy(r => r.Address);
        var reserved = clients.Values.Where(c => c.FixedIp != null).Select(c => c.FixedIp!).ToHashSet();

        var issues = new List<AuditIssue>();
        foreach (var reference in references)
        {
            var address = reference.Key;
            if (reserved.Contains(address) || infrastructure.Contains(address)
                || !pools.Any(p => NetworkUtilities.IsIpInEntry(address, p)))
                continue;
            // The latest holder: an address that moved between devices is known by each of them.
            var holder = clients.Values.Where(c => c.Ip == address).MaxBy(c => c.LastSeen);
            if (holder == null || holder.FixedIp != null) continue;

            var names = reference.Select(r => r.Name).Distinct().ToList();
            issues.Add(new AuditIssue
            {
                Type = IssueTypes.RuleAddressNotFixed,
                Severity = AuditSeverity.Informational,
                Message = $"{holder.Name} ({address}) has no fixed IP, but {FirewallPolicyText.Names(names)} {(names.Count == 1 ? "names" : "name")} its address. " +
                          "If the address moves to another device, so does what the firewall allows or blocks for it.",
                RecommendedAction = $"Set a fixed IP for {holder.Name}, unless its address is set on the device itself.",
                ClientMac = holder.Mac,
                ClientName = holder.Name,
                Metadata = new Dictionary<string, object> { ["address"] = address, ["named_by"] = names },
                RuleId = "FW-ADDRESS-001",
                ScoreImpact = 0,
            });
        }
        return issues;
    }

    private static IEnumerable<(string Address, string Name)> References(IReadOnlyList<FirewallRule> rules, IReadOnlyList<UniFiPortForwardRule> forwards)
    {
        foreach (var rule in rules.Where(r => r.Enabled && !r.Predefined && !ManagedFirewallPolicies.IsManaged(r.Name)))
        {
            var source = string.Equals(rule.SourceMatchingTarget, "IP", StringComparison.OrdinalIgnoreCase) ? rule.SourceIps : null;
            var destination = string.Equals(rule.DestinationMatchingTarget, "IP", StringComparison.OrdinalIgnoreCase) ? rule.DestinationIps : null;
            foreach (var entry in (source ?? []).Concat(destination ?? []))
                if (OneAddress(entry) is { } address)
                    yield return (address, FirewallPolicyText.Policy(rule));
        }
        foreach (var forward in forwards.Where(f => f.Enabled == true && f.IsStatic))
            if (OneAddress(forward.Fwd) is { } address)
                yield return (address, $"port forward \"{(string.IsNullOrWhiteSpace(forward.Name) ? forward.DstPort : forward.Name.Trim())}\"");
    }

    private static string? OneAddress(string? entry)
    {
        var text = entry?.Trim() ?? "";
        if (text.EndsWith("/32", StringComparison.Ordinal)) text = text[..^3];
        return text.Length == 0 || text.Contains('/') || text.Contains('-') ? null : text;
    }
}
