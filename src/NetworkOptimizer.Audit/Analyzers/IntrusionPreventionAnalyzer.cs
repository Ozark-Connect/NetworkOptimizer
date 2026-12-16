using System.Text.Json;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Audit.Analyzers;

/// <summary>CyberSecure Intrusion Prevention as set in UniFi Network: the <c>ips</c> setting's mode and selected networks.</summary>
/// <param name="Mode"><c>disabled</c>, <c>ids</c> (Notify), <c>ips</c> (Notify and Block), or <c>ipsInline</c>.</param>
public sealed record IntrusionPreventionSetting(string Mode, IReadOnlyList<string> EnabledNetworks)
{
    public bool IsOff => Mode == IntrusionPreventionAnalyzer.ModeDisabled;
    public bool IsOn => Mode is IntrusionPreventionAnalyzer.ModeIds or IntrusionPreventionAnalyzer.ModeIps or IntrusionPreventionAnalyzer.ModeIpsInline;
}

/// <summary>The gateway device's fields that bear on Intrusion Prevention, from <c>stat/device</c>.</summary>
/// <param name="ReportsSuricata">The gateway reports a running or supported Suricata version (firmware 5.1.21 and later).</param>
public sealed record IntrusionPreventionGateway(string Name, string? Model, bool ReportsSuricata, long? MemoryBytes);

/// <summary>
/// Security Audit findings for CyberSecure Intrusion Prevention: off, Notify only, a user or server network left out,
/// and, from the gateway, Suricata not running, a selected network not captured, or Notify and Block blocking nothing.
/// Every finding needs positive evidence: an unknown mode, a missing field, or an unread gateway gives none.
/// </summary>
[VendorSpecific("UniFi", "rest/setting ips (ips_mode, enabled_networks), stat/device suricata_version, the UI's per-model ipsLimits table, /run/ips/config on the gateway")]
public static class IntrusionPreventionAnalyzer
{
    public const string RuleId = "IPS-CYBERSECURE";
    public const string ModeDisabled = "disabled";
    public const string ModeIds = "ids";
    public const string ModeIps = "ips";
    public const string ModeIpsInline = "ipsInline";

    public const int OffScoreImpact = 7;
    public const int NotifyOnlyScoreImpact = 2;
    public const int NetworkExcludedScoreImpact = 4;
    public const int NotRunningScoreImpact = 7;
    public const int NetworkNotInspectedScoreImpact = 4;
    public const int NotBlockingScoreImpact = 7;

    /// <summary>Metadata: the network a per-network finding is about (also its dismissal scope).</summary>
    public const string NetworkIdKey = "network_id";

    /// <summary>
    /// Network purposes left out of the Network Excluded finding. Management is held to UniFi's services by the firewall
    /// findings, and Security (cameras, NVRs) seldom reaches the internet. Every other purpose carries clients or servers.
    /// </summary>
    public static readonly IReadOnlySet<NetworkPurpose> UnflaggedPurposes = new HashSet<NetworkPurpose>
    {
        NetworkPurpose.Management, NetworkPurpose.Security,
    };

    // UniFi Network's inter-VLAN routing network, which its Selected Networks picker leaves out.
    private const int InterVlanRoutingVlan = 4040;

