using NetworkOptimizer.Core.Helpers;

namespace NetworkOptimizer.Audit.Models;

/// <summary>
/// Represents a firewall rule from UniFi configuration
/// </summary>
public class FirewallRule
{
    /// <summary>
    /// Rule ID
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// Rule name/description
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// Whether the rule is enabled
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>
    /// Rule index/order
    /// </summary>
    public int Index { get; init; }

    /// <summary>
    /// Action (accept, drop, reject)
    /// </summary>
    public string? Action { get; init; }

    /// <summary>
    /// Parsed action type enum (computed from Action string)
    /// </summary>
    public FirewallAction ActionType => FirewallActionExtensions.Parse(Action);

    /// <summary>
    /// Protocol (tcp, udp, all, etc.)
    /// </summary>
    public string? Protocol { get; init; }

    /// <summary>
    /// When true, protocol is INVERTED (means "all protocols EXCEPT this one")
    /// </summary>
    public bool MatchOppositeProtocol { get; init; }

    /// <summary>
    /// Address family the rule matches (IPV4, IPV6, BOTH). Null or BOTH matches either family.
    /// </summary>
    public string? IpVersion { get; init; }

    /// <summary>
    /// Set on UniFi's predefined "Isolate IPv6 traffic from PD interface brN" rules: the VLAN of the
    /// prefix-delegated network the gateway enforces them for. The API reports their source as ANY,
    /// so the parser rescopes it to this network. Null on every other rule.
    /// </summary>
    public int? PdIsolationVlanId { get; init; }

    /// <summary>
    /// Whether the rule matches traffic of the given address family.
    /// BOTH, a missing ip_version, or an unknown value matches either family.
    /// </summary>
    public bool MatchesIpFamily(IpFamily family) => IpVersionMatcher.Matches(IpVersion, family);

    /// <summary>
    /// Source type (address, network, group, any)
    /// </summary>
    public string? SourceType { get; init; }

    /// <summary>
    /// Source address/network/group
    /// </summary>
    public string? Source { get; init; }

    /// <summary>
    /// Source port
    /// </summary>
    public string? SourcePort { get; init; }

    /// <summary>
    /// Destination type (address, network, group, any)
    /// </summary>
    public string? DestinationType { get; init; }

    /// <summary>
    /// Destination address/network/group
    /// </summary>
    public string? Destination { get; init; }

    /// <summary>
    /// Destination port
    /// </summary>
    public string? DestinationPort { get; init; }

    /// <summary>
    /// Whether this rule has been hit (traffic matched)
    /// </summary>
    public bool HasBeenHit { get; init; }

    /// <summary>
    /// Hit count (if available)
    /// </summary>
    public long HitCount { get; init; }

    /// <summary>
    /// Ruleset (LAN_IN, WAN_OUT, etc.)
    /// </summary>
    public string? Ruleset { get; init; }

    /// <summary>
    /// Source network IDs (for network-based rules)
    /// </summary>
    public List<string>? SourceNetworkIds { get; init; }

    /// <summary>
    /// Destination web domains (for web filtering rules)
    /// </summary>
    public List<string>? WebDomains { get; init; }

    /// <summary>
    /// Destination countries as ISO 3166-1 alpha-2 codes (for REGION rules, e.g. "US").
    /// </summary>
    public List<string>? DestinationRegions { get; init; }

    /// <summary>
    /// Application IDs for app-based matching (e.g., 589885 = DNS, 1310917 = DoT, 1310919 = DoH).
    /// Used when DestinationMatchingTarget is "APP".
    /// </summary>
    public List<int>? AppIds { get; init; }

    /// <summary>
    /// Application category IDs for category-based matching (e.g., 13 = Web Services, 19 = Network Protocols).
    /// Used when matching entire categories of applications.
    /// </summary>
    public List<int>? AppCategoryIds { get; init; }

    /// <summary>
    /// Whether this is a predefined/system rule (not user-created)
    /// </summary>
    public bool Predefined { get; init; }

    /// <summary>
    /// What generated a predefined policy (UniFi's origin_type, e.g. "console_setting_direct_connection"); null for user rules.
    /// </summary>
    public string? OriginType { get; init; }

    // === Extended Matching Criteria for Overlap Detection ===

