using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Core;
using NetworkOptimizer.UniFi.Models;
using IssueTypes = NetworkOptimizer.Audit.IssueTypes;

namespace NetworkOptimizer.Web.Services.ChangeControl;

/// <summary>An Intrusion Prevention finding's fix: the desired config, the one setting object it changes, and its notes.</summary>
public sealed record IpsFix(ConfigState Desired, string SettingId, List<string> Notes, string Title);

/// <summary>
/// Fix it for me for CyberSecure Intrusion Prevention findings. Each fix edits only the <c>ips</c> setting, exactly as
/// UniFi Network's own Settings - CyberSecure would: Notify Only moves Detection Mode to Notify and Block, Network
/// Excluded adds that one network, and Off applies the console's own turn-on defaults with Notify and Block. Anything
/// unexpected refuses the write (<see cref="InvalidOperationException"/>, its message shown on the finding).
/// </summary>
[VendorSpecific("UniFi", "rest/setting ips; v2 settings/ips/advanced-filtering-defaults, the object the UI merges in on turn-on")]
public static class IpsFixes
{
    /// <summary>The findings Fix it for me covers.</summary>
    public static readonly IReadOnlySet<string> Types = new HashSet<string>(StringComparer.Ordinal)
    {
        IssueTypes.IpsOff, IssueTypes.IpsNotifyOnly, IssueTypes.IpsNetworkExcluded,
    };

    /// <summary>The v2 path UniFi Network's UI reads when Intrusion Prevention is turned on.</summary>
    public const string DefaultsPath = "settings/ips/advanced-filtering-defaults";

    // Fields the UI's turn-on writes from the defaults object; key and ids stay the live object's.
    private static readonly string[] DefaultFields =
        ["advanced_filtering_preference", "ips_mode", "enabled_categories", "enabled_networks", "memory_optimized"];

    /// <summary>
    /// The fix for <paramref name="issueType"/>. <paramref name="networkId"/> is the Network Excluded finding's network;
    /// <paramref name="defaults"/> the console's turn-on defaults (Off only); <paramref name="gateway"/> gives the model's
    /// Selected Networks limit.
    /// </summary>
    public static IpsFix Build(ConfigState live, string issueType, string? networkId, JsonNode? defaults,
        IntrusionPreventionGateway? gateway)
    {
        var desired = live.Clone();
        desired.Collections["setting"] = desired.Get("setting").Select(s => (JsonObject)s.DeepClone()).ToList();
        var ips = desired.Get("setting").FirstOrDefault(s => Str(s["key"]) == "ips")
            ?? throw new InvalidOperationException(Copy.SettingUnreadable);
        var mode = Str(ips["ips_mode"]);
        if (mode is not (IntrusionPreventionAnalyzer.ModeDisabled or IntrusionPreventionAnalyzer.ModeIds or IntrusionPreventionAnalyzer.ModeIps or IntrusionPreventionAnalyzer.ModeIpsInline))
            throw new InvalidOperationException(Copy.SettingUnreadable);
        var notes = new List<string>();

        switch (issueType)
        {
            case IssueTypes.IpsNotifyOnly:
                if (mode != IntrusionPreventionAnalyzer.ModeIds)
                    throw new InvalidOperationException(Copy.NoLongerNotify);
                ips["ips_mode"] = IntrusionPreventionAnalyzer.ModeIps;
                return new IpsFix(desired, ConfigState.IdOf(ips), notes, "CyberSecure: Intrusion Prevention Notify Only");

            case IssueTypes.IpsNetworkExcluded:
                if (mode is not (IntrusionPreventionAnalyzer.ModeIds or IntrusionPreventionAnalyzer.ModeIps or IntrusionPreventionAnalyzer.ModeIpsInline))
                    throw new InvalidOperationException(Copy.NoLongerOn);
                var network = desired.Get("networkconf").FirstOrDefault(n => ConfigState.IdOf(n) == networkId);
                var config = network?.Deserialize<UniFiNetworkConfig>();
                if (network == null || config == null || !IntrusionPreventionAnalyzer.IsSelectable(config))
                    throw new InvalidOperationException(Copy.NetworkGone);
                var selected = (ips["enabled_networks"] as JsonArray ?? []).Select(Str).OfType<string>().ToList();
                if (selected.Contains(config.Id, StringComparer.Ordinal))
                    throw new InvalidOperationException(Copy.AlreadySelected(config.Name));
                var cap = IpsNetworkLimits.HardCap(gateway?.Model, gateway?.MemoryBytes);
                if (selected.Count >= cap)
                    throw new InvalidOperationException(Copy.AtLimit(cap, config.Name));
                ips["enabled_networks"] = new JsonArray([.. selected.Append(config.Id).Select(id => (JsonNode?)id)]);
                return new IpsFix(desired, ConfigState.IdOf(ips), notes, "CyberSecure: Network Excluded from Intrusion Prevention");

            case IssueTypes.IpsOff:
                if (mode != IntrusionPreventionAnalyzer.ModeDisabled && (ips["enabled_networks"] as JsonArray)?.Count > 0)
                    throw new InvalidOperationException(Copy.AlreadyOn);
                var turnOn = ValidDefaults(defaults) ?? throw new InvalidOperationException(Copy.NoDefaults);
                foreach (var field in DefaultFields)
                {
                    if (turnOn[field] is { } value)
                        ips[field] = value.DeepClone();
                }
                ips["ips_mode"] = IntrusionPreventionAnalyzer.ModeIps;
                notes.Add(Copy.ThroughputNote);
                notes.Add(Copy.DefaultsNote);
                return new IpsFix(desired, ConfigState.IdOf(ips), notes, "CyberSecure: Intrusion Prevention Off");

            default:
                throw new InvalidOperationException("Network Optimizer cannot fix this finding for you yet.");
        }
    }

