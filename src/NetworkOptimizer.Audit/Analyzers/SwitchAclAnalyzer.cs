using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi.Helpers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Audit.Analyzers;

[VendorSpecific("UniFi", "Switch ACL capability counters and v2 acl-rules configuration")]
internal static class SwitchAclAnalyzer
{
    private static readonly TimeSpan ClientFreshness = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ClientClockSkewTolerance = TimeSpan.FromMinutes(1);
    private const string Isolation = "Device Isolation";
    private const string L3Isolation = "L3 Network Isolation";
    private const string MacAcl = "MAC ACLs";
    private const string IpAcl = "IPv4 ACLs";

    private sealed record Endpoint(SwitchInfo Switch, PortInfo Port, NetworkInfo Network, UniFiClientResponse Client);

    private readonly record struct PathGap(Endpoint Source, Endpoint Destination, IEnumerable<SwitchInfo> Path,
        string Kind, string Policy);

    private readonly record struct PathKey(SwitchInfo Source, NetworkInfo SourceNetwork, SwitchInfo Destination,
        NetworkInfo DestinationNetwork);

    private readonly record struct Traffic(string Protocol, int SourcePort = 0, int DestinationPort = 0);

    private readonly record struct RuleDecision(JsonElement? Rule, bool IsUnresolved = false);

    private sealed class GapDetails
    {
        public SortedSet<string> Policies { get; } = new(StringComparer.Ordinal);
        public SortedSet<int> SourcePorts { get; } = [];
        public SortedSet<int> DestinationPorts { get; } = [];
    }

    internal static List<AuditIssue> Analyze(IReadOnlyList<SwitchInfo> switches, IReadOnlyList<NetworkInfo> networks,
        IReadOnlyList<UniFiClientResponse>? clients, JsonElement? settings, JsonElement? customRules,
        IReadOnlyList<UniFiWlanConfig>? wlans, DateTimeOffset now, ILogger logger)
    {
        var switchSettings = settings is { } data ? GlobalSwitchSettings.FromSettingsJson(data) : null;
        var isolationIds = switchSettings?.DeviceIsolationNetworkIds;
        var activeNetworks = networks.Where(n => n.Enabled).ToList();
        var activeIds = activeNetworks.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var l3Pairs = (switchSettings?.L3IsolationPairs ?? [])
            .Where(p => activeIds.Contains(p.Source) && activeIds.Contains(p.Destination) && !SameId(p.Source, p.Destination))
            .ToLookup(p => p.Source, p => p.Destination, StringComparer.OrdinalIgnoreCase);
        var rules = customRules?.UnwrapDataArray()
            .Where(r => r.ValueKind == JsonValueKind.Object && r.GetBoolOrDefault("enabled"))
            .ToList() ?? [];
        var macRules = rules.Where(r => r.GetStringOrNull("type") == "MAC").ToLookup(
            r => r.GetStringOrDefault("mac_acl_network_id"), StringComparer.OrdinalIgnoreCase);
        var ipRules = rules.Where(r => r.GetStringOrNull("type") == "IPV4").ToList();
        var orderedIp = InRuleOrder(ipRules, logger);
        var endpoints = FindEndpoints(switches, activeNetworks, clients ?? [], now);
        var topology = new SwitchAclTopology(switches);
        var gaps = new Dictionary<PathKey, GapDetails>();
        var reported = new HashSet<(SwitchInfo Switch, string Kind)>();
        var pathGaps = FindBridgedGaps(activeNetworks, isolationIds, macRules, endpoints, topology, logger)
            .Concat(FindRoutedGaps(activeNetworks, orderedIp, l3Pairs, endpoints, topology, logger));

        foreach (var (source, destination, path, kind, policy) in pathGaps)
        {
            var key = new PathKey(source.Switch, source.Network, destination.Switch, destination.Network);
            if (!gaps.TryGetValue(key, out var details))
                gaps[key] = details = new GapDetails();
            details.SourcePorts.Add(source.Port.PortIndex);
            details.DestinationPorts.Add(destination.Port.PortIndex);
            details.Policies.Add(policy);
            foreach (var sw in path.Where(sw => Supports(sw, kind) == false))
                reported.Add((sw, kind));
        }

        var issues = gaps.Select(entry => CreateGapIssue(entry.Key, entry.Value)).ToList();
        if (CreateCapabilityIssue(switches, activeNetworks, isolationIds, l3Pairs, macRules, ipRules, reported) is { } capabilityIssue)
            issues.Add(capabilityIssue);
        issues.AddRange(FindShadowedRules(orderedIp));
        foreach (var group in macRules.Where(g => !string.IsNullOrWhiteSpace(g.Key) && g.Skip(1).Any()))
            issues.AddRange(FindShadowedRules(InRuleOrder(group, logger)));
        issues.AddRange(FindWlanIsolationAdvisories(wlans, activeNetworks, isolationIds));
        return issues;
    }

