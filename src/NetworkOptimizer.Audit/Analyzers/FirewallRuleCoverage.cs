using System.Net.Sockets;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Audit.Analyzers;

/// <summary>
/// Whether one zone-based policy matches everything another does, and whether two policies can meet at all.
/// Both answers lean the safe way: what cannot be judged is not covered, and may overlap.
/// <see cref="FirewallRuleOverlapDetector"/> answers "do they likely overlap" instead, and treats unlike target
/// kinds (a client and an address) as apart; never use it to show that a policy between two others is harmless.
/// </summary>
public sealed class FirewallRuleCoverage
{
    /// <summary>One policy covering another.</summary>
    /// <param name="ThroughFixedIps">The cover holds only while the narrower policy's devices keep their fixed IPs.</param>
    public sealed record Result(bool ThroughFixedIps);

    /// <summary>
    /// UDP ports only a server listens on. Other UDP services (WireGuard, Tailscale, NTP, IPsec) also send from their
    /// own port, so a reply can carry it as its destination: never add one of those here.
    /// </summary>
    private static readonly HashSet<int> UdpServerPorts = [80, 443, 445, 2049, 3389];

    /// <summary>Below every range an operating system picks a TCP client port from.</summary>
    private const int FirstTcpClientPort = 10000;

    private enum Side { Source, Destination }

    private static readonly string[] KnownProtocols = ["tcp", "udp", "icmp", "icmpv6"];

    private readonly Dictionary<string, NetworkInfo> _networks;
    private readonly Dictionary<string, UniFiNetworkConfig> _configs;
    private readonly IReadOnlyDictionary<string, KnownClient> _clients;
    // By list instance: each policy is compared with every other in its zone pair, and a list can be long.
    private readonly Dictionary<List<string>, IpRangeSet?> _parsedLists = new(ReferenceEqualityComparer.Instance);

    /// <param name="networks">Internal networks as the audit reads them.</param>
    /// <param name="configs">rest/networkconf, for the networks the audit's list leaves out (VPN clients).</param>
    /// <param name="clients">Known clients by MAC.</param>
    public FirewallRuleCoverage(IEnumerable<NetworkInfo> networks, IEnumerable<UniFiNetworkConfig>? configs,
        IReadOnlyDictionary<string, KnownClient> clients)
    {
        _networks = networks.GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        _configs = (configs ?? []).GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        _clients = clients;
    }

    /// <summary>
    /// How <paramref name="outer"/> matches all the traffic <paramref name="inner"/> does, or null when it does not or
    /// cannot be shown to. Actions and order are the caller's to judge.
    /// </summary>
    public Result? Covers(FirewallRule outer, FirewallRule inner)
    {
        if (!SameZones(outer, inner) || !outer.IsAlwaysOn) return null;
        if (outer.IpSecMatch != null && outer.IpSecMatch != inner.IpSecMatch) return null;
        if (!inner.MatchedConnectionStates().IsSubsetOf(outer.MatchedConnectionStates())) return null;
        if (!Protocols(inner, outer, inner).IsSubsetOf(Protocols(outer, outer, inner))) return null;
        if (!IcmpCovers(outer, inner)) return null;
        foreach (var side in (Side[])[Side.Source, Side.Destination])
            if (!PortsCover(outer, inner, side)) return null;

        var families = Families(inner);
        if (families.Count == 0) return null;
        var throughFixedIps = false;
        foreach (var family in families)
        {
            if (!outer.MatchesIpFamily(family)) return null;
            foreach (var side in (Side[])[Side.Source, Side.Destination])
                if (!SideCovers(outer, inner, side, family, ref throughFixedIps)) return null;
        }
        return new Result(throughFixedIps);
    }

