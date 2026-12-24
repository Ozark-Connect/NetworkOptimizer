using System.Net.Sockets;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Audit.Analyzers;

/// <summary>
/// Private subnets behind the External zone (remote sites over a VPN, modem networks) that the operator blocks for
/// one network but an untrusted network, or a device on one, can still reach. The operator's own blocks state what
/// is protected; with none there is no finding. External holds VPN clients and WANs together, so an allow meant as
/// "let this device out to the internet" also opens every one of those subnets.
/// </summary>
public static class IncompleteBlockAnalyzer
{
    /// <summary>Metadata key for the id of the policy that opens the subnets.</summary>
    public const string RuleIdKey = "rule_id";

    /// <summary>Metadata key for the open address entries.</summary>
    public const string DestinationsKey = "destinations";

    private static readonly IpRangeSet PrivateSpace =
        IpRangeSet.TryParse(["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "fc00::/7"])!;

    private static readonly IpRangeSet Everything = IpRangeSet.TryParse(["0.0.0.0/0", "::/0"])!;

    /// <summary>The inputs the check reads.</summary>
    public sealed record Inputs
    {
        /// <summary>Parsed firewall policies, predefined ones included: UniFi's own blocks count as coverage.</summary>
        public IReadOnlyList<FirewallRule>? Rules { get; init; }
        /// <summary>Internal networks, with purpose overrides applied.</summary>
        public IReadOnlyList<NetworkInfo> Networks { get; init; } = [];
        /// <summary>The External zone's id; null or the legacy marker skips the check.</summary>
        public string? ExternalZoneId { get; init; }
        /// <summary>Known clients by MAC, to place a policy's devices.</summary>
        public IReadOnlyDictionary<string, KnownClient> Clients { get; init; } = new Dictionary<string, KnownClient>();
        /// <summary>This server and the site's On-Site Agents: they reach modems to monitor them.</summary>
        public IReadOnlyList<ManagementHost> ManagementHosts { get; init; } = [];
        /// <summary>Zone names by id.</summary>
        public IReadOnlyDictionary<string, string>? ZoneNames { get; init; }
    }

    /// <summary>A private address entry some block names, without the part that is one of the site's own subnets.</summary>
    private sealed record Destination(string Entry, IpRangeSet Range);

    /// <summary>Where one source's traffic to the protected subnets ends up.</summary>
    /// <param name="Exposed">The part a broad allow lets through.</param>
    /// <param name="AllowedBy">That allow, or null when nothing is exposed.</param>
    /// <param name="Blocked">The part the operator's own address blocks stop.</param>
    private sealed record Reach(IpRangeSet Exposed, FirewallRule? AllowedBy, IpRangeSet Blocked);

    /// <summary>A policy's devices on one network. <paramref name="Range"/> is null when their address is unknown.</summary>
    internal sealed record Devices(NetworkInfo Network, List<string> Names, List<string> Macs, IpRangeSet? Range);

    /// <summary>One finding per untrusted network, and one per allow that opens the subnets to specific devices.</summary>
    public static List<AuditIssue> Analyze(Inputs input)
    {
        var ext = input.ExternalZoneId;
        if (input.Rules is not { } all || string.IsNullOrEmpty(ext) || ext == FirewallRuleParser.LegacyExternalZoneId) return [];

        var rules = all.Where(r => r.Enabled && Is(r.DestinationZoneId, ext)).OrderBy(r => r.Index).ToList();
        var networks = input.Networks.Where(n => n.Enabled && !string.IsNullOrEmpty(n.FirewallZoneId) && !Is(n.FirewallZoneId, ext)).ToList();
        var destinations = Destinations(rules, networks);
        if (destinations.Count == 0) return [];
        var candidates = destinations.Aggregate(IpRangeSet.Empty, (set, d) => set.Union(d.Range));

        var reachByNetwork = networks.ToDictionary(n => n, n => Walk(rules, n, r => NetworkMatch(r.Rule, n, r.Family), candidates));
        var protectedRange = reachByNetwork.Values.Aggregate(IpRangeSet.Empty, (set, r) => set.Union(r.Blocked));
        if (protectedRange.IsEmpty) return [];

        var issues = new List<AuditIssue>();
        foreach (var network in networks.Where(n => FirewallPolicyText.IsUntrusted(n.Purpose)))
        {
            var reach = reachByNetwork[network];
            var exposed = reach.Exposed.Intersect(protectedRange);
            // With Internet Access off, UniFi's own block stops this traffic even when the policy list lacks it.
            if (exposed.IsEmpty || (reach.AllowedBy!.Predefined && !network.InternetAccessEnabled)) continue;
            issues.Add(NetworkIssue(input, network, reach.AllowedBy, Listed(destinations, exposed), Blockers(reachByNetwork, exposed)));
        }

        foreach (var allow in rules.Where(IsDeviceAllow))
        {
            var open = IpRangeSet.Empty;
            var affected = new List<Devices>();
            foreach (var devices in Place(allow, networks, input.Clients, input.ManagementHosts))
            {
                var reach = Walk(rules, devices.Network, r => DeviceMatch(r.Rule, devices, r.Family, input.Clients), candidates);
                if (reach.AllowedBy != allow) continue;
                // What the whole network can reach is that network's finding.
                var exposed = reach.Exposed.Intersect(protectedRange).Except(reachByNetwork[devices.Network].Exposed);
                if (exposed.IsEmpty) continue;
                open = open.Union(exposed);
                affected.Add(devices);
            }
            if (affected.Count > 0)
                issues.Add(DeviceIssue(input, allow, affected, Listed(destinations, open), Blockers(reachByNetwork, open)));
        }
        return issues;
    }

    /// <summary>
    /// The private addresses the operator's blocks to the External zone name. Entries on one of the site's own
    /// subnets are left out: that traffic never leaves by the External zone.
    /// </summary>
    private static List<Destination> Destinations(List<FirewallRule> rules, List<NetworkInfo> networks)
    {
        var own = networks.SelectMany(n => n.SubnetsFor(IpFamily.IPv4).Concat(n.SubnetsFor(IpFamily.IPv6)))
            .Select(s => IpRangeSet.TryParse([s])).OfType<IpRangeSet>().Aggregate(IpRangeSet.Empty, (set, s) => set.Union(s));
        var found = new List<Destination>();
        foreach (var entry in rules.Where(IsAddressBlock).SelectMany(r => r.DestinationIps ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
            if (IpRangeSet.TryParse([entry]) is { } range && PrivateSpace.Contains(range) && range.Except(own) is { IsEmpty: false } remote)
                found.Add(new Destination(entry.Trim(), remote));
        return found;
    }

    /// <summary>A custom block that names addresses and stops all traffic to them.</summary>
    private static bool IsAddressBlock(FirewallRule rule) =>
        !rule.Predefined && !ManagedFirewallPolicies.IsManaged(rule.Name) && rule.ActionType.IsBlockAction() && rule.BlocksNewConnections()
        && Is(rule.DestinationMatchingTarget, "IP") && !rule.DestinationMatchOppositeIps
        && rule.IpSecMatch == null && MatchesAllTraffic(rule);

    /// <summary>
    /// A custom allow from named devices to anything in the External zone. One that names a destination or a port is
    /// a deliberate exception.
    /// </summary>
    internal static bool IsDeviceAllow(FirewallRule rule) =>
        !rule.Predefined && !ManagedFirewallPolicies.IsManaged(rule.Name) && rule.ActionType.IsAllowAction() && rule.AllowsNewConnections()
        && rule.IsAnyDestination() && rule.IpSecMatch == null && MatchesAllTraffic(rule)
        && (Is(rule.SourceMatchingTarget, "CLIENT") || (Is(rule.SourceMatchingTarget, "IP") && !rule.SourceMatchOppositeIps));

    /// <summary>TCP and UDP on every port at all times. ICMP alone left out does not make a block a partial one.</summary>
    private static bool MatchesAllTraffic(FirewallRule rule) =>
        rule.IsAlwaysOn
        && FirewallGroupHelper.AllowsProtocol(rule.Protocol, rule.MatchOppositeProtocol, "tcp")
        && FirewallGroupHelper.AllowsProtocol(rule.Protocol, rule.MatchOppositeProtocol, "udp")
        && string.IsNullOrEmpty(rule.DestinationPort) && !rule.HasUnresolvedDestinationPortGroup
        && string.IsNullOrEmpty(rule.SourcePort) && !rule.HasUnresolvedSourcePortGroup
        && rule.WebDomains is not { Count: > 0 } && rule.AppIds is not { Count: > 0 } && rule.AppCategoryIds is not { Count: > 0 };

    /// <summary>
    /// Walks the policies in order for one source, taking off what each block stops, until a broad allow lets the
    /// rest through. A block that cannot be judged ends the walk with nothing exposed.
    /// </summary>
    private static Reach Walk(List<FirewallRule> rules, NetworkInfo network, Func<(FirewallRule Rule, IpFamily Family), bool?> matches, IpRangeSet candidates)
    {
        var (exposed, blocked) = (IpRangeSet.Empty, IpRangeSet.Empty);
        FirewallRule? allowedBy = null;
        foreach (var family in network.EvaluableFamilies)
        {
            var left = candidates.Only(family == IpFamily.IPv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
            foreach (var rule in rules)
            {
                if (left.IsEmpty) break;
                if (!Is(rule.SourceZoneId, network.FirewallZoneId) || !rule.MatchesIpFamily(family)
                    || rule.IsSingleWanBlock || !MatchesAllTraffic(rule)) continue;
                var isBlock = rule.ActionType.IsBlockAction() && rule.BlocksNewConnections();
                if (!isBlock && !(rule.ActionType.IsAllowAction() && rule.AllowsNewConnections())) continue;
                var source = matches((rule, family));
                if (source == false || (source == null && !isBlock)) continue;
                // Whether an IPsec match takes this traffic depends on the tunnel behind each subnet.
                if (rule.IpSecMatch != null)
                {
                    if (isBlock) break;
                    continue;
                }

                var destination = DestinationRange(rule);
                if (isBlock)
                {
                    if (destination == null ? !IsMatchedByContent(rule) : source == null && destination.Overlaps(left)) break;
                    if (destination == null) continue;
                    if (IsAddressBlock(rule)) blocked = blocked.Union(left.Intersect(destination));
                    left = left.Except(destination);
                    continue;
                }
                if (destination == null) continue;
                // An allow naming private addresses is a deliberate exception; one matching anything is not.
                if (rule.IsAnyDestination() || rule.DestinationMatchOppositeIps)
                {
                    var through = left.Intersect(destination);
                    exposed = exposed.Union(through);
                    if (!through.IsEmpty) allowedBy ??= rule;
                }
                left = left.Except(destination);
            }
        }
        return new Reach(exposed, exposed.IsEmpty ? null : allowedBy, blocked);
    }

    /// <summary>The addresses a policy's destination matches, or null when it is not matched by address.</summary>
    private static IpRangeSet? DestinationRange(FirewallRule rule)
    {
        if (rule.IsAnyDestination()) return Everything;
        if (!Is(rule.DestinationMatchingTarget, "IP") || rule.DestinationIps is not { Count: > 0 } ips || IpRangeSet.TryParse(ips) is not { } set)
            return null;
        return rule.DestinationMatchOppositeIps ? Everything.Except(set) : set;
    }

    /// <summary>
    /// Region destinations are countries, which no private address is in. A network destination (a WAN or a VPN
    /// client) can lead to a private subnet, so a block on one cannot be judged.
    /// </summary>
    private static bool IsMatchedByContent(FirewallRule rule) =>
        Is(rule.DestinationMatchingTarget, "REGION") || Is(rule.DestinationMatchingTarget, "WEB")
        || Is(rule.DestinationMatchingTarget, "APP") || Is(rule.DestinationMatchingTarget, "APP_CATEGORY");

    /// <summary>Whether the policy's source is the whole network; null when an address group did not resolve.</summary>
    private static bool? NetworkMatch(FirewallRule rule, NetworkInfo network, IpFamily family)
    {
        if (rule.AppliesToSourceNetwork(network, family)) return true;
        return Is(rule.SourceMatchingTarget, "IP") && rule.SourceIps is not { Count: > 0 } ? null : false;
    }

    /// <summary>Whether the policy's source is all of these devices; null when it could be some of them.</summary>
    internal static bool? DeviceMatch(FirewallRule rule, Devices devices, IpFamily family, IReadOnlyDictionary<string, KnownClient> clients)
    {
        if (rule.AppliesToSourceNetwork(devices.Network, family)) return true;
        if (Is(rule.SourceMatchingTarget, "NETWORK")) return false;
        if (Is(rule.SourceMatchingTarget, "CLIENT"))
        {
            var listed = (rule.SourceClientMacs ?? []).Select(MacAddressUtilities.Normalize).ToHashSet();
            if (devices.Macs.Count > 0) return devices.Macs.All(listed.Contains) ? true : devices.Macs.Any(listed.Contains) ? null : false;
            return listed.Any(m => clients.GetValueOrDefault(m) is not { Ip: { } ip }
                || IpRangeSet.TryParse([ip]) is not { } address || devices.Range?.Overlaps(address) != false) ? null : false;
        }
        if (!Is(rule.SourceMatchingTarget, "IP") || rule.SourceIps is not { Count: > 0 } ips || IpRangeSet.TryParse(ips) is not { } set) return null;
        // Devices are known by their IPv4 addresses only.
        if (family == IpFamily.IPv6 || devices.Range is not { } range) return null;
        bool? inside = set.Contains(range) ? true : set.Overlaps(range) ? null : false;
        return rule.SourceMatchOppositeIps ? !inside : inside;
    }

    /// <summary>
    /// The allow's devices on untrusted networks in its source zone, by network. Hosts that monitor the site are left
    /// out, as is an address entry covering a whole network, which that network's own check judges.
    /// </summary>
    internal static IEnumerable<Devices> Place(FirewallRule allow, IReadOnlyList<NetworkInfo> networks,
        IReadOnlyDictionary<string, KnownClient> known, IReadOnlyList<ManagementHost> managementHosts)
    {
        var untrusted = networks.Where(n => Is(n.FirewallZoneId, allow.SourceZoneId) && FirewallPolicyText.IsUntrusted(n.Purpose)).ToList();
        var hosts = IpRangeSet.TryParse(managementHosts.Select(h => h.Ip)) ?? IpRangeSet.Empty;
        if (Is(allow.SourceMatchingTarget, "CLIENT"))
        {
            var clients = (allow.SourceClientMacs ?? []).Select(m => known.GetValueOrDefault(MacAddressUtilities.Normalize(m))).OfType<KnownClient>()
                .Where(c => c.NetworkId != null);
            // Each device alone: a block for one of them says nothing about the others.
            foreach (var client in clients)
            {
                if (untrusted.FirstOrDefault(n => Is(n.Id, client.NetworkId)) is not { } network) continue;
                var address = (client.FixedIp ?? client.IpOn(network)) is { } ip ? IpRangeSet.TryParse([ip]) : null;
                if (address?.Overlaps(hosts) == true) continue;
                yield return new Devices(network, [client.Name], [client.Mac], address);
            }
            yield break;
        }

        foreach (var network in untrusted)
        {
            if (IpRangeSet.TryParse(network.SubnetsFor(IpFamily.IPv4)) is not { IsEmpty: false } subnet) continue;
            foreach (var entry in allow.SourceIps ?? [])
            {
                if (IpRangeSet.TryParse([entry]) is not { } listed || listed.Contains(subnet)) continue;
                var range = listed.Intersect(subnet).Except(hosts);
                if (range.IsEmpty) continue;
                var name = known.Values.FirstOrDefault(c => c.Ip == entry.Trim())?.Name;
                yield return new Devices(network, [name == null ? entry.Trim() : $"{name} ({entry.Trim()})"], [], range);
            }
        }
    }

    private static List<string> Listed(List<Destination> destinations, IpRangeSet exposed) =>
        destinations.Where(d => d.Range.Overlaps(exposed)).Select(d => d.Entry).ToList();

    private static List<string> Blockers(Dictionary<NetworkInfo, Reach> reaches, IpRangeSet exposed) =>
        reaches.Where(r => r.Value.Blocked.Overlaps(exposed)).Select(r => r.Key.Name).ToList();

    private static AuditIssue NetworkIssue(Inputs input, NetworkInfo network, FirewallRule allowedBy, List<string> open, List<string> blockers)
    {
        var via = allowedBy.Predefined ? "" : $" through {FirewallPolicyText.Policy(allowedBy)}";
        return new AuditIssue
        {
            Type = IssueTypes.IncompleteBlock,
            Severity = AuditSeverity.Recommended,
            Message = $"{network.Name} ({network.Purpose.ToDisplayString()}) can reach {FirewallPolicyText.Names(open)} in the External zone{via}. " +
                      $"Your policies block {(open.Count == 1 ? "it" : "these")} for {FirewallPolicyText.Names(blockers)}.",
            RecommendedAction = Recommend(input, [network], open, allowedBy),
            CurrentNetwork = network.Name,
            CurrentVlan = network.VlanId,
            Metadata = Metadata(allowedBy, open, [network.Name]),
            RuleId = "FW-INCOMPLETE-BLOCK-001",
            ScoreImpact = 5,
        };
    }

    private static AuditIssue DeviceIssue(Inputs input, FirewallRule allow, List<Devices> affected, List<string> open, List<string> blockers)
    {
        var networks = affected.Select(d => d.Network).Distinct().ToList();
        var where = string.Join(", ", networks.Select(n => $"{n.Name} ({n.Purpose.ToDisplayString()})"));
        return new AuditIssue
        {
            Type = IssueTypes.IncompleteBlock,
            Severity = AuditSeverity.Recommended,
            Message = $"{FirewallPolicyText.Policy(allow)} lets {FirewallPolicyText.Names(affected.SelectMany(d => d.Names).Distinct().ToList())} on {where} reach " +
                      $"{FirewallPolicyText.Names(open)} in the External zone. Your policies block {(open.Count == 1 ? "it" : "these")} for {FirewallPolicyText.Names(blockers)}.",
            RecommendedAction = Recommend(input, networks, open, allow),
            Metadata = Metadata(allow, open, networks.Select(n => n.Name)),
            RuleId = "FW-INCOMPLETE-BLOCK-002",
            ScoreImpact = 3,
        };
    }

    // The list is whole here, unlike the message's: this is what the operator types into the policy.
    private static string Recommend(Inputs input, List<NetworkInfo> networks, List<string> open, FirewallRule allow) =>
        $"Add a Block policy from Source Zone {FirewallPolicyText.Zone(input.ZoneNames, networks[0].FirewallZoneId)}, " +
        $"Source Network {string.Join(", ", networks.Select(n => n.Name))}, to Destination Zone {FirewallPolicyText.Zone(input.ZoneNames, input.ExternalZoneId)}, " +
        $"Destination IP {string.Join(", ", open)}, Protocol All, above {(allow.Predefined ? "any Allow policy for the same traffic" : FirewallPolicyText.Policy(allow))}." +
        FirewallPolicyText.KeepMonitoring(networks, input.ManagementHosts);

    private static Dictionary<string, object> Metadata(FirewallRule allow, List<string> open, IEnumerable<string> networks) => new()
    {
        ["rule_name"] = allow.Name ?? allow.Id,
        [RuleIdKey] = allow.Id,
        [DestinationsKey] = open,
        ["networks"] = networks.ToList(),
    };

    private static bool Is(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
