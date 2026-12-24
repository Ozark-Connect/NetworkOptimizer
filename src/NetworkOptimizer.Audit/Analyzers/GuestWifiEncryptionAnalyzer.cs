using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Audit.Scoring;
using NetworkOptimizer.Core;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Audit.Analyzers;

/// <summary>
/// Guest Wi-Fi networks left on plain Open security, whose traffic is not encrypted over the air. Enhanced Open (OWE)
/// and Enhanced Open with Transition both pass.
/// </summary>
[VendorSpecific("UniFi", "wlanconf security open: wpa3_support is Enhanced Open (OWE), with wpa3_transition the Transition mode")]
public static class GuestWifiEncryptionAnalyzer
{
    /// <summary>Metadata key holding the Wi-Fi network's ID.</summary>
    public const string WlanIdKey = "wlan_id";

    /// <summary>
    /// One issue per enabled Open Wi-Fi network without OWE that is a UniFi guest (Hotspot) network or sits on a network
    /// classified as Guest.
    /// </summary>
    public static List<AuditIssue> Analyze(IReadOnlyList<UniFiWlanConfig>? wlans, IReadOnlyList<NetworkInfo> networks)
    {
        var issues = new List<AuditIssue>();
        foreach (var wlan in wlans ?? [])
        {
            // OWE only applies to Open security: on a password network wpa3_support means WPA3.
            if (!wlan.Enabled || wlan.Wpa3Support == true
                || !string.Equals(wlan.Security, "open", StringComparison.OrdinalIgnoreCase))
                continue;

            var network = string.IsNullOrEmpty(wlan.NetworkConfId) ? null
                : networks.FirstOrDefault(n => string.Equals(n.Id, wlan.NetworkConfId, StringComparison.OrdinalIgnoreCase));
            if (!wlan.IsGuest && network?.Purpose != NetworkPurpose.Guest) continue;

            issues.Add(new AuditIssue
            {
                Type = IssueTypes.GuestWifiNotEncrypted,
                Severity = AuditSeverity.Critical,
                Message = $"{wlan.Name} is an Open guest Wi-Fi network without Enhanced Open (OWE), so its traffic is unencrypted over the air and anyone in range can capture it.",
                // UniFi Network does not offer Transition on a hidden network.
                RecommendedAction = wlan.HideSsid
                    ? $"In UniFi Network: Settings > WiFi > {wlan.Name}, set Security Mode to Enhanced Open (OWE). To let devices without OWE support connect, stop hiding the Wi-Fi name and use Enhanced Open with Transition instead."
                    : $"In UniFi Network: Settings > WiFi > {wlan.Name}, set Security Mode to Enhanced Open with Transition, which still lets devices without OWE support connect, or to Enhanced Open (OWE) if every device supports it.",
                CurrentNetwork = network?.Name,
                CurrentVlan = network?.VlanId,
                Metadata = new Dictionary<string, object> { [WlanIdKey] = wlan.Id },
                RuleId = "WIFI-GUEST-OWE-001",
                ScoreImpact = ScoreConstants.CriticalImpact,
            });
        }
        return issues;
    }
}
