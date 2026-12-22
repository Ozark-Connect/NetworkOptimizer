using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services.ChangeControl;

/// <summary>
/// Fix it for me for Firewall: Modem Management Exposed: one Block policy per source zone for the device's address and
/// open ports, above whatever lets the traffic through, and an Allow ahead of it for each host that monitors the
/// device from a blocked network. Who reaches the device is the Security Audit's own answer
/// (<see cref="ModemAccessAnalyzer.Exposures"/>), so the fix and the finding never disagree.
/// </summary>
[VendorSpecific("UniFi", "v2 firewall policy shape")]
public static class ModemAccessFix
{
    /// <summary>The finding this fixes.</summary>
    public const string Type = Audit.IssueTypes.ModemManagementExposed;

    /// <summary>The finding's title, which names the plan.</summary>
    public const string Title = "Firewall: Modem Management Exposed";

    /// <summary>What the site monitors and from where, as the audit reads it.</summary>
    public sealed record Equipment(IReadOnlyList<ModemManagementAddress> Modems, IReadOnlyList<ModemManagementAddress> UniFiModems,
        IReadOnlyList<ManagementHost> Hosts, Dictionary<string, string>? PurposeOverrides = null,
        IReadOnlyList<UniFiFirewallGroup>? LiveGroups = null);

    /// <summary>The desired config and what Review Plan should say about it.</summary>
    public sealed record Result(ConfigState Desired, List<string> Notes);

    /// <summary>The fix for one device address, or null when no untrusted network reaches it.</summary>
    public static Result? Build(ConfigState live, string? address, Equipment equipment)
    {
        var external = live.Get("firewall_zone").FirstOrDefault(z => z["zone_key"]?.ToString() == "external") is { } e ? ConfigState.IdOf(e) : null;
        if (address == null || external == null) return null;
        var parsed = ZonePaths.Parse(live, live.Get("firewall_policy"), equipment.LiveGroups);
        var exposure = Exposures(live, parsed.Keys.ToList(), external, equipment).FirstOrDefault(x => x.Address == address);
        if (exposure == null) return null;

        var desired = live.Clone();
        var policies = desired.Collections["firewall_policy"] = live.Get("firewall_policy").Select(p => (JsonObject)p.DeepClone()).ToList();
        var device = exposure.Names.Count > 0 ? string.Join(", ", exposure.Names) : address;
        var zones = exposure.Open.GroupBy(o => o.Network.FirewallZoneId!, StringComparer.OrdinalIgnoreCase).ToList();
        var zoneNames = live.NamesById();
        var notes = new List<string>();
        // Without the client list a client policy may always overlap, which is the side to err on for a note.
        var overlap = new FirewallRuleCoverage(ZonePaths.Networks(live), null, new Dictionary<string, KnownClient>());
        foreach (var zone in zones)
        {
            var suffix = zones.Count > 1 ? $" ({zoneNames.GetValueOrDefault(zone.Key, "zone")})" : "";
            var networks = zone.Select(o => o.Network).DistinctBy(n => n.Id).ToList();
            var ports = zone.Select(o => o.Port).Distinct().Order().ToList();
            var portText = string.Join(",", ports);
            // A new policy with no index goes last of the operator's own, which is above every predefined one. Only the
            // operator's own Allow needs the block placed ahead of it.
            var opener = zone.Select(o => o.AllowedBy).Where(r => !r.Predefined).MinBy(r => r.Index);
            var ahead = parsed.Keys.Where(r => !r.Predefined && Is(r.SourceZoneId, zone.Key) && Is(r.DestinationZoneId, external)
                && (opener == null || r.Index < opener.Index)).ToList();

            var added = new List<JsonObject>();
            foreach (var host in equipment.Hosts)
            {
                if (networks.FirstOrDefault(n => NetworkUtilities.IsIpInSubnet(host.Ip, n.Subnet)) is not { } home) continue;
                if (ports.All(port => LetsHostThrough(ahead, home.Id, host.Ip, address, port))) continue;
                added.Add(Policy($"fix-modem-allow-{zone.Key}-{host.Ip}", $"Allow {host.Name} to {device}", "ALLOW", zone.Key, external, address, portText,
                    new JsonObject { ["matching_target"] = "IP", ["matching_target_type"] = "SPECIFIC", ["ips"] = new JsonArray(host.Ip), ["match_opposite_ips"] = false }));
                notes.Add($"{host.Name} ({host.Ip}): keeps its access to {device}, so monitoring goes on.");
            }
            var block = Policy($"fix-modem-block-{zone.Key}", $"Block Access to {device}{suffix}", "BLOCK", zone.Key, external, address, portText,
                new JsonObject
                {
                    ["matching_target"] = "NETWORK", ["network_ids"] = new JsonArray(networks.Select(n => (JsonNode?)n.Id).ToArray()), ["match_opposite_networks"] = false,
                });
            added.Add(block);

            if (opener == null)
            {
                policies.AddRange(added);
                continue;
            }
            // The same index, listed first, is the spot right above it. A long: the plan does not read an int here.
            foreach (var policy in added) policy["index"] = (long)opener.Index;
            policies.InsertRange(policies.FindIndex(p => ConfigState.IdOf(p) == opener.Id), added);
            var rule = ZonePaths.Parse(live, [block]).Keys.Single();
            foreach (var exception in parsed.Keys.Where(r => !r.Predefined && r.Enabled && r.ActionType.IsAllowAction() && r.Index > opener.Index
                         && Is(r.SourceZoneId, zone.Key) && Is(r.DestinationZoneId, external) && Is(r.DestinationMatchingTarget, "IP")
                         && r.MatchesDestinationHost(null, address) == true && networks.All(n => !r.AppliesToSourceNetwork(n, IpFamily.IPv4))
                         && overlap.MayOverlap(rule, r)))
                notes.Add($"{exception.Name}: sits below the new Block policy, which now decides its traffic to {device}. Move it above to keep that access.");
        }
        return new Result(desired, notes);
    }