    /// <summary>Reads the <c>ips</c> setting from rest/setting; null when the key or its mode is absent.</summary>
    public static IntrusionPreventionSetting? ReadSetting(JsonElement? settings)
    {
        if (settings is not { } data || data.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            return null;
        var ips = data.UnwrapDataArray()
            .FirstOrDefault(s => s.ValueKind == JsonValueKind.Object && s.GetStringOrNull("key") == "ips");
        if (ips.ValueKind != JsonValueKind.Object || ips.GetStringOrNull("ips_mode") is not { Length: > 0 } mode)
            return null;
        return new IntrusionPreventionSetting(mode, ips.GetStringArrayOrNull("enabled_networks") ?? []);
    }

    /// <summary>The gateway device's Intrusion Prevention fields from stat/device; null when there is no gateway.</summary>
    public static IntrusionPreventionGateway? ReadGateway(JsonElement deviceData, string gatewayName)
    {
        if (deviceData.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            return null;
        foreach (var device in deviceData.UnwrapDataArray())
        {
            if (device.ValueKind != JsonValueKind.Object || device.GetStringOrNull("type") is not ("ugw" or "udm" or "uxg"))
                continue;
            var reports = device.GetPropertyOrNull("supported_suricata_version") is { ValueKind: not JsonValueKind.Null }
                || device.GetPropertyOrNull("suricata_version") is { ValueKind: not JsonValueKind.Null };
            long? memory = device.GetPropertyOrNull("sys_stats") is { ValueKind: JsonValueKind.Object } stats
                ? stats.GetLongOrNull("mem_total") : null;
            return new IntrusionPreventionGateway(device.GetStringOrNull("name") ?? gatewayName, device.GetStringOrNull("model"), reports, memory);
        }
        return null;
    }

    /// <summary>
    /// The findings. <paramref name="networks"/> carries each network's audit purpose (user overrides applied);
    /// <paramref name="configs"/> the raw networkconf for who routes it; <paramref name="gatewayState"/> is null
    /// without gateway SSH, which skips the gateway checks.
    /// </summary>
    public static List<AuditIssue> Analyze(IntrusionPreventionSetting? setting, IntrusionPreventionGateway? gateway,
        IReadOnlyList<NetworkInfo> networks, IReadOnlyList<UniFiNetworkConfig>? configs, GatewayIpsState? gatewayState)
    {
        var issues = new List<AuditIssue>();
        if (setting == null || gateway == null)
            return issues;

        var routed = RoutedNetworks(networks, configs);
        var selected = setting.EnabledNetworks.ToHashSet(StringComparer.Ordinal);
        var selectedRouted = routed.Where(r => selected.Contains(r.Network.Id)).ToList();

        if (setting.IsOff || (setting.IsOn && selected.Count == 0))
        {
            // Firmware before 5.1.21 and gateways without IPS (UniFi Express) report no Suricata version.
            if (gateway.ReportsSuricata)
                issues.Add(Off());
            return issues;
        }
        if (!setting.IsOn)
            return issues;

        if (setting.Mode == ModeIds)
            issues.Add(NotifyOnly());

        // The UI stops adding networks at the model's cap; never recommend one past it.
        if (selected.Count < IpsNetworkLimits.HardCap(gateway.Model, gateway.MemoryBytes))
        {
            foreach (var r in routed.Where(r => !selected.Contains(r.Network.Id) && !UnflaggedPurposes.Contains(r.Network.Purpose)))
                issues.Add(NetworkExcluded(r.Network));
        }

        if (gatewayState is { ProcessListRead: true } state)
            issues.AddRange(GatewayChecks(setting, gateway.Name, state, selectedRouted));
        return issues;
    }

    /// <summary>A network the gateway routes and UniFi Network offers for Intrusion Prevention, with its gateway bridge.</summary>
    public sealed record RoutedNetwork(NetworkInfo Network, string Bridge);

    /// <summary>
    /// Networks UniFi Network's Selected Networks picker offers (corporate or guest, not inter-VLAN routing, not an
    /// SD-WAN underlay), enabled and routed by the gateway rather than a Layer 3 switch.
    /// </summary>
    public static List<RoutedNetwork> RoutedNetworks(IReadOnlyList<NetworkInfo> networks, IReadOnlyList<UniFiNetworkConfig>? configs)
    {
        var byId = (configs ?? []).Where(c => !string.IsNullOrEmpty(c.Id)).ToDictionary(c => c.Id, StringComparer.Ordinal);
        var result = new List<RoutedNetwork>();
        foreach (var network in networks)
        {
            if (network.Enabled && byId.TryGetValue(network.Id, out var config) && IsSelectable(config))
                result.Add(new RoutedNetwork(network, BridgeOf(config)));
        }
        return result;
    }

    /// <summary>
    /// UniFi Network's Selected Networks picker offers this network (corporate or guest, not inter-VLAN routing, not an
    /// SD-WAN underlay), it is enabled, and the gateway routes it rather than a Layer 3 switch.
    /// </summary>
    public static bool IsSelectable(UniFiNetworkConfig config) =>
        config.Enabled
        && config.Purpose is ("corporate" or "guest")
        && !config.SdwanUnderlay
        && !string.Equals(config.GatewayType, "switch", StringComparison.OrdinalIgnoreCase)
        && VlanOf(config) != InterVlanRoutingVlan;

    /// <summary>The gateway bridge Suricata captures for this network: <c>br0</c> untagged, <c>brN</c> for VLAN N.</summary>
    public static string BridgeOf(UniFiNetworkConfig config) => VlanOf(config) is var vlan and > 0 ? $"br{vlan}" : "br0";

    private static int VlanOf(UniFiNetworkConfig config) => config.VlanEnabled && config.Vlan is > 0 ? config.Vlan.Value : 0;

    private static IEnumerable<AuditIssue> GatewayChecks(IntrusionPreventionSetting setting, string gatewayName,
        GatewayIpsState state, List<RoutedNetwork> selectedRouted)
    {
        if (!state.Running)
        {
            // Only reached when the setting is on; the caller re-reads after Suricata's restart window first.
            yield return NotRunning(gatewayName);
            yield break;
        }

        if (state.InspectedInterfaces is { } inspected)
        {
            var bridges = state.Bridges.ToHashSet(StringComparer.Ordinal);
            foreach (var r in selectedRouted.Where(r => bridges.Contains(r.Bridge) && !inspected.Contains(r.Bridge, StringComparer.Ordinal)))
                yield return NetworkNotInspected(r.Network, gatewayName);
        }

        if (setting.Mode == ModeIps && DropCategoryCount(state.ConfigJson) == 0)
            yield return NotBlocking(gatewayName);
    }

    /// <summary>How many categories <c>config.json</c> blocks; null when the file is absent or not the expected shape.</summary>
    public static int? DropCategoryCount(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(configJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || doc.RootElement.GetPropertyOrNull("drop") is not { ValueKind: JsonValueKind.Object } drop
                || drop.GetPropertyOrNull("category") is not { ValueKind: JsonValueKind.Array } categories)
                return null;
            return categories.GetArrayLength();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AuditIssue Off() => new()
    {
        Type = IssueTypes.IpsOff,
        Severity = AuditSeverity.Recommended,
        Message = "Intrusion Prevention is off, so the gateway does not inspect traffic for known attacks, malware, or command-and-control connections.",
        RecommendedAction = "Turn on Intrusion Prevention in Settings - CyberSecure, with Detection Mode set to Notify and Block. Turning it off can raise throughput on some gateways, but with cyber attacks on the rise we recommend leaving it on.",
        RuleId = RuleId,
        ScoreImpact = OffScoreImpact,
    };

    private static AuditIssue NotifyOnly() => new()
    {
        Type = IssueTypes.IpsNotifyOnly,
        // Recommended, not Informational: Change Control counts only issues, so Notify and Block to Notify is then a regression.
        Severity = AuditSeverity.Recommended,
        Message = "Detection Mode is set to Notify, so the gateway detects known attacks but does not block them.",
        RecommendedAction = "Set Detection Mode to Notify and Block in Settings - CyberSecure. Notify uses the same gateway resources, so blocking costs no extra throughput.",
        RuleId = RuleId,
        ScoreImpact = NotifyOnlyScoreImpact,
    };

    private static AuditIssue NetworkExcluded(NetworkInfo network) => new()
    {
        Type = IssueTypes.IpsNetworkExcluded,
        Severity = AuditSeverity.Recommended,
        Message = $"{network.Name} is not in Intrusion Prevention's Selected Networks, so the gateway does not inspect its traffic for known attacks.",
        RecommendedAction = $"Add {network.Name} to Selected Networks in Settings - CyberSecure. If it is left out on purpose, such as a honeypot or test network, Acknowledge this finding.",
        CurrentNetwork = network.Name,
        CurrentVlan = network.VlanId,
        Metadata = new Dictionary<string, object> { { NetworkIdKey, network.Id } },
        RuleId = RuleId,
        ScoreImpact = NetworkExcludedScoreImpact,
    };

    private static AuditIssue NotRunning(string gatewayName) => new()
    {
        Type = IssueTypes.IpsNotRunning,
        Severity = AuditSeverity.Recommended,
        Message = $"Intrusion Prevention is on in Settings - CyberSecure, but not running on {gatewayName}, so no traffic is inspected.",
        RecommendedAction = $"Turn Intrusion Prevention off, then on again, in Settings - CyberSecure. If it still does not start, restart {gatewayName}.",
        DeviceName = gatewayName,
        RuleId = RuleId,
        ScoreImpact = NotRunningScoreImpact,
    };

    private static AuditIssue NetworkNotInspected(NetworkInfo network, string gatewayName) => new()
    {
        Type = IssueTypes.IpsNetworkNotInspected,
        Severity = AuditSeverity.Recommended,
        Message = $"{network.Name} is in Intrusion Prevention's Selected Networks, but {gatewayName} does not inspect its traffic.",
        RecommendedAction = $"Turn Intrusion Prevention off, then on again, in Settings - CyberSecure so {gatewayName} reloads its network list. If {network.Name} is still not inspected, restart {gatewayName}.",
        DeviceName = gatewayName,
        CurrentNetwork = network.Name,
        CurrentVlan = network.VlanId,
        Metadata = new Dictionary<string, object> { { NetworkIdKey, network.Id } },
        RuleId = RuleId,
        ScoreImpact = NetworkNotInspectedScoreImpact,
    };

    private static AuditIssue NotBlocking(string gatewayName) => new()
    {
        Type = IssueTypes.IpsNotBlocking,
        Severity = AuditSeverity.Recommended,
        Message = $"Detection Mode is Notify and Block, but {gatewayName} is set to block no threat categories, so it only notifies.",
        RecommendedAction = $"Turn Intrusion Prevention off, then on again, in Settings - CyberSecure. If it still blocks nothing, restart {gatewayName}.",
        DeviceName = gatewayName,
        RuleId = RuleId,
        ScoreImpact = NotBlockingScoreImpact,
    };
}

/// <summary>
/// How many networks UniFi Network's Selected Networks picker lets a gateway model select for Intrusion Prevention: the
/// device database's <c>ipsLimits.etOptionsLimits</c> hard limit (Network 11.1.58). The UI applies the lower limit with a
/// CyberSecure subscription; the subscription is not read here, so the lower of the two is used.
/// </summary>
[VendorSpecific("UniFi", "Device database ipsLimits.etOptionsLimits per model; the UI's default {soft: 3, hard: 5} for models without one")]
public static class IpsNetworkLimits
{
    /// <summary>The UI's limit for a model the device database gives none.</summary>
    public const int DefaultHardCap = 5;

    private static readonly IReadOnlyDictionary<string, int> HardCaps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["UDM"] = 5, ["UDR"] = 5, ["UDMA67A"] = 5, ["UDMA6B9"] = 5, ["UDMA6B7"] = 5, ["UDMA69B"] = 5, ["UDMA6B4"] = 5,
        ["UDMENT"] = 25, ["UDMEA4D"] = 25, ["UXGENT"] = 25,
        ["UDMEA4B"] = 64,
    };

    // The UI raises an EFG with at least 64 GB of memory to 64.
    private const long LargeEfgMemoryBytes = 64_000_000_000;

    /// <summary>The hard cap for this model; an EFG (<c>UDMENT</c>) with 64 GB or more gets 64, as in the UI.</summary>
    public static int HardCap(string? model, long? memoryBytes)
    {
        if (string.Equals(model, "UDMENT", StringComparison.OrdinalIgnoreCase) && memoryBytes >= LargeEfgMemoryBytes)
            return 64;
        return model != null && HardCaps.TryGetValue(model, out var cap) ? cap : DefaultHardCap;
    }
}
