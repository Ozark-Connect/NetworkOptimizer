using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.ApAgent;

namespace NetworkOptimizer.Web.Services.GuestWifi;

/// <summary>
/// The security each guest used. Most networks have one for everyone. Enhanced Open with Transition has two, and the
/// console does not say which a device took: only an access point's agent does.
/// </summary>
public sealed class GuestSecurity(IReadOnlyList<GuestNetwork> networks, IReadOnlyList<OpenNetworkSighting> sightings)
{
    public const string Open = "Open";
    public const string EnhancedOpen = "Enhanced Open";

    /// <summary>A join is stamped by another clock than the sighting after it.</summary>
    private static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(2);

    private readonly Dictionary<string, GuestNetwork> _networks = networks.ToDictionary(n => n.Id);
    private readonly ILookup<(string, string), OpenNetworkSighting> _sightings = sightings.ToLookup(s => (s.ClientMac, s.Ssid));

    /// <summary>What every guest on the network uses, or null when it is each device's choice.</summary>
    public static string? OfNetwork(UniFiWlanConfig wlan)
    {
        if (!string.Equals(wlan.Security, "open", StringComparison.OrdinalIgnoreCase)) return GuestNetworks.SecurityName(wlan);
        return wlan.Wpa3Support != true ? Open : wlan.Wpa3Transition == true ? null : EnhancedOpen;
    }

    /// <summary>What a device that joined at this time used. Null when nothing says.</summary>
    /// <param name="joined">It got on. A failed attempt on a transition network leaves no trace of which it tried.</param>
    public string? Of(string mac, string? networkId, DateTime at, bool joined = true)
    {
        if (networkId == null || !_networks.TryGetValue(networkId, out var network)) return null;
        if (network.Security != null || !joined) return network.Security;
        // A sighting from before this join was an earlier visit.
        return _sightings[(mac, network.Name)].FirstOrDefault(s => s.LastSeenAt >= at - ClockSlack) is { } seen
            ? seen.Owe ? EnhancedOpen : Open : null;
    }
}
