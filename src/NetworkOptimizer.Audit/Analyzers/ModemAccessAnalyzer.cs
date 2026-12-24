using System.Text.Json;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core.Helpers;

namespace NetworkOptimizer.Audit.Analyzers;

/// <summary>
/// Untrusted networks, and devices on one with their own Allow policy, that the firewall lets reach a modem's, ONT's, or
/// dish's management services behind a WAN: the counterpart of the gateway management check. It says what the firewall allows, not that the device answers.
/// </summary>
public static class ModemAccessAnalyzer
{
    /// <summary>Metadata key for the device address, which Fix it for me takes as its target.</summary>
    public const string AddressKey = "address";

    /// <summary>
    /// Metadata key for the finding as v2.12.8 worded it, which acknowledgements saved there are keyed on. Never reword it.
    /// </summary>
    public const string EarlierTextKey = "earlier_text";

    /// <summary>
    /// Metadata key for who reaches the device: a network's id, or "id/device" for a device whose whole network does not.
    /// An acknowledgement covers these, so new access raises the finding again and a change of ports does not.
    /// </summary>
    public const string AccessKey = "access";

    /// <summary>
    /// SSH and the web UI, checked on every device beside the port it is polled on. Never add a port here: every site that
    /// blocked these would get the finding again. A port only some devices open comes with the device that answered on it.
    /// </summary>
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
        /// <summary>Known clients by MAC, to place a policy's devices.</summary>
        public IReadOnlyDictionary<string, KnownClient> Clients { get; init; } = new Dictionary<string, KnownClient>();
        /// <summary>The <see cref="IncompleteBlockAnalyzer"/> findings, so one policy opening one address is reported once.</summary>
        public IReadOnlyList<AuditIssue> IncompleteBlocks { get; init; } = [];
        /// <summary>Zone names by id.</summary>
        public IReadOnlyDictionary<string, string>? ZoneNames { get; init; }
    }

    /// <summary>One port one network reaches, and the policy that lets it.</summary>
    /// <param name="Network">The network.</param>
    /// <param name="Port">The TCP port.</param>
    /// <param name="AllowedBy">The policy.</param>
    /// <param name="OnlyAnswered">The port is checked only because the device answered on it, which can change between audits.</param>
    public sealed record OpenPort(NetworkInfo Network, int Port, FirewallRule AllowedBy, bool OnlyAnswered = false);

    /// <summary>Devices on an untrusted network that reach ports through their own Allow policy.</summary>
    public sealed record DeviceAccess(NetworkInfo Network, IReadOnlyList<string> Devices, IReadOnlyList<int> Ports, FirewallRule AllowedBy);

    /// <summary>One device address untrusted networks reach, with the names it is set up under.</summary>
    /// <param name="Address">The address.</param>
    /// <param name="Names">The names it is set up under; empty when nothing names it.</param>
    /// <param name="Open">What whole networks reach.</param>
    /// <param name="DeviceOpen">What single devices reach, whether or not their whole network does too.</param>
    /// <param name="Found">The device only answered the audit; monitoring does not know it.</param>
    public sealed record Exposure(string Address, IReadOnlyList<string> Names, IReadOnlyList<OpenPort> Open,
        IReadOnlyList<DeviceAccess> DeviceOpen, bool Found);

    /// <summary>One finding per address, however many devices share it or networks reach it.</summary>
    public static List<AuditIssue> Analyze(Inputs input) =>
        Exposures(input).Select(e => e with { DeviceOpen = e.DeviceOpen.Where(d => IsNews(input, e, d)).ToList() })
            .Where(e => e.Open.Count + e.DeviceOpen.Count > 0).Select(e => BuildIssue(input, e)).ToList();

    /// <summary>Whether device access adds to the finding: not when its whole network reaches the same, or an Incomplete Block names it.</summary>
    private static bool IsNews(Inputs input, Exposure exposure, DeviceAccess access) =>
        access.Ports.Any(port => !exposure.Open.Any(o => o.Network == access.Network && o.Port == port))
        && !input.IncompleteBlocks.Any(i => i.Metadata?.GetValueOrDefault(IncompleteBlockAnalyzer.RuleIdKey) as string == access.AllowedBy.Id
            && i.Metadata.GetValueOrDefault(IncompleteBlockAnalyzer.DestinationsKey) is IEnumerable<string> open
            && open.Any(entry => NetworkUtilities.IsIpInEntry(exposure.Address, entry)));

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
            var ports = ManagementPorts.Concat(modem.Select(m => m.Port).OfType<int>()).Distinct().ToList();
            // A monitoring setup always has a name; a port with none is one the device answered on.
            var steady = ManagementPorts.Concat(modem.Where(m => m.Name != null).Select(m => m.Port).OfType<int>()).ToHashSet();
            var behindCellular = input.UniFiModems.Any(m => m.Address == modem.Key);
            foreach (var network in networks)
                foreach (var port in ports)
                {
                    var decision = FirewallRuleEvaluator.DecideFlow(
                        rules.Where(r => Is(r.SourceZoneId, network.FirewallZoneId)), r => Matches(r, NetworkMatch(r, network), modem.Key, port, behindCellular), IpFamily.IPv4);
                    // With Internet Access off, UniFi's own block stops this traffic even when the policy list lacks it.
                    if (decision.Rule is { } rule && rule.ActionType.IsAllowAction() && !(rule.Predefined && !network.InternetAccessEnabled))
                        open.Add(new OpenPort(network, port, rule, !steady.Contains(port)));
                }
            var deviceOpen = new List<DeviceAccess>();
            foreach (var allow in rules.Where(IncompleteBlockAnalyzer.IsDeviceAllow))
                foreach (var devices in IncompleteBlockAnalyzer.Place(allow, networks, input.Clients, input.ManagementHosts))
                {
                    var reached = ports.Where(port => FirewallRuleEvaluator.DecideFlow(rules.Where(r => Is(r.SourceZoneId, devices.Network.FirewallZoneId)),
                        r => Matches(r, IncompleteBlockAnalyzer.DeviceMatch(r, devices, IpFamily.IPv4, input.Clients), modem.Key, port, behindCellular),
                        IpFamily.IPv4).Rule == allow).ToList();
                    if (reached.Count > 0) deviceOpen.Add(new DeviceAccess(devices.Network, devices.Names, reached, allow));
                }
            if (open.Count + deviceOpen.Count > 0)
                exposures.Add(new Exposure(modem.Key, modem.Select(m => m.Name).OfType<string>().Distinct().ToList(), open, deviceOpen, modem.All(m => m.Found)));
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
    /// Whether the policy's source is the whole network, null when an address group did not resolve. A policy for some of
    /// the network's devices is not.
    /// </summary>
    private static bool? NetworkMatch(FirewallRule rule, NetworkInfo network) =>
        rule.AppliesToSourceNetwork(network, IpFamily.IPv4) ? true
        : Is(rule.SourceMatchingTarget, "IP") && rule.SourceIps is not { Count: > 0 } ? null : false;

    /// <summary>
    /// Whether the policy decides a new TCP connection from the source to the device. Null when a group did not resolve,
    /// or a block names a WAN or VPN network that may lead to the device.
    /// </summary>
    private static bool? Matches(FirewallRule rule, bool? source, string address, int port, bool behindCellular)
    {
        // It stops a modem that is that WAN itself, and says nothing about one behind another WAN.
        if (rule.IsSingleWanBlock && !behindCellular) return false;
        if (!rule.IsAlwaysOn || !string.IsNullOrEmpty(rule.SourcePort)
            || rule.WebDomains is { Count: > 0 } || rule.AppIds is { Count: > 0 } || rule.AppCategoryIds is { Count: > 0 })
            return false;
        var isBlock = rule.ActionType.IsBlockAction();
        bool? unknown = isBlock ? null : false;

        if (source == false) return false;
        if (Is(rule.DestinationMatchingTarget, "IP") && rule.DestinationIps is not { Count: > 0 }) return unknown;
        if (Is(rule.DestinationMatchingTarget, "NETWORK")) return unknown;
        if (rule.MatchesDestinationHost(null, address) != true) return false;
        if (rule.IpSecMatch != null) return unknown;
        if (rule.HasUnresolvedDestinationPortGroup || rule.HasUnresolvedSourcePortGroup) return unknown;
        if (!FirewallGroupHelper.RuleMatchesPortAndProtocol(rule, port.ToString(), "tcp")) return false;
        return source ?? unknown;
    }

    private static AuditIssue BuildIssue(Inputs input, Exposure exposure)
    {
        var (address, names, open, deviceOpen, found) = exposure;
        var whole = open.Select(o => o.Network).Distinct().ToList();
        var networks = whole.Concat(deviceOpen.Select(d => d.Network)).Distinct().ToList();
        var ports = string.Join(", ", open.Select(o => o.Port).Concat(deviceOpen.SelectMany(d => d.Ports)).Distinct().Order());
        var device = names.Count > 0 ? $"{FirewallPolicyText.Names(names)} ({address})"
            : found ? $"a device that answers at {address}" : $"the modem or ONT at {address}";
        var sentences = new List<string>();
        if (whole.Count > 0)
            sentences.Add($"The firewall lets {FirewallPolicyText.Names(whole.Select(Named).ToList())} reach the management of {device} " +
                          $"on TCP {string.Join(", ", open.Select(o => o.Port).Distinct().Order())}.");
        foreach (var allow in deviceOpen.GroupBy(d => d.AllowedBy))
            sentences.Add($"{FirewallPolicyText.Policy(allow.Key)} lets {FirewallPolicyText.Names(allow.SelectMany(d => d.Devices).Distinct().ToList())} " +
                          $"on {string.Join(", ", allow.Select(d => Named(d.Network)).Distinct())} reach " +
                          (sentences.Count > 0 ? "it too." : $"the management of {device} on TCP {string.Join(", ", allow.SelectMany(d => d.Ports).Distinct().Order())}."));
        var zones = networks.Select(n => FirewallPolicyText.Zone(input.ZoneNames, n.FirewallZoneId)).Distinct().ToList();
        var access = whole.Select(n => n.Id)
            .Concat(deviceOpen.Where(d => !whole.Contains(d.Network)).SelectMany(d => d.Devices.Select(name => $"{d.Network.Id}/{name}"))).Distinct().ToList();
        var steady = open.Where(o => !o.OnlyAnswered).ToList();
        // Empty when v2.12.8 did not name everyone who has access, so an acknowledgement saved there never hides the rest.
        var earlierText = found || steady.Count == 0 || steady.Select(o => o.Network).Distinct().Count() < access.Count ? ""
            : $"The firewall lets {FirewallPolicyText.Names(steady.Select(o => o.Network).Distinct().Select(Named).ToList())} reach the management of {device} " +
              $"on TCP {string.Join(", ", steady.Select(o => o.Port).Distinct().Order())}.";
        return new AuditIssue
        {
            Type = IssueTypes.ModemManagementExposed,
            Severity = AuditSeverity.Recommended,
            Message = string.Join(" ", sentences),
            RecommendedAction = $"Block all traffic to {address} in Destination Zone {FirewallPolicyText.Zone(input.ZoneNames, input.ExternalZoneId)} " +
                                $"from {string.Join(", ", networks.Select(n => n.Name))} (Source Zone {string.Join(", ", zones)}), " +
                                $"above any Allow policy for the same traffic.{FirewallPolicyText.KeepMonitoring(networks, input.ManagementHosts)}",
            Metadata = new Dictionary<string, object>
            {
                [AddressKey] = address,
                [EarlierTextKey] = earlierText,
                [AccessKey] = access,
                ["devices"] = names,
                ["networks"] = networks.Select(n => n.Name).ToList(),
                ["ports"] = ports,
            },
            RuleId = "FW-MODEM-MGMT",
            ScoreImpact = 3,
        };
    }

    private static string Named(NetworkInfo network) => $"{network.Name} ({network.Purpose.ToDisplayString()})";

    private static bool Is(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
