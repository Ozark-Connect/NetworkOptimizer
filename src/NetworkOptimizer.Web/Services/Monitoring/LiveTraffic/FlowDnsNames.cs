namespace NetworkOptimizer.Web.Services.Monitoring.LiveTraffic;

/// <summary>One answered lookup: the name asked for, and how the resolver answered.</summary>
internal sealed record DnsLookup(string Name, string QType, string ServerIp, double LatencyMs, DateTime SeenAt, DateTime Expires);

/// <summary>
/// The names DNS gave each address, per client and across the site. One address often serves many names (a reverse
/// proxy, a CDN), so another client's lookup never says which of them a flow is for. Not thread-safe: the store's lock covers it.
/// </summary>
internal sealed class FlowDnsNames(int max)
{
    /// <summary>A lookup this close before a flow is the flow's own, whatever else the client looked up on that address.</summary>
    private static readonly TimeSpan JustBefore = TimeSpan.FromSeconds(10);

    /// <summary>A flow and its lookup reach the server in batches of a few seconds, with ages in whole seconds.</summary>
    private static readonly TimeSpan BatchSlack = TimeSpan.FromSeconds(5);

    /// <summary>The newest lookup of an address, and until when an earlier one under another name is still good.</summary>
    private sealed class Entry
    {
        public required DnsLookup Newest;
        public DateTime OtherNameUntil = DateTime.MinValue;

        public bool OnlyName(DateTime now) => Newest.Expires > now && OtherNameUntil <= now;
        public bool Stale(DateTime now) => Newest.Expires <= now && OtherNameUntil <= now;
    }

    private readonly Dictionary<string, Entry> _site = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Client, string Address), Entry> _own = new();

    /// <summary>Notes one answer. A client is kept under its address and its MAC: it may look up over IPv4 and connect over IPv6.</summary>
    public void Note(string clientIp, string clientMac, string address, DnsLookup lookup)
    {
        Note(_site, address, lookup);
        if (clientIp.Length > 0) Note(_own, (clientIp, address), lookup);
        if (clientMac.Length > 0) Note(_own, (clientMac, address), lookup);
    }

    private void Note<TKey>(Dictionary<TKey, Entry> names, TKey key, DnsLookup lookup) where TKey : notnull
    {
        if (!names.TryGetValue(key, out var entry))
        {
            if (names.Count < max) names[key] = new Entry { Newest = lookup };
            return;
        }
        if (!string.Equals(entry.Newest.Name.TrimEnd('.'), lookup.Name.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
            && entry.Newest.Expires > entry.OtherNameUntil)
            entry.OtherNameUntil = entry.Newest.Expires;
        entry.Newest = lookup;
    }

    /// <summary>
    /// The client's own lookup for a flow that began at <paramref name="started"/> (null when its start is unknown).
    /// Null when the lookup came after the flow, or when the client has two names for the address and neither was just before.
    /// </summary>
    public DnsLookup? Own(string clientIp, string clientMac, string address, DateTime? started, DateTime now)
    {
        if (started is not { } start) return null;
        var entry = _own.GetValueOrDefault((clientIp, address));
        if (clientMac.Length > 0 && _own.GetValueOrDefault((clientMac, address)) is { } byMac
            && (entry == null || byMac.Newest.SeenAt > entry.Newest.SeenAt))
            entry = byMac;
        if (entry == null || entry.Newest.Expires <= now || entry.Newest.SeenAt > start + BatchSlack) return null;
        return start - entry.Newest.SeenAt <= JustBefore || entry.OnlyName(now) ? entry.Newest : null;
    }

    /// <summary>The address's name when every client's lookups agree on one, else null.</summary>
    public DnsLookup? Only(string address, DateTime now) =>
        _site.TryGetValue(address, out var entry) && entry.OnlyName(now) ? entry.Newest : null;

    public void Prune(DateTime now)
    {
        Prune(_site, now);
        Prune(_own, now);
    }

    private void Prune<TKey>(Dictionary<TKey, Entry> names, DateTime now) where TKey : notnull
    {
        if (names.Count <= max / 2) return;
        foreach (var key in names.Where(kv => kv.Value.Stale(now)).Select(kv => kv.Key).ToList())
            names.Remove(key);
    }

    public void Clear()
    {
        _site.Clear();
        _own.Clear();
    }
}