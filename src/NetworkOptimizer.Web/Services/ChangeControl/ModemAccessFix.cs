using System.Text.Json;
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
/// Fix it for me for Firewall: Modem Management Exposed: one Block policy per source zone for all traffic to the
/// device's address, above whatever lets it through (a single device's own Allow included), and an Allow ahead of it for
/// each host that monitors the device from a blocked network. Policies this fix made before are widened, not repeated.
/// Who reaches the device is the Security Audit's own answer (<see cref="ModemAccessAnalyzer.Exposures"/>), so the fix and the finding never disagree.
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
        IReadOnlyList<UniFiFirewallGroup>? LiveGroups = null, IReadOnlyDictionary<string, KnownClient>? Clients = null,
        JsonElement Devices = default);

    /// <summary>The desired config and what Review Plan should say about it.</summary>
    public sealed record Result(ConfigState Desired, List<string> Notes);

    /// <summary>
    /// The monitored modems with what the audit may have raised the address for by dialing it: a device monitoring does not
    /// know, or a port only that device opens. The block covers every port either way.
    /// </summary>
    public static List<ModemManagementAddress> WithAudited(IReadOnlyList<ModemManagementAddress> monitored, string? address)
    {
        if (address == null) return [.. monitored];
        var found = monitored.All(m => m.Address != address);
        return [.. monitored, .. ModemDiscovery.ExtraPorts.Select(port => new ModemManagementAddress(address, null, port, found))];
    }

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
        var reaching = exposure.Open.Select(o => (o.Network, o.AllowedBy)).Concat(exposure.DeviceOpen.Select(d => (d.Network, d.AllowedBy)));
        var zones = reaching.GroupBy(o => o.Network.FirewallZoneId!, StringComparer.OrdinalIgnoreCase).ToList();
        var zoneNames = live.NamesById();
        var notes = new List<string>();
        // Without the client list a client policy may always overlap, which is the side to err on for a note.
        var overlap = new FirewallRuleCoverage(ZonePaths.Networks(live), null, new Dictionary<string, KnownClient>());
        foreach (var zone in zones)
        {
            var suffix = zones.Count > 1 ? $" ({zoneNames.GetValueOrDefault(zone.Key, "zone")})" : "";
            var networks = zone.Select(o => o.Network).DistinctBy(n => n.Id).ToList();
            var custom = parsed.Keys.Where(r => !r.Predefined && Is(r.SourceZoneId, zone.Key) && Is(r.DestinationZoneId, external)).ToList();
            var earlier = parsed.Where(p => custom.Contains(p.Key) && IsOwn(p.Value, "BLOCK", address)).Select(p => p.Key).MinBy(r => r.Index);
            // A new policy with no index goes last of the operator's own, which is above every predefined one. Only the
            // operator's own Allow, or this fix's earlier block, needs the policies placed ahead of it.
            var opener = zone.Select(o => o.AllowedBy).Where(r => !r.Predefined).Append(earlier).OfType<FirewallRule>().MinBy(r => r.Index);
            var ahead = custom.Where(r => opener == null || r.Index < opener.Index).ToList();

            var added = new List<JsonObject>();
            foreach (var host in equipment.Hosts)
            {
                if (networks.FirstOrDefault(n => NetworkUtilities.IsIpInSubnet(host.Ip, n.Subnet)) is not { } home) continue;
                if (LetsHostThrough(ahead, home.Id, host.Ip, address)) continue;
                var own = parsed.FirstOrDefault(p => custom.Contains(p.Key) && IsOwn(p.Value, "ALLOW", address)
                    && Is(p.Key.SourceMatchingTarget, "IP") && p.Key.SourceIps is [var ip] && ip == host.Ip).Value;
                added.Add(own != null ? Widened(own) : Policy($"fix-modem-allow-{zone.Key}-{host.Ip}", $"Allow {host.Name} to {device}", "ALLOW",
                    zone.Key, external, address,
                    new JsonObject { ["matching_target"] = "IP", ["matching_target_type"] = "SPECIFIC", ["ips"] = new JsonArray(host.Ip), ["match_opposite_ips"] = false }));
                notes.Add($"{host.Name} ({host.Ip}): keeps its access to {device}, so monitoring goes on.");
            }
            var ids = networks.Select(n => n.Id).Union(earlier?.SourceNetworkIds ?? []).ToList();
            var block = earlier != null ? Widened(parsed[earlier]) : Policy($"fix-modem-block-{zone.Key}", $"Block Access to {device}{suffix}", "BLOCK",
                zone.Key, external, address,
                new JsonObject { ["matching_target"] = "NETWORK", ["match_opposite_networks"] = false });
            block["source"]!["network_ids"] = new JsonArray(ids.Select(id => (JsonNode?)id).ToArray());
            added.Add(block);

            // A widened policy moves with its new neighbors, so its old copy goes.
            var at = opener == null ? policies.Count : policies.FindIndex(p => ConfigState.IdOf(p) == opener.Id);
            var replaced = added.Select(ConfigState.IdOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
            at -= policies.Take(at).Count(p => replaced.Contains(ConfigState.IdOf(p)));
            policies.RemoveAll(p => replaced.Contains(ConfigState.IdOf(p)));
            // The same index, listed first, is the spot right above it. A long: the plan does not read an int here.
            foreach (var policy in added)
                if (opener != null) policy["index"] = (long)opener.Index;
                else policy.Remove("index");
            policies.InsertRange(at, added);
            if (opener == null) continue;

            var rule = ZonePaths.Parse(live, [block]).Keys.Single();
            foreach (var exception in custom.Where(r => r.Enabled && r.ActionType.IsAllowAction() && r.Index > opener.Index && !replaced.Contains(r.Id)
                         && Is(r.DestinationMatchingTarget, "IP") && r.MatchesDestinationHost(null, address) == true
                         && networks.All(n => !r.AppliesToSourceNetwork(n, IpFamily.IPv4)) && overlap.MayOverlap(rule, r)))
                notes.Add($"{exception.Name}: sits below the new Block policy, which now decides its traffic to {device}. Move it above to keep that access.");
        }
        return new Result(desired, notes);
    }

    /// <summary>An enabled policy this fix made for the address before, which may cover the management ports only.</summary>
    private static bool IsOwn(JsonObject policy, string action, string address) =>
        FixPolicyDescription.IsOwn(policy["description"]?.ToString()) && Is(policy["action"]?.ToString(), action)
        && Is(policy["enabled"]?.ToString(), "true") && !Is(policy["source"]?["match_opposite_networks"]?.ToString(), "true")
        && Is(policy["source"]?["matching_target"]?.ToString(), action == "BLOCK" ? "NETWORK" : "IP")
        && policy["destination"]?["ips"] is JsonArray { Count: 1 } ips && ips[0]?.ToString() == address;

    /// <summary>The policy with every protocol and port.</summary>
    private static JsonObject Widened(JsonObject policy)
    {
        var copy = (JsonObject)policy.DeepClone();
        copy["protocol"] = "all";
        var destination = (JsonObject)copy["destination"]!;
        destination["port_matching_type"] = "ANY";
        destination.Remove("port");
        return copy;
    }

    /// <summary>The audit's answer for this config, its purpose overrides applied.</summary>
    internal static List<ModemAccessAnalyzer.Exposure> Exposures(ConfigState state, IReadOnlyList<FirewallRule> rules, string external, Equipment equipment)
    {
        var networks = ZonePaths.Networks(state).Where(n => !string.IsNullOrEmpty(n.FirewallZoneId) && !Is(n.FirewallZoneId, external)).ToList();
        new VlanAnalyzer(NullLogger<VlanAnalyzer>.Instance).ResolvePurposes(networks, equipment.PurposeOverrides, equipment.Devices);
        return ModemAccessAnalyzer.Exposures(new ModemAccessAnalyzer.Inputs
        {
            Rules = rules, Networks = networks, ExternalZoneId = external, Modems = equipment.Modems, UniFiModems = equipment.UniFiModems, ManagementHosts = equipment.Hosts,
            Clients = equipment.Clients ?? new Dictionary<string, KnownClient>(),
        });
    }

    /// <summary>
    /// Whether a policy above the block already allows the host everything, ping included. One for some ports or protocols
    /// does not count, nor a client policy, which cannot be told without its MAC.
    /// </summary>
    private static bool LetsHostThrough(List<FirewallRule> ahead, string networkId, string host, string address) =>
        FirewallRuleEvaluator.DecideFlow(ahead, r =>
        {
            if (r.MatchesDestinationHost(null, address) == false || r.MatchesSourceHost(networkId, host, null) == false) return false;
            var everything = r.IsAlwaysOn && string.IsNullOrEmpty(r.SourcePort) && string.IsNullOrEmpty(r.DestinationPort) && r.IpSecMatch == null
                && !r.HasUnresolvedDestinationPortGroup && !r.HasUnresolvedSourcePortGroup
                && new[] { "tcp", "udp", "icmp" }.All(p => FirewallGroupHelper.AllowsProtocol(r.Protocol, r.MatchOppositeProtocol, p));
            if (!everything) return r.ActionType.IsAllowAction() ? false : null;
            return r.MatchesSourceHost(networkId, host, null) is null ? null : r.MatchesDestinationHost(null, address);
        }, IpFamily.IPv4) is { Undecided: null, Rule: { } rule } && rule.ActionType.IsAllowAction();

    private static JsonObject Policy(string id, string name, string action, string sourceZone, string external, string address, JsonObject source)
    {
        source["zone_id"] = sourceZone;
        source["port_matching_type"] = "ANY";
        source["match_opposite_ports"] = false;
        return new JsonObject
        {
            ["_id"] = id, ["name"] = name, ["description"] = FixPolicyDescription.Text, ["enabled"] = true, ["action"] = action, ["ip_version"] = "IPV4",
            ["protocol"] = "all", ["connection_state_type"] = "ALL", ["connection_states"] = new JsonArray(), ["create_allow_respond"] = false,
            ["logging"] = false, ["match_ip_sec"] = false, ["match_opposite_protocol"] = false, ["icmp_typename"] = "ANY", ["icmp_v6_typename"] = "ANY",
            ["predefined"] = false, ["schedule"] = new JsonObject { ["mode"] = "ALWAYS" },
            ["source"] = source,
            ["destination"] = new JsonObject
            {
                ["zone_id"] = external, ["matching_target"] = "IP", ["matching_target_type"] = "SPECIFIC", ["ips"] = new JsonArray(address),
                ["match_opposite_ips"] = false, ["port_matching_type"] = "ANY", ["match_opposite_ports"] = false,
            },
        };
    }

    private static bool Is(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
