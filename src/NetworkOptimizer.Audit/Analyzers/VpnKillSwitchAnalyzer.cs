using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Audit.Analyzers;

/// <summary>
/// Policy-Based Routes to a VPN client with Kill Switch on, checked for a Block firewall policy that keeps their
/// traffic off every WAN. Kill Switch alone does not: UniFi can still send the traffic out a WAN in some VPN
/// failure states. Zone-based firewall puts WANs and VPN clients in one External zone, so the block must name
/// the WAN networks as its destination (possible from Network 11.0.103) or cover every External destination.
/// </summary>
[VendorSpecific("UniFi", "v2 trafficroutes kill_switch_enabled/target_devices against zone-based firewall policies")]
public static class VpnKillSwitchAnalyzer
{
    /// <summary>First UniFi Network version that can name a network in the External zone as a policy destination.</summary>
    public static readonly Version MinExternalNetworkDestinationVersion = new(11, 0, 103);

    /// <summary>The inputs the check reads; every collection may be missing when its read failed.</summary>
    public sealed record Inputs
    {
        /// <summary>v2 trafficroutes.</summary>
        public IReadOnlyList<UniFiTrafficRouteResponse>? Routes { get; init; }
        /// <summary>rest/networkconf: WANs, VPN clients, and internal networks.</summary>
        public IReadOnlyList<UniFiNetworkConfig>? NetworkConfigs { get; init; }
        /// <summary>Internal networks as the Audit reads them.</summary>
        public IReadOnlyList<NetworkInfo> Networks { get; init; } = [];
        /// <summary>Parsed firewall policies, predefined ones included.</summary>
        public IReadOnlyList<FirewallRule>? Rules { get; init; }
        /// <summary>The External zone's id; null or the legacy marker skips the check.</summary>
        public string? ExternalZoneId { get; init; }
        /// <summary>Each known client's network id and address, by MAC.</summary>
        public IReadOnlyDictionary<string, (string NetworkId, string? Ip)> ClientsByMac { get; init; } =
            new Dictionary<string, (string, string?)>();
        /// <summary>Zone names by id, for the recommendation.</summary>
        public IReadOnlyDictionary<string, string>? ZoneNames { get; init; }
        /// <summary>
        /// WAN network groups ("WAN", "WAN2") the gateway has an interface for; null when unknown, which checks every
        /// enabled WAN. A WAN record outside it (UniFi Network's unused default WAN profile) carries no traffic.
        /// </summary>
        public IReadOnlySet<string>? LiveWanGroups { get; init; }
        /// <summary>The UniFi Network application version, or null when unknown.</summary>
        public string? NetworkApplicationVersion { get; init; }
        /// <summary>The gateway's name, which the finding is filed under.</summary>
        public string GatewayName { get; init; } = "Gateway";
    }

    private sealed record Source(NetworkInfo Network, string? Mac, string? Ip);