    private static IEnumerable<AuditIssue> FindShadowedRules(List<JsonElement>? ordered)
    {
        if (ordered is not { Count: > 1 })
            yield break;

        var earlier = new List<ShadowMatch>();
        foreach (var rule in ordered)
        {
            if (ReadComparableMatch(rule) is not { } later)
                continue;

            var covering = earlier.FirstOrDefault(e =>
                CoversValues(e.Switches, later.Switches) &&
                (e.Protocol == later.Protocol || e.Protocol == "ALL" ||
                    (e.Protocol == "TCP_UDP" && later.Protocol is "TCP" or "UDP")) &&
                CoversEndpoint(e.Source, later.Source) && CoversEndpoint(e.Destination, later.Destination));
            if (covering != null)
            {
                var name = RuleName(rule, "Unnamed rule");
                var prefix = rule.GetStringOrNull("type") == "MAC" ? MacAcl : IpAcl;
                yield return new AuditIssue
                {
                    Type = IssueTypes.SwitchAclShadowed,
                    Severity = AuditSeverity.Informational,
                    Message = $"{prefix}: \"{name}\" is fully covered by the earlier rule " +
                        $"\"{RuleName(covering.Rule, "Unnamed rule")}\" on all its configured switches.",
                    RecommendedAction = "Review the rule order or remove the later rule if it is redundant.",
                    Metadata = new() { ["dismissal_scope"] = rule.GetStringOrNull("_id") ?? $"{prefix}|{rule.GetStringOrNull("mac_acl_network_id")}|{name}" }
                };
            }
            earlier.Add(later);
        }
    }

    private sealed record ShadowMatch(JsonElement Rule, string[] Switches, string Protocol, ShadowEndpoint Source, ShadowEndpoint Destination);
    private sealed record ShadowEndpoint(string Type, string[] Values, int[] Ports);

    private static ShadowMatch? ReadComparableMatch(JsonElement rule)
    {
        var mac = rule.GetStringOrNull("type") == "MAC";
        if (rule.GetStringOrNull("action") is not ("ALLOW" or "BLOCK") ||
            rule.GetPropertyOrNull("ip_acl_protocol") is { ValueKind: not (JsonValueKind.String or JsonValueKind.Null) } ||
            ReadSelectorValues(rule, "specific_enforcers") is not { } switches || !HasSupportedTransport(rule) ||
            ReadShadowEndpoint(rule, "traffic_source", mac) is not { } source ||
            ReadShadowEndpoint(rule, "traffic_destination", mac) is not { } destination)
            return null;

        var protocol = rule.GetStringOrNull("ip_acl_protocol");
        protocol = protocol is null or "" or "ANY" ? "ALL" : protocol;
        return mac && protocol != "ALL" ? null : new ShadowMatch(rule, switches, protocol, source, destination);
    }

    private static ShadowEndpoint? ReadShadowEndpoint(JsonElement rule, string side, bool mac)
    {
        if (rule.GetPropertyOrNull(side) is not { ValueKind: JsonValueKind.Object } filter)
            return null;
        var type = filter.GetStringOrNull("type");
        var field = type switch
        {
            "CLIENT_MAC" when mac => "specific_mac_addresses",
            "IP_OR_SUBNET" when !mac => "ips_or_subnets",
            "NETWORK" when !mac => "network_ids",
            "ANY" => "",
            _ => null
        };
        if (field == null)
            return null;

        // UniFi emits empty lists for unused selector types. Don't infer containment for other match shapes.
        foreach (var property in filter.EnumerateObject())
        {
            if (property.Name is "type" or "ports" || property.Name == field)
                continue;
            if (property.Name is not ("specific_mac_addresses" or "ips_or_subnets" or "network_ids") ||
                property.Value.ValueKind != JsonValueKind.Array || property.Value.GetArrayLength() != 0)
                return null;
        }

        var values = field.Length == 0 ? [] : ReadSelectorValues(filter, field);
        var ports = Ports(rule, side);
        if (values == null || (mac && ports.Length > 0) ||
            (type is "NETWORK" or "IP_OR_SUBNET" && values.Length == 0))
            return null;

        if (type == "IP_OR_SUBNET")
        {
            for (var i = 0; i < values.Length; i++)
            {
                var cidr = values[i].Contains('/') ? values[i] : $"{values[i]}/32";
                if (!IPNetwork.TryParse(cidr, out var network) || network.BaseAddress.AddressFamily != AddressFamily.InterNetwork)
                    return null;
                values[i] = cidr;
            }
        }

        return new ShadowEndpoint(values.Length == 0 ? "ANY" : type!, values, ports);
    }

