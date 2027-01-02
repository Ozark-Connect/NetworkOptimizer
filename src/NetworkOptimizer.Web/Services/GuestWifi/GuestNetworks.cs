using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services.GuestWifi;

/// <summary>
/// A guest Wi-Fi network as the page lists it, without its passwords. Stored per site, so the menu and the page still
/// know the networks while the console is offline.
/// </summary>
/// <param name="Id">The console's ID for the Wi-Fi network.</param>
/// <param name="Name">The SSID.</param>
/// <param name="HasLandingPage">Guests go through the landing page before they reach the internet.</param>
/// <param name="HasPassword">Joining takes a Wi-Fi password.</param>
/// <param name="Wpa3">Joins use WPA3, where a wrong password fails one step earlier than on WPA2.</param>
/// <param name="Security">What every guest on it uses. Null on Enhanced Open with Transition, where it is each device's choice.</param>
public sealed record GuestNetwork(string Id, string Name, bool HasLandingPage, bool HasPassword, bool Wpa3 = false, string? Security = null);

/// <summary>
/// What a guest needs to get online on one network. A class and never a record: a record prints its passwords when it is
/// logged.
/// </summary>
public sealed class GuestNetworkDetails
{
    public required GuestNetwork Network { get; init; }

    /// <summary>Its security as UniFi Network names it.</summary>
    public required string Security { get; init; }

    public bool Encrypted { get; init; }
    public bool Hidden { get; init; }

    /// <summary>The one Wi-Fi password. Null when there is none, or each guest has their own.</summary>
    public string? WifiPassword { get; init; }

    /// <summary>It has one password, but the console left it out of its answer.</summary>
    public bool PasswordMissing { get; init; }

    /// <summary>The password typed on the landing page, when that is a way to sign in.</summary>
    public string? LandingPagePassword { get; init; }

    /// <summary>The other ways to sign in on the landing page: "Voucher, Payment". Null when there are none.</summary>
    public string? OtherSignIns { get; init; }

    /// <summary>How long a landing page sign-in lasts.</summary>
    public TimeSpan? AccessLasts { get; init; }

    /// <summary>What a phone's camera joins with. Null when one code cannot join every guest.</summary>
    public string? QrText { get; init; }
}

/// <summary>Reads guest networks and their sign-in details out of the console's Wi-Fi and landing page settings.</summary>
[VendorSpecific("UniFi", "wlanconf security/wpa_mode/wpa3_support/wpa3_transition/x_passphrase, guest_access auth and *_enabled")]
public static class GuestNetworks
{
    /// <summary>The enabled guest networks, by name.</summary>
    public static IEnumerable<T> Select<T>(IEnumerable<T> wlans, IReadOnlyList<NetworkInfo> networks) where T : UniFiWlanConfig =>
        wlans.Where(w => w.Enabled && !string.IsNullOrEmpty(w.Id) && GuestWifiEncryptionAnalyzer.IsGuest(w, networks))
            .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase);

    /// <param name="wlan">The Wi-Fi network.</param>
    /// <param name="access">The landing page setting. UniFi shows the page only on its own guest networks.</param>
    public static GuestNetwork Describe(UniFiWlanConfig wlan, UniFiGuestAccess? access) =>
        new(wlan.Id, wlan.Name, wlan.IsGuest && access?.PortalEnabled == true, Is(wlan.Security, "wpapsk"),
            Is(wlan.Security, "wpapsk") && wlan.Wpa3Support == true, GuestSecurity.OfNetwork(wlan));

    public static GuestNetworkDetails Details(UniFiWlanWithPassword wlan, UniFiGuestAccess? access)
    {
        var network = Describe(wlan, access);
        var password = network.HasPassword && !wlan.PrivatePresharedKeysEnabled && !string.IsNullOrEmpty(wlan.Passphrase) ? wlan.Passphrase : null;
        return new GuestNetworkDetails
        {
            Network = network,
            Security = SecurityName(wlan),
            Encrypted = !GuestWifiEncryptionAnalyzer.IsUnencrypted(wlan),
            Hidden = wlan.HideSsid,
            WifiPassword = password,
            PasswordMissing = network.HasPassword && !wlan.PrivatePresharedKeysEnabled && password == null,
            LandingPagePassword = network.HasLandingPage && SignsInWith(access!, access!.PasswordEnabled, "password") && !string.IsNullOrEmpty(access.Password)
                ? access.Password : null,
            OtherSignIns = network.HasLandingPage ? OtherSignIns(access!) : null,
            AccessLasts = network.HasLandingPage ? AccessLasts(access!) : null,
            QrText = Is(wlan.Security, "open") ? WifiQrCode.Open(wlan.Name, wlan.HideSsid)
                : password != null ? WifiQrCode.WithPassword(wlan.Name, password, wlan.HideSsid) : null,
        };
    }

    /// <summary>The security mode as UniFi Network's own Wi-Fi settings name it.</summary>
    public static string SecurityName(UniFiWlanConfig wlan)
    {
        if (Is(wlan.Security, "open"))
            return wlan.Wpa3Support != true ? "Open" : wlan.Wpa3Transition == true ? "Enhanced Open with Transition" : "Enhanced Open (OWE)";
        if (Is(wlan.Security, "wep")) return "WEP";
        var version = wlan.Wpa3Support == true ? wlan.Wpa3Transition == true ? "WPA2/WPA3" : "WPA3" : Is(wlan.WpaMode, "wpa1") ? "WPA" : "WPA2";
        return Is(wlan.Security, "wpaeap") ? $"{version} Enterprise" : version;
    }

    /// <summary>A method counts under "hotspot", where each has its own switch, or as the whole sign-in on an older console.</summary>
    private static bool SignsInWith(UniFiGuestAccess access, bool enabled, string olderAuth) =>
        (Is(access.Auth, "hotspot") && enabled) || Is(access.Auth, olderAuth);

    private static string? OtherSignIns(UniFiGuestAccess access)
    {
        var ways = new List<string>();
        if (SignsInWith(access, access.VoucherEnabled, "voucher")) ways.Add("Voucher");
        if (SignsInWith(access, access.PaymentEnabled, "payment")) ways.Add("Payment");
        if (SignsInWith(access, access.RadiusEnabled, "radius")) ways.Add("RADIUS");
        if (SignsInWith(access, access.FacebookEnabled, "facebook")) ways.Add("Facebook");
        if (Is(access.Auth, "custom")) ways.Add("External Portal Server");
        return ways.Count == 0 ? null : string.Join(", ", ways);
    }

    private static TimeSpan? AccessLasts(UniFiGuestAccess access)
    {
        // Never the number and unit first: a console set to one of its preset times keeps old ones beside it.
        // Widened first: a console holds any number here, and the product can pass what an int does.
        var minutes = access.ExpireMinutes ?? (long)(access.ExpireNumber ?? 0) * (access.ExpireUnit ?? 0);
        return minutes is > 0 and < 60L * 24 * 365 * 100 ? TimeSpan.FromMinutes(minutes) : null;
    }

    private static bool Is(string? value, string expected) => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
}