    /// <summary>
    /// Source matching target type (ANY, IP, NETWORK, CLIENT).
    /// CLIENT is the canonical form for device-scoped sources: the parser normalizes the
    /// "MAC"/"macs" shape (UniFi's raw source MAC restriction feature) to
    /// CLIENT/SourceClientMacs, alongside the older client-based "CLIENT"/"client_macs" shape.
    /// </summary>
    public string? SourceMatchingTarget { get; init; }

    /// <summary>
    /// Source IP addresses/CIDRs (when SourceMatchingTarget is IP)
    /// </summary>
    public List<string>? SourceIps { get; init; }

    /// <summary>
    /// Source client MAC addresses (when SourceMatchingTarget is CLIENT).
    /// Populated from v2 "client_macs" or "macs", or legacy "src_mac_address".
    /// </summary>
    public List<string>? SourceClientMacs { get; init; }

    /// <summary>
    /// Destination matching target type (ANY, IP, NETWORK, WEB)
    /// </summary>
    public string? DestinationMatchingTarget { get; init; }

    /// <summary>
    /// Destination IP addresses/CIDRs (when DestinationMatchingTarget is IP)
    /// </summary>
    public List<string>? DestinationIps { get; init; }

    /// <summary>
    /// Destination network IDs (when DestinationMatchingTarget is NETWORK)
    /// </summary>
    public List<string>? DestinationNetworkIds { get; init; }

    /// <summary>
    /// True when a destination web_group_id was present but its domain-group members could not be resolved.
    /// </summary>
    public bool HasUnresolvedDestinationDomainGroup { get; init; }

    /// <summary>
    /// ICMP type name (ANY, ECHO_REQUEST, etc.) - for ICMP protocol
    /// </summary>
    public string? IcmpTypename { get; init; }

    /// <summary>
    /// ICMPv6 type name (ANY, ECHO_REQUEST, etc.) - for ICMPv6 protocol
    /// </summary>
    public string? IcmpV6Typename { get; init; }

    /// <summary>Whether an allow also lets the return traffic back, as UniFi's Auto Allow Return Traffic does.</summary>
    public bool CreateAllowRespond { get; init; }

    /// <summary>Whether matching traffic is written to the syslog.</summary>
    public bool Logging { get; init; }