    private static string[]? ReadSelectorValues(JsonElement obj, string field) =>
        obj.GetPropertyOrNull(field) is { ValueKind: JsonValueKind.Array } values &&
        values.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
            ? values.EnumerateArray().Select(v => v.GetString()!).ToArray() : null;

    private static bool CoversValues(string[] earlier, string[] later) =>
        earlier.Length == 0 || (later.Length > 0 && later.All(v => earlier.Contains(v, StringComparer.OrdinalIgnoreCase)));

    private static bool CoversEndpoint(ShadowEndpoint earlier, ShadowEndpoint later) =>
        (earlier.Ports.Length == 0 || (later.Ports.Length > 0 && later.Ports.All(earlier.Ports.Contains))) &&
        (earlier.Type == "ANY" || (earlier.Type == later.Type &&
            (earlier.Type == "IP_OR_SUBNET"
                ? later.Values.All(v => earlier.Values.Any(e => NetworkUtilities.CidrCoversSubnet(e, v)))
                : CoversValues(earlier.Values, later.Values))));

    private static IEnumerable<AuditIssue> FindWlanIsolationAdvisories(IReadOnlyList<UniFiWlanConfig>? wlans,
        IReadOnlyList<NetworkInfo> networks, IReadOnlyCollection<string>? isolationIds)
    {
        if (wlans == null || isolationIds is not { Count: > 0 })
            yield break;

        foreach (var wlan in wlans.Where(w => w.Enabled && w.L2Isolation == false &&
            !string.IsNullOrWhiteSpace(w.Id) && !string.IsNullOrWhiteSpace(w.Name)))
        {
            // A PPSK WLAN's default VLAN doesn't tell us which VLANs its keys serve.
            IEnumerable<string?> networkIds = wlan.PrivatePresharedKeysEnabled
                ? wlan.PrivatePresharedKeys?.Select(key => key.NetworkConfId) ?? []
                : [wlan.NetworkConfId];
            var served = networkIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var isolated = networks.Where(n => served.Contains(n.Id) && HasDeviceIsolation(n, isolationIds))
                .Select(Label).Distinct().Order(StringComparer.Ordinal).ToList();
            if (isolated.Count == 0)
                continue;

            yield return new AuditIssue
            {
                Type = IssueTypes.WlanClientIsolationOff,
                Severity = AuditSeverity.Informational,
                Message = $"Device Isolation (ACL) is enabled for {string.Join(", ", isolated)}, but Client Device Isolation " +
                    $"is off on WLAN \"{wlan.Name}\". Clients on the same AP may communicate without traversing a switch.",
                RecommendedAction = "Review whether clients on this WLAN should be isolated. Enabling Client Device Isolation can also affect other VLANs served by the WLAN.",
                Metadata = new() { ["dismissal_scope"] = wlan.Id }
            };
        }
    }

    private static ILookup<NetworkInfo, Endpoint> FindEndpoints(IReadOnlyList<SwitchInfo> switches,
        IReadOnlyList<NetworkInfo> networks, IReadOnlyList<UniFiClientResponse> clients, DateTimeOffset now)
    {
        var cutoff = now.Subtract(ClientFreshness).ToUnixTimeSeconds();
        var latest = now.Add(ClientClockSkewTolerance).ToUnixTimeSeconds();
        // Unlike the per-port rules, ACL selectors need every current IP/MAC record on the attachment.
        // This includes bonded hosts and bridged VMs; it doesn't turn one port into multiple paths.
        var clientsByPort = clients.Where(c => c.IsWired && !string.IsNullOrWhiteSpace(c.SwMac) &&
                c.SwPort.HasValue && !string.IsNullOrWhiteSpace(c.Mac) && c.LastSeen >= cutoff && c.LastSeen <= latest)
            .ToLookup(c => (c.SwMac!.ToLowerInvariant(), c.SwPort!.Value));
        return (from sw in switches
            let switchMac = sw.MacAddress?.ToLowerInvariant() ?? ""
            where sw.IsAdopted && sw.IsOnline && (sw.Type == "usw" || sw.IsGateway) && !sw.HasUnmanageablePorts
                && switchMac.Length > 0
            from port in sw.Ports
            where IsEndpointPort(port)
            from client in clientsByPort[(switchMac, port.PortIndex)]
            from network in networks
            where SameId(port.NativeNetworkId, network.Id) && IsOnNetwork(client, network)
            select new Endpoint(sw, port, network, client)).ToLookup(e => e.Network);
    }

