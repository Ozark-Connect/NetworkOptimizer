namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// Each UniFi device's directly connected clients, from the console's client list: a wireless client counts on its
/// AP, a wired one on the switch or gateway port it plugs into. Keyed by lowercase colon MAC. A gateway's own count
/// is the site's (<see cref="Site"/>): every client reaches the network through it.
/// </summary>
public static class DeviceClientCounts
{
    /// <param name="clients">Each client's wired flag, AP MAC, switch MAC, and own MAC.</param>
    public static Dictionary<string, int> Count(IEnumerable<(bool IsWired, string? ApMac, string? SwMac, string? Mac)> clients)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in clients)
        {
            if (string.IsNullOrEmpty(c.Mac)) continue;
            var host = c.IsWired ? c.SwMac : c.ApMac;
            if (string.IsNullOrEmpty(host)) continue;
            var key = host.Trim().ToLowerInvariant().Replace('-', ':');
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        return counts;
    }

    /// <summary>An access point's (or a Wi-Fi gateway's) client count on one radio, on <c>device_health</c>: the band key follows.</summary>
    public const string BandFieldPrefix = "client_count_";

    private static readonly (string Band, string Key)[] BandKeys = [("2.4ghz", "2g"), ("5ghz", "5g"), ("6ghz", "6g")];

    /// <summary>Every per-band client count field, in band order.</summary>
    public static readonly IReadOnlyList<string> BandFields = BandKeys.Select(b => BandFieldPrefix + b.Key).ToList();

    /// <summary>Wireless clients per AP and band. An MLO client counts once, on the band the console lists it on.</summary>
    /// <param name="clients">Each wireless client's AP MAC, band ("2.4ghz", "5ghz", "6ghz"), and own MAC.</param>
    public static Dictionary<(string ApMac, string Band), int> CountByBand(IEnumerable<(string? ApMac, string Band, string? Mac)> clients) =>
        clients.Where(c => !string.IsNullOrEmpty(c.Mac) && !string.IsNullOrEmpty(c.ApMac) && c.Band.Length > 0)
            .GroupBy(c => (c.ApMac!.Trim().ToLowerInvariant().Replace('-', ':'), c.Band))
            .ToDictionary(g => g.Key, g => g.Count());

    /// <summary>
    /// One AP's field per radio it has, zero included, so a band that loses its last client draws a drop. Never a field
    /// for a band it has no radio on: that would chart as a radio with no clients.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, object>> FieldsByBand(
        string apMac, IEnumerable<string> radioBands, IReadOnlyDictionary<(string ApMac, string Band), int> counts)
    {
        var mac = apMac.Trim().ToLowerInvariant().Replace('-', ':');
        var has = radioBands.ToHashSet();
        return BandKeys.Where(b => has.Contains(b.Band))
            .Select(b => new KeyValuePair<string, object>(BandFieldPrefix + b.Key, (long)counts.GetValueOrDefault((mac, b.Band))));
    }

    /// <summary>The site's clients, wired and wireless: each MAC once.</summary>
    public static int Site(IEnumerable<string?> clientMacs) =>
        clientMacs.Where(m => !string.IsNullOrEmpty(m)).Select(m => m!.Trim().ToLowerInvariant().Replace('-', ':')).Distinct().Count();
}
