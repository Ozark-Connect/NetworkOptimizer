using System.Text.Json;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core.Helpers;

namespace NetworkOptimizer.Audit.Analyzers;

/// <summary>
/// Whole untrusted networks the firewall lets reach a modem's, ONT's, or dish's management services behind a WAN:
/// the counterpart of the gateway management check. It says what the firewall allows, not that the device answers.
/// </summary>
public static class ModemAccessAnalyzer
{
    /// <summary>Metadata key for the device address, which Fix it for me takes as its target.</summary>
    public const string AddressKey = "address";

    /// <summary>SSH and the web UI, checked on every device beside the port it is polled on.</summary>
    private static readonly int[] ManagementPorts = [22, 80, 443];

    /// <summary>The inputs the check reads.</summary>
    public sealed record Inputs
    {
        /// <summary>Parsed firewall policies, predefined ones included.</summary>
        public IReadOnlyList<FirewallRule>? Rules { get; init; }
        /// <summary>Internal networks, with purpose overrides applied.</summary>
        public IReadOnlyList<NetworkInfo> Networks { get; init; } = [];
        /// <summary>The External zone's id; null or the legacy marker skips the check.</summary>
        public string? ExternalZoneId { get; init; }
        /// <summary>Devices the site's monitoring is set up with.</summary>
        public IReadOnlyList<ModemManagementAddress> Modems { get; init; } = [];
        /// <summary>Adopted UniFi cellular modems, from the device list.</summary>
        public IReadOnlyList<ModemManagementAddress> UniFiModems { get; init; } = [];
        /// <summary>This server and the site's On-Site Agents: they reach modems to monitor them.</summary>
        public IReadOnlyList<ManagementHost> ManagementHosts { get; init; } = [];
        /// <summary>Zone names by id.</summary>
        public IReadOnlyDictionary<string, string>? ZoneNames { get; init; }
    }

    /// <summary>One port one network reaches, and the policy that lets it.</summary>
    public sealed record OpenPort(NetworkInfo Network, int Port, FirewallRule AllowedBy);

    /// <summary>One device address untrusted networks reach, with the names it is set up under.</summary>
    public sealed record Exposure(string Address, IReadOnlyList<string> Names, IReadOnlyList<OpenPort> Open);

    /// <summary>One finding per address, however many devices share it or networks reach it.</summary>
    public static List<AuditIssue> Analyze(Inputs input) => Exposures(input).Select(e => BuildIssue(input, e)).ToList();

    /// <summary>The site's adopted UniFi cellular modems, from stat/device.</summary>
    public static List<ModemManagementAddress> UniFiModemsOf(JsonElement deviceData) => deviceData.UnwrapDataArray()
        .Where(d => UniFi.UniFiProductDatabase.IsCellularModem(d.GetStringOrNull("model"), d.GetStringOrNull("shortname"), d.GetStringOrNull("type"))
            && !string.IsNullOrEmpty(d.GetStringOrNull("ip")))
        .Select(d => new ModemManagementAddress(d.GetStringOrNull("ip")!, d.GetStringOrNull("name") ?? d.GetStringOrNull("model")))
        .ToList();

    /// <summary>What the finding reports, before it is worded: Fix it for me builds its policies from the same answer.</summary>
    public static List<Exposure> Exposures(Inputs input)
    {
        var ext = input.ExternalZoneId;
        if (input.Rules is not { } all || string.IsNullOrEmpty(ext) || ext == FirewallRuleParser.LegacyExternalZoneId) return [];

        var rules = all.Where(r => Is(r.DestinationZoneId, ext)).ToList();
        var networks = input.Networks
            .Where(n => n.Enabled && FirewallPolicyText.IsUntrusted(n.Purpose) && !string.IsNullOrEmpty(n.FirewallZoneId) && !Is(n.FirewallZoneId, ext)).ToList();
        var exposures = new List<Exposure>();
        foreach (var modem in Targets(input).GroupBy(m => m.Address))
        {
            var open = new List<OpenPort>();
            var behindCellular = input.UniFiModems.Any(m => m.Address == modem.Key);
            foreach (var network in networks)
                foreach (var port in ManagementPorts.Concat(modem.Select(m => m.Port).OfType<int>()).Distinct())
                {
                    var decision = FirewallRuleEvaluator.DecideFlow(
                        rules.Where(r => Is(r.SourceZoneId, network.FirewallZoneId)), r => Matches(r, network, modem.Key, port, behindCellular), IpFamily.IPv4);
                    // With Internet Access off, UniFi's own block stops this traffic even when the policy list lacks it.
                    if (decision.Rule is { } rule && rule.ActionType.IsAllowAction() && !(rule.Predefined && !network.InternetAccessEnabled))
                        open.Add(new OpenPort(network, port, rule));
                }
            if (open.Count > 0) exposures.Add(new Exposure(modem.Key, modem.Select(m => m.Name).OfType<string>().Distinct().ToList(), open));
        }
        return exposures;
    }