    /// <summary>
    /// UniFi's predefined block for networks not allowed to use a cellular WAN. The policy says any destination, but the
    /// gateway enforces it on that WAN's interface only. The name is its only stable identity.
    /// </summary>
    public bool IsSingleWanBlock =>
        Predefined && Name?.StartsWith("Block Non-Permitted Networks Out WAN", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// The IPsec match (MATCH_IP_SEC, MATCH_NON_IP_SEC) when the rule uses one; null when it matches either.
    /// </summary>
    public string? IpSecMatch { get; init; }

    /// <summary>
    /// The schedule mode (ALWAYS, or a timed mode such as CUSTOM); null when the rule carries none, which UniFi treats as
    /// always. A timed rule matches only part of the time.
    /// </summary>
    public string? ScheduleMode { get; init; }

    /// <summary>Whether the rule applies at all times: no schedule, or ALWAYS.</summary>
    public bool IsAlwaysOn => string.IsNullOrEmpty(ScheduleMode) || ScheduleMode.Equals("ALWAYS", StringComparison.OrdinalIgnoreCase);

    // === Zone and Match Opposite Flags for Accurate Overlap Detection ===

    /// <summary>
    /// Source zone ID - rules with different zones cannot overlap
    /// </summary>
    public string? SourceZoneId { get; init; }

    /// <summary>
    /// Destination zone ID - rules with different zones cannot overlap
    /// </summary>
    public string? DestinationZoneId { get; init; }

    /// <summary>
    /// When true, source IPs are INVERTED (means "everyone EXCEPT these IPs")
    /// </summary>
    public bool SourceMatchOppositeIps { get; init; }

    /// <summary>
    /// When true, source networks are INVERTED (means "all networks EXCEPT these")
    /// </summary>
    public bool SourceMatchOppositeNetworks { get; init; }

    /// <summary>
    /// When true, source ports are INVERTED (means "all ports EXCEPT these")
    /// </summary>
    public bool SourceMatchOppositePorts { get; init; }

    /// <summary>
    /// When true, destination IPs are INVERTED (means "everyone EXCEPT these IPs")
    /// </summary>
    public bool DestinationMatchOppositeIps { get; init; }

    /// <summary>
    /// When true, destination networks are INVERTED (means "all networks EXCEPT these")
    /// </summary>
    public bool DestinationMatchOppositeNetworks { get; init; }

    /// <summary>
    /// When true, destination ports are INVERTED (means "all ports EXCEPT these")
    /// </summary>
    public bool DestinationMatchOppositePorts { get; init; }

    /// <summary>
    /// Whether this rule has an unresolved destination port group reference.
    /// When true, DestinationPort is null because the referenced port group could not be resolved,
    /// not because the rule intentionally targets all ports.
    /// </summary>
    public bool HasUnresolvedDestinationPortGroup { get; init; }

    /// <summary>
    /// The source counterpart of <see cref="HasUnresolvedDestinationPortGroup"/>: SourcePort is null because the
    /// group did not resolve, not because the rule matches every source port.
    /// </summary>
    public bool HasUnresolvedSourcePortGroup { get; init; }

    /// <summary>
    /// Dynamic Network Lists the destination uses whose addresses could not be read, so what the rule matches is unknown.
    /// </summary>
    public IReadOnlyList<UnreadNetworkList> UnreadDestinationLists { get; init; } = [];

    // === Connection State Matching ===

    /// <summary>
    /// Connection state type: ALL, CUSTOM, or null (defaults to ALL behavior)
    /// </summary>
    public string? ConnectionStateType { get; init; }

    /// <summary>
    /// Specific connection states when ConnectionStateType is CUSTOM.
    /// Values: NEW, ESTABLISHED, RELATED, INVALID
    /// </summary>
    public List<string>? ConnectionStates { get; init; }

    private static readonly string[] AllConnectionStates = ["NEW", "ESTABLISHED", "RELATED", "INVALID"];

    /// <summary>
    /// The connection states this rule matches. Stateless, ALL, an unknown type, or an empty CUSTOM list
    /// match all four; RESPOND_ONLY matches ESTABLISHED and RELATED.
    /// </summary>
    public IReadOnlySet<string> MatchedConnectionStates()
    {
        if (ConnectionStateType?.Equals("RESPOND_ONLY", StringComparison.OrdinalIgnoreCase) == true)
            return new HashSet<string>(["ESTABLISHED", "RELATED"], StringComparer.OrdinalIgnoreCase);

        if (ConnectionStateType?.Equals("CUSTOM", StringComparison.OrdinalIgnoreCase) == true &&
            ConnectionStates is { Count: > 0 })
            return new HashSet<string>(ConnectionStates, StringComparer.OrdinalIgnoreCase);

        return new HashSet<string>(AllConnectionStates, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true if this rule blocks NEW connections (not just INVALID).
    /// Rules that only block INVALID connections don't provide inter-VLAN isolation.
    /// </summary>
    public bool BlocksNewConnections()
    {
        // If no connection state type specified, assume ALL (blocks everything including NEW)
        if (string.IsNullOrEmpty(ConnectionStateType))
            return true;

        // ALL means it blocks all connection states including NEW
        if (ConnectionStateType.Equals("ALL", StringComparison.OrdinalIgnoreCase))
            return true;

        // CUSTOM - check if NEW is in the list
        if (ConnectionStateType.Equals("CUSTOM", StringComparison.OrdinalIgnoreCase))
        {
            return ConnectionStates?.Any(s =>
                s.Equals("NEW", StringComparison.OrdinalIgnoreCase)) == true;
        }

        // Unknown type - be conservative and assume it might block NEW
        return true;
    }

    /// <summary>
    /// Returns true if the source targets all addresses (ANY or unspecified).
    /// Handles both v2 API format (SourceMatchingTarget) and legacy format (SourceType/Source).
    /// </summary>
    public bool IsAnySource()
    {
        if (!string.IsNullOrEmpty(SourceMatchingTarget))
            return SourceMatchingTarget.Equals("ANY", StringComparison.OrdinalIgnoreCase);

        return SourceType?.Equals("any", StringComparison.OrdinalIgnoreCase) == true
            || string.IsNullOrEmpty(Source);
    }

    /// <summary>
    /// Returns true if the destination targets all addresses (ANY or unspecified).
    /// Handles both v2 API format (DestinationMatchingTarget) and legacy format (DestinationType/Destination).
    /// </summary>
    public bool IsAnyDestination()
    {
        if (!string.IsNullOrEmpty(DestinationMatchingTarget))
            return DestinationMatchingTarget.Equals("ANY", StringComparison.OrdinalIgnoreCase);

        return DestinationType?.Equals("any", StringComparison.OrdinalIgnoreCase) == true
            || string.IsNullOrEmpty(Destination);
    }

    /// <summary>
    /// Returns true if this rule allows NEW connections (not just ESTABLISHED/RELATED).
    /// Rules with RESPOND_ONLY only allow return traffic, not new connections.
    /// </summary>
    public bool AllowsNewConnections()
    {
        // If no connection state type specified, assume ALL (allows everything including NEW)
        if (string.IsNullOrEmpty(ConnectionStateType))
            return true;

        // ALL means it allows all connection states including NEW
        if (ConnectionStateType.Equals("ALL", StringComparison.OrdinalIgnoreCase))
            return true;

        // RESPOND_ONLY means it only allows ESTABLISHED/RELATED, not NEW
        if (ConnectionStateType.Equals("RESPOND_ONLY", StringComparison.OrdinalIgnoreCase))
            return false;

        // CUSTOM - check if NEW is in the list
        if (ConnectionStateType.Equals("CUSTOM", StringComparison.OrdinalIgnoreCase))
        {
            return ConnectionStates?.Any(s =>
                s.Equals("NEW", StringComparison.OrdinalIgnoreCase)) == true;
        }

        // Unknown type - be conservative and assume it might allow NEW
        return true;
    }

    /// <summary>
    /// Returns true if this rule allows only ESTABLISHED/RELATED return traffic.
    /// Handles both zone-based RESPOND_ONLY and legacy CUSTOM state lists.
    /// </summary>
    public bool AllowsOnlyReturnTraffic()
    {
        if (ConnectionStateType?.Equals("RESPOND_ONLY", StringComparison.OrdinalIgnoreCase) == true)
            return true;

        if (ConnectionStateType?.Equals("CUSTOM", StringComparison.OrdinalIgnoreCase) != true ||
            ConnectionStates == null || ConnectionStates.Count == 0)
        {
            return false;
        }

        return ConnectionStates.All(s =>
            s.Equals("ESTABLISHED", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("RELATED", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Returns true if this rule applies to traffic from a specific source network.
    /// Checks zone matching, network ID matching (with Match Opposite), and IP/CIDR coverage
    /// against the network's IPv4 subnet. Family-agnostic: ip_version is not consulted, so use
    /// the <see cref="IpFamily"/> overload for any claim about what traffic is blocked or allowed.
    /// Handles v2 API format (SourceMatchingTarget) and legacy format (Source).
    /// </summary>
    public bool AppliesToSourceNetwork(NetworkInfo network) =>
        AppliesToSourceNetworkCore(network, network.SubnetsFor(IpFamily.IPv4));

    /// <summary>
    /// Returns true if this rule applies to the given family's traffic from a source network:
    /// the rule must match the family, and IP/CIDR sources are matched against that family's subnets.
    /// </summary>
    public bool AppliesToSourceNetwork(NetworkInfo network, IpFamily family) =>
        MatchesIpFamily(family) && AppliesToSourceNetworkCore(network, network.SubnetsFor(family));

    private bool AppliesToSourceNetworkCore(NetworkInfo network, IReadOnlyList<string> subnets)
    {
        // Zone check: if rule has a source zone and network has a zone, they must match
        if (!string.IsNullOrEmpty(SourceZoneId) && !string.IsNullOrEmpty(network.FirewallZoneId))
        {
            if (!string.Equals(SourceZoneId, network.FirewallZoneId, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (PdIsolationVlanId is { } pdVlanId)
            return network.VlanId == pdVlanId;

        // v2 API: Check SourceMatchingTarget
        if (!string.IsNullOrEmpty(SourceMatchingTarget))
        {
            if (SourceMatchingTarget.Equals("ANY", StringComparison.OrdinalIgnoreCase))
                return true;

            if (SourceMatchingTarget.Equals("NETWORK", StringComparison.OrdinalIgnoreCase))
            {
                var networkIds = SourceNetworkIds ?? [];
                return SourceMatchOppositeNetworks
                    ? !networkIds.Contains(network.Id, StringComparer.OrdinalIgnoreCase)
                    : networkIds.Contains(network.Id, StringComparer.OrdinalIgnoreCase);
            }

            if (SourceMatchingTarget.Equals("IP", StringComparison.OrdinalIgnoreCase) &&
                SourceIps?.Count > 0 && subnets.Count > 0)
            {
                // Match Opposite excludes the network only when one of its subnets is listed
                return SourceMatchOppositeIps
                    ? !subnets.Any(s => NetworkUtilities.AnyCidrCoversSubnet(SourceIps, s))
                    : subnets.All(s => NetworkUtilities.AnyCidrCoversSubnet(SourceIps, s));
            }

            // CLIENT, etc. - doesn't match by network
            return false;
        }

        // Legacy: check SourceNetworkIds if populated
        if (SourceNetworkIds != null && SourceNetworkIds.Count > 0)
        {
            return SourceMatchOppositeNetworks
                ? !SourceNetworkIds.Contains(network.Id, StringComparer.OrdinalIgnoreCase)
                : SourceNetworkIds.Contains(network.Id, StringComparer.OrdinalIgnoreCase);
        }

        // Legacy fallback
        return string.Equals(Source, network.Id, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true if the rule's source includes one address: ANY, a listed network (the address's own, when it is in
    /// one), or an address entry covering it (one address, a range, or a CIDR), each with Match Opposite. Unlike
    /// <see cref="AppliesToSourceNetwork(NetworkInfo)"/>, a rule naming that one host applies. Client sources are not
    /// judged by address, so they return false.
    /// </summary>
    /// <param name="networkId">The network the address is in, or null for none.</param>
    /// <param name="address">The source address.</param>
    public bool AppliesToSourceAddress(string? networkId, string address)
    {
        if (string.IsNullOrEmpty(SourceMatchingTarget) || SourceMatchingTarget.Equals("ANY", StringComparison.OrdinalIgnoreCase))
            return true;

        if (SourceMatchingTarget.Equals("NETWORK", StringComparison.OrdinalIgnoreCase))
        {
            var listed = networkId != null && (SourceNetworkIds ?? []).Contains(networkId, StringComparer.OrdinalIgnoreCase);
            return listed != SourceMatchOppositeNetworks;
        }

        if (SourceMatchingTarget.Equals("IP", StringComparison.OrdinalIgnoreCase))
        {
            var listed = (SourceIps ?? []).Any(entry => NetworkUtilities.IsIpInEntry(address, entry));
            return listed != SourceMatchOppositeIps;
        }

        return false;
    }

    /// <summary>
    /// Whether the rule's source includes one host of a live connection: by network, address entry, or client
    /// MAC. Null when it cannot be told: a client source with no MAC known for the host, or a source kind not
    /// judged by address. Unlike <see cref="AppliesToSourceAddress"/>, "cannot tell" is not "no".
    /// </summary>
    /// <param name="networkId">The network the address is in, or null for none.</param>
    /// <param name="address">The host's address.</param>
    /// <param name="mac">The host's MAC, or null when unknown.</param>
    public bool? MatchesSourceHost(string? networkId, string address, string? mac)
    {
        if (string.Equals(SourceMatchingTarget, "CLIENT", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(mac)) return null;
            var normalized = NormalizeMac(mac);
            return (SourceClientMacs ?? []).Any(m => NormalizeMac(m) == normalized);
        }
        if (string.IsNullOrEmpty(SourceMatchingTarget)
            || SourceMatchingTarget.Equals("ANY", StringComparison.OrdinalIgnoreCase)
            || SourceMatchingTarget.Equals("NETWORK", StringComparison.OrdinalIgnoreCase)
            || SourceMatchingTarget.Equals("IP", StringComparison.OrdinalIgnoreCase))
            return AppliesToSourceAddress(networkId, address);
        return null;

        static string NormalizeMac(string m) => m.Replace('-', ':').ToLowerInvariant();
    }

    /// <summary>
    /// Whether the rule's destination includes one address of a live connection. Null when it cannot be told:
    /// web, app, and region destinations are matched by UniFi on what the connection carries, not its address.
    /// </summary>
    /// <param name="networkId">The network the address is in, or null for none (an internet address).</param>
    /// <param name="address">The destination address.</param>
    public bool? MatchesDestinationHost(string? networkId, string address)
    {
        if (string.IsNullOrEmpty(DestinationMatchingTarget)
            || DestinationMatchingTarget.Equals("ANY", StringComparison.OrdinalIgnoreCase)
            || DestinationMatchingTarget.Equals("NETWORK", StringComparison.OrdinalIgnoreCase)
            || DestinationMatchingTarget.Equals("IP", StringComparison.OrdinalIgnoreCase))
            return AppliesToDestination(networkId, address);
        return null;
    }

    /// <summary>
    /// Whether a web (domain) destination covers one live connection, as UniFi matches it: by the domains'
    /// resolved addresses. A connection to a listed domain or a subdomain of one matches by its name; one
    /// whose address a listed domain resolves to matches by address. Null when it cannot be told: a domain
    /// group that did not resolve, or a connection with no known name while a listed domain has no answer yet.
    /// </summary>
    /// <param name="hostname">The name the connection was looked up by, or null when unknown.</param>
    /// <param name="resolvesToAddress">For a listed domain: whether it resolves to the connection's address,
    /// or null when that is not known yet.</param>
    public bool? MatchesDestinationDomain(string? hostname, Func<string, bool?> resolvesToAddress)
    {
        if (HasUnresolvedDestinationDomainGroup) return null;
        var name = hostname?.Trim().TrimEnd('.').ToLowerInvariant();
        var unanswered = false;
        foreach (var entry in WebDomains ?? [])
        {
            var domain = entry.Trim().TrimEnd('.').ToLowerInvariant();
            if (domain.StartsWith("*.", StringComparison.Ordinal)) domain = domain[2..];
            if (domain.Length == 0) continue;
            if (name != null && (name == domain || name.EndsWith("." + domain, StringComparison.Ordinal))) return true;
            switch (resolvesToAddress(domain))
            {
                case true: return true;
                case null: unanswered = true; break;
            }
        }
        return name == null && unanswered ? null : false;
    }

    /// <summary>
    /// Whether a region (country) destination covers one live connection. Null when it cannot be told: no
    /// countries parsed, or no country known for the address.
    /// </summary>
    /// <param name="countryCode">The address's ISO country code, or null when unknown.</param>
    public bool? MatchesDestinationRegion(string? countryCode)
    {
        if (DestinationRegions is not { Count: > 0 } || string.IsNullOrEmpty(countryCode)) return null;
        return DestinationRegions.Contains(countryCode, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true if the rule's destination includes an address: ANY, a listed network (the address's own,
    /// when it is in one), or an address entry covering it (one address, a range, or a CIDR, groups already
    /// flattened by the parser), each with Match Opposite. Web, app, and region destinations are not judged
    /// by address, so they return false.
    /// </summary>
    /// <param name="networkId">The network the address is in, or null for none (an internet address).</param>
    /// <param name="address">The destination address.</param>
    public bool AppliesToDestination(string? networkId, string address)
    {
        if (string.IsNullOrEmpty(DestinationMatchingTarget) || DestinationMatchingTarget.Equals("ANY", StringComparison.OrdinalIgnoreCase))
            return true;

        if (DestinationMatchingTarget.Equals("NETWORK", StringComparison.OrdinalIgnoreCase))
        {
            var listed = networkId != null && (DestinationNetworkIds ?? []).Contains(networkId, StringComparer.OrdinalIgnoreCase);
            return listed != DestinationMatchOppositeNetworks;
        }

        if (DestinationMatchingTarget.Equals("IP", StringComparison.OrdinalIgnoreCase))
        {
            var listed = (DestinationIps ?? []).Any(entry => NetworkUtilities.IsIpInEntry(address, entry));
            return listed != DestinationMatchOppositeIps;
        }

        return false;
    }
}
