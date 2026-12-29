namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// Each UniFi device's directly connected clients, from the console's client list: a wireless client counts on its
/// AP, a wired one on the switch or gateway port it plugs into. Keyed by lowercase colon MAC.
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
}