    /// <summary>Whether the two policies could match the same connection. False only when they provably cannot.</summary>
    public bool MayOverlap(FirewallRule a, FirewallRule b)
    {
        if (!SameZones(a, b)
            || !FirewallRuleOverlapDetector.IpVersionsOverlap(a, b)
            || !FirewallRuleOverlapDetector.ConnectionStatesOverlap(a, b)
            || !Protocols(a, a, b).Overlaps(Protocols(b, a, b)))
            return false;
        return !Apart(a, b, Side.Source) && !Apart(a, b, Side.Destination)
            && !PortsApart(a, b, Side.Source) && !PortsApart(a, b, Side.Destination);
    }

    /// <summary>
    /// Whether the policy could match a reply to a connection the other side opened. False only for policies on NEW
    /// alone, or to service ports no client sends from.
    /// </summary>
    public static bool MayMatchReplies(FirewallRule rule)
    {
        if (!rule.MatchedConnectionStates().Overlaps(["ESTABLISHED", "RELATED"])) return false;
        var protocols = Protocols(rule, rule, rule);
        if (!protocols.IsSubsetOf(["tcp", "udp"])) return true;
        var (ports, opposite, unresolved) = Ports(rule, Side.Destination);
        if (unresolved || opposite || string.IsNullOrEmpty(ports) || ReadPorts(ports) is not { } read) return true;
        return (protocols.Contains("tcp") && read.Any(p => p >= FirstTcpClientPort))
            || (protocols.Contains("udp") && !read.IsSubsetOf(UdpServerPorts));
    }

    private static bool SameZones(FirewallRule a, FirewallRule b) =>
        !string.IsNullOrEmpty(a.SourceZoneId) && !string.IsNullOrEmpty(a.DestinationZoneId)
        && Is(a.SourceZoneId, b.SourceZoneId) && Is(a.DestinationZoneId, b.DestinationZoneId);

    /// <summary>
    /// The families the policy can match. Both narrows to IPv4 when an address list holds only IPv4, or when no
    /// source network has IPv6.
    /// </summary>
    private List<IpFamily> Families(FirewallRule rule) => new[] { IpFamily.IPv4, IpFamily.IPv6 }
        .Where(f => rule.MatchesIpFamily(f) && ListReaches(rule, Side.Source, f) && ListReaches(rule, Side.Destination, f)
            && (f == IpFamily.IPv4 || SourceHasIpv6(rule)))
        .ToList();

    private bool ListReaches(FirewallRule rule, Side side, IpFamily family) =>
        Kind(rule, side) != "IP" || Opposite(rule, side) || Addresses(rule, side)?.Only(Af(family)).IsEmpty != true;

    private bool SourceHasIpv6(FirewallRule rule)
    {
        var kind = Kind(rule, Side.Source);
        if (kind == "NETWORK" && !Opposite(rule, Side.Source))
            return Items(rule, Side.Source).Any(id => !_networks.TryGetValue(id, out var n) || n.HasIpv6);
        // A device with a fixed IP is on that address's network; one without could be on any.
        if (kind == "CLIENT")
            return Items(rule, Side.Source).Any(mac => Client(mac)?.LastingAddress is not { } ip
                || !_networks.Values.Any(n => NetworkUtilities.IsIpInSubnet(ip, n.Subnet))
                || _networks.Values.Any(n => n.HasIpv6 && NetworkUtilities.IsIpInSubnet(ip, n.Subnet)));
        var zone = _networks.Values.Where(n => Is(n.FirewallZoneId, rule.SourceZoneId)).ToList();
        return zone.Count == 0 || zone.Any(n => n.HasIpv6);
    }