    private static IEnumerable<PathGap> FindBridgedGaps(IReadOnlyList<NetworkInfo> networks,
        IReadOnlyCollection<string>? isolationIds, ILookup<string, JsonElement> macRules,
        ILookup<NetworkInfo, Endpoint> endpoints, SwitchAclTopology topology, ILogger logger)
    {
        foreach (var network in networks)
        {
            var isolationEnabled = HasDeviceIsolation(network, isolationIds);
            var orderedMac = InRuleOrder(macRules[network.Id], logger);
            if (!isolationEnabled && !HasBlock(orderedMac))
                continue;

            foreach (var (source, destination) in BridgedPairs(endpoints[network]))
            {
                if (source.Port.IsolationEnabled || destination.Port.IsolationEnabled)
                    continue;

                if (topology.BridgePath(source.Switch, destination.Switch, network.Id) is not { } path)
                    continue;
                if (isolationEnabled && path.All(s => Supports(s, Isolation) == false) &&
                    !IsAllowedAcrossPath(orderedMac, source, destination, path, AllowsMacTraffic))
                    yield return new PathGap(source, destination, path, Isolation, Isolation);
                foreach (var policy in MissingBlocks(orderedMac, MacAcl, source, destination, path, [], logger)
                    .Concat(MissingBlocks(orderedMac, MacAcl, destination, source, path, [], logger)))
                    yield return new PathGap(source, destination, path, MacAcl, policy);
            }
        }
    }

    private static bool IsAllowedAcrossPath(List<JsonElement>? rules, Endpoint source, Endpoint destination,
        IEnumerable<SwitchInfo> path, Func<List<JsonElement>, Endpoint, Endpoint, SwitchInfo, bool> allows)
    {
        // Judge the intended policy as if these switches supported ACLs. If the custom rules
        // would allow both directions end to end, missing isolation is not a gap for this pair.
        if (rules is not { Count: > 0 })
            return false;
        var switches = path.Where(sw => sw.Type == "usw" && !sw.IsGateway).Distinct().ToList();
        return switches.Count > 0 &&
            switches.All(sw => allows(rules, source, destination, sw) && allows(rules, destination, source, sw));
    }

    private static bool AllowsMacTraffic(List<JsonElement> rules, Endpoint source, Endpoint destination, SwitchInfo sw) =>
        FirstMatch(rules, source, destination, sw, new Traffic("MAC")).Rule is { } winner &&
        winner.GetStringOrNull("action") == "ALLOW" && ReadComparableMatch(winner) != null;

    private static bool AllowsAllIpv4Traffic(List<JsonElement> rules, Endpoint source, Endpoint destination, SwitchInfo sw)
    {
        foreach (var rule in rules)
        {
            var targets = TargetsSwitch(rule, sw);
            if (targets == false)
                continue;
            var matchesSource = Match(rule.GetPropertyOrNull("traffic_source"), source);
            var matchesDestination = Match(rule.GetPropertyOrNull("traffic_destination"), destination);
            if (matchesSource == false || matchesDestination == false)
                continue;

            if (targets != true || matchesSource != true || matchesDestination != true ||
                rule.GetStringOrNull("action") != "ALLOW" || ReadComparableMatch(rule) is not { } allow)
                return false;

            // Narrow Allows don't prove full coverage, and a potentially matching earlier Block
            // prevents a later unrestricted Allow from proving it.
            if (allow.Protocol == "ALL" && allow.Source.Ports.Length == 0 && allow.Destination.Ports.Length == 0)
                return true;
        }
        return false;
    }