    /// <summary>
    /// The defaults object when it has the shape the UI relies on: <c>key</c> ips, <c>manual</c> filtering, and a
    /// non-empty category and network list. Anything else is null: no fallback list is ever built.
    /// </summary>
    public static JsonObject? ValidDefaults(JsonNode? defaults)
    {
        if (defaults is not JsonObject o || Str(o["key"]) != "ips" || Str(o["advanced_filtering_preference"]) != "manual")
            return null;
        if (o["enabled_categories"] is not JsonArray { Count: > 0 } categories || categories.Any(c => Str(c) is not { Length: > 0 }))
            return null;
        if (o["enabled_networks"] is not JsonArray { Count: > 0 } networks || networks.Any(n => Str(n) is not { Length: > 0 }))
            return null;
        return o;
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Refusal messages and Review Plan notes.</summary>
    internal static class Copy
    {
        public const string SettingUnreadable = "Could not read the Intrusion Prevention setting from the UniFi Console.";
        public const string NoLongerNotify = "Detection Mode is no longer Notify. Run the audit again to see its current findings.";
        public const string NoLongerOn = "Intrusion Prevention is no longer on. Run the audit again to see its current findings.";
        public const string AlreadyOn = "Intrusion Prevention is already on. Run the audit again to see its current findings.";
        public const string NetworkGone = "This network no longer exists or can no longer be selected for Intrusion Prevention.";
        public static string AlreadySelected(string network) => $"{network} is already in Selected Networks.";
        public static string AtLimit(int cap, string network) =>
            $"Selected Networks is at this gateway's limit of {cap} networks, so UniFi Network does not allow adding {network}.";
        public const string NoDefaults = "The UniFi Console did not return its Intrusion Prevention defaults, so Network Optimizer will not turn it on for you. Turn it on in Settings - CyberSecure.";
        public const string ThroughputNote = "Turning on Intrusion Prevention can lower throughput on some gateways.";
        public const string DefaultsNote = "Uses the threat categories and networks UniFi Network selects when you turn it on in Settings - CyberSecure, with Detection Mode set to Notify and Block.";
    }
}