    private bool SideCovers(FirewallRule outer, FirewallRule inner, Side side, IpFamily family, ref bool throughFixedIps)
    {
        var (outerKind, innerKind) = (Kind(outer, side), Kind(inner, side));
        if (outerKind == "ANY") return true;
        if (innerKind == "ANY") return false;
        var (outerOpposite, innerOpposite) = (Opposite(outer, side), Opposite(inner, side));

        if (outerKind == innerKind)
        {
            switch (outerKind)
            {
                case "IP":
                    if (Addresses(outer, side)?.Only(Af(family)) is not { } o || Addresses(inner, side)?.Only(Af(family)) is not { } i)
                        return false;
                    // What an "all but these" list does to a family it names no address of is not known.
                    return (outerOpposite, innerOpposite) switch
                    {
                        (false, false) => !i.IsEmpty && o.Contains(i),
                        (true, true) => o.IsEmpty == i.IsEmpty && i.Contains(o),
                        (true, false) => !o.IsEmpty && !o.Overlaps(i),
                        _ => false,
                    };
                case "NETWORK":
                    var (outerIds, innerIds) = (Items(outer, side), Items(inner, side));
                    return (outerOpposite, innerOpposite) switch
                    {
                        (false, false) => innerIds.Count > 0 && innerIds.IsSubsetOf(outerIds),
                        (true, true) => outerIds.IsSubsetOf(innerIds),
                        (true, false) => innerIds.Count > 0 && !outerIds.Overlaps(innerIds),
                        _ => false,
                    };
                case "CLIENT" or "WEB" or "REGION" or "APP" or "APP_CATEGORY":
                    // A group that did not resolve, or a kind the parser leaves empty, cannot be compared.
                    if (side == Side.Destination && (outer.HasUnresolvedDestinationDomainGroup || inner.HasUnresolvedDestinationDomainGroup))
                        return false;
                    var innerItems = Items(inner, side);
                    return innerItems.Count > 0 && innerItems.IsSubsetOf(Items(outer, side));
                default:
                    return false;
            }
        }

        // Across kinds, compare by address; Match Opposite there is not judged.
        if (outerOpposite || innerOpposite || outerKind is not ("IP" or "NETWORK")) return false;
        if (AddressesOf(outer, side, outerKind, family) is not { } outerSet) return false;
        if (innerKind is "IP" or "NETWORK")
            return AddressesOf(inner, side, innerKind, family) is { IsEmpty: false } innerSet && outerSet.Contains(innerSet);
        if (innerKind != "CLIENT" || family != IpFamily.IPv4) return false;

        var fixedIps = Items(inner, side).Select(mac => Client(mac)?.LastingAddress).ToList();
        if (fixedIps.Count == 0 || fixedIps.Any(ip => ip == null)) return false;
        if (IpRangeSet.TryParse(fixedIps!) is not { IsEmpty: false } devices || !outerSet.Contains(devices)) return false;
        throughFixedIps = true;
        return true;
    }

    /// <summary>The addresses a list or a set of networks names, or null when one cannot be read.</summary>
    private IpRangeSet? AddressesOf(FirewallRule rule, Side side, string kind, IpFamily family)
    {
        if (kind == "IP") return Addresses(rule, side)?.Only(Af(family));
        var subnets = new List<string>();
        foreach (var id in Items(rule, side))
        {
            var own = _networks.TryGetValue(id, out var network) ? network.SubnetsFor(family)
                : _configs.TryGetValue(id, out var config) && family == IpFamily.IPv4 && !string.IsNullOrEmpty(config.IpSubnet) ? [config.IpSubnet]
                : [];
            if (own.Count == 0) return null;
            subnets.AddRange(own);
        }
        return subnets.Count == 0 ? null : IpRangeSet.TryParse(subnets);
    }