    /// <summary>The audit's answer for this config, its purpose overrides applied.</summary>
    internal static List<ModemAccessAnalyzer.Exposure> Exposures(ConfigState state, IReadOnlyList<FirewallRule> rules, string external, Equipment equipment)
    {
        var networks = ZonePaths.Networks(state).Where(n => !string.IsNullOrEmpty(n.FirewallZoneId) && !Is(n.FirewallZoneId, external)).ToList();
        new VlanAnalyzer(NullLogger<VlanAnalyzer>.Instance).ApplyPurposeOverrides(networks, equipment.PurposeOverrides);
        return ModemAccessAnalyzer.Exposures(new ModemAccessAnalyzer.Inputs
        {
            Rules = rules, Networks = networks, ExternalZoneId = external, Modems = equipment.Modems, UniFiModems = equipment.UniFiModems, ManagementHosts = equipment.Hosts,
        });
    }

    /// <summary>Whether a policy above the block already allows the host. A client policy cannot be told without its MAC, so it does not count.</summary>
    private static bool LetsHostThrough(List<FirewallRule> ahead, string networkId, string host, string address, int port) =>
        FirewallRuleEvaluator.DecideFlow(ahead, r =>
        {
            if (!r.IsAlwaysOn || !string.IsNullOrEmpty(r.SourcePort) || r.IpSecMatch != null || r.HasUnresolvedDestinationPortGroup) return null;
            if (r.MatchesDestinationHost(null, address) == false || !FirewallGroupHelper.RuleMatchesPortAndProtocol(r, port.ToString(), "tcp")) return false;
            return r.MatchesSourceHost(networkId, host, null) is not { } source ? null : !source ? false : r.MatchesDestinationHost(null, address);
        }, IpFamily.IPv4) is { Undecided: null, Rule: { } rule } && rule.ActionType.IsAllowAction();

    private static JsonObject Policy(string id, string name, string action, string sourceZone, string external, string address, string ports, JsonObject source)
    {
        source["zone_id"] = sourceZone;
        source["port_matching_type"] = "ANY";
        source["match_opposite_ports"] = false;
        return new JsonObject
        {
            ["_id"] = id, ["name"] = name, ["description"] = "Fix it for me", ["enabled"] = true, ["action"] = action, ["ip_version"] = "IPV4",
            ["protocol"] = "tcp", ["connection_state_type"] = "ALL", ["connection_states"] = new JsonArray(), ["create_allow_respond"] = false,
            ["logging"] = false, ["match_ip_sec"] = false, ["match_opposite_protocol"] = false, ["icmp_typename"] = "ANY", ["icmp_v6_typename"] = "ANY",
            ["predefined"] = false, ["schedule"] = new JsonObject { ["mode"] = "ALWAYS" },
            ["source"] = source,
            ["destination"] = new JsonObject
            {
                ["zone_id"] = external, ["matching_target"] = "IP", ["matching_target_type"] = "SPECIFIC", ["ips"] = new JsonArray(address),
                ["match_opposite_ips"] = false, ["port_matching_type"] = "SPECIFIC", ["port"] = ports, ["match_opposite_ports"] = false,
            },
        };
    }

    private static bool Is(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
