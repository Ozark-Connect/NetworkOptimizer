using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Audit.Models;

/// <summary>
/// One client as the audit knows it from the live list and the client history, with how far its address and MAC can
/// be relied on.
/// </summary>
public sealed record KnownClient
{
    /// <summary>A private MAC seen this long is treated as kept: the device is not rotating it.</summary>
    private static readonly TimeSpan SettledPrivateMac = TimeSpan.FromDays(90);

    /// <summary>MAC in lower case with colons.</summary>
    public required string Mac { get; init; }

    /// <summary>The name UniFi Network shows, or the MAC when it has none.</summary>
    public required string Name { get; init; }

    /// <summary>The network it is on, or was last on; null when unknown.</summary>
    public string? NetworkId { get; init; }

    /// <summary>Its current or last address.</summary>
    public string? Ip { get; init; }

    /// <summary>Whether <see cref="Ip"/> can be from another network than <see cref="NetworkId"/>.</summary>
    public bool IpMayBeFromAnotherNetwork { get; init; }

    /// <summary>Its address, or null when that is left over from another network than the one given.</summary>
    public string? IpOn(NetworkInfo network) =>
        Ip != null && IpMayBeFromAnotherNetwork && !network.SubnetsFor(IpFamily.IPv4).Any(s => NetworkUtilities.IsIpInEntry(Ip, s)) ? null : Ip;

    /// <summary>Its fixed IP, or null when it has none.</summary>
    public string? FixedIp { get; init; }

    /// <summary>First and last seen, Unix seconds; 0 when unknown.</summary>
    public long FirstSeen { get; init; }

    /// <inheritdoc cref="FirstSeen"/>
    public long LastSeen { get; init; }

    /// <summary>
    /// The address the device can be counted on to keep: its fixed IP, when its MAC is the maker's or a private one
    /// it has kept for 90 days. Null otherwise, since a new private MAC leaves the fixed IP behind.
    /// </summary>
    public string? LastingAddress =>
        FixedIp != null && (!MacAddressUtilities.IsLocallyAdministered(Mac)
            || (FirstSeen > 0 && LastSeen - FirstSeen >= (long)SettledPrivateMac.TotalSeconds))
            ? FixedIp : null;

    /// <summary>Every known client by MAC. The live list wins; history fills in devices that are offline.</summary>
    public static Dictionary<string, KnownClient> Index(
        IEnumerable<UniFiClientResponse>? clients, IEnumerable<UniFiClientDetailResponse>? history)
    {
        var known = new Dictionary<string, KnownClient>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in clients ?? [])
        {
            if (string.IsNullOrEmpty(c.Mac)) continue;
            var mac = MacAddressUtilities.Normalize(c.Mac);
            known.TryAdd(mac, new KnownClient
            {
                Mac = mac,
                Name = FirstText(c.Name, c.Hostname) ?? mac,
                NetworkId = FirstText(c.NetworkId),
                Ip = c.BestIp,
                FixedIp = c.UseFixedIp ? FirstText(c.FixedIp) : null,
                FirstSeen = c.FirstSeen,
                LastSeen = c.LastSeen,
            });
        }
        foreach (var h in history ?? [])
        {
            if (string.IsNullOrEmpty(h.Mac)) continue;
            var mac = MacAddressUtilities.Normalize(h.Mac);
            known.TryAdd(mac, new KnownClient
            {
                Mac = mac,
                Name = FirstText(h.Name, h.DisplayName, h.Hostname) ?? mac,
                NetworkId = FirstText(h.OfflineNetworkId),
                Ip = h.BestIp,
                IpMayBeFromAnotherNetwork = h.OverrideDiffersFromLast,
                FixedIp = h.UseFixedIp ? FirstText(h.FixedIp) : null,
                FirstSeen = h.FirstSeen,
                LastSeen = h.LastSeen,
            });
        }
        return known;
    }

    private static string? FirstText(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