    private static IEnumerable<PathGap> FindRoutedGaps(IReadOnlyList<NetworkInfo> networks, List<JsonElement>? orderedIp,
        ILookup<string, string> l3Pairs, ILookup<NetworkInfo, Endpoint> endpoints, SwitchAclTopology topology, ILogger logger)
    {
        // UniFi rejects overlapping subnets for custom IPv4 ACLs. Same-VLAN peers are handled above.
        var hasCustomBlocks = HasBlock(orderedIp);
        if (!hasCustomBlocks && l3Pairs.Count == 0)
            yield break;

        var routedNetworks = networks.Where(n => n.RoutingDeviceMac != null).ToList();
        var pairs = from sourceNetwork in routedNetworks
                    from destinationNetwork in routedNetworks
                    where !SameId(sourceNetwork.Id, destinationNetwork.Id) &&
                        SameId(sourceNetwork.RoutingDeviceMac, destinationNetwork.RoutingDeviceMac)
                    // Built-in isolation blocks both directions. The modeled path reverses through the
                    // same switches, so check the unordered network pair once, even with reciprocal entries.
                    let hasL3Isolation = StringComparer.OrdinalIgnoreCase.Compare(sourceNetwork.Id, destinationNetwork.Id) < 0 &&
                        (l3Pairs[sourceNetwork.Id].Contains(destinationNetwork.Id, StringComparer.OrdinalIgnoreCase) ||
                         l3Pairs[destinationNetwork.Id].Contains(sourceNetwork.Id, StringComparer.OrdinalIgnoreCase))
                    where hasCustomBlocks || hasL3Isolation
                    from source in endpoints[sourceNetwork]
                    from destination in endpoints[destinationNetwork]
                    where AreSeparateEndpoints(source, destination) && IsRoutedIpv4Pair(source, destination)
                    select (Source: source, Destination: destination, HasL3Isolation: hasL3Isolation);

        foreach (var (source, destination, hasL3Isolation) in pairs)
        {
            if (topology.RoutedPath(source.Switch, source.Network, destination.Switch, destination.Network) is not { } legs)
                continue;
            var path = legs.Before.Concat(legs.After);
            if (hasL3Isolation && path.All(s => Supports(s, L3Isolation) == false) &&
                !IsAllowedAcrossPath(orderedIp, source, destination, path, AllowsAllIpv4Traffic))
                yield return new PathGap(source, destination, path, L3Isolation, L3Isolation);
            if (hasCustomBlocks)
                foreach (var policy in MissingBlocks(orderedIp, IpAcl, source, destination, legs.Before, legs.After, logger))
                    yield return new PathGap(source, destination, path, IpAcl, policy);
        }
    }

