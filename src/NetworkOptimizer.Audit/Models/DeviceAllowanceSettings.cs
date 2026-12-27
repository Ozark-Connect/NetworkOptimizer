namespace NetworkOptimizer.Audit.Models;

/// <summary>
/// Settings for allowing certain device types on main/corporate networks
/// without triggering warnings. These devices will be reported as Informational
/// instead of Recommended when found on non-IoT networks. They never apply on Management, Management Access,
/// or Server networks, where these devices are Critical, unless the audit only inferred the Management network.
/// </summary>
public class DeviceAllowanceSettings
{
    /// <summary>
    /// Allow Apple streaming devices (Apple TV, HomePod) on main network.
    /// </summary>
    public bool AllowAppleStreamingOnMainNetwork { get; set; } = false;

    /// <summary>
    /// Allow all streaming devices (Apple TV, Roku, Fire TV, Chromecast) on main network.
    /// </summary>
    public bool AllowAllStreamingOnMainNetwork { get; set; } = false;

    /// <summary>
    /// Allow name-brand Smart TVs (LG, Samsung, Sony) on main network.
    /// </summary>
    public bool AllowNameBrandTVsOnMainNetwork { get; set; } = false;

    /// <summary>
    /// Allow all Smart TVs on main network.
    /// </summary>
    public bool AllowAllTVsOnMainNetwork { get; set; } = false;

    /// <summary>
    /// Allow media players (AV receivers, soundbars, media centers) on main network.
    /// </summary>
    public bool AllowMediaPlayersOnMainNetwork { get; set; } = false;

    /// <summary>
    /// Allow printers on main network. When false, printers on main network
    /// will be flagged as Informational (should move to IoT or Printer VLAN).
    /// </summary>
    public bool AllowPrintersOnMainNetwork { get; set; } = true;

    /// <summary>
    /// Vendors the site adds to the built-in cloud list (<see cref="Services.CloudSecurityVendors"/>). Their cameras
    /// and security systems need the internet, so they belong on an IoT VLAN, not a Security VLAN.
    /// </summary>
    public IReadOnlyList<string> CloudSecurityVendors { get; set; } = [];

    /// <summary>
    /// Check if a streaming device should be allowed on main network based on vendor.
    /// </summary>
    public bool IsStreamingDeviceAllowed(string? vendor)
    {
        if (AllowAllStreamingOnMainNetwork)
            return true;

        if (AllowAppleStreamingOnMainNetwork &&
            !string.IsNullOrEmpty(vendor) &&
            vendor.Contains("Apple", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    /// <summary>
    /// Check if a smart speaker should be allowed on main network based on vendor.
    /// Smart speakers are covered by AllowMediaPlayersOnMainNetwork (they are media devices).
    /// Apple HomePods are also covered by AllowAppleStreamingOnMainNetwork.
    /// </summary>
    public bool IsSmartSpeakerAllowed(string? vendor)
    {
        if (AllowMediaPlayersOnMainNetwork)
            return true;

        if (AllowAppleStreamingOnMainNetwork &&
            !string.IsNullOrEmpty(vendor) &&
            vendor.Contains("Apple", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    /// <summary>
    /// Check if a Smart TV should be allowed on main network based on vendor.
    /// Note: Apple TV is categorized as SmartTV (dev_type_id=47) by UniFi, so we
    /// also check AllowAppleStreamingOnMainNetwork here.
    /// </summary>
    public bool IsSmartTVAllowed(string? vendor)
    {
        if (AllowAllTVsOnMainNetwork)
            return true;

        // Apple TV is categorized as SmartTV by UniFi fingerprint (dev_type_id=47)
        // so respect the Apple streaming allowance setting
        if (AllowAppleStreamingOnMainNetwork &&
            !string.IsNullOrEmpty(vendor) &&
            vendor.Contains("Apple", StringComparison.OrdinalIgnoreCase))
            return true;

        if (AllowNameBrandTVsOnMainNetwork && !string.IsNullOrEmpty(vendor))
        {
            if (vendor.Contains("LG", StringComparison.OrdinalIgnoreCase) ||
                vendor.Contains("Samsung", StringComparison.OrdinalIgnoreCase) ||
                vendor.Contains("Sony", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Check if a media player should be allowed on main network.
    /// Media players include AV receivers, soundbars, and media center devices.
    /// </summary>
    public bool IsMediaPlayerAllowed()
    {
        return AllowMediaPlayersOnMainNetwork;
    }

    /// <summary>
    /// Default settings with no allowances.
    /// </summary>
    public static DeviceAllowanceSettings Default => new();
}