    /// <summary>
    /// The devices behind a WAN. One on a LAN subnet, the gateway included, is judged by the isolation and gateway
    /// checks. A UniFi modem on a WAN port reports 192.0.0.1, which is not a private address, so any non-private
    /// address it reports counts, as does that link's address in a monitoring setup.
    /// </summary>
    private static IEnumerable<ModemManagementAddress> Targets(Inputs input)
    {
        var onLan = (string address) => input.Networks.Any(n => NetworkUtilities.IsIpInSubnet(address, n.Subnet));
        return input.UniFiModems
            .Concat(input.Modems.Where(m => NetworkUtilities.IsPrivateIpAddress(m.Address) || NetworkUtilities.IsIpv4ServiceContinuityAddress(m.Address)))
            .Where(m => System.Net.IPAddress.TryParse(m.Address, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                && !System.Net.IPAddress.IsLoopback(ip) && !ip.Equals(System.Net.IPAddress.Any) && !onLan(m.Address));
    }

    /// <summary>
    /// Whether the policy decides a new TCP connection from the whole network to the device. A policy for some of the
    /// network's devices does not. Null when a group did not resolve, or a block names a WAN or VPN network that may
    /// lead to the device.
    /// </summary>
    private static bool? Matches(FirewallRule rule, NetworkInfo network, string address, int port, bool behindCellular)
    {
        // It stops a modem that is that WAN itself, and says nothing about one behind another WAN.
        if (rule.IsSingleWanBlock && !behindCellular) return false;
        if (!rule.IsAlwaysOn || !string.IsNullOrEmpty(rule.SourcePort)
            || rule.WebDomains is { Count: > 0 } || rule.AppIds is { Count: > 0 } || rule.AppCategoryIds is { Count: > 0 })
            return false;
        var isBlock = rule.ActionType.IsBlockAction();
        bool? unknown = isBlock ? null : false;

        if (!rule.AppliesToSourceNetwork(network, IpFamily.IPv4))
            return Is(rule.SourceMatchingTarget, "IP") && rule.SourceIps is not { Count: > 0 } ? unknown : false;
        if (Is(rule.DestinationMatchingTarget, "IP") && rule.DestinationIps is not { Count: > 0 }) return unknown;
        if (Is(rule.DestinationMatchingTarget, "NETWORK")) return unknown;
        if (rule.MatchesDestinationHost(null, address) != true) return false;
        if (rule.IpSecMatch != null) return unknown;
        if (rule.HasUnresolvedDestinationPortGroup || rule.HasUnresolvedSourcePortGroup) return unknown;
        return FirewallGroupHelper.RuleMatchesPortAndProtocol(rule, port.ToString(), "tcp");
    }

    private static AuditIssue BuildIssue(Inputs input, Exposure exposure)
    {
        var (address, names, open) = exposure;
        var networks = open.Select(o => o.Network).Distinct().ToList();
        var ports = string.Join(", ", open.Select(o => o.Port).Distinct().Order());
        var device = names.Count == 0 ? $"the modem or ONT at {address}" : $"{FirewallPolicyText.Names(names)} ({address})";
        var who = FirewallPolicyText.Names(networks.Select(n => $"{n.Name} ({n.Purpose.ToDisplayString()})").ToList());
        var zones = networks.Select(n => FirewallPolicyText.Zone(input.ZoneNames, n.FirewallZoneId)).Distinct().ToList();
        return new AuditIssue
        {
            Type = IssueTypes.ModemManagementExposed,
            Severity = AuditSeverity.Recommended,
            Message = $"The firewall lets {who} reach the management of {device} on TCP {ports}.",
            RecommendedAction = $"Block TCP {ports} to {address} in Destination Zone {FirewallPolicyText.Zone(input.ZoneNames, input.ExternalZoneId)} " +
                                $"from {string.Join(", ", networks.Select(n => n.Name))} (Source Zone {string.Join(", ", zones)}), " +
                                $"above any Allow policy for the same traffic.{FirewallPolicyText.KeepMonitoring(networks, input.ManagementHosts)}",
            Metadata = new Dictionary<string, object>
            {
                [AddressKey] = address,
                ["devices"] = names,
                ["networks"] = networks.Select(n => n.Name).ToList(),
                ["ports"] = ports,
            },
            RuleId = "FW-MODEM-MGMT",
            ScoreImpact = 3,
        };
    }

    private static bool Is(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