    private static IEnumerable<(Endpoint Source, Endpoint Destination)> BridgedPairs(IEnumerable<Endpoint> endpoints)
    {
        // Use the same display order for both directions of the same bridged path.
        var ordered = endpoints.OrderBy(e => e.Switch.MacAddress, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Port.PortIndex).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            for (var j = i + 1; j < ordered.Count; j++)
            {
                if (AreSeparateEndpoints(ordered[i], ordered[j]))
                    yield return (ordered[i], ordered[j]);
            }
        }
    }

    private static AuditIssue CreateGapIssue(PathKey key, GapDetails gap)
    {
        var (src, fromNetwork, dst, toNetwork) = key;
        var sameNetwork = SameId(fromNetwork.Id, toNetwork.Id);
        var sameSwitch = src == dst;
        var allPorts = gap.SourcePorts.Union(gap.DestinationPorts).Order();
        var link = gap.Policies.SetEquals([L3Isolation]) ? "↔" : "→";
        var endpointsText = sameNetwork && sameSwitch
            ? $"{Label(fromNetwork)}, {src.Name} ports {string.Join(", ", allPorts)}"
            : $"{Label(fromNetwork)}, {src.Name} port(s) {string.Join(", ", gap.SourcePorts)} {link} " +
              $"{Label(toNetwork)}, {dst.Name} port(s) {string.Join(", ", gap.DestinationPorts)}";
        return new AuditIssue
        {
            Type = IssueTypes.SwitchAclCoverageGap,
            Severity = AuditSeverity.Recommended,
            ScoreImpact = 4,
            DeviceName = src.Name,
            DeviceMac = src.MacAddress,
            CurrentNetwork = fromNetwork.Name,
            CurrentVlan = fromNetwork.VlanId,
            Metadata = new()
            {
                ["dismissal_scope"] = $"{fromNetwork.Id}|{toNetwork.Id}|{dst.MacAddress}",
                ["acl_attachments"] = gap.SourcePorts.Select(p => (src.MacAddress!, p, fromNetwork.Id, fromNetwork.VlanId))
                    .Concat(gap.DestinationPorts.Select(p => (dst.MacAddress!, p, toNetwork.Id, toNetwork.VlanId)))
                    .Distinct().ToArray()
            },
            Message = $"{endpointsText}: {string.Join(", ", gap.Policies)} may not protect these wired clients. " +
                "No eligible switch on the known path is expected to enforce the matching block. " +
                (sameNetwork ? "" : "Gateway firewall coverage is separate. ") + "Packet enforcement was not tested.",
            RecommendedAction = "Review the switch ACL targets and move the clients to a path with an eligible switch " +
                "or use a separate network boundary that enforces the intended policy."
        };
    }

    private static AuditIssue? CreateCapabilityIssue(IReadOnlyList<SwitchInfo> switches, IReadOnlyList<NetworkInfo> networks,
        IReadOnlyCollection<string>? isolationIds, ILookup<string, string> l3Pairs,
        ILookup<string, JsonElement> macRules, IReadOnlyList<JsonElement> ipRules,
        HashSet<(SwitchInfo Switch, string Kind)> reported)
    {
        var limits = new List<string>();
        var l3NetworkIds = l3Pairs.SelectMany(p => p.Append(p.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var sw in switches.Where(s => s.IsAdopted && s.Type == "usw" && !s.HasUnmanageablePorts))
        {
            var carried = networks.Where(n => sw.Ports.Any(p => SwitchAclTopology.Carries(p, n.Id))).ToList();
            var kinds = new List<string>();
            AddLimit(Isolation, carried.Any(n => HasDeviceIsolation(n, isolationIds)));
            AddLimit(L3Isolation, carried.Any(n => l3NetworkIds.Contains(n.Id)));
            AddLimit(IpAcl, ipRules.Any(r => TargetsSwitch(r, sw) == true));
            AddLimit(MacAcl, carried.Any(n => macRules[n.Id].Any(r => TargetsSwitch(r, sw) == true)));
            if (kinds.Count > 0)
                limits.Add($"{sw.Name} ({string.Join(", ", kinds)})");

            void AddLimit(string kind, bool enabled)
            {
                if (enabled && Supports(sw, kind) == false && !reported.Contains((sw, kind)))
                    kinds.Add(kind);
            }
        }
        if (limits.Count == 0)
            return null;
        return new AuditIssue
        {
            Type = IssueTypes.SwitchAclCapabilityLimit,
            Severity = AuditSeverity.Informational,
            Message = $"Switches in scope for enabled ACL policies have no reported capacity for the relevant ACLs: " +
                $"{string.Join("; ", limits.Order(StringComparer.Ordinal))}. This does not establish an active bypass."
        };
    }

    private static bool HasDeviceIsolation(NetworkInfo network, IReadOnlyCollection<string>? isolationIds) =>
        isolationIds?.Contains(network.Id, StringComparer.OrdinalIgnoreCase) == true;

    private static string Label(NetworkInfo network) => $"{network.Name} (VLAN {network.VlanId})";

    private static bool? Supports(SwitchInfo sw, string kind)
    {
        if (sw.IsGateway)
            return false;
        var caps = sw.Capabilities;
        if (!caps.HasReportedCapabilities)
            return null;

        // An omitted counter in a reported object can mean unsupported. An absent object
        // is missing telemetry, not evidence of zero capacity.
        var mac = caps.ReportedCustomMacAclCapacity ?? 0;
        var ip = caps.MaxCustomIpAcls ?? 0;
        var global = caps.MaxGlobalAcls ?? 0;
        return kind switch
        {
            MacAcl => mac > 0,
            IpAcl => ip > 0,
            Isolation when mac == 0 && global == 0 => false,
            Isolation when mac > 0 && global > 0 => true,
            L3Isolation when ip == 0 && global == 0 => false,
            L3Isolation when ip > 0 && global > 0 => true,
            _ => null
        };
    }

    private static bool IsBlock(JsonElement? rule) => rule?.GetStringOrNull("action") == "BLOCK";

    private static bool HasBlock(List<JsonElement>? rules) => rules?.Any(rule => IsBlock(rule)) == true;

    private static IEnumerable<string> MissingBlocks(List<JsonElement>? ordered, string kind, Endpoint src, Endpoint dst,
        IReadOnlyList<SwitchInfo> before, IReadOnlyList<SwitchInfo> after, ILogger logger)
    {
        if (ordered == null)
            yield break;
        var switches = before.Concat(after).Distinct().ToList();
        foreach (var rule in ordered)
        {
            if (!IsBlock(rule) || Match(rule.GetPropertyOrNull("traffic_source"), src) != true ||
                Match(rule.GetPropertyOrNull("traffic_destination"), dst) != true ||
                !switches.Any(s => TargetsSwitch(rule, s) == true) || !HasSupportedTransport(rule))
                continue;

            foreach (var traffic in Samples(rule, kind))
            {
                // Targeting changes which rule wins on each switch. A different winning block can
                // supply expected coverage for this flow, but only on the known path.
                var decisions = switches.Select(sw => (Switch: sw, Decision: FirstMatch(ordered, src, dst, sw, traffic))).ToList();
                if (!decisions.Any(d => d.Decision.Rule is { } winner && winner.Equals(rule)))
                    continue;
                var enforcers = decisions.Where(d => IsBlock(d.Decision.Rule) && Supports(d.Switch, kind) == true)
                    .Select(d => d.Switch).ToList();
                if (enforcers.Count != 0)
                {
                    if (kind == IpAcl)
                    {
                        var router = before[^1];
                        logger.LogDebug("Expected IPv4 switch ACL enforcement for {Rule}: before routing={Before}, at router={Router}, after routing={After}",
                            RuleName(rule, kind), enforcers.Any(s => before.Contains(s) && s != router),
                            enforcers.Contains(router), enforcers.Any(s => after.Contains(s) && s != router));
                    }
                    continue;
                }
                if (decisions.Any(d => d.Decision.IsUnresolved ||
                    (IsBlock(d.Decision.Rule) && Supports(d.Switch, kind) == null)))
                    continue;
                yield return RuleName(rule, kind);
                break;
            }
        }
    }

    private static bool IsEndpointPort(PortInfo port) =>
        port is { IsEnabled: true, IsUp: true, IsWan: false, IsUplink: false, IsLagChild: false,
            IsMirrorDestination: false, HasReportedForwardMode: true, ForwardMode: "native" or "all" or "custom",
            StpState: null or "forwarding" } &&
        string.IsNullOrEmpty(port.ConnectedDeviceType) &&
        (string.IsNullOrEmpty(port.PortProfileId) || port.AssignedPortProfile != null);

    private static bool IsOnNetwork(UniFiClientResponse client, NetworkInfo network) =>
        (SameId(client.EffectiveNetworkId, network.Id) ||
            (string.IsNullOrEmpty(client.EffectiveNetworkId) && client.Vlan == network.VlanId)) &&
        (client.Vlan == null || client.Vlan == network.VlanId);

    private static bool AreSeparateEndpoints(Endpoint src, Endpoint dst) =>
        (src.Switch != dst.Switch || src.Port.PortIndex != dst.Port.PortIndex) && !SameId(src.Client.Mac, dst.Client.Mac);

    private static bool? TargetsSwitch(JsonElement rule, SwitchInfo sw)
    {
        if (rule.GetPropertyOrNull("specific_enforcers") is not { ValueKind: JsonValueKind.Array } enforcers ||
            enforcers.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(e.GetString())))
            return null;
        // The v2 API represents "All" as an explicit empty list, not a missing field.
        if (enforcers.GetArrayLength() == 0)
            return true;
        if (string.IsNullOrEmpty(sw.Id) && string.IsNullOrEmpty(sw.MacAddress))
            return null;
        return enforcers.EnumerateArray().Any(e => SameId(e.GetString(), sw.Id) || SameId(e.GetString(), sw.MacAddress));
    }

    private static List<JsonElement>? InRuleOrder(IEnumerable<JsonElement> rules, ILogger logger)
    {
        var indexed = rules.Select(r => (Rule: r, Index:
            r.GetPropertyOrNull("acl_index") is { ValueKind: JsonValueKind.Number } value &&
            value.TryGetInt32(out var index) ? index : -1)).ToList();
        if (indexed.Any(r => r.Index < 0) || indexed.Select(r => r.Index).Distinct().Count() != indexed.Count)
        {
            logger.LogDebug("Switch ACL priority is ambiguous; skipping active coverage inference for these rules");
            return null;
        }
        return indexed.OrderBy(r => r.Index).Select(r => r.Rule).ToList();
    }

    private static RuleDecision FirstMatch(List<JsonElement> ordered, Endpoint src, Endpoint dst, SwitchInfo sw, Traffic traffic)
    {
        foreach (var rule in ordered)
        {
            var targets = TargetsSwitch(rule, sw);
            if (targets == false)
                continue;
            var source = Match(rule.GetPropertyOrNull("traffic_source"), src);
            var destination = Match(rule.GetPropertyOrNull("traffic_destination"), dst);
            if (source == false || destination == false)
                continue;
            if (!HasSupportedTransport(rule))
                return new RuleDecision(null, IsUnresolved: true);
            if (traffic.Protocol != "MAC" && !MatchesTraffic(rule, traffic))
                continue;
            // An unresolved earlier rule is not a non-match.
            if (source == null || destination == null || targets == null ||
                rule.GetStringOrNull("action") is not ("ALLOW" or "BLOCK"))
                return new RuleDecision(null, IsUnresolved: true);
            return new RuleDecision(rule);
        }
        return default;
    }

    private static bool? Match(JsonElement? endpoint, Endpoint host)
    {
        if (endpoint is not { ValueKind: JsonValueKind.Object } filter)
            return null;
        return filter.GetStringOrNull("type") switch
        {
            "ANY" => true,
            "CLIENT_MAC" when filter.GetPropertyOrNull("specific_mac_addresses") is { ValueKind: JsonValueKind.Array } addresses &&
                addresses.EnumerateArray().All(m => m.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(m.GetString())) =>
                addresses.GetArrayLength() == 0 || addresses.EnumerateArray().Any(m => SameId(m.GetString(), host.Client.Mac)),
            "IP_OR_SUBNET" when !string.IsNullOrEmpty(host.Client.Ip) && filter.GetStringArrayOrNull("ips_or_subnets") is { } entries =>
                entries.Any(entry => NetworkUtilities.IsIpInEntry(host.Client.Ip, entry)),
            "NETWORK" when filter.GetStringArrayOrNull("network_ids") is { } ids =>
                ids.Contains(host.Network.Id, StringComparer.OrdinalIgnoreCase),
            _ => null
        };
    }

    private static bool HasSupportedTransport(JsonElement rule) =>
        (rule.GetStringOrNull("ip_acl_protocol") is null or "" or "ALL" or "ANY" or "TCP_UDP" or "TCP" or "UDP") &&
        ValidPorts(rule.GetPropertyOrNull("traffic_source")) && ValidPorts(rule.GetPropertyOrNull("traffic_destination"));

    private static bool ValidPorts(JsonElement? endpoint) =>
        endpoint is { ValueKind: JsonValueKind.Object } filter &&
        (filter.GetPropertyOrNull("ports") is not { } ports ||
            (ports.ValueKind == JsonValueKind.Array &&
                ports.EnumerateArray().All(p => p.ValueKind == JsonValueKind.Number &&
                    p.TryGetInt32(out var port) && port is >= 1 and <= 65535)));

    private static int[] Ports(JsonElement rule, string side) =>
        rule.GetPropertyOrNull(side) is { ValueKind: JsonValueKind.Object } endpoint
            ? endpoint.GetArrayOrEmpty("ports").Select(p => p.GetInt32()).ToArray() : [];

    private static bool MatchesTraffic(JsonElement rule, Traffic traffic)
    {
        var protocol = rule.GetStringOrNull("ip_acl_protocol");
        var source = Ports(rule, "traffic_source");
        var destination = Ports(rule, "traffic_destination");
        return (protocol is null or "" or "ALL" or "ANY" || protocol == traffic.Protocol ||
            (protocol == "TCP_UDP" && traffic.Protocol is "TCP" or "UDP")) &&
            (source.Length == 0 || source.Contains(traffic.SourcePort)) &&
            (destination.Length == 0 || destination.Contains(traffic.DestinationPort));
    }

    private static IEnumerable<Traffic> Samples(JsonElement rule, string kind)
    {
        if (kind == MacAcl)
        {
            yield return new Traffic("MAC");
            yield break;
        }

        var source = Ports(rule, "traffic_source");
        var destination = Ports(rule, "traffic_destination");
        // Sample a few protocol/port combinations in memory; this is neither exhaustive nor a packet probe.
        foreach (var protocol in new[] { "ICMP", "TCP", "UDP" })
        {
            var traffic = protocol == "ICMP" ? new Traffic(protocol)
                : new Traffic(protocol, source.FirstOrDefault(49152), destination.FirstOrDefault(443));
            if (MatchesTraffic(rule, traffic))
                yield return traffic;
        }
    }

    private static bool IsRoutedIpv4Pair(Endpoint src, Endpoint dst) =>
        IPAddress.TryParse(src.Client.Ip, out var source) && source.AddressFamily == AddressFamily.InterNetwork &&
        IPAddress.TryParse(dst.Client.Ip, out var destination) && destination.AddressFamily == AddressFamily.InterNetwork &&
        NetworkUtilities.IsIpInSubnet(src.Client.Ip, src.Network.Subnet) &&
        NetworkUtilities.IsIpInSubnet(dst.Client.Ip, dst.Network.Subnet) &&
        !NetworkUtilities.IsIpInSubnet(src.Client.Ip, dst.Network.Subnet) &&
        !NetworkUtilities.IsIpInSubnet(dst.Client.Ip, src.Network.Subnet);

    private static string RuleName(JsonElement rule, string fallback) =>
        rule.GetStringFromAny("name", "description") is { Length: > 0 } name ? name : fallback;

    private static bool SameId(string? left, string? right) =>
        !string.IsNullOrEmpty(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