    /// <summary>One finding per route whose traffic some WAN would still carry.</summary>
    public static List<AuditIssue> Analyze(Inputs input)
    {
        var issues = new List<AuditIssue>();
        var ext = input.ExternalZoneId;
        if (input.Routes is not { Count: > 0 } routes || input.Rules is not { } rules || input.NetworkConfigs is not { } configs
            || string.IsNullOrEmpty(ext) || ext == FirewallRuleParser.LegacyExternalZoneId)
            return issues;

        // A paused (disabled) VPN client stays in: a paused VPN is one of the states Kill Switch lets traffic out by a WAN.
        var vpnClients = configs.Where(n => Is(n.Purpose, "vpn-client"))
            .ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var wans = configs.Where(n => n.Enabled && Is(n.Purpose, "wan")
            && (input.LiveWanGroups == null || string.IsNullOrEmpty(n.WanNetworkgroup) || input.LiveWanGroups.Contains(n.WanNetworkgroup)))
            .ToList();
        if (vpnClients.Count == 0 || wans.Count == 0) return issues;
        var zoneRules = rules.Where(r => string.Equals(r.DestinationZoneId, ext, StringComparison.OrdinalIgnoreCase)).ToList();
        var internalNetworks = input.Networks
            .Where(n => n.Enabled && !string.Equals(n.FirewallZoneId, ext, StringComparison.OrdinalIgnoreCase)).ToList();
        var networksById = internalNetworks.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var route in routes)
        {
            if (!route.Enabled || !route.KillSwitchEnabled || route.NetworkId is not { } vpnId
                || !vpnClients.TryGetValue(vpnId, out var vpn))
                continue;
            if (!ReachesInternet(route, out var routeEntries)) continue;

            var sources = Sources(route, internalNetworks, networksById, input.ClientsByMac);
            if (sources.Count == 0) continue;

            // Each WAN that would carry some of the route's traffic, with the families and the policy that lets it out.
            var leaks = new List<(UniFiNetworkConfig Wan, IpFamily Family, FirewallRule? AllowedBy)>();
            foreach (var wan in wans)
                foreach (var family in Families(route, routeEntries, wan))
                    foreach (var source in sources)
                    {
                        // A network without IPv6 sends nothing over IPv6.
                        if (family == IpFamily.IPv6 && !source.Network.HasIpv6) continue;
                        var decision = FirewallRuleEvaluator.DecideFlow(zoneRules,
                            rule => rule.IsSingleWanBlock && SingleWanBlockCovers(wan, wans) is var covers and not true ? covers
                                : Matches(rule, source, wan, family, routeEntries, input.ClientsByMac), family);
                        // No deciding policy means the zone pair's predefined policies are missing: cannot tell.
                        if (decision.Undecided != null || decision.Rule is not { } decider || decider.ActionType.IsBlockAction()) continue;
                        leaks.Add((wan, family, decider));
                        break;
                    }
            if (leaks.Count == 0) continue;

            issues.Add(BuildIssue(input, route, vpn, sources, leaks));
        }
        return issues;
    }

    /// <summary>
    /// Whether UniFi's block on one cellular WAN applies to this WAN: never on another kind of WAN, and unknown with two
    /// cellular WANs, since the policy does not say which.
    /// </summary>
    private static bool? SingleWanBlockCovers(UniFiNetworkConfig wan, List<UniFiNetworkConfig> wans) =>
        !wan.IsCellularWan ? false : wans.Count(w => w.IsCellularWan) == 1 ? true : null;

    /// <summary>
    /// Whether a leak of the route's traffic could reach anything: an IP route only to private addresses (a remote
    /// site's subnet) cannot. <paramref name="entries"/> gets an IP route's entries, null for the other kinds.
    /// </summary>
    private static bool ReachesInternet(UniFiTrafficRouteResponse route, out List<UniFiTrafficRouteIpEntry>? entries)
    {
        entries = null;
        if (!Is(route.MatchingTarget, "IP")) return true;
        // A range joins the list as "start-stop", the form firewall address entries use.
        var ranges = (route.IpRanges ?? [])
            .Where(r => !string.IsNullOrWhiteSpace(r.IpStart) && !string.IsNullOrWhiteSpace(r.IpStop))
            .Select(r => new UniFiTrafficRouteIpEntry { IpOrSubnet = $"{r.IpStart!.Trim()}-{r.IpStop!.Trim()}", IpVersion = r.IpVersion });
        entries = (route.IpAddresses ?? []).Where(e => !string.IsNullOrWhiteSpace(e.IpOrSubnet)).Concat(ranges).ToList();
        return entries.Any(e => Ends(e.IpOrSubnet!).Any(a => !NetworkUtilities.IsPrivateIpAddress(a)));
    }

    private static IEnumerable<IpFamily> Families(UniFiTrafficRouteResponse route, List<UniFiTrafficRouteIpEntry>? entries, UniFiNetworkConfig wan)
    {
        var wanHasV6 = !string.IsNullOrEmpty(wan.WanTypeV6) && !Is(wan.WanTypeV6, "disabled");
        if (entries == null)
        {
            yield return IpFamily.IPv4;
            if (wanHasV6) yield return IpFamily.IPv6;
            yield break;
        }
        if (entries.Any(e => !IsV6(e))) yield return IpFamily.IPv4;
        if (wanHasV6 && entries.Any(IsV6)) yield return IpFamily.IPv6;
    }

    private static List<Source> Sources(UniFiTrafficRouteResponse route, List<NetworkInfo> internalNetworks,
        Dictionary<string, NetworkInfo> networksById, IReadOnlyDictionary<string, (string NetworkId, string? Ip)> clients)
    {
        var sources = new List<Source>();
        foreach (var target in route.TargetDevices ?? [])
        {
            if (Is(target.Type, "ALL_CLIENTS"))
                sources.AddRange(internalNetworks.Select(n => new Source(n, null, null)));
            else if (Is(target.Type, "NETWORK") && target.NetworkId is { } netId && networksById.TryGetValue(netId, out var net))
                sources.Add(new Source(net, null, null));
            // A client never seen has no network to place it in, so its policies cannot be judged.
            else if (Is(target.Type, "CLIENT") && target.ClientMac is { } mac
                     && clients.TryGetValue(NormalizeMac(mac), out var client)
                     && networksById.TryGetValue(client.NetworkId, out var clientNet))
                sources.Add(new Source(clientNet, mac, client.Ip));
        }
        return sources;
    }

    /// <summary>
    /// The rule's say in one new connection from the source out the WAN. A Block counts only when it covers all of
    /// the route's traffic; an Allow counts when it covers any of it, since a slice let out is still a leak.
    /// </summary>
    private static bool? Matches(FirewallRule rule, Source source, UniFiNetworkConfig wan, IpFamily family,
        List<UniFiTrafficRouteIpEntry>? routeEntries, IReadOnlyDictionary<string, (string NetworkId, string? Ip)> clients)
    {
        var isBlock = rule.ActionType.IsBlockAction();
        if (!string.IsNullOrEmpty(rule.SourceZoneId) && !string.IsNullOrEmpty(source.Network.FirewallZoneId)
            && !string.Equals(rule.SourceZoneId, source.Network.FirewallZoneId, StringComparison.OrdinalIgnoreCase))
            return false;

        var sourceMatch = SourceMatch(rule, source, family, clients, isBlock);
        if (sourceMatch != true) return sourceMatch;

        var destination = DestinationCoverage(rule, wan, family, routeEntries);
        var everything = destination == Coverage.All && CoversAllTraffic(rule);
        return isBlock ? everything : destination != Coverage.None;
    }

    private static bool? SourceMatch(FirewallRule rule, Source source, IpFamily family,
        IReadOnlyDictionary<string, (string NetworkId, string? Ip)> clients, bool isBlock)
    {
        if (source.Mac != null)
        {
            if (Is(rule.SourceMatchingTarget, "CLIENT") || !string.IsNullOrEmpty(source.Ip))
                return rule.MatchesSourceHost(source.Network.Id, source.Ip ?? "", source.Mac);
            return Is(rule.SourceMatchingTarget, "IP") ? null : rule.AppliesToSourceNetwork(source.Network, family);
        }

        if (rule.AppliesToSourceNetwork(source.Network, family)) return true;
        // A block on some of a network's devices does not cover the network; an allow for some of them leaks them.
        if (isBlock) return false;
        return Is(rule.SourceMatchingTarget, "CLIENT")
            && (rule.SourceClientMacs ?? []).Any(m => clients.TryGetValue(NormalizeMac(m), out var c)
                && string.Equals(c.NetworkId, source.Network.Id, StringComparison.OrdinalIgnoreCase));
    }

    private enum Coverage { None, Some, All }

    private static Coverage DestinationCoverage(FirewallRule rule, UniFiNetworkConfig wan, IpFamily family,
        List<UniFiTrafficRouteIpEntry>? routeEntries)
    {
        var target = rule.DestinationMatchingTarget;
        if (string.IsNullOrEmpty(target) || Is(target, "ANY")) return Coverage.All;
        if (Is(target, "NETWORK"))
        {
            var named = (rule.DestinationNetworkIds ?? []).Contains(wan.Id, StringComparer.OrdinalIgnoreCase);
            return named != rule.DestinationMatchOppositeNetworks ? Coverage.All : Coverage.None;
        }
        if (Is(target, "IP"))
        {
            var ips = rule.DestinationIps ?? [];
            if (rule.DestinationMatchOppositeIps || ips.Count == 0) return Coverage.Some;
            // A route's leak goes to internet addresses; a policy on private addresses only (a VPN's remote subnet) never meets it.
            if (ips.All(i => NetworkUtilities.IsPrivateIpAddress(BaseAddress(i)))) return Coverage.None;
            if (routeEntries == null) return Coverage.Some;
            var wanted = routeEntries.Where(e => IsV6(e) == (family == IpFamily.IPv6)).Select(e => AsCidr(e.IpOrSubnet!)).ToList();
            var ruleCidrs = ips.Select(AsCidr).ToList();
            if (wanted.All(e => e.Contains('-')
                    ? ips.Any(i => Ends(e).All(a => NetworkUtilities.IsIpInEntry(a, i)))
                    : NetworkUtilities.AnyCidrCoversSubnet(ruleCidrs, e)))
                return Coverage.All;
            return wanted.Any(e => ips.Any(i => NetworkUtilities.IsIpInEntry(BaseAddress(e), i) || NetworkUtilities.IsIpInEntry(BaseAddress(i), e)))
                ? Coverage.Some : Coverage.None;
        }
        // Web, app, and region destinations match a slice of any route's traffic.
        return Coverage.Some;
    }

    private static bool CoversAllTraffic(FirewallRule rule) =>
        (string.IsNullOrEmpty(rule.Protocol) || Is(rule.Protocol, "all")) && !rule.MatchOppositeProtocol
        && string.IsNullOrEmpty(rule.DestinationPort) && !rule.HasUnresolvedDestinationPortGroup
        && string.IsNullOrEmpty(rule.SourcePort) && rule.IsAlwaysOn
        && rule.AppIds is not { Count: > 0 } && rule.AppCategoryIds is not { Count: > 0 };

    private static AuditIssue BuildIssue(Inputs input, UniFiTrafficRouteResponse route, UniFiNetworkConfig vpn,
        List<Source> sources, List<(UniFiNetworkConfig Wan, IpFamily Family, FirewallRule? AllowedBy)> leaks)
    {
        var routeName = string.IsNullOrWhiteSpace(route.Description) ? "Unnamed route" : route.Description.Trim();
        var wanNames = leaks.Select(l => l.Wan).DistinctBy(w => w.Id).Select(WanName).ToList();
        var wanList = string.Join(", ", wanNames);
        var ipv6Only = leaks.All(l => l.Family == IpFamily.IPv6);
        // Name an Allow only when that one custom policy lets out every leak listed; a predefined default says nothing.
        var deciders = leaks.Select(l => l.AllowedBy).DistinctBy(r => r?.Id).ToList();
        var allowedBy = deciders.Count == 1 && deciders[0] is { Predefined: false } only ? only : null;

        var message = allowedBy != null
            ? $"Policy-Based Route \"{routeName}\" sends its traffic through {vpn.Name} with Kill Switch on, but Allow policy \"{allowedBy.Name}\" lets it out by {wanList}{IpFamilyText.Suffix(ipv6Only)}. Kill Switch alone doesn't always keep this traffic off a WAN."
            : $"Policy-Based Route \"{routeName}\" sends its traffic through {vpn.Name} with Kill Switch on, but no Block policy stops it leaving by {wanList}{IpFamilyText.Suffix(ipv6Only)}. Kill Switch alone doesn't always keep this traffic off a WAN.";

        var zone = sources.Select(s => s.Network.FirewallZoneId).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var zoneName = zone.Count == 1 && input.ZoneNames?.TryGetValue(zone[0], out var name) == true ? name : "your devices' zone";
        var targets = route.TargetDevices ?? [];
        var sourceText = targets.Any(t => Is(t.Type, "ALL_CLIENTS")) ? "Any"
            : sources.All(s => s.Mac == null) ? string.Join(", ", sources.Select(s => s.Network.Name).Distinct())
            : "this route's devices";
        var policy = $"add a Block policy from Source Zone {zoneName}, Source {sourceText}, to Destination Zone External, " +
                     $"Destination Network {wanList}, Protocol All, IP Version Both, above any Allow policy for the same traffic.";
        var version = PortLockSupport.ParseVersion(input.NetworkApplicationVersion);
        var recommendation = version != null && version < MinExternalNetworkDestinationVersion
            ? $"Update UniFi Network to {MinExternalNetworkDestinationVersion} or later, which can name a WAN as a policy destination, then {policy}"
            : char.ToUpperInvariant(policy[0]) + policy[1..];

        return new AuditIssue
        {
            Type = IssueTypes.VpnKillSwitchLeak,
            Severity = AuditSeverity.Recommended,
            Message = message,
            DeviceName = input.GatewayName,
            Metadata = IpFamilyText.Tag(new Dictionary<string, object>
            {
                ["route"] = routeName,
                ["vpn"] = vpn.Name,
                ["wans"] = wanNames,
                ["allowed_by"] = allowedBy?.Name ?? "",
            }, ipv6Only),
            RuleId = "FW-VPN-KILLSWITCH-001",
            ScoreImpact = 5,
            RecommendedAction = recommendation,
        };
    }

    private static string WanName(UniFiNetworkConfig wan) =>
        wan.Name.Length > 0 ? wan.Name : wan.WanNetworkgroup ?? "WAN";

    private static bool IsV6(UniFiTrafficRouteIpEntry e) =>
        Is(e.IpVersion, "v6") || (e.IpOrSubnet?.Contains(':') ?? false);

    private static string BaseAddress(string entry) => entry.Split('/')[0].Split('-')[0].Trim();

    /// <summary>A range's two ends; an address or subnet's base address alone. One entry covering both ends covers the range.</summary>
    private static string[] Ends(string entry) =>
        entry.Contains('-') && !entry.Contains('/') ? entry.Split('-').Select(p => p.Trim()).ToArray() : [BaseAddress(entry)];

    /// <summary>A bare address as a one-host CIDR, so it compares against subnets; anything else unchanged.</summary>
    private static string AsCidr(string entry)
    {
        var e = entry.Trim();
        if (e.Contains('/') || e.Contains('-')) return e;
        return e + (e.Contains(':') ? "/128" : "/32");
    }

    private static string NormalizeMac(string mac) => mac.Replace('-', ':').ToLowerInvariant();

    private static bool Is(string? value, string expected) => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
}