    private bool Apart(FirewallRule a, FirewallRule b, Side side)
    {
        var (kindA, kindB) = (Kind(a, side), Kind(b, side));
        var (oppositeA, oppositeB) = (Opposite(a, side), Opposite(b, side));
        if (kindA == "CLIENT" && kindB == "CLIENT")
            return Items(a, side) is { Count: > 0 } macsA && Items(b, side) is { Count: > 0 } macsB && !macsA.Overlaps(macsB);
        if (kindA is not ("IP" or "NETWORK") || kindB is not ("IP" or "NETWORK") || (oppositeA && oppositeB)) return false;
        if (kindA == "NETWORK" && kindB == "NETWORK")
        {
            var (idsA, idsB) = (Items(a, side), Items(b, side));
            if (idsA.Count == 0 || idsB.Count == 0) return false;
            return oppositeA ? idsB.IsSubsetOf(idsA) : oppositeB ? idsA.IsSubsetOf(idsB) : !idsA.Overlaps(idsB);
        }
        foreach (var family in (IpFamily[])[IpFamily.IPv4, IpFamily.IPv6])
        {
            if (!a.MatchesIpFamily(family) || !b.MatchesIpFamily(family)) continue;
            // An address list matches nothing of a family it names no address of.
            if (!ListReaches(a, side, family) || !ListReaches(b, side, family)) continue;
            // A network without a readable IPv6 prefix could hold any address of the family.
            if (AddressesOf(a, side, kindA, family) is not { } setA || AddressesOf(b, side, kindB, family) is not { } setB) return false;
            if ((oppositeA && setA.IsEmpty) || (oppositeB && setB.IsEmpty)) return false;
            var apart = oppositeA ? setA.Contains(setB) : oppositeB ? setB.Contains(setA) : !setA.Overlaps(setB);
            if (!apart) return false;
        }
        return true;
    }

    /// <summary>The protocols a policy matches, over the known ones, any either policy names, and "other" for the rest.</summary>
    private static HashSet<string> Protocols(FirewallRule rule, FirewallRule a, FirewallRule b)
    {
        var named = Split(rule.Protocol);
        if (named.Count == 0) return rule.MatchOppositeProtocol ? [] : All();
        if (!rule.MatchOppositeProtocol) return named;
        var rest = All();
        rest.ExceptWith(named);
        return rest;

        HashSet<string> All() => [.. KnownProtocols, "other", .. Split(a.Protocol), .. Split(b.Protocol)];

        static HashSet<string> Split(string? protocol) => (protocol ?? "all").Trim().ToLowerInvariant() switch
        {
            "" or "all" => [],
            // UniFi has stored TCP and UDP both ways.
            "tcp_udp" or "tcp udp" => ["tcp", "udp"],
            var one => [one],
        };
    }

    private static bool IcmpCovers(FirewallRule outer, FirewallRule inner) =>
        !Protocols(inner, outer, inner).Overlaps(["icmp", "icmpv6"])
        || (TypeCovers(outer.IcmpTypename, inner.IcmpTypename) && TypeCovers(outer.IcmpV6Typename, inner.IcmpV6Typename));

    private static bool TypeCovers(string? outer, string? inner) =>
        string.IsNullOrEmpty(outer) || Is(outer, "ANY") || Is(outer, inner);

    private static bool PortsCover(FirewallRule outer, FirewallRule inner, Side side)
    {
        var (outerPorts, outerOpposite, outerUnresolved) = Ports(outer, side);
        if (outerUnresolved) return false;
        if (string.IsNullOrEmpty(outerPorts)) return true;
        var (innerPorts, innerOpposite, innerUnresolved) = Ports(inner, side);
        if (innerUnresolved || string.IsNullOrEmpty(innerPorts)) return false;
        if (ReadPorts(outerPorts) is not { } o || ReadPorts(innerPorts) is not { } i) return false;
        return (outerOpposite, innerOpposite) switch
        {
            (false, false) => i.IsSubsetOf(o),
            (true, true) => o.IsSubsetOf(i),
            (true, false) => !o.Overlaps(i),
            _ => false,
        };
    }

