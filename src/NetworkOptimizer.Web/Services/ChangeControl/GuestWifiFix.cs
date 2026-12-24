using System.Text.Json.Nodes;
using NetworkOptimizer.Core;

namespace NetworkOptimizer.Web.Services.ChangeControl;

/// <summary>
/// Fix it for me for an Open guest Wi-Fi network: sets its Security Mode to Enhanced Open with Transition, the mode
/// that keeps devices without OWE support connecting. Writes the fields UniFi Network's own Wi-Fi settings write for it.
/// </summary>
[VendorSpecific("UniFi", "wlanconf security open + wpa3_support + wpa3_transition, with pmf_mode optional, is Enhanced Open with Transition")]
public static class GuestWifiFix
{
    /// <summary>The finding Fix it for me covers.</summary>
    public const string Type = Audit.IssueTypes.GuestWifiNotEncrypted;

    /// <summary>The finding's title, which names the plan.</summary>
    public const string Title = "Wi-Fi: Guest Network Not Encrypted";

    /// <summary>The desired config for one Wi-Fi network. A refused fix throws, its message shown on the finding.</summary>
    public static ConfigState Build(ConfigState live, string? wlanId)
    {
        var desired = live.Clone();
        desired.Collections["wlanconf"] = desired.Get("wlanconf").Select(w => (JsonObject)w.DeepClone()).ToList();
        var wlan = desired.Get("wlanconf").FirstOrDefault(w => ConfigState.IdOf(w) == wlanId)
            ?? throw new InvalidOperationException("This Wi-Fi network no longer exists. Run the audit again to see its current findings.");
        if (wlan["security"]?.ToString() != "open" || On(wlan, "wpa3_support"))
            throw new InvalidOperationException("This Wi-Fi network is no longer Open. Run the audit again to see its current findings.");
        // UniFi Network does not offer Transition on a hidden network, and OWE alone would lock older devices out.
        if (On(wlan, "hide_ssid"))
            throw new InvalidOperationException("This Wi-Fi network's name is hidden, and UniFi Network does not allow Enhanced Open with Transition on a hidden network. Show the name first, or set Security Mode to Enhanced Open (OWE) in UniFi Network.");

        wlan["wpa3_support"] = true;
        wlan["wpa3_transition"] = true;
        wlan["pmf_mode"] = "optional";
        return desired;
    }

    private static bool On(JsonObject o, string field) => o[field] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}
