using System.Text.Json;
using Microsoft.Extensions.Logging;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Audit.Services;
using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Audit.Analyzers;

/// <summary>
/// Analyzes firewall rules for security issues
/// </summary>
public class FirewallRuleAnalyzer
{
    private static readonly string[] CarrierRegistrationDomains = ["trafficmanager.net", "t-mobile.com", "gsma.com"];

    private readonly ILogger<FirewallRuleAnalyzer> _logger;
    private readonly FirewallRuleParser _parser;

    public FirewallRuleAnalyzer(ILogger<FirewallRuleAnalyzer> logger, FirewallRuleParser parser)
    {
        _logger = logger;
        _parser = parser;
    }

    /// <summary>
    /// Set firewall groups for flattening port_group_id, ip_group_id, and web_group_id references.
    /// Call this before ExtractFirewallPolicies to enable group resolution.
    /// </summary>
    public void SetFirewallGroups(IEnumerable<UniFiFirewallGroup>? groups)
        => _parser.SetFirewallGroups(groups);

    /// <summary>
    /// Extract firewall rules from UniFi device JSON (delegates to parser)
    /// </summary>
    public List<FirewallRule> ExtractFirewallRules(JsonElement deviceData)
        => _parser.ExtractFirewallRules(deviceData);

    /// <summary>
    /// Extract firewall rules from UniFi firewall policies API response (delegates to parser)
    /// </summary>
    public List<FirewallRule> ExtractFirewallPolicies(JsonElement? firewallPoliciesData)
        => _parser.ExtractFirewallPolicies(firewallPoliciesData);

    /// <summary>
    /// Parse a single firewall policy JSON element into a FirewallRule (delegates to parser)
    /// </summary>
    public FirewallRule? ParseFirewallPolicy(JsonElement policyElement)
        => _parser.ParseFirewallPolicy(policyElement);

    /// <summary>
    /// Detect conflicting user-created firewall rules where order causes unexpected behavior.
    /// Only checks user-created rules (not predefined/system rules).
    /// - Info: DENY before ALLOW makes the ALLOW ineffective
    /// - Warning: ALLOW before DENY subverts a security rule
    /// </summary>
    public List<AuditIssue> DetectShadowedRules(List<FirewallRule> rules, List<UniFiNetworkConfig>? networkConfigs = null, string? externalZoneId = null, List<NetworkInfo>? networks = null)
    {
        var issues = new List<AuditIssue>();

        // Only check user-created rules (skip predefined/system rules)
        var userRules = rules.Where(r => !r.Predefined && r.Enabled).ToList();

        // Group by ruleset
        var rulesets = userRules.GroupBy(r => r.Ruleset ?? "default");

        foreach (var ruleset in rulesets)
        {
            var orderedRules = ruleset.OrderBy(r => r.Index).ToList();

            for (int i = 0; i < orderedRules.Count; i++)
            {
                var laterRule = orderedRules[i];

                // Check if any earlier rule conflicts with this one
                for (int j = 0; j < i; j++)
                {
                    var earlierRule = orderedRules[j];

                    // Only care about conflicting actions (ALLOW vs DENY/BLOCK/DROP)
                    var earlierIsAllow = earlierRule.ActionType.IsAllowAction();
                    var laterIsAllow = laterRule.ActionType.IsAllowAction();

                    // Skip if same action type (both allow or both deny)
                    if (earlierIsAllow == laterIsAllow)
                        continue;

                    // Automatic Blocking orders its own policies on purpose (own blocks, exceptions, public lists).
                    // A pair with a user's rule is still checked: that one can really shadow or subvert ours.
                    if (ManagedFirewallPolicies.IsManaged(earlierRule.Name) && ManagedFirewallPolicies.IsManaged(laterRule.Name))
                        continue;

                    // Check if rules could overlap (same source/dest/protocol patterns)
                    if (!FirewallRuleOverlapDetector.RulesOverlap(earlierRule, laterRule, networkConfigs))
                        continue;

                    if (earlierIsAllow && !laterIsAllow)
                    {
                        // Return-traffic allows never admit a new session, so they are intentional
                        // exceptions to denies that block NEW traffic (#1019).
                        if (earlierRule.AllowsOnlyReturnTraffic() && laterRule.BlocksNewConnections())
                        {
                            issues.Add(new AuditIssue
                            {
                                Type = IssueTypes.AllowExceptionPattern,
                                Severity = AuditSeverity.Informational,
                                Message = $"Return-traffic rule '{earlierRule.Name}' creates an intentional established/related exception to deny rule '{laterRule.Name}'",
                                Description = GetExceptionPatternDescription(laterRule, earlierRule, externalZoneId, networks),
                                Metadata = new Dictionary<string, object>
                                {
                                    { "allow_rule", earlierRule.Name ?? earlierRule.Id },
                                    { "allow_index", earlierRule.Index },
                                    { "deny_rule", laterRule.Name ?? laterRule.Id },
                                    { "deny_index", laterRule.Index },
                                    { "pattern", "return_traffic" }
                                },
                                RuleId = "FW-EXCEPTION-001",
                                ScoreImpact = 0,
                                RecommendedAction = "This rule only allows established/related return traffic and does not permit new connections - no action required."
                            });
                            continue;
                        }

                        // Earlier ALLOW subverts later DENY
                        // Check if this is a "narrow exception before broad deny" pattern
                        // An ICMP-only allow above an all-protocol deny is a control-plane exception. TCP/UDP
                        // without ports stays broad: it admits nearly everything the deny blocks.
                        var isNarrowException = FirewallRuleOverlapDetector.IsNarrowerScope(earlierRule, laterRule)
                            || (IsIcmpOnly(earlierRule) && IsAllProtocols(laterRule));

                        if (isNarrowException)
                        {
                            // Skip known management service exceptions - they're covered by MGMT_MISSING_* rules
                            if (IsKnownManagementServiceException(earlierRule))
                            {
                                _logger.LogDebug(
                                    "Skipping management service exception: '{AllowRule}' allows known service traffic",
                                    earlierRule.Name);
                                continue;
                            }

                            // Determine traffic pattern description for grouping
                            // Use the allow rule for destination purpose since it's more specific
                            var description = GetExceptionPatternDescription(laterRule, earlierRule, externalZoneId, networks);

                            // Narrow allow before broad deny = intentional exception pattern (Info only)
                            issues.Add(new AuditIssue
                            {
                                Type = IssueTypes.AllowExceptionPattern,
                                Severity = AuditSeverity.Informational,
                                Message = $"Allow rule '{earlierRule.Name}' creates an intentional exception to deny rule '{laterRule.Name}'",
                                Description = description,
                                Metadata = new Dictionary<string, object>
                                {
                                    { "allow_rule", earlierRule.Name ?? earlierRule.Id },
                                    { "allow_index", earlierRule.Index },
                                    { "deny_rule", laterRule.Name ?? laterRule.Id },
                                    { "deny_index", laterRule.Index },
                                    { "pattern", "narrow_exception" }
                                },
                                RuleId = "FW-EXCEPTION-001",
                                ScoreImpact = 0,
                                RecommendedAction = "This appears to be a deliberate exception pattern - no action required."
                            });
                        }
                        else
                        {
                            // Broad or similar scope allow before deny = potential security issue.
                            // A source port alone is no narrowing (the sender picks it), and reordering
                            // will not fix that, so that shape gets its own text. It scores lower: an
                            // attacker has to know the port to send from.
                            var sourcePortOnly = IsSourcePortOnly(earlierRule);
                            var metadata = new Dictionary<string, object>
                            {
                                { "allow_rule", earlierRule.Name ?? earlierRule.Id },
                                { "allow_index", earlierRule.Index },
                                { "deny_rule", laterRule.Name ?? laterRule.Id },
                                { "deny_index", laterRule.Index }
                            };
                            string message, recommendation;
                            int scoreImpact;
                            if (sourcePortOnly)
                            {
                                message = SourcePortOnlySubvertMessage(earlierRule, laterRule);
                                recommendation = SourcePortOnlySubvertRecommendation(earlierRule);
                                scoreImpact = 2;
                            }
                            else
                            {
                                (message, recommendation, scoreImpact) = SubvertText(earlierRule, laterRule, networks, metadata);
                            }
                            issues.Add(new AuditIssue
                            {
                                Type = IssueTypes.AllowSubvertsDeny,
                                Severity = AuditSeverity.Recommended,
                                Message = message,
                                Metadata = metadata,
                                RuleId = "FW-SUBVERT-001",
                                ScoreImpact = scoreImpact,
                                RecommendedAction = recommendation
                            });
                            // For subverts, only report the first one
                            break;
                        }
                        // For exception patterns, continue to find all of them
                    }
                    else if (!earlierIsAllow && laterIsAllow)
                    {
                        // Earlier DENY before later ALLOW
                        // Check if the deny is narrower than the allow in ANY dimension
                        // If deny has more specific criteria, it's a partial restriction, not full shadow
                        var isDenyNarrower = FirewallRuleOverlapDetector.IsNarrowerScope(earlierRule, laterRule);
                        var denyHasSpecificPort = !string.IsNullOrEmpty(earlierRule.DestinationPort) &&
                                                  string.IsNullOrEmpty(laterRule.DestinationPort);
                        var denyHasSpecificProtocol = !IsAllProtocols(earlierRule) && IsAllProtocols(laterRule);

                        // Check if deny has specific destinations while allow is broader
                        var allowDestTarget = laterRule.DestinationMatchingTarget?.ToUpperInvariant() ?? "ANY";
                        var denyHasSpecificDomains = earlierRule.WebDomains?.Count > 0 && allowDestTarget == "ANY";
                        var denyHasSpecificNetworks = earlierRule.DestinationNetworkIds?.Count > 0 && allowDestTarget == "ANY";
                        // An IP deny without addresses points at an empty Network List: it blocks nothing, not everything.
                        // Automatic Blocking's lists are empty most of the time.
                        var denyHasEmptyIpList = earlierRule.DestinationIps is not { Count: > 0 } && !earlierRule.DestinationMatchOppositeIps
                            && string.Equals(earlierRule.DestinationMatchingTarget, "IP", StringComparison.OrdinalIgnoreCase);
                        var denyHasSpecificIps = (earlierRule.DestinationIps?.Count > 0 || denyHasEmptyIpList) && allowDestTarget == "ANY";
                        var denyHasSpecificApps = earlierRule.AppIds?.Count > 0 && (laterRule.AppIds == null || laterRule.AppIds.Count == 0);
                        var denyHasSpecificAppCategories = earlierRule.AppCategoryIds?.Count > 0 && (laterRule.AppCategoryIds == null || laterRule.AppCategoryIds.Count == 0);
                        var denyHasSpecificDestination = denyHasSpecificDomains || denyHasSpecificNetworks || denyHasSpecificIps || denyHasSpecificApps || denyHasSpecificAppCategories;

                        // A deny for listed sources, such as a blocklist, leaves the allow working for every other source.
                        // An inverted list is everyone but a few, so it still counts as broad.
                        var denyHasSpecificSource = laterRule.IsAnySource() && earlierRule.SourceMatchingTarget?.ToUpperInvariant() switch
                        {
                            "IP" => !earlierRule.SourceMatchOppositeIps,
                            "NETWORK" => !earlierRule.SourceMatchOppositeNetworks,
                            "CLIENT" => true,
                            _ => false
                        };

                        // A deny on INVALID only cannot shadow an allow for NEW traffic.
                        var denyHasSpecificStates = !laterRule.MatchedConnectionStates().IsSubsetOf(earlierRule.MatchedConnectionStates());

                        if (isDenyNarrower || denyHasSpecificPort || denyHasSpecificProtocol || denyHasSpecificDestination || denyHasSpecificSource || denyHasSpecificStates)
                        {
                            // Deny is more specific in some dimension = partial restriction
                            // Example: Block specific domains before Allow all to External - only those domains are blocked
                            // This is usually intentional and not worth flagging
                            _logger.LogDebug(
                                "Skipping partial restriction: deny '{Deny}' is more specific than allow '{Allow}' " +
                                "(narrower={Narrower}, specificPort={Port}, specificProtocol={Protocol}, specificDest={Dest}, specificSource={Source}, specificStates={States})",
                                earlierRule.Name, laterRule.Name, isDenyNarrower, denyHasSpecificPort, denyHasSpecificProtocol, denyHasSpecificDestination, denyHasSpecificSource, denyHasSpecificStates);
                        }
                        else
                        {
                            // Broad deny before allow = the allow may truly be ineffective
                            issues.Add(new AuditIssue
                            {
                                Type = IssueTypes.DenyShadowsAllow,
                                Severity = AuditSeverity.Recommended,
                                Message = $"Allow rule '{laterRule.Name}' may be ineffective due to earlier deny rule '{earlierRule.Name}'",
                                Metadata = new Dictionary<string, object>
                                {
                                    { "allow_rule", laterRule.Name ?? laterRule.Id },
                                    { "allow_index", laterRule.Index },
                                    { "deny_rule", earlierRule.Name ?? earlierRule.Id },
                                    { "deny_index", earlierRule.Index }
                                },
                                RuleId = "FW-SHADOW-001",
                                ScoreImpact = 0,
                                RecommendedAction = "Review rule order - the allow rule may never match due to the earlier deny rule."
                            });
                        }
                        // Continue checking other earlier rules that may also shadow this allow
                    }
                }
            }
        }

        return issues;
    }