    private static bool PortsApart(FirewallRule a, FirewallRule b, Side side)
    {
        // Ports say nothing about a protocol without them, so only two TCP/UDP policies can be apart by port.
        HashSet<string> tcpUdp = ["tcp", "udp"];
        if (!Protocols(a, a, b).IsSubsetOf(tcpUdp) || !Protocols(b, a, b).IsSubsetOf(tcpUdp)) return false;
        var (portsA, oppositeA, _) = Ports(a, side);
        var (portsB, oppositeB, _) = Ports(b, side);
        if (string.IsNullOrEmpty(portsA) || string.IsNullOrEmpty(portsB) || (oppositeA && oppositeB)
            || ReadPorts(portsA) is not { } setA || ReadPorts(portsB) is not { } setB)
            return false;
        return oppositeA ? setB.IsSubsetOf(setA) : oppositeB ? setA.IsSubsetOf(setB) : !setA.Overlaps(setB);
    }

    private static (string? Ports, bool Opposite, bool Unresolved) Ports(FirewallRule rule, Side side) => side == Side.Source
        ? (rule.SourcePort, rule.SourceMatchOppositePorts, rule.HasUnresolvedSourcePortGroup)
        : (rule.DestinationPort, rule.DestinationMatchOppositePorts, rule.HasUnresolvedDestinationPortGroup);

    /// <summary>The ports in a list, or null when a part of it is not a port or range.</summary>
    private static HashSet<int>? ReadPorts(string ports)
    {
        var parts = ports.Split(',').Select(FirewallRuleOverlapDetector.ParsePortString).ToList();
        return parts.Any(p => p.Count == 0) ? null : [.. parts.SelectMany(p => p)];
    }

    private static string Kind(FirewallRule rule, Side side)
    {
        if (side == Side.Source) return Named(rule.SourceMatchingTarget);
        // App and domain lists narrow the destination whatever its target says.
        if (rule.AppCategoryIds is { Count: > 0 }) return "APP_CATEGORY";
        if (rule.AppIds is { Count: > 0 }) return "APP";
        if (rule.WebDomains is { Count: > 0 }) return "WEB";
        return Named(rule.DestinationMatchingTarget);

        static string Named(string? target) => string.IsNullOrEmpty(target) ? "ANY" : target.ToUpperInvariant();
    }

    private static bool Opposite(FirewallRule rule, Side side) => Kind(rule, side) switch
    {
        "IP" => side == Side.Source ? rule.SourceMatchOppositeIps : rule.DestinationMatchOppositeIps,
        "NETWORK" => side == Side.Source ? rule.SourceMatchOppositeNetworks : rule.DestinationMatchOppositeNetworks,
        _ => false,
    };

    private static HashSet<string> Items(FirewallRule rule, Side side)
    {
        IEnumerable<string>? items = Kind(rule, side) switch
        {
            "NETWORK" => side == Side.Source ? rule.SourceNetworkIds : rule.DestinationNetworkIds,
            "CLIENT" when side == Side.Source => rule.SourceClientMacs?.Select(MacAddressUtilities.Normalize),
            "WEB" => rule.WebDomains,
            "REGION" => rule.DestinationRegions,
            "APP" => rule.AppIds?.Select(i => i.ToString()),
            // A policy naming both apps and categories is matched on both.
            "APP_CATEGORY" => rule.AppCategoryIds?.Select(i => $"category {i}").Concat((rule.AppIds ?? []).Select(i => i.ToString())),
            _ => null,
        };
        return new HashSet<string>(items ?? [], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A side's address list, or null when it is missing (a group that did not resolve) or cannot be read.</summary>
    private IpRangeSet? Addresses(FirewallRule rule, Side side)
    {
        if ((side == Side.Source ? rule.SourceIps : rule.DestinationIps) is not { Count: > 0 } ips) return null;
        if (!_parsedLists.TryGetValue(ips, out var parsed)) _parsedLists[ips] = parsed = IpRangeSet.TryParse(ips);
        return parsed;
    }

    private KnownClient? Client(string mac) => _clients.GetValueOrDefault(MacAddressUtilities.Normalize(mac));

    private static AddressFamily Af(IpFamily family) =>
        family == IpFamily.IPv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;

    private static bool Is(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