    /// <summary>
    /// Detect overly permissive rules (any/any)
    /// </summary>
    public List<AuditIssue> DetectPermissiveRules(List<FirewallRule> rules, List<NetworkInfo>? networks = null, FirewallZoneLookup? zoneLookup = null)
    {
        var issues = new List<AuditIssue>();

        foreach (var rule in rules)
        {
            if (!rule.Enabled)
                continue;

            // Skip predefined/system rules - these are UniFi built-in rules that users can't change
            // Includes "Allow All Traffic", "Allow Return Traffic", auto-generated "(Return)" rules, etc.
            if (rule.Predefined)
                continue;

            // Skip allow rules that don't allow NEW connections (e.g., "Allow Established/Related").
            // These are infrastructure rules that handle return traffic and should not be flagged
            // as permissive or broad.
            if (rule.ActionType.IsAllowAction() && !rule.AllowsNewConnections())
                continue;

            // An allow between two LAN zones (Internal or a custom zone) is the operator's zone design, and
            // the isolation rules judge that pair. Any->any stays Critical out of External, Hotspot, DMZ, or VPN.
            if (rule.ActionType.IsAllowAction() && IsLanZonePair(rule, zoneLookup))
                continue;

            // Check for any->any rules
            // v2 API uses SourceMatchingTarget/DestinationMatchingTarget = "ANY"
            // Legacy API uses SourceType/DestinationType = "any" or empty Source/Destination
            var isAnySource = rule.IsAnySource();
            var isAnyDest = rule.IsAnyDestination();
            var isAnyProtocol = rule.Protocol?.Equals("all", StringComparison.OrdinalIgnoreCase) == true
                || string.IsNullOrEmpty(rule.Protocol);

            var hasSpecificPorts = !string.IsNullOrEmpty(rule.DestinationPort)
                || !string.IsNullOrEmpty(rule.SourcePort);

            if (isAnySource && isAnyDest && isAnyProtocol && !hasSpecificPorts && rule.ActionType.IsAllowAction())
            {
                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.PermissiveRule,
                    Severity = AuditSeverity.Critical,
                    Message = $"Overly permissive rule '{rule.Name}' allows any->any traffic",
                    Metadata = new Dictionary<string, object>
                    {
                        { "rule_name", rule.Name ?? rule.Id },
                        { "rule_index", rule.Index },
                        { "ruleset", rule.Ruleset ?? "default" },
                        { "recommendation", "Restrict source, destination, or protocol" }
                    },
                    RuleId = "FW-PERMISSIVE-001",
                    ScoreImpact = 15
                });
            }
            // Check for any source or any destination (less critical)
            // But don't flag if the rule has other restrictions that make it specific:
            // - Specific destination ports limit what can be accessed
            // - Specific source IPs limit who can access
            // - Web domains limit destination to specific sites
            else if ((isAnySource || isAnyDest) && rule.ActionType.IsAllowAction())
            {
                var hasSpecificSourceIps = rule.SourceIps?.Any() == true;
                var hasWebDomains = rule.WebDomains?.Any() == true;

                // If ANY destination but has specific ports, source IPs, source MACs, or web domains, it's not truly "broad"
                if (isAnyDest && (hasSpecificPorts || hasSpecificSourceIps || IsSourceMacBased(rule) || hasWebDomains))
                    continue;

                // If ANY source but has specific destination ports, dest IPs, or web domains, it's not truly "broad"
                var hasSpecificDestIps = rule.DestinationIps?.Any() == true;
                if (isAnySource && (hasSpecificPorts || hasSpecificDestIps || hasWebDomains))
                    continue;

                // If ANY source is scoped to a custom zone or a zone with fewer than 5 networks,
                // it's effectively narrow - the zone already restricts the source sufficiently.
                // Custom zones (default_zone=false) are user-created and intentionally scoped.
                if (isAnySource && !string.IsNullOrEmpty(rule.SourceZoneId))
                {
                    var sourceZone = zoneLookup?.GetZoneById(rule.SourceZoneId);
                    if (sourceZone != null && !sourceZone.IsDefaultZone)
                        continue;

                    if (networks != null)
                    {
                        var networksInZone = networks.Count(n =>
                            string.Equals(n.FirewallZoneId, rule.SourceZoneId, StringComparison.OrdinalIgnoreCase));
                        if (networksInZone < 5)
                            continue;
                    }
                }

                var directionDesc = isAnySource ? "from any source" : "to any destination";
                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.BroadRule,
                    Severity = AuditSeverity.Recommended,
                    Message = $"Broad rule '{rule.Name}' allows traffic {directionDesc}",
                    Metadata = new Dictionary<string, object>
                    {
                        { "rule_name", rule.Name ?? rule.Id },
                        { "rule_index", rule.Index },
                        { "ruleset", rule.Ruleset ?? "default" },
                        { "direction", directionDesc }
                    },
                    RuleId = "FW-BROAD-001",
                    ScoreImpact = 5
                });
            }
        }

        return issues;
    }

    /// <summary>Both zones of a zone-based policy are LAN zones: Internal, or a custom zone (no zone key).</summary>
    private static bool IsLanZonePair(FirewallRule rule, FirewallZoneLookup? zoneLookup)
    {
        if (zoneLookup == null || string.IsNullOrEmpty(rule.SourceZoneId) || string.IsNullOrEmpty(rule.DestinationZoneId))
            return false;
        bool IsLan(string zoneId) => zoneLookup.GetZoneById(zoneId) is { } zone
            && (string.IsNullOrEmpty(zone.ZoneKey) || string.Equals(zone.ZoneKey, FirewallZoneKeys.Internal, StringComparison.OrdinalIgnoreCase));
        return IsLan(rule.SourceZoneId) && IsLan(rule.DestinationZoneId);
    }

    /// <summary>
    /// Detect orphaned rules (referencing deleted groups or networks)
    /// </summary>
    /// <param name="networkConfigs">
    /// rest/networkconf. A zone-based policy can also name a WAN or VPN client, which <paramref name="networks"/>
    /// leaves out, so zone-based policies are checked only when it was read.
    /// </param>
    public List<AuditIssue> DetectOrphanedRules(List<FirewallRule> rules, List<NetworkInfo> networks, List<UniFiNetworkConfig>? networkConfigs = null)
    {
        var issues = new List<AuditIssue>();
        var networkIds = networks.Select(n => n.Id).Concat((networkConfigs ?? []).Select(n => n.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in rules)
        {
            if (!rule.Enabled || rule.Predefined)
                continue;

            if (MissingNetwork(rule.SourceType, rule.Source, rule.SourceMatchingTarget, rule.SourceNetworkIds) is { } source)
                issues.Add(Orphaned(rule, "source", source, "FW-ORPHAN-001"));
            if (MissingNetwork(rule.DestinationType, rule.Destination, rule.DestinationMatchingTarget, rule.DestinationNetworkIds) is { } destination)
                issues.Add(Orphaned(rule, "destination", destination, "FW-ORPHAN-002"));
        }

        return issues;

        string? MissingNetwork(string? legacyType, string? legacyId, string? target, List<string>? ids)
        {
            if (legacyType == "network" && !string.IsNullOrEmpty(legacyId))
                return networkIds.Contains(legacyId) ? null : legacyId;
            return networkConfigs is { Count: > 0 } && string.Equals(target, "NETWORK", StringComparison.OrdinalIgnoreCase)
                ? ids?.FirstOrDefault(id => !networkIds.Contains(id)) : null;
        }

        static AuditIssue Orphaned(FirewallRule rule, string side, string missingId, string ruleId) => new()
        {
            Type = IssueTypes.OrphanedRule,
            Severity = AuditSeverity.Informational,
            Message = $"Rule '{rule.Name}' references non-existent {side} network",
            Metadata = new Dictionary<string, object>
            {
                { "rule_name", rule.Name ?? rule.Id },
                { "rule_index", rule.Index },
                { "missing_network_id", missingId }
            },
            RuleId = ruleId,
            ScoreImpact = 3
        };
    }

    /// <summary>
    /// Check for missing inter-VLAN isolation rules.
    ///
    /// IMPORTANT: UniFi's "Network Isolation" feature only blocks OUTBOUND traffic FROM the isolated network.
    /// It does NOT block INBOUND traffic TO the isolated network. Therefore:
    /// - For SOURCE networks (IoT, Guest): we filter by !NetworkIsolationEnabled because if they have
    ///   isolation enabled, they can't initiate outbound connections anyway.
    /// - For DESTINATION networks (Management, Security): we must check ALL networks regardless of their
    ///   isolation status, because isolation doesn't protect them from inbound access.
    ///
    /// UniFi Guest networks (purpose="guest") have implicit isolation at switch/AP level, so skip them.
    /// </summary>
    /// <param name="rules">Firewall rules to analyze</param>
    /// <param name="networks">Network configurations</param>
    /// <param name="externalZoneId">External zone ID - rules targeting this zone are not inter-VLAN rules</param>
    public List<AuditIssue> CheckInterVlanIsolation(List<FirewallRule> rules, List<NetworkInfo> networks, string? externalZoneId = null)
    {
        var issues = new List<AuditIssue>();

        // ============================================================================
        // DESTINATION NETWORKS (what we're protecting)
        // Do NOT filter by isolation status - UniFi isolation only blocks outbound,
        // not inbound. We need explicit block rules to protect these networks.
        // ============================================================================
        var allSecurityNetworks = networks.Where(n => n.Purpose == NetworkPurpose.Security).ToList();
        var allManagementNetworks = networks.Where(n => n.Purpose == NetworkPurpose.Management).ToList();

        // ============================================================================
        // SOURCE NETWORKS (what's trying to reach protected networks)
        // Filter by !NetworkIsolationEnabled because if source has isolation enabled,
        // it can't initiate outbound connections anyway (isolation blocks outbound).
        // UniFi Guest networks have implicit isolation at switch/AP level, so skip them too.
        // ============================================================================

        // SIMPLIFIED: Everything (except Security) should be blocked from reaching Security
        // This covers: Corporate, Home, IoT, Guest, Management, Printer, DMZ, Unknown → Security
        var networksToBlockFromSecurity = networks
            .Where(n => n.Purpose != NetworkPurpose.Security && !n.NetworkIsolationEnabled)
            .Where(n => n.Purpose != NetworkPurpose.Guest || !n.IsUniFiGuestNetwork) // Skip UniFi guest networks
            .ToList();

        foreach (var srcNet in networksToBlockFromSecurity)
        {
            foreach (var security in allSecurityNetworks)
            {
                CheckAndAddIsolationIssue(issues, rules, srcNet, security, "FW-ISOLATION-SEC");
            }
        }

        // SIMPLIFIED: Everything (except Management) should be blocked from reaching Management
        // This covers: Corporate, Home, IoT, Guest, Security, Printer, DMZ, Unknown → Management
        // Management Access is exempt: the operator declared they manage devices from it.
        var networksToBlockFromManagement = networks
            .Where(n => n.Purpose is not (NetworkPurpose.Management or NetworkPurpose.ManagementAccess) && !n.NetworkIsolationEnabled)
            .Where(n => n.Purpose != NetworkPurpose.Guest || !n.IsUniFiGuestNetwork) // Skip UniFi guest networks
            .ToList();

        foreach (var srcNet in networksToBlockFromManagement)
        {
            foreach (var mgmt in allManagementNetworks)
            {
                CheckAndAddIsolationIssue(issues, rules, srcNet, mgmt, "FW-ISOLATION-MGMT");
            }
        }

        // ============================================================================
        // ADDITIONAL ISOLATION CHECKS (separate concerns)
        // These are about isolating untrusted networks from trusted networks
        // ============================================================================

        // Trusted networks that IoT/Guest should not access
        // Do NOT filter by isolation - these are DESTINATIONS, and isolation only blocks outbound
        var corporateNetworks = networks.Where(n => n.Purpose == NetworkPurpose.Corporate).ToList();
        var homeNetworks = networks.Where(n => n.Purpose == NetworkPurpose.Home).ToList();
        var serverNetworks = networks.Where(n => n.Purpose == NetworkPurpose.Server).ToList();
        var gamingNetworks = networks.Where(n => n.Purpose == NetworkPurpose.Gaming).ToList();
        var managementAccessNetworks = networks.Where(n => n.Purpose == NetworkPurpose.ManagementAccess).ToList();
        var trustedNetworks = corporateNetworks.Concat(homeNetworks).Concat(gamingNetworks).Concat(serverNetworks)
            .Concat(managementAccessNetworks).ToList();

        // IoT should be isolated from: Corporate, Home, Server
        // (IoT → Security and IoT → Management already covered above)
        var iotNetworks = networks.Where(n => n.Purpose == NetworkPurpose.IoT && !n.NetworkIsolationEnabled).ToList();
        foreach (var iot in iotNetworks)
        {
            foreach (var trusted in trustedNetworks)
            {
                CheckAndAddIsolationIssue(issues, rules, iot, trusted, "FW-ISOLATION-IOT");
            }
        }

        // Media should be isolated from: Corporate, Home, Server (same as IoT)
        // Media is a peer of IoT - no isolation between them
        // Guest → Media is explicitly allowed (guests can access streaming/entertainment)
        var mediaNetworks = networks.Where(n => n.Purpose == NetworkPurpose.Media && !n.NetworkIsolationEnabled).ToList();
        foreach (var media in mediaNetworks)
        {
            foreach (var trusted in trustedNetworks)
            {
                CheckAndAddIsolationIssue(issues, rules, media, trusted, "FW-ISOLATION-MEDIA");
            }
        }

        // Corporate <-> Home should be isolated from each other (bidirectional)
        // These are separate trust domains that shouldn't have unrestricted access
        var nonIsolatedCorporate = corporateNetworks.Where(n => !n.NetworkIsolationEnabled).ToList();
        var nonIsolatedHome = homeNetworks.Where(n => !n.NetworkIsolationEnabled).ToList();

        foreach (var corp in nonIsolatedCorporate)
        {
            foreach (var home in homeNetworks)
            {
                CheckAndAddIsolationIssue(issues, rules, corp, home, "FW-ISOLATION-CORP-HOME");
            }
        }
        foreach (var home in nonIsolatedHome)
        {
            foreach (var corp in corporateNetworks)
            {
                CheckAndAddIsolationIssue(issues, rules, home, corp, "FW-ISOLATION-HOME-CORP");
            }
        }

        // Corporate <-> Gaming should be isolated from each other (bidirectional, same as Corp <-> Home)
        var nonIsolatedGaming = gamingNetworks.Where(n => !n.NetworkIsolationEnabled).ToList();

        foreach (var corp in nonIsolatedCorporate)
        {
            foreach (var gaming in gamingNetworks)
            {
                CheckAndAddIsolationIssue(issues, rules, corp, gaming, "FW-ISOLATION-CORP-GAMING");
            }
        }
        foreach (var gaming in nonIsolatedGaming)
        {
            foreach (var corp in corporateNetworks)
            {
                CheckAndAddIsolationIssue(issues, rules, gaming, corp, "FW-ISOLATION-GAMING-CORP");
            }
        }

        // Guest should be isolated from: Corporate, Home, Gaming, IoT
        // (Guest → Security and Guest → Management already covered above)
        var guestNetworks = networks.Where(n => n.Purpose == NetworkPurpose.Guest && !n.NetworkIsolationEnabled && !n.IsUniFiGuestNetwork).ToList();
        var allIotNetworks = networks.Where(n => n.Purpose == NetworkPurpose.IoT).ToList();

        foreach (var guest in guestNetworks)
        {
            foreach (var trusted in trustedNetworks)
            {
                CheckAndAddIsolationIssue(issues, rules, guest, trusted, "FW-ISOLATION-GUEST");
            }
            // Guest should be isolated from IoT (guests shouldn't control smart home devices)
            foreach (var iot in allIotNetworks)
            {
                CheckAndAddIsolationIssue(issues, rules, guest, iot, "FW-ISOLATION-GUEST-IOT");
            }
        }

        // ============================================================================
        // CHECK FOR ALLOW RULES BETWEEN NETWORKS THAT SHOULD BE ISOLATED
        // This catches rules that explicitly open up traffic between isolated network types
        // ============================================================================
        var allGuestNetworks = networks.Where(n => n.Purpose == NetworkPurpose.Guest).ToList();
        var trustedPlusManagement = trustedNetworks.Concat(allManagementNetworks).ToList();

        // Check for allow rules from any network to Security
        foreach (var srcNet in networksToBlockFromSecurity)
        {
            foreach (var security in allSecurityNetworks)
            {
                CheckForProblematicAllowRules(issues, rules, srcNet, security, externalZoneId);
            }
        }

        // Check for allow rules from any network to Management
        foreach (var srcNet in networksToBlockFromManagement)
        {
            foreach (var mgmt in allManagementNetworks)
            {
                CheckForProblematicAllowRules(issues, rules, srcNet, mgmt, externalZoneId);
            }
        }

        // Check for allow rules between IoT and trusted networks
        foreach (var iot in allIotNetworks)
        {
            foreach (var trusted in trustedPlusManagement)
            {
                CheckForProblematicAllowRules(issues, rules, iot, trusted, externalZoneId);
            }
        }

        // Check for allow rules between Media and trusted networks
        var allMediaNetworks = networks.Where(n => n.Purpose == NetworkPurpose.Media).ToList();
        foreach (var media in allMediaNetworks)
        {
            foreach (var trusted in trustedPlusManagement)
            {
                CheckForProblematicAllowRules(issues, rules, media, trusted, externalZoneId);
            }
        }

        // Check for allow rules between Guest and trusted/IoT networks
        foreach (var guest in allGuestNetworks)
        {
            foreach (var trusted in trustedPlusManagement)
            {
                CheckForProblematicAllowRules(issues, rules, guest, trusted, externalZoneId);
            }
            foreach (var iot in allIotNetworks)
            {
                CheckForProblematicAllowRules(issues, rules, guest, iot, externalZoneId);
            }
        }

        // Check for allow rules between Corporate and Home networks (bidirectional)
        foreach (var corp in corporateNetworks)
        {
            foreach (var home in homeNetworks)
            {
                CheckForProblematicAllowRules(issues, rules, corp, home, externalZoneId);
                CheckForProblematicAllowRules(issues, rules, home, corp, externalZoneId);
            }
        }

        // Check for allow rules between Corporate and Gaming networks (bidirectional)
        foreach (var corp in corporateNetworks)
        {
            foreach (var gaming in gamingNetworks)
            {
                CheckForProblematicAllowRules(issues, rules, corp, gaming, externalZoneId);
                CheckForProblematicAllowRules(issues, rules, gaming, corp, externalZoneId);
            }
        }

        return issues;
    }

    /// <summary>
    /// Detect user-created ALLOW rules that create exceptions to the UniFi-managed "Isolated Networks" rules.
    /// When a network has NetworkIsolationEnabled, UniFi creates predefined BLOCK rules that block traffic
    /// FROM isolated networks to other destinations. User ALLOW rules that allow traffic FROM these
    /// isolated networks create exceptions that should be reported as Info issues.
    /// Note: Traffic TO isolated networks is not blocked by the predefined rules, so we only check source.
    /// </summary>
    /// <param name="rules">Firewall rules to analyze (including predefined rules)</param>
    /// <param name="networks">Network configurations</param>
    /// <returns>List of Info-level issues for network isolation exceptions</returns>
    /// <summary>
    /// Detect user-created rules that create exceptions to the predefined "Isolated Networks" rules.
    /// Only flags rules allowing traffic FROM isolated networks TO other internal networks (inter-VLAN).
    /// Rules allowing traffic to external/internet are NOT flagged as they don't violate isolation.
    /// </summary>
    /// <param name="rules">Firewall rules to analyze</param>
    /// <param name="networks">Network configurations</param>
    /// <param name="externalZoneId">External zone ID - rules targeting this zone are internet access, not isolation exceptions</param>
    public List<AuditIssue> DetectNetworkIsolationExceptions(List<FirewallRule> rules, List<NetworkInfo> networks, string? externalZoneId = null)
    {
        var issues = new List<AuditIssue>();

        // Find networks that have isolation enabled (these have predefined "Isolated Networks" rules)
        var isolatedNetworks = networks.Where(n => n.NetworkIsolationEnabled).ToList();

        if (!isolatedNetworks.Any())
        {
            _logger.LogDebug("No networks with isolation enabled found");
            return issues;
        }

        // Verify there are predefined "Isolated Networks" rules
        var isolatedNetworkRules = rules.Where(r =>
            r.Predefined &&
            r.Enabled &&
            r.ActionType.IsBlockAction() &&
            string.Equals(r.Name, "Isolated Networks", StringComparison.OrdinalIgnoreCase)).ToList();

        if (!isolatedNetworkRules.Any())
        {
            _logger.LogDebug("No predefined 'Isolated Networks' rules found");
            return issues;
        }

        _logger.LogDebug("Found {Count} networks with isolation enabled and {RuleCount} 'Isolated Networks' rules",
            isolatedNetworks.Count, isolatedNetworkRules.Count);

        // Find user-created ALLOW rules that allow traffic FROM isolated networks
        // The predefined "Isolated Networks" rules block traffic FROM isolated networks TO other VLANs,
        // so only ALLOW rules with isolated networks as SOURCE that target INTERNAL networks are exceptions.
        // Rules targeting the external zone (internet) are NOT isolation exceptions.
        var userAllowRules = rules.Where(r =>
            !r.Predefined &&
            r.Enabled &&
            r.ActionType.IsAllowAction() &&
            !IsExternalZoneRule(r, externalZoneId)).ToList(); // Exclude internet-bound rules

        foreach (var rule in userAllowRules)
        {
            // Check if this rule allows traffic FROM an isolated network (source only)
            // Traffic TO isolated networks is implicitly allowed, so we don't check destination
            var sourceIsolatedNetworks = GetInvolvedIsolatedNetworks(rule, isolatedNetworks, isSource: true);

            if (sourceIsolatedNetworks.Any())
            {
                // Skip required management access rules (NTP, UniFi, AFC, 5G) - these are expected
                var mgmtNetworks = sourceIsolatedNetworks.Where(n => n.Purpose == NetworkPurpose.Management).ToList();
                if (mgmtNetworks.Any() && IsRequiredManagementAccessRule(rule))
                {
                    _logger.LogDebug("Skipping required management access rule '{RuleName}'", rule.Name);
                    continue;
                }

                // Use "Source -> Destination" format for consistent grouping with AllowExceptionPattern
                var description = GetSourceToDestinationDescription(rule, networks);

                var networkNames = string.Join(", ", sourceIsolatedNetworks.Select(n => n.Name));

                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.NetworkIsolationException,
                    Severity = AuditSeverity.Informational,
                    Message = $"Allow rule '{rule.Name}' creates an exception to network isolation for: {networkNames}",
                    Description = description,
                    Metadata = new Dictionary<string, object>
                    {
                        { "rule_name", rule.Name ?? rule.Id },
                        { "rule_index", rule.Index },
                        { "isolated_networks", networkNames },
                        { "pattern", "isolation_exception" }
                    },
                    RuleId = "FW-ISOLATION-EXCEPTION-001",
                    ScoreImpact = 0,
                    RecommendedAction = "This appears to be a deliberate exception pattern - no action required."
                });
            }
        }

        return issues;
    }

    /// <summary>
    /// Get the isolated networks involved in a firewall rule as source.
    /// Checks both network ID references AND IP/CIDR-based sources that cover the network's subnet.
    /// </summary>
    private List<NetworkInfo> GetInvolvedIsolatedNetworks(FirewallRule rule, List<NetworkInfo> isolatedNetworks, bool isSource)
    {
        var result = new List<NetworkInfo>();

        foreach (var network in isolatedNetworks)
        {
            // Rule-level: an exception in either family is an exception
            var isInvolved = isSource
                ? rule.AppliesToSourceNetwork(network) ||
                  (network.IsIpv6Evaluable && rule.AppliesToSourceNetwork(network, IpFamily.IPv6))
                : AppliesToDestinationNetwork(rule, network.Id);

            if (isInvolved)
            {
                result.Add(network);
            }
        }

        return result;
    }

    /// <summary>
    /// Get a purpose suffix for isolation exception grouping based on the network purposes involved.
    /// </summary>
    private static string GetIsolationExceptionPurposeSuffix(List<NetworkInfo> sourceNetworks)
    {
        // Collect unique purposes from source networks
        var purposes = sourceNetworks
            .Select(n => n.Purpose)
            .Distinct()
            .ToList();

        if (purposes.Count == 1)
        {
            return purposes[0] switch
            {
                NetworkPurpose.IoT => " (IoT)",
                NetworkPurpose.Security => " (Security)",
                NetworkPurpose.Management => " (Management)",
                NetworkPurpose.Guest => " (Guest)",
                NetworkPurpose.Corporate => " (Corporate)",
                NetworkPurpose.Home => " (Home)",
                NetworkPurpose.Server => " (Server)",
                _ => ""
            };
        }

        // Multiple purposes - check for common patterns
        if (purposes.Count == 2)
        {
            // Sort for consistent naming
            var sorted = purposes.OrderBy(p => p.ToString()).ToList();

            // Management exceptions are common
            if (sorted.Contains(NetworkPurpose.Management))
            {
                return " (Management)";
            }

            // Security/IoT exceptions
            if (sorted.Contains(NetworkPurpose.Security) && sorted.Contains(NetworkPurpose.IoT))
            {
                return " (Security/IoT)";
            }
        }

        return "";
    }

    /// <summary>
    /// Check if a rule is a required management access rule (NTP, UniFi, AFC, 5G).
    /// These are expected rules for isolated management networks and should not be flagged.
    /// </summary>
    private static bool IsRequiredManagementAccessRule(FirewallRule rule)
    {
        // Check for UniFi cloud access (ui.com)
        if (rule.WebDomains?.Any(d => d.Contains("ui.com", StringComparison.OrdinalIgnoreCase)) == true)
            return true;

        // Check for AFC access (qcs.qualcomm.com)
        if (rule.WebDomains?.Any(d => d.Contains("qcs.qualcomm.com", StringComparison.OrdinalIgnoreCase)) == true)
            return true;

        // Check for NTP access (UDP port 123)
        if (FirewallGroupHelper.RuleAllowsPortAndProtocol(rule, "123", "udp"))
            return true;

        // Check for 5G/LTE carrier domains
        if (Allows5GRegistrationDomains(rule))
            return true;

        return false;
    }

    /// <summary>
    /// Helper to find and flag ALLOW rules between networks that should be isolated.
    /// Rules targeting the External zone are skipped - they're for outbound internet access, not inter-VLAN traffic.
    /// Uses FirewallRuleEvaluator to account for rule ordering - only flags allow rules that actually take effect.
    ///
    /// Note: This is unidirectional - checks sourceNetwork → destNetwork only.
    /// The caller must specify the correct direction based on the isolation requirement:
    /// - For isolated networks (IoT, Guest): Check isolated → other (outbound from isolated)
    /// - For protected networks (Management, Security): Check other → protected (inbound to protected)
    /// </summary>
    private void CheckForProblematicAllowRules(
        List<AuditIssue> issues,
        List<FirewallRule> rules,
        NetworkInfo sourceNetwork,
        NetworkInfo destNetwork,
        string? externalZoneId)
    {
        // Don't check network against itself
        if (sourceNetwork.Id == destNetwork.Id)
            return;

        // Filter to non-predefined, non-external-zone rules for evaluation
        var relevantRules = rules.Where(r =>
            !r.Predefined &&
            !IsExternalZoneRule(r, externalZoneId))
            .ToList();

        // Check only the specified direction (source → dest)
        CheckDirectionForProblematicAllowRule(issues, relevantRules, sourceNetwork, destNetwork);
    }

    /// <summary>
    /// Check a single direction (source → dest) for problematic allow rules.
    /// </summary>
    private void CheckDirectionForProblematicAllowRule(
        List<AuditIssue> issues,
        List<FirewallRule> rules,
        NetworkInfo sourceNet,
        NetworkInfo destNet)
    {
        // Use FirewallRuleEvaluator to find the effective rule for this traffic direction
        // Use forNewConnections=true to skip infrastructure rules like "Allow Established/Related"
        // that only handle return traffic and shouldn't be considered as isolation bypasses.
        // Partial block rules (specific ports/protocols/domains) are skipped, mirroring
        // CheckAndAddIsolationIssue: traffic outside their scope falls through, so an allow
        // rule behind a narrow block still takes effect for the remaining traffic.
        // Evaluated per family; a rule that bypasses both is reported once, over IPv4.
        string? reportedRuleId = null;
        foreach (var family in PairFamilies(sourceNet, destNet))
        {
            var evalResult = FirewallRuleEvaluator.Evaluate(rules,
                r => HasNetworkPair(r, sourceNet, destNet, family) &&
                     (!r.ActionType.IsBlockAction() || BlocksAllTraffic(r)),
                forNewConnections: true,
                family: family);

            // Only flag if traffic is effectively allowed (allow rule takes effect)
            if (!evalResult.IsAllowed)
                continue;

            var effectiveRule = evalResult.EffectiveRule!;

            // DNS rules (port 53 only, UDP or TCP+UDP) are legitimate cross-VLAN exceptions
            // for Pi-hole, AdGuard Home, or other DNS servers
            if (IsDnsOnlyRule(effectiveRule) || effectiveRule.Id == reportedRuleId)
                continue;

            reportedRuleId = effectiveRule.Id;
            var ipv6Only = family == IpFamily.IPv6;
            issues.Add(new AuditIssue
            {
                Type = IssueTypes.IsolationBypassed,
                Severity = AuditSeverity.Critical,
                Message = $"Rule '{effectiveRule.Name}' allows traffic from {sourceNet.Name} ({sourceNet.Purpose}) to {destNet.Name} ({destNet.Purpose}){IpFamilyText.Suffix(ipv6Only)} which should be isolated",
                Metadata = IpFamilyText.Tag(new Dictionary<string, object>
                {
                    { "rule_name", effectiveRule.Name ?? effectiveRule.Id },
                    { "rule_index", effectiveRule.Index },
                    { "source_network", sourceNet.Name },
                    { "source_purpose", sourceNet.Purpose.ToString() },
                    { "dest_network", destNet.Name },
                    { "dest_purpose", destNet.Purpose.ToString() },
                    { "recommendation", "Delete this rule or restrict to specific ports/protocols if necessary" }
                }, ipv6Only),
                RuleId = "FW-ISOLATION-BYPASS",
                ScoreImpact = 12
            });
        }
    }

    /// <summary>
    /// Check if a firewall rule only allows DNS traffic (port 53 with UDP or TCP+UDP).
    /// DNS-only rules are legitimate cross-VLAN exceptions for Pi-hole, AdGuard Home, etc.
    /// </summary>
    private static bool IsDnsOnlyRule(FirewallRule rule)
    {
        // Must have a destination port specified (no port = allows all traffic)
        if (string.IsNullOrEmpty(rule.DestinationPort))
            return false;

        // Port must be exactly 53 (not a range or list with other ports)
        // Parse the port spec to check
        if (!IsDnsPortOnly(rule.DestinationPort))
            return false;

        // Protocol must include UDP (DNS is primarily UDP, TCP is for zone transfers/large responses)
        var protocol = rule.Protocol?.ToLowerInvariant();
        return protocol is "udp" or "tcp_udp";
    }

    /// <summary>
    /// Check if a port specification contains only port 53.
    /// Returns false for ranges, lists with other ports, etc.
    /// </summary>
    private static bool IsDnsPortOnly(string portSpec)
    {
        // Simple case: exactly "53"
        if (portSpec.Trim() == "53")
            return true;

        // Could be "53,853" or a range - those aren't DNS-only
        return false;
    }

    /// <summary>
    /// Helper to check for isolation rule between two networks and add issue if missing.
    /// Checks if sourceNetwork can reach destNetwork.
    ///
    /// Protection can come from:
    /// 1. Source network has isolation enabled (blocks all outbound from source)
    /// 2. A firewall rule specifically blocking sourceNetwork → destNetwork
    ///
    /// Note: Destination's isolation status is irrelevant - it only blocks the destination's outbound,
    /// not incoming traffic from other networks.
    /// </summary>
    private void CheckAndAddIsolationIssue(
        List<AuditIssue> issues,
        List<FirewallRule> rules,
        NetworkInfo sourceNetwork,
        NetworkInfo destNetwork,
        string ruleIdPrefix)
    {
        // Don't check network against itself
        if (sourceNetwork.Id == destNetwork.Id)
            return;

        // If source network has isolation enabled, it can't reach the destination (or anywhere)
        if (sourceNetwork.NetworkIsolationEnabled)
            return;

        // One finding per pair: IPv4 first, IPv6 only when IPv4 isolation holds
        foreach (var family in PairFamilies(sourceNetwork, destNetwork))
        {
            if (!CheckIsolationForFamily(issues, rules, sourceNetwork, destNetwork, ruleIdPrefix, family))
                return;
        }
    }

    /// <summary>
    /// Address families whose traffic can flow between two networks: IPv4 always, IPv6 only
    /// when both carry it.
    /// </summary>
    private static IEnumerable<IpFamily> PairFamilies(NetworkInfo sourceNetwork, NetworkInfo destNetwork) =>
        sourceNetwork.IsIpv6Evaluable && destNetwork.IsIpv6Evaluable
            ? [IpFamily.IPv4, IpFamily.IPv6]
            : [IpFamily.IPv4];

    /// <summary>
    /// Isolation check for one address family. Returns true when isolation holds; otherwise adds
    /// the Missing Isolation finding (or leaves it to Isolation Bypassed) and returns false.
    /// </summary>
    private bool CheckIsolationForFamily(
        List<AuditIssue> issues,
        List<FirewallRule> rules,
        NetworkInfo sourceNetwork,
        NetworkInfo destNetwork,
        string ruleIdPrefix,
        IpFamily family)
    {
        _logger.LogDebug("Checking isolation over {Family}: {Source} (zone={SrcZone}) → {Dest} (zone={DstZone})",
            family, sourceNetwork.Name, sourceNetwork.FirewallZoneId, destNetwork.Name, destNetwork.FirewallZoneId);

        // Debug: Log block rules that match the zone pair
        var zoneMatchingBlockRules = rules.Where(r =>
            r.Enabled &&
            r.ActionType.IsBlockAction() &&
            (string.IsNullOrEmpty(r.SourceZoneId) || string.Equals(r.SourceZoneId, sourceNetwork.FirewallZoneId, StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrEmpty(r.DestinationZoneId) || string.Equals(r.DestinationZoneId, destNetwork.FirewallZoneId, StringComparison.OrdinalIgnoreCase)))
            .Take(5).ToList();

        foreach (var r in zoneMatchingBlockRules)
        {
            _logger.LogDebug("  Potential block rule: '{Name}' srcZone={SrcZone} dstZone={DstZone} srcTarget={SrcTarget} dstTarget={DstTarget} predefined={Predefined}",
                r.Name, r.SourceZoneId, r.DestinationZoneId, r.SourceMatchingTarget, r.DestinationMatchingTarget, r.Predefined);
        }

        // Evaluate firewall rules considering rule ordering (lower index = higher priority)
        // Use forNewConnections=true to skip RESPOND_ONLY allow rules (like "Allow Return Traffic")
        // since we care about whether NEW connections can be initiated, not established traffic.
        // Block rules restricted to specific ports/protocols/domains are skipped entirely: they
        // only remove a slice of traffic and the remainder falls through to later rules, so a
        // broad block behind a narrow one still provides isolation (#1010). Allow rules are
        // never skipped - an earlier allow genuinely bypasses a later broad block.
        var evalResult = FirewallRuleEvaluator.Evaluate(rules,
            r => HasNetworkPair(r, sourceNetwork, destNetwork, family) &&
                 (!r.ActionType.IsBlockAction() || BlocksAllTraffic(r)),
            forNewConnections: true,
            family: family);

        // For isolation, the rule must:
        // 1. Be a block action (checked by IsBlocked)
        // 2. Block NEW connections (checked by IsBlocked via BlocksNewConnections)
        // 3. Block ALL traffic, not just specific ports/protocols/domains (guaranteed by the predicate)
        var hasIsolationRule = evalResult.IsBlocked;

        if (evalResult.BlockRuleEclipsed)
        {
            _logger.LogDebug("Isolation {Source} → {Dest}: Allow rule '{AllowRule}' (index={AllowIndex}) eclipses block rule '{BlockRule}' (index={BlockIndex})",
                sourceNetwork.Name, destNetwork.Name,
                evalResult.EffectiveRule?.Name, evalResult.EffectiveRule?.Index,
                evalResult.EclipsedBlockRule?.Name, evalResult.EclipsedBlockRule?.Index);
        }

        if (hasIsolationRule)
        {
            _logger.LogDebug("Isolation {Source} → {Dest} satisfied by rule '{RuleName}' (src={SrcTarget}, dst={DstTarget}, index={Index})",
                sourceNetwork.Name, destNetwork.Name, evalResult.EffectiveRule!.Name,
                evalResult.EffectiveRule.SourceMatchingTarget, evalResult.EffectiveRule.DestinationMatchingTarget, evalResult.EffectiveRule.Index);
        }

        if (!hasIsolationRule)
        {
            _logger.LogDebug("Isolation {Source} → {Dest}: NO isolation rule found. IsBlocked={IsBlocked}, EffectiveRule={Rule}, BlocksAll={BlocksAll}",
                sourceNetwork.Name, destNetwork.Name, evalResult.IsBlocked,
                evalResult.EffectiveRule?.Name ?? "(none)",
                evalResult.EffectiveRule != null ? BlocksAllTraffic(evalResult.EffectiveRule) : false);

            // If there's a non-predefined effective allow rule, CheckForProblematicAllowRules will catch it
            // with a more specific "Isolation Bypassed" message - skip the generic "Missing Isolation".
            // But if the allow rule is predefined (like "Allow All Traffic"), we must report "Missing Isolation"
            // because CheckForProblematicAllowRules filters out predefined rules.
            if (evalResult.IsAllowed && evalResult.EffectiveRule?.Predefined != true)
            {
                _logger.LogDebug("Isolation {Source} → {Dest}: Skipping 'Missing Isolation' - non-predefined allow rule '{RuleName}' will be reported as 'Isolation Bypassed'",
                    sourceNetwork.Name, destNetwork.Name, evalResult.EffectiveRule?.Name);
                return false;
            }

            var ipv6Only = family == IpFamily.IPv6;

            // Determine severity based on network types
            // Critical: Guest to sensitive networks, anything to Management
            var isCritical = IsCriticalIsolationMissing(sourceNetwork.Purpose, destNetwork.Purpose);
            var severity = isCritical ? AuditSeverity.Critical : AuditSeverity.Recommended;
            var scoreImpact = isCritical ? 12 : 7;

            issues.Add(new AuditIssue
            {
                Type = IssueTypes.MissingIsolation,
                Severity = severity,
                Message = $"No rule blocking {sourceNetwork.Name} ({sourceNetwork.Purpose}) from reaching {destNetwork.Name} ({destNetwork.Purpose}){IpFamilyText.Suffix(ipv6Only)}",
                RecommendedAction = $"Add block rules from these network(s) to {destNetwork.Name}. Network Isolation is outbound-only and can be inadvertently bypassed.",
                Metadata = IpFamilyText.Tag(new Dictionary<string, object>
                {
                    { "source_network", sourceNetwork.Name },
                    { "source_purpose", sourceNetwork.Purpose.ToString() },
                    { "dest_network", destNetwork.Name },
                    { "dest_purpose", destNetwork.Purpose.ToString() }
                }, ipv6Only),
                RuleId = ruleIdPrefix,
                ScoreImpact = scoreImpact
            });
            return false;
        }

        return true;
    }

    /// <summary>
    /// Determines if missing isolation between two network types is critical.
    /// Guest accessing sensitive networks, and anything accessing Management are critical.
    /// </summary>
    private static bool IsCriticalIsolationMissing(NetworkPurpose purpose1, NetworkPurpose purpose2)
    {
        // Guest to Corporate, Management, Security, Server, or Management Access = Critical
        if (purpose1 == NetworkPurpose.Guest || purpose2 == NetworkPurpose.Guest)
        {
            var other = purpose1 == NetworkPurpose.Guest ? purpose2 : purpose1;
            if (other is NetworkPurpose.Corporate or NetworkPurpose.Management or NetworkPurpose.Security or NetworkPurpose.Server
                or NetworkPurpose.ManagementAccess)
                return true;
        }

        // Anything to Management = Critical (Management should only be accessed by specific admin devices)
        // This includes: IoT, Corporate, Home, Security, Server
        if (purpose1 == NetworkPurpose.Management || purpose2 == NetworkPurpose.Management)
        {
            var other = purpose1 == NetworkPurpose.Management ? purpose2 : purpose1;
            if (other is NetworkPurpose.IoT or NetworkPurpose.Corporate or NetworkPurpose.Home or NetworkPurpose.Security or NetworkPurpose.Server)
                return true;
        }

        return false;
    }

    /// <summary>TCP ports of the gateway's own management services: SSH and the web UI.</summary>
    private static readonly string[] GatewayManagementPorts = ["22", "80", "443"];

    /// <summary>
    /// Flags networks that can open TCP 22, 80, or 443 on the Gateway zone as a whole network.
    /// Without a Management Access network only untrusted purposes are checked, so following a finding can never
    /// lock the operator out. Once one is declared, every other network is checked.
    /// Access limited to specific hosts or clients passes: those rules do not cover the network.
    /// </summary>
    /// <remarks>
    /// Zone-based firewalls only: legacy LAN_LOCAL has no predefined rule to evaluate, so a missing
    /// rule cannot be told apart from an unparsed one. Network Isolation does not cover the Gateway
    /// zone (UniFi's "Isolated Networks" rules target other zones only), so isolated networks are checked.
    /// </remarks>
    /// <param name="rules">Firewall rules to analyze, including predefined rules</param>
    /// <param name="networks">Network configurations, with purpose overrides applied</param>
    /// <param name="gatewayZoneId">Gateway zone ID; null skips the check</param>
    public List<AuditIssue> CheckGatewayManagementAccess(List<FirewallRule> rules, List<NetworkInfo> networks, string? gatewayZoneId)
    {
        var issues = new List<AuditIssue>();
        if (string.IsNullOrEmpty(gatewayZoneId))
            return issues;

        var accessNetworks = networks.Where(n => n.Enabled && n.Purpose == NetworkPurpose.ManagementAccess).ToList();
        var strict = accessNetworks.Count > 0;
        var accessNames = string.Join(", ", accessNetworks.Select(n => n.Name));

        var candidates = networks.Where(n => n.Enabled &&
            (strict ? n.Purpose != NetworkPurpose.ManagementAccess : FirewallPolicyText.IsUntrusted(n.Purpose)));

        foreach (var network in candidates)
        {
            var exposedPorts = new List<string>();
            var exposedOverIpv4 = false;
            FirewallRule? userAllowRule = null;

            foreach (var family in network.EvaluableFamilies)
            {
                foreach (var port in GatewayManagementPorts)
                {
                    var result = FirewallRuleEvaluator.Evaluate(rules,
                        r => MatchesGatewayManagementTraffic(r, network, gatewayZoneId, port, family),
                        forNewConnections: true,
                        family: family);
                    if (!result.IsAllowed)
                        continue;

                    if (!exposedPorts.Contains(port))
                        exposedPorts.Add(port);
                    exposedOverIpv4 |= family == IpFamily.IPv4;
                    if (!result.EffectiveRule!.Predefined)
                        userAllowRule ??= result.EffectiveRule;
                }
            }

            if (exposedPorts.Count == 0)
                continue;

            var ipv6Only = !exposedOverIpv4;
            var critical = FirewallPolicyText.IsUntrusted(network.Purpose);
            var portList = string.Join(", ", GatewayManagementPorts.Where(exposedPorts.Contains));
            var via = userAllowRule != null ? $" through rule '{userAllowRule.Name}'" : "";

            // A block that only misses because it names specific gateway addresses gets called out by name
            var addressBlock = userAllowRule == null
                ? FindAddressNarrowedBlock(rules, network, gatewayZoneId, exposedPorts)
                : null;
            // A specific IP block is a real mitigation for current gateway addresses, but the list
            // can miss new interfaces later; keep it visible as a recommendation with a smaller penalty.
            var severity = addressBlock != null
                ? AuditSeverity.Recommended
                : critical ? AuditSeverity.Critical : AuditSeverity.Recommended;
            var scoreImpact = addressBlock != null ? 3 : critical ? 12 : 7;

            var message = $"{network.Name} ({network.Purpose.ToDisplayString()}) can reach the gateway's management on TCP {portList}{via}{IpFamilyText.Suffix(ipv6Only)}";
            var action = $"Block TCP {portList} from {network.Name} to the Gateway zone.";
            if (addressBlock != null)
            {
                message += $". Rule '{addressBlock.Name}' blocks only specific gateway addresses, and the gateway " +
                    "also answers on its address in every other network";
                action = $"Set the destination of rule '{addressBlock.Name}' to any address in the Gateway zone, " +
                    "so it covers every gateway address, including networks added later.";
            }
            if (strict)
                action += $" Allow access from {accessNames} (Management Access).";

            issues.Add(new AuditIssue
            {
                Type = IssueTypes.GatewayManagementExposed,
                Severity = severity,
                Message = message,
                RecommendedAction = action,
                Metadata = IpFamilyText.Tag(new Dictionary<string, object>
                {
                    { "source_network", network.Name },
                    { "source_purpose", network.Purpose.ToString() },
                    { "ports", portList },
                    { "rule_name", userAllowRule?.Name ?? "" },
                    { "address_narrowed_rule_name", addressBlock?.Name ?? "" },
                    { "management_access_networks", accessNames }
                }, ipv6Only),
                RuleId = "FW-GATEWAY-MGMT",
                ScoreImpact = scoreImpact
            });
        }

        return issues;
    }

    /// <summary>
    /// True when the rule governs new TCP connections from the whole network to the given
    /// management port on any Gateway zone address. Rules narrowed by source port, destination
    /// address, app, or domain do not decide this traffic and are skipped.
    /// </summary>
    private static bool MatchesGatewayManagementTraffic(
        FirewallRule rule, NetworkInfo network, string gatewayZoneId, string port, IpFamily family,
        bool requireAnyDestination = true)
    {
        if (!string.Equals(rule.DestinationZoneId, gatewayZoneId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (requireAnyDestination && IsDestinationNarrowed(rule))
            return false;
        if (!string.IsNullOrEmpty(rule.SourcePort) ||
            rule.WebDomains is { Count: > 0 } || rule.AppIds is { Count: > 0 } || rule.AppCategoryIds is { Count: > 0 })
            return false;
        if (!rule.AppliesToSourceNetwork(network, family))
            return false;
        if (IsHotspotPortalRedirectRule(rule))
            return false;

        if (rule.ActionType.IsBlockAction())
            return FirewallGroupHelper.RuleBlocksPortAndProtocol(rule, port, "tcp");

        // Allow: no port means every port; Match Opposite means every port except those listed
        var portCovered = string.IsNullOrEmpty(rule.DestinationPort) ||
            FirewallGroupHelper.IncludesPort(rule.DestinationPort, port) != rule.DestinationMatchOppositePorts;
        return portCovered && FirewallGroupHelper.AllowsProtocol(rule.Protocol, rule.MatchOppositeProtocol, "tcp");
    }

    private static bool IsDestinationNarrowed(FirewallRule rule) =>
        !string.IsNullOrEmpty(rule.DestinationMatchingTarget) &&
        !rule.DestinationMatchingTarget.Equals("ANY", StringComparison.OrdinalIgnoreCase);

    private static bool IsSpecificIpDestination(FirewallRule rule) =>
        string.Equals(rule.DestinationMatchingTarget, "IP", StringComparison.OrdinalIgnoreCase) &&
        rule.DestinationIps is { Count: > 0 } && !rule.DestinationMatchOppositeIps;

    /// <summary>
    /// The first enabled block rule that would cover an exposed port from this network, except that its
    /// destination names specific gateway addresses. The gateway answers on its address in every network,
    /// so such a rule leaves the others reachable.
    /// </summary>
    private static FirewallRule? FindAddressNarrowedBlock(
        List<FirewallRule> rules, NetworkInfo network, string gatewayZoneId, List<string> exposedPorts) =>
        rules.Where(r => r.Enabled && r.ActionType.IsBlockAction() && IsSpecificIpDestination(r))
            .OrderBy(r => r.Index)
            .FirstOrDefault(r => network.EvaluableFamilies.Any(family => exposedPorts.Any(port =>
                MatchesGatewayManagementTraffic(r, network, gatewayZoneId, port, family, requireAnyDestination: false))));

    /// <summary>
    /// UniFi's predefined Hotspot -> Gateway "Allow Hotspot Portal Redirects" rule. Newer UniFi Network
    /// reports it as TCP to any port, but the gateway enforces it against the portal redirector ports
    /// (ipset UBIOS_guest_portal_redirector_p: 39080, 39443) only. The API carries no field for that, and
    /// origin_id differs per install, so the predefined flag and name are the only stable identity.
    /// </summary>
    [VendorSpecific("UniFi", "Predefined policy name; API omits the redirector ipset restriction")]
    private static bool IsHotspotPortalRedirectRule(FirewallRule rule) =>
        rule.Predefined && string.Equals(rule.Name, "Allow Hotspot Portal Redirects", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Check for networks with internet disabled but that have allow rules permitting broad external access.
    /// This is a misconfiguration: the allow rule is ineffective because internet is blocked,
    /// but it suggests the user may have intended to allow internet access.
    /// </summary>
    public List<AuditIssue> CheckInternetDisabledBroadAllow(
        List<FirewallRule> rules,
        List<NetworkInfo> networks,
        string? externalZoneId)
    {
        var issues = new List<AuditIssue>();

        // Only check Management and Security networks - these are the networks where
        // internet should be intentionally restricted and bypass rules are a concern.
        // Other network types (IoT, Corporate, Home, etc.) may legitimately have
        // internet disabled without it being a security-sensitive configuration.
        var relevantNetworks = networks.Where(n =>
            n.Purpose is NetworkPurpose.Management or NetworkPurpose.Security).ToList();

        _logger.LogDebug("Internet bypass check: {Total} total networks, {Relevant} are Management/Security",
            networks.Count, relevantNetworks.Count);

        foreach (var n in relevantNetworks)
        {
            _logger.LogDebug("Internet bypass candidate: '{Name}' (purpose={Purpose}, zone={Zone}, internetEnabled={Internet})",
                n.Name, n.Purpose, n.FirewallZoneId, n.InternetAccessEnabled);
        }

        // HTTP/HTTPS app IDs that represent broad internet access
        // These are well-known app categories in UniFi
        var broadInternetAppIds = HttpAppIds.AllHttpAppIds;

        foreach (var network in relevantNetworks)
        {
            // Evaluated per family: internet can be disabled over IPv4 and not IPv6, and a bypass
            // rule only circumvents the block for the family it matches. A rule already reported
            // over IPv4 is not reported again over IPv6.
            var reportedRuleIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var family in network.EvaluableFamilies)
            {
                if (HasEffectiveInternetAccess(network, rules, externalZoneId, family))
                    continue;

                _logger.LogDebug("Internet bypass check: '{Network}' has internet disabled over {Family}", network.Name, family);

                foreach (var rule in FindInternetBypassRules(rules, network, family, externalZoneId, broadInternetAppIds))
                {
                    if (!reportedRuleIds.Add(rule.Id))
                        continue;

                    var ipv6Only = family == IpFamily.IPv6;
                    var accessType = GetBroadAccessDescription(rule, externalZoneId);
                    issues.Add(new AuditIssue
                    {
                        Type = IssueTypes.InternetBlockBypassed,
                        Severity = AuditSeverity.Recommended,
                        Message = $"Network '{network.Name}' has internet disabled{IpFamilyText.Suffix(ipv6Only)} but rule '{rule.Name}' allows {accessType}. " +
                                  "This firewall rule circumvents the network's internet access restriction.",
                        Metadata = IpFamilyText.Tag(new Dictionary<string, object>
                        {
                            { "network_name", network.Name },
                            { "network_id", network.Id },
                            { "rule_name", rule.Name ?? rule.Id },
                            { "rule_id", rule.Id },
                            { "access_type", accessType }
                        }, ipv6Only),
                        ScoreImpact = 3
                    });
                }
            }
        }

        return issues;
    }

    /// <summary>
    /// Allow rules that give a network broad external access for one address family despite its
    /// internet block. Skips predefined/system rules (like "Allow Return Traffic"), return-only
    /// rules, and allow rules eclipsed by a block with a lower index in the same family.
    /// </summary>
    private List<FirewallRule> FindInternetBypassRules(
        List<FirewallRule> rules,
        NetworkInfo network,
        IpFamily family,
        string? externalZoneId,
        HashSet<int> broadInternetAppIds)
    {
        var broadAllowRules = new List<FirewallRule>();
        foreach (var rule in rules)
        {
            if (!rule.Enabled || rule.Predefined || !rule.ActionType.IsAllowAction())
                continue;

            // Return-only rules cannot initiate internet connections, even when
            // their protocol or port would otherwise look like broad web access.
            if (!rule.AllowsNewConnections())
            {
                _logger.LogDebug(
                    "Internet bypass: rule '{Rule}' cannot initiate new connections (connectionStateType={ConnectionStateType}, connectionStates={ConnectionStates})",
                    rule.Name, rule.ConnectionStateType,
                    rule.ConnectionStates != null ? string.Join(",", rule.ConnectionStates) : "none");
                continue;
            }

            if (!rule.AppliesToSourceNetwork(network, family))
            {
                _logger.LogDebug("Internet bypass: rule '{Rule}' does not apply to network '{Network}' over {Family} (srcTarget={SrcTarget}, srcZone={SrcZone}, netZone={NetZone})",
                    rule.Name, network.Name, family, rule.SourceMatchingTarget, rule.SourceZoneId, network.FirewallZoneId);
                continue;
            }

            if (!IsBroadExternalAccess(rule, externalZoneId, broadInternetAppIds))
            {
                _logger.LogDebug("Internet bypass: rule '{Rule}' is not broad external access (destTarget={DestTarget}, destZone={DestZone}, protocol={Protocol}, destPort={DestPort}, appIds={AppIds})",
                    rule.Name, rule.DestinationMatchingTarget, rule.DestinationZoneId, rule.Protocol, rule.DestinationPort, rule.AppIds != null ? string.Join(",", rule.AppIds) : "none");
                continue;
            }

            if (IsAllowRuleEclipsedByBlockRule(rules, rule, network, externalZoneId, family))
            {
                _logger.LogDebug("Internet bypass: rule '{Rule}' is eclipsed by a block rule over {Family}", rule.Name, family);
                continue;
            }

            _logger.LogDebug("Internet bypass: rule '{Rule}' PASSES all filters for network '{Network}' over {Family}", rule.Name, network.Name, family);
            broadAllowRules.Add(rule);
        }

        return broadAllowRules;
    }

    /// <summary>
    /// Determines if an allow rule permits broad external/internet access (HTTP/HTTPS/QUIC).
    /// We only want to flag rules that allow general web traffic, not narrow rules like NTP or specific domains.
    /// </summary>
    private static bool IsBroadExternalAccess(
        FirewallRule rule,
        string? externalZoneId,
        HashSet<int> broadInternetAppIds)
    {
        // Rules with specific domains are narrow, not broad (e.g., UniFi cloud access)
        if (rule.WebDomains?.Count > 0)
            return false;

        // Rules with specific destination IPs are narrow
        if (rule.DestinationIps?.Count > 0)
            return false;

        // Rules with specific destination networks are narrow
        if (rule.DestinationNetworkIds?.Count > 0)
            return false;

        var destTarget = rule.DestinationMatchingTarget?.ToUpperInvariant();
        var protocol = rule.Protocol?.ToLowerInvariant() ?? "all";

        // When zone information is available, a rule explicitly targeting a
        // non-external zone cannot provide internet access.
        if (!string.IsNullOrEmpty(externalZoneId) &&
            !string.IsNullOrEmpty(rule.DestinationZoneId) &&
            !string.Equals(rule.DestinationZoneId, externalZoneId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (destTarget == "WEB" && rule.HasUnresolvedDestinationDomainGroup)
            return false;

        // Check for HTTP/HTTPS app IDs - these are always broad web access
        if (rule.AppIds != null && rule.AppIds.Any(id =>
            broadInternetAppIds.Contains(id)))
            return true;

        // Check for Web Services app category (13) - includes HTTP, HTTPS, and many web apps
        if (rule.AppCategoryIds != null && rule.AppCategoryIds.Any(HttpAppIds.IsWebCategory))
            return true;

        // Check for HTTP/HTTPS/QUIC ports with correct protocol combinations:
        // - HTTP: Port 80 + TCP (or All/TCP_UDP) - UDP port 80 is NOT HTTP
        // - HTTPS: Port 443 + TCP (or All/TCP_UDP)
        // - QUIC: Port 443 + UDP (or All/TCP_UDP)
        if (!string.IsNullOrEmpty(rule.DestinationPort))
        {
            var ports = ParsePorts(rule.DestinationPort);
            var includesTcp = protocol is "all" or "tcp" or "tcp_udp";
            var includesUdp = protocol is "all" or "udp" or "tcp_udp";

            // Port 80 requires TCP for HTTP
            if (ports.Contains(80) && includesTcp)
                return true;

            // Port 443 with TCP = HTTPS, with UDP = QUIC - both are broad web access
            if (ports.Contains(443) && (includesTcp || includesUdp))
                return true;

            // If rule has specific non-HTTP ports or wrong protocol, it's narrow
            return false;
        }

        // Check if destination is the External zone with ANY target and ALL protocols
        // This is truly broad access
        if (!string.IsNullOrEmpty(externalZoneId) &&
            string.Equals(rule.DestinationZoneId, externalZoneId, StringComparison.OrdinalIgnoreCase))
        {
            if ((destTarget == "ANY" || string.IsNullOrEmpty(destTarget)) &&
                protocol == "all")
                return true;
        }

        // Check for ANY destination with all protocols (no zone specified)
        if ((destTarget == "ANY" || string.IsNullOrEmpty(destTarget)) &&
            protocol == "all" &&
            string.IsNullOrEmpty(rule.DestinationPort))
            return true;

        return false;
    }

    /// <summary>
    /// Parse port specification into a set of individual ports
    /// </summary>
    private static HashSet<int> ParsePorts(string portSpec)
    {
        var ports = new HashSet<int>();
        if (string.IsNullOrEmpty(portSpec))
            return ports;

        foreach (var part in portSpec.Split(','))
        {
            var trimmed = part.Trim();
            if (trimmed.Contains('-'))
            {
                // Port range
                var rangeParts = trimmed.Split('-');
                if (rangeParts.Length == 2 &&
                    int.TryParse(rangeParts[0], out var start) &&
                    int.TryParse(rangeParts[1], out var end))
                {
                    for (var port = start; port <= end; port++)
                        ports.Add(port);
                }
            }
            else if (int.TryParse(trimmed, out var port))
            {
                ports.Add(port);
            }
        }

        return ports;
    }

    /// <summary>
    /// Get a human-readable description of what broad access the rule permits
    /// </summary>
    private static string GetBroadAccessDescription(FirewallRule rule, string? externalZoneId)
    {
        var destTarget = rule.DestinationMatchingTarget?.ToUpperInvariant();

        if (!string.IsNullOrEmpty(externalZoneId) &&
            string.Equals(rule.DestinationZoneId, externalZoneId, StringComparison.OrdinalIgnoreCase))
        {
            return "external/internet access";
        }

        if (!string.IsNullOrEmpty(rule.DestinationPort))
        {
            var ports = ParsePorts(rule.DestinationPort);
            if (ports.Contains(80) && ports.Contains(443))
                return "HTTP/HTTPS access";
            if (ports.Contains(80))
                return "HTTP access";
            if (ports.Contains(443))
                return "HTTPS access";
        }

        if (destTarget == "ANY" || string.IsNullOrEmpty(destTarget))
            return "broad external access";

        return "external access";
    }

    /// <summary>
    /// Run all firewall analyses
    /// </summary>
    public List<AuditIssue> AnalyzeFirewallRules(List<FirewallRule> rules, List<NetworkInfo> networks, List<UniFiNetworkConfig>? networkConfigs = null, string? externalZoneId = null, FirewallZoneLookup? zoneLookup = null)
    {
        var issues = new List<AuditIssue>();

        _logger.LogInformation("Analyzing {RuleCount} firewall rules", rules.Count);

        issues.AddRange(DetectShadowedRules(rules, networkConfigs, externalZoneId, networks));
        issues.AddRange(DetectPermissiveRules(rules, networks, zoneLookup));
        issues.AddRange(DetectOrphanedRules(rules, networks, networkConfigs));
        issues.AddRange(CheckInterVlanIsolation(rules, networks, externalZoneId));
        issues.AddRange(CheckInternetDisabledBroadAllow(rules, networks, externalZoneId));
        issues.AddRange(DetectNetworkIsolationExceptions(rules, networks, externalZoneId));
        issues.AddRange(CheckGatewayManagementAccess(rules, networks, zoneLookup?.GetZoneByKey(FirewallZoneKeys.Gateway)?.Id));

        _logger.LogInformation("Found {IssueCount} firewall issues", issues.Count);

        return issues;
    }

    /// <summary>
    /// Analyze firewall rules for isolated management networks.
    /// When a management network has isolation enabled but internet disabled,
    /// it needs specific firewall rules to allow UniFi cloud, AFC, and device registration traffic.
    /// </summary>
    /// <remarks>
    /// IPv4 only, by design: UniFi Network devices cannot be given a static IPv6 address, so their
    /// management traffic is IPv4. Do not add an IPv6 pass here.
    /// </remarks>
    /// <param name="rules">Firewall rules to analyze</param>
    /// <param name="networks">Network configurations</param>
    /// <param name="has5GDevice">Whether a 5G/LTE device is present on the network</param>
    /// <param name="externalZoneId">Optional External/WAN zone ID for validating port-based rule destinations</param>
    /// <param name="cellularDevices">Actual modem inventory for device-scoped source matching. Without it, only network-wide access can be established.</param>
    public List<AuditIssue> AnalyzeManagementNetworkFirewallAccess(List<FirewallRule> rules, List<NetworkInfo> networks, bool has5GDevice = false, string? externalZoneId = null, IReadOnlyList<CellularModemIdentity>? cellularDevices = null)
    {
        var issues = new List<AuditIssue>();

        // Find management networks without effective internet access. Internet can be blocked
        // via: 1) network config (InternetAccessEnabled=false), 2) a firewall rule blocking all
        // traffic to the External zone, or 3) zone-based isolation. The isolation toggle is not
        // required: VLAN 1 can't have it, but internet can still be blocked by zones or rules.
        var isolatedMgmtNetworks = networks.Where(n =>
            n.Purpose == NetworkPurpose.Management &&
            !HasEffectiveInternetAccess(n, rules, externalZoneId, IpFamily.IPv4)).ToList();

        if (!isolatedMgmtNetworks.Any())
        {
            _logger.LogDebug("No management networks without internet access found");
            return issues;
        }

        foreach (var mgmtNetwork in isolatedMgmtNetworks)
        {
            _logger.LogDebug("Checking firewall access for isolated management network '{Name}' (ID: {Id})", mgmtNetwork.Name, mgmtNetwork.Id);

            // Check for UniFi cloud access rule (config-based only)
            // Must have: source = management network, destination web domain = ui.com, TCP allowed
            // Also check if the allow rule is eclipsed by a block rule with lower index

            // Debug: log all rules with ui.com domain
            foreach (var r in rules.Where(r => r.WebDomains?.Any(d => d.Contains("ui.com", StringComparison.OrdinalIgnoreCase)) == true))
            {
                var appliesToSource = r.AppliesToSourceNetwork(mgmtNetwork);
                var allowsTcp = FirewallGroupHelper.AllowsProtocol(r.Protocol, r.MatchOppositeProtocol, "tcp");
                _logger.LogDebug("UniFi rule candidate '{Name}': enabled={Enabled}, isAllow={IsAllow}, appliesToMgmt={AppliesTo}, allowsTcp={AllowsTcp}, sourceTarget={SourceTarget}, sourceNets={SourceNets}",
                    r.Name, r.Enabled, r.ActionType.IsAllowAction(), appliesToSource, allowsTcp,
                    r.SourceMatchingTarget, string.Join(",", r.SourceNetworkIds ?? new List<string>()));
            }

            var unifiAllowRule = rules.FirstOrDefault(r =>
                r.Enabled &&
                r.ActionType.IsAllowAction() &&
                r.AppliesToSourceNetwork(mgmtNetwork, IpFamily.IPv4) &&
                r.WebDomains?.Any(d => d.Contains("ui.com", StringComparison.OrdinalIgnoreCase)) == true &&
                FirewallGroupHelper.AllowsProtocol(r.Protocol, r.MatchOppositeProtocol, "tcp"));

            var hasUniFiAccess = unifiAllowRule != null && !IsAllowRuleEclipsedByBlockRule(rules, unifiAllowRule, mgmtNetwork, externalZoneId, IpFamily.IPv4);
            _logger.LogDebug("UniFi access check: foundRule={FoundRule}, hasAccess={HasAccess}", unifiAllowRule?.Name, hasUniFiAccess);

            if (!hasUniFiAccess)
            {
                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.MgmtMissingUnifiAccess,
                    Severity = AuditSeverity.Informational,
                    Message = $"Management network '{mgmtNetwork.Name}' may lack UniFi cloud access",
                    CurrentNetwork = mgmtNetwork.Name,
                    CurrentVlan = mgmtNetwork.VlanId,
                    Metadata = new Dictionary<string, object>
                    {
                        { "network", mgmtNetwork.Name },
                        { "vlan", mgmtNetwork.VlanId },
                        { "required_domain", "ui.com" }
                    },
                    RuleId = "FW-MGMT-001",
                    ScoreImpact = 0,
                    RecommendedAction = "Add firewall rule allowing TCP 443 to ui.com for UniFi cloud management. If rule exists, ensure it isn't overridden by a block rule higher in the rule order."
                });
            }

            // Firmware comes from three hosts: images from fw-download.ubnt.com, the release feed
            // from fw-update.ubnt.com, and the download links in Ubiquiti's release notes from
            // dl.ui.com. Each is needed unless a rule covers its domain as a whole (ubnt.com,
            // ui.com): a rule naming only some of them leaves the rest blocked.
            List<string> AllowedDomainsUnder(string domain) => rules
                .Where(r =>
                    r.Enabled &&
                    r.ActionType.IsAllowAction() &&
                    r.AppliesToSourceNetwork(mgmtNetwork, IpFamily.IPv4) &&
                    r.WebDomains?.Any(d => d.Contains(domain, StringComparison.OrdinalIgnoreCase)) == true &&
                    FirewallGroupHelper.AllowsProtocol(r.Protocol, r.MatchOppositeProtocol, "tcp") &&
                    !IsAllowRuleEclipsedByBlockRule(rules, r, mgmtNetwork, externalZoneId, IpFamily.IPv4))
                .SelectMany(r => r.WebDomains!)
                .Select(d => d.TrimStart('*', '.'))
                .Where(d => d.Contains(domain, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var allowedUbntDomains = AllowedDomainsUnder("ubnt.com");
            var hasUbntAccess = allowedUbntDomains.Any(d => d.Equals("ubnt.com", StringComparison.OrdinalIgnoreCase)) || (
                allowedUbntDomains.Any(d => d.Contains("fw-download.ubnt.com", StringComparison.OrdinalIgnoreCase)) &&
                allowedUbntDomains.Any(d => d.Contains("fw-update.ubnt.com", StringComparison.OrdinalIgnoreCase)));

            var allowedUiDomains = AllowedDomainsUnder("ui.com");
            var hasDlUiAccess = allowedUiDomains.Any(d =>
                d.Equals("ui.com", StringComparison.OrdinalIgnoreCase) || d.Contains("dl.ui.com", StringComparison.OrdinalIgnoreCase));

            var hasFwDownloadAccess = hasUbntAccess && hasDlUiAccess;

            if (!hasFwDownloadAccess)
            {
                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.MgmtMissingFirmwareDownload,
                    Severity = AuditSeverity.Informational,
                    Message = $"Management network '{mgmtNetwork.Name}' may lack firmware download access",
                    CurrentNetwork = mgmtNetwork.Name,
                    CurrentVlan = mgmtNetwork.VlanId,
                    Metadata = new Dictionary<string, object>
                    {
                        { "network", mgmtNetwork.Name },
                        { "vlan", mgmtNetwork.VlanId },
                        { "required_domain", "fw-download.ubnt.com, fw-update.ubnt.com, dl.ui.com" }
                    },
                    RuleId = "FW-MGMT-004",
                    ScoreImpact = 0,
                    RecommendedAction = "Add firewall rule allowing TCP 443 to fw-download.ubnt.com, fw-update.ubnt.com, and dl.ui.com (or ubnt.com and ui.com) for firmware downloads. Without this, devices on this network cannot download firmware updates from Ubiquiti."
                });
            }

            // Check for AFC (Automated Frequency Coordination) traffic rule - needed for 6GHz WiFi
            // Must have: source = management network, destination web domain = qcs.qualcomm.com, TCP allowed
            // Also check if the allow rule is eclipsed by a block rule with lower index
            var afcAllowRule = rules.FirstOrDefault(r =>
                r.Enabled &&
                r.ActionType.IsAllowAction() &&
                r.AppliesToSourceNetwork(mgmtNetwork, IpFamily.IPv4) &&
                r.WebDomains?.Any(d => d.Contains("qcs.qualcomm.com", StringComparison.OrdinalIgnoreCase)) == true &&
                FirewallGroupHelper.AllowsProtocol(r.Protocol, r.MatchOppositeProtocol, "tcp"));

            var hasAfcAccess = afcAllowRule != null && !IsAllowRuleEclipsedByBlockRule(rules, afcAllowRule, mgmtNetwork, externalZoneId, IpFamily.IPv4);

            if (!hasAfcAccess)
            {
                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.MgmtMissingAfcAccess,
                    Severity = AuditSeverity.Informational,
                    Message = $"Management network '{mgmtNetwork.Name}' may lack AFC traffic access",
                    CurrentNetwork = mgmtNetwork.Name,
                    CurrentVlan = mgmtNetwork.VlanId,
                    Metadata = new Dictionary<string, object>
                    {
                        { "network", mgmtNetwork.Name },
                        { "vlan", mgmtNetwork.VlanId },
                        { "required_domains", "afcapi.qcs.qualcomm.com, location.qcs.qualcomm.com, api.qcs.qualcomm.com" }
                    },
                    RuleId = "FW-MGMT-002",
                    ScoreImpact = 0,
                    RecommendedAction = "Add firewall rule allowing AFC traffic for 6GHz WiFi coordination. If rule exists, ensure it isn't overridden by a block rule higher in the rule order."
                });
            }

            // Check for NTP access rule - needed for time sync (required for AFC)
            // NTP uses UDP port 123 - domain filtering doesn't help since NTP talks directly to IP addresses
            // Also check if the allow rule is eclipsed by a block rule with lower index
            var ntpAllowRule = rules.FirstOrDefault(r =>
                r.Enabled &&
                r.ActionType.IsAllowAction() &&
                r.AppliesToSourceNetwork(mgmtNetwork, IpFamily.IPv4) &&
                FirewallGroupHelper.RuleAllowsPortAndProtocol(r, "123", "udp") &&
                TargetsExternalZone(r, externalZoneId));

            var hasNtpAccess = ntpAllowRule != null &&
                !IsNonWebAllowRuleEclipsed(rules, ntpAllowRule, mgmtNetwork, externalZoneId, "123", "udp", IpFamily.IPv4);

            if (!hasNtpAccess)
            {
                issues.Add(new AuditIssue
                {
                    Type = IssueTypes.MgmtMissingNtpAccess,
                    Severity = AuditSeverity.Informational,
                    Message = $"Management network '{mgmtNetwork.Name}' may lack NTP time sync access",
                    CurrentNetwork = mgmtNetwork.Name,
                    CurrentVlan = mgmtNetwork.VlanId,
                    Metadata = new Dictionary<string, object>
                    {
                        { "network", mgmtNetwork.Name },
                        { "vlan", mgmtNetwork.VlanId },
                        { "required_access", "UDP port 123 to External zone" }
                    },
                    RuleId = "FW-MGMT-004",
                    ScoreImpact = 0,
                    RecommendedAction = "Add firewall rule allowing NTP traffic (UDP port 123 to External zone). If rule exists, ensure it isn't overridden by a block rule higher in the rule order."
                });
            }

            if (has5GDevice || cellularDevices?.Count > 0)
            {
                // Unknown placement retains identity for block matching, but only network-wide
                // allows can establish access. Known modems on other networks are excluded.
                var modems = cellularDevices?.Select(d => new
                {
                    Device = d,
                    Network = networks.FirstOrDefault(n =>
                        NetworkUtilities.IsIpInSubnet(d.Ip ?? "", n.Subnet))
                }).Where(d => d.Network == null || d.Network.Id == mgmtNetwork.Id).ToList();

                var has5GModemAccess = modems is { Count: > 0 }
                    ? modems.All(d => Has5GModemAccess(rules, mgmtNetwork,
                        d.Device, externalZoneId, networkKnown: d.Network != null))
                    : cellularDevices is { Count: > 0 } ||
                        Has5GModemAccess(rules, mgmtNetwork, null, externalZoneId);

                if (!has5GModemAccess)
                {
                    issues.Add(new AuditIssue
                    {
                        Type = IssueTypes.MgmtMissing5gAccess,
                        Severity = AuditSeverity.Informational,
                        Message = $"Management network '{mgmtNetwork.Name}' may lack 5G/LTE modem registration access",
                        CurrentNetwork = mgmtNetwork.Name,
                        CurrentVlan = mgmtNetwork.VlanId,
                        Metadata = new Dictionary<string, object>
                        {
                            { "network", mgmtNetwork.Name },
                            { "vlan", mgmtNetwork.VlanId },
                            { "required_domains", string.Join(", ", CarrierRegistrationDomains) }
                        },
                        RuleId = "FW-MGMT-003",
                        ScoreImpact = 0,
                        RecommendedAction = $"Add firewall rule allowing 5G/LTE modem registration traffic ({string.Join(", ", CarrierRegistrationDomains)}). If rule exists, ensure it isn't overridden by a block rule higher in the rule order."
                    });
                }
            }
        }

        return issues;
    }

    /// <summary>
    /// Check if a firewall rule targets a specific MAC address (client) as the source
    /// </summary>
    private static bool IsSourceMacBased(FirewallRule rule)
    {
        return rule.SourceMatchingTarget?.Equals("CLIENT", StringComparison.OrdinalIgnoreCase) == true
            && rule.SourceClientMacs?.Count > 0;
    }

    /// <summary>
    /// Checks if a block rule affects the same source as an allow rule.
    /// Used to determine if a block rule would eclipse an allow rule.
    /// This method examines the allow rule's actual source specification rather than
    /// requiring a network ID to be passed in.
    /// </summary>
    /// <param name="blockRule">The block rule to check</param>
    /// <param name="allowRule">The allow rule whose source we're checking against</param>
    /// <returns>True if the block rule affects the same source as the allow rule</returns>
    private static bool BlockRuleAffectsSameSource(FirewallRule blockRule, FirewallRule allowRule)
    {
        // Rules scoped to different source zones cannot affect each other's sources.
        // An ANY source is ANY within its zone, not global - a broad block in zone A
        // never covers an allow whose source lives in zone B. Zone-based rules always
        // carry a source zone ID; an empty one only occurs on pre-Zone-Based (legacy)
        // sites (unmapped rulesets parse with no zone), where the check must not apply.
        if (!string.IsNullOrEmpty(blockRule.SourceZoneId) &&
            !string.IsNullOrEmpty(allowRule.SourceZoneId) &&
            !string.Equals(blockRule.SourceZoneId, allowRule.SourceZoneId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Block rule with ANY source affects all sources
        if (blockRule.IsAnySource())
            return true;

        // Check based on allow rule's source type
        var allowSourceTarget = allowRule.SourceMatchingTarget?.ToUpperInvariant() ?? "";

        switch (allowSourceTarget)
        {
            case "ANY":
                // Allow rule matches everything - any block rule source is a subset
                return true;

            case "NETWORK":
                // Allow rule targets specific networks - check if block rule covers any of them
                var allowNetworkIds = allowRule.SourceNetworkIds ?? [];
                if (allowNetworkIds.Count == 0) return false;

                if (blockRule.SourceMatchingTarget?.Equals("NETWORK", StringComparison.OrdinalIgnoreCase) == true)
                {
                    var blockNetworkIds = blockRule.SourceNetworkIds ?? [];
                    if (blockRule.SourceMatchOppositeNetworks)
                        return allowNetworkIds.Any(netId => !blockNetworkIds.Contains(netId));
                    return allowNetworkIds.Any(netId => blockNetworkIds.Contains(netId));
                }
                return false;

            case "IP":
                // Allow rule targets specific IPs
                if (blockRule.SourceMatchingTarget?.Equals("IP", StringComparison.OrdinalIgnoreCase) == true)
                {
                    var allowIps = allowRule.SourceIps ?? [];
                    var blockIps = blockRule.SourceIps ?? [];
                    // CIDR-aware overlap check (e.g., block 192.168.0.0/16 covers allow 192.168.1.1)
                    // Bare IPs use IsIpInAnySubnet; CIDRs use AnyCidrCoversSubnet
                    if (blockRule.SourceMatchOppositeIps)
                        return allowIps.Any(ip => !IpOrCidrCoveredByAny(ip, blockIps));
                    return allowIps.Any(ip => IpOrCidrCoveredByAny(ip, blockIps));
                }
                return false;

            case "CLIENT":
                // Allow rule targets specific MACs
                if (blockRule.SourceMatchingTarget?.Equals("CLIENT", StringComparison.OrdinalIgnoreCase) == true)
                {
                    var allowMacs = allowRule.SourceClientMacs ?? [];
                    var blockMacs = blockRule.SourceClientMacs ?? [];
                    return allowMacs.Any(mac =>
                        blockMacs.Contains(mac, StringComparer.OrdinalIgnoreCase));
                }
                return false;

            default:
                // Unknown source type or legacy format - fall back to checking if block uses ANY
                return false;
        }
    }

    private static bool IpOrCidrCoveredByAny(string ipOrCidr, List<string> cidrs)
    {
        if (ipOrCidr.Contains('/'))
            return NetworkUtilities.AnyCidrCoversSubnet(cidrs, ipOrCidr);

        // Bare IP: check if any CIDR covers it, or if there's an exact IP match
        // IsIpInSubnet requires CIDR notation, so bare IPs in the list won't match
        return NetworkUtilities.IsIpInAnySubnet(ipOrCidr, cidrs)
            || cidrs.Any(c => !c.Contains('/') && c == ipOrCidr);
    }

    /// <summary>
    /// Check if a firewall rule allows 5G/LTE modem registration domains
    /// Known carrier domains:
    /// - T-Mobile: trafficmanager.net, t-mobile.com
    /// - Generic: gsma.com (used by multiple carriers)
    /// </summary>
    private static bool Allows5GRegistrationDomains(FirewallRule rule)
    {
        return rule.WebDomains?.Any(d =>
            CarrierRegistrationDomains.Any(domain => d.Contains(domain, StringComparison.OrdinalIgnoreCase))) == true;
    }

    /// <summary>
    /// Check if a firewall rule applies to traffic to a specific destination network.
    /// Handles v2 API format (DestinationNetworkIds + DestinationMatchOppositeNetworks) and legacy format (Destination).
    /// </summary>
    /// <param name="rule">The firewall rule to check</param>
    /// <param name="networkId">The network ID to check against</param>
    /// <returns>True if the rule applies to traffic to the specified network</returns>
    private static bool AppliesToDestinationNetwork(FirewallRule rule, string networkId)
    {
        // v2 API: Check DestinationMatchingTarget first
        if (!string.IsNullOrEmpty(rule.DestinationMatchingTarget))
        {
            if (rule.DestinationMatchingTarget.Equals("ANY", StringComparison.OrdinalIgnoreCase))
            {
                return true; // Matches all networks
            }

            if (rule.DestinationMatchingTarget.Equals("NETWORK", StringComparison.OrdinalIgnoreCase))
            {
                var networkIds = rule.DestinationNetworkIds ?? new List<string>();
                if (rule.DestinationMatchOppositeNetworks)
                {
                    // Match Opposite: rule applies to all networks EXCEPT those listed
                    return !networkIds.Contains(networkId);
                }
                else
                {
                    // Normal: rule applies ONLY to networks listed
                    return networkIds.Contains(networkId);
                }
            }

            // For IP, etc. - doesn't match by network ID
            return false;
        }

        // Backward compatibility: if DestinationMatchingTarget is not set but DestinationNetworkIds is populated,
        // check the network IDs (this handles rules created without explicit DestinationMatchingTarget)
        if (rule.DestinationNetworkIds != null && rule.DestinationNetworkIds.Count > 0)
        {
            if (rule.DestinationMatchOppositeNetworks)
            {
                return !rule.DestinationNetworkIds.Contains(networkId);
            }
            return rule.DestinationNetworkIds.Contains(networkId);
        }

        // Legacy format
        return rule.Destination == networkId;
    }

    /// <summary>
    /// Check if a firewall rule applies to traffic to a specific destination network.
    /// Also checks if IP-based destinations cover the network's subnet.
    /// </summary>
    /// <param name="rule">The firewall rule to check</param>
    /// <param name="network">The network to check against</param>
    /// <param name="family">Address family; IP-based destinations are matched against its subnets</param>
    /// <returns>True if the rule applies to traffic to the specified network</returns>
    private static bool AppliesToDestinationNetwork(FirewallRule rule, NetworkInfo network, IpFamily family)
    {
        // Zone check: if rule has a destination zone and network has a zone, they must match
        if (!string.IsNullOrEmpty(rule.DestinationZoneId) && !string.IsNullOrEmpty(network.FirewallZoneId))
        {
            if (!string.Equals(rule.DestinationZoneId, network.FirewallZoneId, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        // First check network ID
        if (AppliesToDestinationNetwork(rule, network.Id))
            return true;

        // Also check if IP-based destination covers the network's subnets for this family
        var subnets = network.SubnetsFor(family);
        if (subnets.Count > 0 &&
            rule.DestinationMatchingTarget?.Equals("IP", StringComparison.OrdinalIgnoreCase) == true)
        {
            return subnets.All(s => NetworkUtilities.AnyCidrCoversSubnet(rule.DestinationIps, s));
        }

        return false;
    }

    /// <summary>
    /// Check if a firewall rule matches a specific source->destination network pair.
    /// Also checks if IP-based source/destination CIDRs cover the network's subnet.
    /// Zone matching is handled by AppliesToSourceNetwork/AppliesToDestinationNetwork.
    /// </summary>
    private static bool HasNetworkPair(FirewallRule rule, NetworkInfo sourceNetwork, NetworkInfo destNetwork, IpFamily family)
    {
        return rule.AppliesToSourceNetwork(sourceNetwork, family) && AppliesToDestinationNetwork(rule, destNetwork, family);
    }

    /// <summary>
    /// Check if a firewall rule blocks ALL traffic (no port/protocol/domain restrictions).
    /// A rule that only blocks specific ports, protocols, or web domains doesn't provide
    /// full network isolation - traffic on other ports/protocols can still pass.
    /// </summary>
    private static bool BlocksAllTraffic(FirewallRule rule)
    {
        // Must be a block action
        if (!rule.ActionType.IsBlockAction())
            return false;

        // Protocol must be "all" or empty (meaning all protocols)
        if (!string.IsNullOrEmpty(rule.Protocol) &&
            !rule.Protocol.Equals("all", StringComparison.OrdinalIgnoreCase))
            return false;

        // No port restrictions
        if (!string.IsNullOrEmpty(rule.SourcePort) || !string.IsNullOrEmpty(rule.DestinationPort))
            return false;

        // No web domain restrictions (rules targeting specific domains don't block all traffic)
        if (rule.WebDomains != null && rule.WebDomains.Count > 0)
            return false;

        // No app category restrictions
        if (rule.AppCategoryIds != null && rule.AppCategoryIds.Count > 0)
            return false;

        return true;
    }

    /// <summary>
    /// Check if a firewall rule targets the External/WAN zone.
    /// Returns true if the rule's destination zone matches the external zone ID,
    /// or if we don't have an external zone ID to check against.
    /// </summary>
    private static bool TargetsExternalZone(FirewallRule rule, string? externalZoneId)
    {
        // If no external zone ID is provided, we can't validate - assume it targets external
        if (string.IsNullOrEmpty(externalZoneId))
            return true;

        // Check if the rule's destination zone matches the external zone
        return string.Equals(rule.DestinationZoneId, externalZoneId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when a rule's destination covers every External address: ANY, or an IP or network
    /// list it inverts (match opposite). A plain IP list, such as a public block list, does not.
    /// </summary>
    private static bool HasBroadExternalDestination(FirewallRule rule)
    {
        if (rule.IsAnyDestination())
            return true;

        return rule.DestinationMatchingTarget?.ToUpperInvariant() switch
        {
            "IP" => rule.DestinationMatchOppositeIps,
            "NETWORK" => rule.DestinationMatchOppositeNetworks,
            _ => false
        };
    }

    /// <summary>
    /// Checks if a specific allow rule is eclipsed by a block rule with lower index.
    /// A block rule eclipses the allow rule if it:
    /// 1. Has a lower index (higher priority)
    /// 2. Applies to the same source network
    /// 3. Would actually block the same traffic (not just narrower/different traffic)
    /// </summary>
    private bool IsAllowRuleEclipsedByBlockRule(
        List<FirewallRule> rules,
        FirewallRule allowRule,
        NetworkInfo sourceNetwork,
        string? externalZoneId,
        IpFamily family)
    {
        var eclipsingRule = rules.FirstOrDefault(r =>
            r.Enabled &&
            r.ActionType.IsBlockAction() &&
            r.BlocksNewConnections() &&
            r.Index < allowRule.Index &&
            r.AppliesToSourceNetwork(sourceNetwork, family) &&
            // Block rule must affect the same traffic
            WouldBlockSameTraffic(r, allowRule, externalZoneId));

        if (eclipsingRule != null)
        {
            _logger.LogDebug("Allow rule '{AllowRule}' (index {AllowIndex}) eclipsed by block rule '{BlockRule}' (index {BlockIndex}, destTarget={DestTarget})",
                allowRule.Name, allowRule.Index, eclipsingRule.Name, eclipsingRule.Index,
                eclipsingRule.DestinationMatchingTarget);
        }

        return eclipsingRule != null;
    }

    /// <summary>
    /// Checks if a non-WEB allow rule (port/protocol based) is eclipsed by a block rule.
    /// Used for NTP access, etc. where we need to check specific port/protocol.
    /// </summary>
    private bool IsNonWebAllowRuleEclipsed(
        List<FirewallRule> rules,
        FirewallRule allowRule,
        NetworkInfo sourceNetwork,
        string? externalZoneId,
        string port,
        string protocol,
        IpFamily family)
    {
        var eclipsingRule = rules.FirstOrDefault(r =>
            r.Enabled &&
            r.ActionType.IsBlockAction() &&
            r.Index < allowRule.Index &&
            // WEB-based block rules target specific web domains, not arbitrary port/protocol traffic
            !string.Equals(r.DestinationMatchingTarget, "WEB", StringComparison.OrdinalIgnoreCase) &&
            HasBroadExternalDestination(r) &&
            r.AppliesToSourceNetwork(sourceNetwork, family) &&
            TargetsExternalZone(r, externalZoneId) &&
            FirewallGroupHelper.RuleBlocksPortAndProtocol(r, port, protocol));

        if (eclipsingRule != null)
        {
            _logger.LogDebug("Non-WEB allow rule '{AllowRule}' (index {AllowIndex}) eclipsed by block rule '{BlockRule}' (index {BlockIndex}) for port {Port}/{Protocol}",
                allowRule.Name, allowRule.Index, eclipsingRule.Name, eclipsingRule.Index, port, protocol);
        }

        return eclipsingRule != null;
    }

    /// <summary>
    /// Establishes registration HTTPS access for one modem, or network-wide access when
    /// its identity or placement is unknown. Carrier-domain rules and unrestricted egress
    /// are both sufficient, but each must take effect before matching registration blocks.
    /// </summary>
    private static bool Has5GModemAccess(
        List<FirewallRule> rules,
        NetworkInfo mgmtNetwork,
        CellularModemIdentity? modem,
        string? externalZoneId,
        bool networkKnown = true)
    {
        var ip = modem?.Ip;
        var mac = modem?.Mac;
        var ipSource = new FirewallRule
        {
            Id = "modem-ip",
            SourceMatchingTarget = "IP",
            SourceIps = string.IsNullOrEmpty(ip) ? [] : [ip],
            SourceZoneId = networkKnown ? mgmtNetwork.FirewallZoneId : null
        };
        var macSource = new FirewallRule
        {
            Id = "modem-mac",
            SourceMatchingTarget = string.IsNullOrEmpty(mac) ? "ANY" : "CLIENT",
            SourceClientMacs = string.IsNullOrEmpty(mac) ? [] : [mac],
            SourceZoneId = networkKnown ? mgmtNetwork.FirewallZoneId : null
        };

        bool MatchesSource(FirewallRule rule) => rule.SourceMatchingTarget?.ToUpperInvariant() switch
        {
            "IP" or "CLIENT" when !networkKnown && rule.ActionType.IsAllowAction() => false,
            "IP" when modem != null => !string.IsNullOrEmpty(ip) && BlockRuleAffectsSameSource(rule, ipSource),
            "IP" when rule.SourceMatchOppositeIps && rule.ActionType.IsAllowAction() => false,
            // Without a MAC, a device-specific block might affect this modem, but a
            // device-specific allow cannot establish access for it.
            "CLIENT" => (!string.IsNullOrEmpty(mac) || rule.ActionType.IsBlockAction()) &&
                BlockRuleAffectsSameSource(rule, macSource),
            _ => rule.AppliesToSourceNetwork(mgmtNetwork, IpFamily.IPv4)
        };

        return rules.Where(r =>
            r.Enabled &&
            !r.Predefined &&
            r.ActionType.IsAllowAction() &&
            r.MatchesIpFamily(IpFamily.IPv4) &&
            MatchesSource(r) &&
            (string.IsNullOrEmpty(r.DestinationZoneId) || TargetsExternalZone(r, externalZoneId)) &&
            !r.HasUnresolvedDestinationDomainGroup &&
            !r.HasUnresolvedDestinationPortGroup &&
            r.AppIds?.Count is not > 0 &&
            r.AppCategoryIds?.Count is not > 0 &&
            string.IsNullOrEmpty(r.SourcePort) &&
            FirewallGroupHelper.RuleMatchesPortAndProtocol(r, "443", "tcp") &&
            (Allows5GRegistrationDomains(r) ||
                (r.IsAnyDestination() && r.WebDomains?.Count is not > 0 &&
                 r.DestinationIps?.Count is not > 0 && r.DestinationNetworkIds?.Count is not > 0)))
            .Any(allowRule =>
            {
                // Limit eclipse detection to registration traffic, not unrelated DNS/NTP drops.
                var registration = new FirewallRule
                {
                    Id = "modem-registration",
                    WebDomains = allowRule.WebDomains?.Count > 0
                        ? allowRule.WebDomains
                        : CarrierRegistrationDomains.ToList()
                };
                return FirewallRuleEvaluator.Evaluate(rules, r =>
                    MatchesSource(r) &&
                    (r == allowRule ||
                        (r.ActionType.IsBlockAction() &&
                         FirewallGroupHelper.RuleBlocksPortAndProtocol(r, "443", "tcp") &&
                         WouldBlockSameTraffic(r, registration, externalZoneId))),
                    forNewConnections: true, family: IpFamily.IPv4).IsAllowed;
            });
    }

    /// <summary>
    /// Determines if a block rule would actually block the traffic allowed by an allow rule.
    /// A narrow block rule (specific domains, IPs, ports) doesn't eclipse a broader allow rule
    /// targeting different destinations.
    /// </summary>
    private static bool WouldBlockSameTraffic(FirewallRule blockRule, FirewallRule allowRule, string? externalZoneId)
    {
        // If the allow rule targets specific web domains (like ui.com),
        // only block rules that affect HTTPS traffic to those domains would eclipse it
        if (allowRule.WebDomains?.Any() == true)
        {
            // Block rule with WEB destination only eclipses if it blocks the same domains
            if (string.Equals(blockRule.DestinationMatchingTarget, "WEB", StringComparison.OrdinalIgnoreCase))
            {
                // If block rule has no specific domains, it's a broad block
                if (blockRule.WebDomains == null || !blockRule.WebDomains.Any())
                    return true;

                // Check if any blocked domain overlaps with allowed domains
                return allowRule.WebDomains.Any(allowDomain =>
                    blockRule.WebDomains.Any(blockDomain =>
                        allowDomain.Contains(blockDomain, StringComparison.OrdinalIgnoreCase) ||
                        blockDomain.Contains(allowDomain, StringComparison.OrdinalIgnoreCase)));
            }

            // A block limited to listed IPs or networks (a block list) does not cover the allowed domains
            if (!HasBroadExternalDestination(blockRule))
                return false;

            // Web traffic uses TCP 443 - if block rule doesn't block that, it doesn't eclipse
            if (!FirewallGroupHelper.RuleBlocksPortAndProtocol(blockRule, "443", "tcp"))
                return false;

            // Block rule blocks HTTPS - but only eclipses if it targets External zone
            // A rule with destTarget=ANY but destZone=Internal doesn't block external web traffic
            return TargetsExternalZone(blockRule, externalZoneId);
        }

        // For non-WEB allow rules, a block rule eclipses only if it covers ALL
        // traffic the allow rule permits across three dimensions:
        //   1. Destination: must be at least as broad (destTarget=ANY + external/no zone)
        //   2. Protocol: must cover the allow rule's protocol
        //   3. Ports: must have no port restriction (specific ports may not fully cover)

        // 1. Destination must be broad (ANY) - specific IPs/networks/domains don't eclipse
        if (!string.Equals(blockRule.DestinationMatchingTarget, "ANY", StringComparison.OrdinalIgnoreCase))
            return false;

        // Destination zone must match external zone (or have no zone = applies everywhere)
        if (!string.IsNullOrEmpty(blockRule.DestinationZoneId) &&
            !TargetsExternalZone(blockRule, externalZoneId))
            return false;

        // 2. Protocol must cover all protocols the allow rule permits
        if (!BlockRuleCoversAllowProtocols(blockRule, allowRule))
            return false;

        // 3. Block must have no port restriction - specific ports may not fully cover
        if (!string.IsNullOrEmpty(blockRule.DestinationPort) || !string.IsNullOrEmpty(blockRule.SourcePort))
            return false;

        return true;
    }

    /// <summary>
    /// Checks if a block rule's protocol covers all protocols an allow rule permits.
    /// Uses FirewallGroupHelper.BlocksProtocol to account for match_opposite_protocol.
    /// </summary>
    private static bool BlockRuleCoversAllowProtocols(FirewallRule blockRule, FirewallRule allowRule)
    {
        var allowProtocol = allowRule.Protocol?.ToLowerInvariant() ?? "all";

        // Determine which protocols the allow rule permits
        var protocolsToCheck = allowProtocol switch
        {
            "all" => new[] { "tcp", "udp" },
            "tcp_udp" => new[] { "tcp", "udp" },
            _ => new[] { allowProtocol }
        };

        // Block rule must block ALL of them
        return protocolsToCheck.All(p =>
            FirewallGroupHelper.BlocksProtocol(blockRule.Protocol, blockRule.MatchOppositeProtocol, p));
    }

    /// <summary>
    /// Check if a firewall rule explicitly targets the External/WAN zone.
    /// Returns true only if we have an external zone ID AND the rule targets it.
    /// Returns false if no external zone ID is provided (conservative - don't skip the rule).
    /// </summary>
    private static bool IsExternalZoneRule(FirewallRule rule, string? externalZoneId)
    {
        // If no external zone ID is provided, we can't determine - return false (don't skip)
        if (string.IsNullOrEmpty(externalZoneId))
            return false;

        // Check if the rule's destination zone matches the external zone
        return string.Equals(rule.DestinationZoneId, externalZoneId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Determines if a network has effective internet access.
    /// Returns false if internet is blocked via either:
    /// 1. internet_access_enabled is false in network config, OR
    /// 2. A firewall rule blocks all traffic from this network to the External zone
    /// </summary>
    private bool HasEffectiveInternetAccess(
        NetworkInfo network,
        List<FirewallRule> firewallRules,
        string? externalZoneId,
        IpFamily family)
    {
        // If internet access is disabled in network config, it's blocked
        if (!network.InternetAccessEnabled)
        {
            _logger.LogDebug("Network '{Name}' has internet_access_enabled=false", network.Name);
            return false;
        }

        // If no External zone detected, use the config setting
        if (string.IsNullOrEmpty(externalZoneId))
        {
            return network.InternetAccessEnabled;
        }

        // Check if there's a firewall rule that blocks internet access for this network
        if (IsInternetBlockedViaFirewall(network, firewallRules, externalZoneId, family))
        {
            _logger.LogDebug("Network '{Name}' has internet blocked via firewall rule", network.Name);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Check if a network has internet access blocked via a firewall rule.
    /// Uses FirewallRuleEvaluator to account for rule ordering - an allow rule with
    /// lower index could eclipse a block rule, meaning internet is not actually blocked.
    /// </summary>
    internal bool IsInternetBlockedViaFirewall(
        NetworkInfo network,
        List<FirewallRule> firewallRules,
        string externalZoneId,
        IpFamily family = IpFamily.IPv4)
    {
        var evalResult = EvaluateInternetTraffic(network, firewallRules, externalZoneId, family);

        if (evalResult.IsBlocked)
        {
            _logger.LogDebug(
                "Network '{NetworkName}' has internet blocked by rule '{RuleName}' " +
                "(index={Index}, sourceMatch={SourceMatchType}, sourceZone={SourceZone}, networkZone={NetworkZone})",
                network.Name, evalResult.EffectiveRule!.Name, evalResult.EffectiveRule.Index,
                evalResult.EffectiveRule.SourceMatchingTarget, evalResult.EffectiveRule.SourceZoneId,
                network.FirewallZoneId);
            return true;
        }

        if (evalResult.BlockRuleEclipsed)
        {
            _logger.LogDebug(
                "Network '{NetworkName}' has block rule '{BlockRule}' eclipsed by allow rule '{AllowRule}'",
                network.Name, evalResult.EclipsedBlockRule?.Name, evalResult.EffectiveRule?.Name);
        }

        return false;
    }

    /// <summary>
    /// Whether UniFi prevents a network from reaching the Internet. This is true when its
    /// Internet Access setting is off, or when the effective broad External-zone policy blocks it.
    /// Consumers that reason about a specific service should use this only as a complete
    /// Internet deny, not as evidence of inter-VLAN isolation.
    /// </summary>
    internal static bool IsInternetBlocked(
        NetworkInfo network,
        List<FirewallRule>? firewallRules,
        string? externalZoneId,
        IpFamily family = IpFamily.IPv4)
    {
        if (!network.InternetAccessEnabled)
            return true;
        if (firewallRules == null || firewallRules.Count == 0 || string.IsNullOrEmpty(externalZoneId))
            return false;
        return EvaluateInternetTraffic(network, firewallRules, externalZoneId, family).IsBlocked;
    }

    /// <summary>
    /// Whether a particular new connection to the External zone is blocked. This honors the
    /// network's Internet Access setting and the first matching External-zone policy, including
    /// a narrower allow that appears before a broad deny.
    /// </summary>
    internal static bool IsInternetTrafficBlocked(
        NetworkInfo network,
        List<FirewallRule>? firewallRules,
        string? externalZoneId,
        string destinationPort,
        string protocol,
        IpFamily family = IpFamily.IPv4)
    {
        if (!network.InternetAccessEnabled)
            return true;
        if (firewallRules == null || firewallRules.Count == 0 || string.IsNullOrEmpty(externalZoneId))
            return false;
        return EvaluateInternetTraffic(network, firewallRules, externalZoneId, family, destinationPort, protocol).IsBlocked;
    }

    private static FirewallRuleEvaluator.EvaluationResult EvaluateInternetTraffic(
        NetworkInfo network,
        List<FirewallRule> firewallRules,
        string externalZoneId,
        IpFamily family,
        string? destinationPort = null,
        string? protocol = null) =>
        FirewallRuleEvaluator.Evaluate(firewallRules, rule =>
            MatchesInternetTrafficPattern(rule, network, externalZoneId, family, destinationPort, protocol), family: family);

    /// <summary>
    /// Check if a rule matches the pattern for blocking internet access from a specific network.
    /// </summary>
    private static bool MatchesInternetTrafficPattern(
        FirewallRule rule,
        NetworkInfo network,
        string externalZoneId,
        IpFamily family,
        string? destinationPort = null,
        string? protocol = null)
    {
        // A block on one cellular WAN leaves the others open.
        if (rule.IsSingleWanBlock)
            return false;

        // Source must match this network (by network ID, IP/CIDR, or ANY)
        if (!rule.AppliesToSourceNetwork(network, family))
            return false;

        // Destination zone must be the External zone
        if (!string.Equals(rule.DestinationZoneId, externalZoneId, StringComparison.OrdinalIgnoreCase))
            return false;

        // Destination must target ANY (all destinations in the zone)
        if (!string.Equals(rule.DestinationMatchingTarget, "ANY", StringComparison.OrdinalIgnoreCase))
            return false;

        if (destinationPort != null && protocol != null)
        {
            if (!string.IsNullOrEmpty(rule.SourcePort)) return false;
            // Ports unknown: a block cannot be credited, but an allow may open this port, so it counts as matching.
            if (rule.HasUnresolvedDestinationPortGroup)
                return rule.ActionType.IsAllowAction() && FirewallGroupHelper.BlocksProtocol(rule.Protocol, rule.MatchOppositeProtocol, protocol);
            return FirewallGroupHelper.RuleMatchesPortAndProtocol(rule, destinationPort, protocol);
        }

        // A general Internet deny must affect every protocol and destination port.
        return string.Equals(rule.Protocol, "all", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(rule.DestinationPort) && string.IsNullOrEmpty(rule.SourcePort);
    }

    /// <summary>
    /// Determines a description for firewall exception patterns based on the deny rule being excepted.
    /// Uses the allow rule's destination for purpose lookup since it's more specific.
    /// </summary>
    private static string GetExceptionPatternDescription(FirewallRule denyRule, FirewallRule allowRule, string? externalZoneId, List<NetworkInfo>? networks)
    {
        var destTarget = denyRule.DestinationMatchingTarget?.ToUpperInvariant();
        var srcTarget = denyRule.SourceMatchingTarget?.ToUpperInvariant();

        // Check for external/internet blocking rules - must target the external zone specifically
        // If the destination zone is external, it's an external access exception regardless of
        // whether the destination is ANY, specific IPs, or domains
        if (!string.IsNullOrEmpty(externalZoneId) &&
            string.Equals(denyRule.DestinationZoneId, externalZoneId, StringComparison.OrdinalIgnoreCase))
        {
            return "External Access";
        }

        // Check for inter-VLAN isolation rules (blocking network-to-network or any-to-network)
        // Use "Source -> Destination" format for clear direction indication
        if (destTarget == "NETWORK" || srcTarget == "NETWORK")
        {
            return GetSourceToDestinationDescription(allowRule, networks);
        }

        // Default for other patterns (including Gateway zone blocks)
        return "";
    }

    /// <summary>
    /// Gets a "Source -> Destination" description for a firewall rule.
    /// Returns format like "Main Network -> Management" for grouping and display.
    /// </summary>
    private static string GetSourceToDestinationDescription(FirewallRule rule, List<NetworkInfo>? networks)
    {
        if (networks == null || networks.Count == 0)
            return "";

        var sourceName = GetNetworkPurposeFromRule(rule, networks, isSource: true);
        var destName = GetNetworkPurposeFromRule(rule, networks, isSource: false);

        // If we have both, format as "Source -> Dest"
        if (!string.IsNullOrEmpty(sourceName) && !string.IsNullOrEmpty(destName))
            return $"{sourceName} -> {destName}";

        // If we only have source
        if (!string.IsNullOrEmpty(sourceName))
            return $"{sourceName} ->";

        // If we only have destination, use "Device(s)" for unknown source
        if (!string.IsNullOrEmpty(destName))
            return $"Device(s) -> {destName}";

        return "";
    }

    /// <summary>
    /// Gets the network purpose(s) from a rule's source or destination.
    /// Returns purpose names like "IoT", "Security", "Management" for grouping.
    /// </summary>
    private static string? GetNetworkPurposeFromRule(FirewallRule rule, List<NetworkInfo> networks, bool isSource)
    {
        var target = isSource ? rule.SourceMatchingTarget : rule.DestinationMatchingTarget;
        var networkIds = isSource ? rule.SourceNetworkIds : rule.DestinationNetworkIds;
        var ips = isSource ? rule.SourceIps : rule.DestinationIps;

        // Check for ANY - represents all networks
        if (string.Equals(target, "ANY", StringComparison.OrdinalIgnoreCase))
            return null; // Don't include "Any" in the description

        var purposes = new HashSet<NetworkPurpose>();

        // Check for NETWORK target with network IDs
        if (string.Equals(target, "NETWORK", StringComparison.OrdinalIgnoreCase) &&
            networkIds != null && networkIds.Count > 0)
        {
            foreach (var networkId in networkIds)
            {
                var network = networks.FirstOrDefault(n =>
                    string.Equals(n.Id, networkId, StringComparison.OrdinalIgnoreCase));
                if (network != null)
                    purposes.Add(network.Purpose);
            }
        }

        // Check for IP target - find which network the IP belongs to
        if (string.Equals(target, "IP", StringComparison.OrdinalIgnoreCase) &&
            ips != null && ips.Count > 0)
        {
            foreach (var ipEntry in ips)
            {
                var ip = ipEntry.Contains('-') ? ipEntry.Split('-')[0] : ipEntry;
                if (ip.Contains('/'))
                    ip = ip.Split('/')[0];

                foreach (var network in networks)
                {
                    if (!string.IsNullOrEmpty(network.Subnet) &&
                        FirewallRuleOverlapDetector.IpMatchesCidr(ip, network.Subnet))
                    {
                        purposes.Add(network.Purpose);
                        break;
                    }
                }
            }
        }

        if (purposes.Count == 0)
            return null;

        // Convert purposes to display names, sorted for consistency
        var purposeNames = purposes
            .OrderBy(p => p)
            .Select(p => p switch
            {
                NetworkPurpose.IoT => "IoT",
                NetworkPurpose.Security => "Security",
                NetworkPurpose.Management => "Management",
                NetworkPurpose.Home => "Home",
                NetworkPurpose.Corporate => "Corporate",
                NetworkPurpose.Guest => "Guest",
                NetworkPurpose.Server => "Server",
                _ => p.ToString()
            })
            .ToList();

        return purposeNames.Count == 1 ? purposeNames[0] : string.Join(", ", purposeNames);
    }

    /// <summary>
    /// Gets a suffix describing the destination network purpose for grouping.
    /// Returns empty string if purpose can't be determined or there are multiple different purposes.
    /// </summary>
    private static string GetDestinationNetworkPurposeSuffix(FirewallRule rule, List<NetworkInfo>? networks)
    {
        if (networks == null || networks.Count == 0)
            return "";

        var purposes = new HashSet<NetworkPurpose>();

        // First try: Check DestinationNetworkIds
        var destNetworkIds = rule.DestinationNetworkIds;
        if (destNetworkIds != null && destNetworkIds.Count > 0)
        {
            foreach (var networkId in destNetworkIds)
            {
                var network = networks.FirstOrDefault(n =>
                    string.Equals(n.Id, networkId, StringComparison.OrdinalIgnoreCase));
                if (network != null)
                {
                    purposes.Add(network.Purpose);
                }
            }
        }
        // Second try: Check DestinationIps - find which network's subnet they belong to
        else if (rule.DestinationIps != null && rule.DestinationIps.Count > 0)
        {
            foreach (var destIp in rule.DestinationIps)
            {
                // Skip IP ranges for now, just check single IPs
                var ip = destIp.Contains('-') ? destIp.Split('-')[0] : destIp;
                // Skip CIDR notation, just check single IPs
                if (ip.Contains('/'))
                    ip = ip.Split('/')[0];

                // Find which network this IP belongs to
                foreach (var network in networks)
                {
                    if (!string.IsNullOrEmpty(network.Subnet) &&
                        FirewallRuleOverlapDetector.IpMatchesCidr(ip, network.Subnet))
                    {
                        purposes.Add(network.Purpose);
                        break; // Found the network for this IP
                    }
                }
            }
        }

        // If all destinations have the same purpose, include it in the description
        if (purposes.Count == 1)
        {
            var purpose = purposes.First();
            return purpose switch
            {
                NetworkPurpose.IoT => " (IoT)",
                NetworkPurpose.Security => " (Security)",
                NetworkPurpose.Management => " (Management)",
                NetworkPurpose.Guest => " (Guest)",
                NetworkPurpose.Corporate => " (Corporate)",
                NetworkPurpose.Home => " (Home)",
                NetworkPurpose.Server => " (Server)",
                _ => ""
            };
        }

        // Multiple different purposes or unknown - no suffix
        return "";
    }

    /// <summary>True when the rule matches only ICMP or only ICMPv6 (not inverted).</summary>
    private static bool IsIcmpOnly(FirewallRule rule) =>
        !rule.MatchOppositeProtocol &&
        (string.Equals(rule.Protocol, "icmp", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(rule.Protocol, "icmpv6", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True when a rule's only port match is a source port: no destination port, and the source
    /// port not inverted.
    /// </summary>
    private static bool IsSourcePortOnly(FirewallRule rule) =>
        !string.IsNullOrEmpty(rule.SourcePort) &&
        !rule.SourceMatchOppositePorts &&
        string.IsNullOrEmpty(rule.DestinationPort);

    private static string SourcePortOnlySubvertMessage(FirewallRule allow, FirewallRule deny) =>
        $"Allow rule '{allow.Name}' lets traffic from source port {allow.SourcePort} past deny rule '{deny.Name}', " +
        (IsAllProtocols(allow) ? "on any port and protocol" : "on any port");

    /// <summary>
    /// Message, recommendation, and score for an allow that subverts a deny: total, partial (naming
    /// the slice of traffic taken), or the generic text when the slice cannot be described. A partial
    /// slice of a few destination ports reads as a deliberate exception and scores 0.
    /// </summary>
    private static (string Message, string Recommendation, int ScoreImpact) SubvertText(
        FirewallRule allow, FirewallRule deny, List<NetworkInfo>? networks, Dictionary<string, object> metadata)
    {
        // The message is the dismissal identity; keep the pre-slice text there so Acknowledge survives rewording.
        var legacyMessage = $"Allow rule '{allow.Name}' may subvert deny rule '{deny.Name}'";
        metadata["dismissal_scope"] = legacyMessage;

        var description = FirewallSubversionDescriber.Describe(allow, deny, networks);
        metadata["subversion"] = description.Extent.ToString().ToLowerInvariant();

        switch (description.Extent)
        {
            case SubversionExtent.Total:
                return ($"Allow rule '{allow.Name}' matches all traffic deny rule '{deny.Name}' blocks, so the deny rule never matches",
                        "Move the deny rule above the allow rule, or narrow the allow rule to the traffic it is meant for.", 5);
            case SubversionExtent.Partial:
                metadata["slice"] = description.Slice!;
                return ($"Allow rule '{allow.Name}' takes {description.Slice} out of deny rule '{deny.Name}'",
                        "The deny rule still blocks everything else. If it should block this traffic too, move it above the allow rule.",
                        description.FewPorts ? 0 : 5);
            default:
                return (legacyMessage, "Review rule order - the deny rule may never match due to the earlier allow rule.", 5);
        }
    }

    private static string SourcePortOnlySubvertRecommendation(FirewallRule allow) =>
        "A source port is chosen by the sender, so any device can use it to reach what the deny blocks. " +
        (allow.SourcePort == "5353"
            ? "Set the allow's protocol and destination port (for mDNS replies: UDP, destination port 5353)."
            : "Set the allow's protocol and destination port to the traffic it is meant for.");

    /// <summary>True when the rule matches every protocol.</summary>
    private static bool IsAllProtocols(FirewallRule rule) =>
        !rule.MatchOppositeProtocol &&
        (string.IsNullOrEmpty(rule.Protocol) || string.Equals(rule.Protocol, "all", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Check if an allow rule is for a known management service (UniFi, AFC, NTP, 5G).
    /// These exceptions are already covered by MGMT_MISSING_* audit rules and don't need
    /// to be reported as generic firewall exceptions.
    /// </summary>
    private static bool IsKnownManagementServiceException(FirewallRule allowRule)
    {
        // Check web domains for known management service domains
        if (allowRule.WebDomains != null)
        {
            foreach (var domain in allowRule.WebDomains)
            {
                // UniFi cloud management
                if (domain.Contains("ui.com", StringComparison.OrdinalIgnoreCase))
                    return true;

                // AFC (Automated Frequency Coordination) for 6GHz WiFi
                if (domain.Contains("qcs.qualcomm.com", StringComparison.OrdinalIgnoreCase))
                    return true;

                // NTP time sync (domain-based)
                if (domain.Contains("ntp.org", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            // 5G/LTE modem registration (use helper for consistency)
            if (Allows5GRegistrationDomains(allowRule))
                return true;
        }

        // NTP port-based rule (UDP 123)
        if (FirewallGroupHelper.RuleAllowsPortAndProtocol(allowRule, "123", "udp"))
            return true;

        return false;
    }
}
