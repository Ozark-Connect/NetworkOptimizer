using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.ClientIcons;
using NetworkOptimizer.Web.Services.Monitoring.BandwidthHogs;
using NetworkOptimizer.Web.Services.Monitoring.LiveTraffic;

namespace NetworkOptimizer.Web.Services;

/// <summary>The All Clients table's sortable columns.</summary>
public enum AllClientsSort { Name, Type, Ip, Via, Network, Signal, WanDown, WanUp, Down, Up, LinkSpeed }

/// <summary>What All Clients filters by value. A name in the table opens its client, so it filters from its header alone.</summary>
// New fields go last: a tab saves its filters by number, and one added earlier would shift them.
public enum AllClientsField { Type, Network, Via, Name, Band }

/// <summary>One picked value: keep only matching clients, or with <see cref="Exclude"/>, drop them.</summary>
public sealed record AllClientsFilter(AllClientsField Field, string Value, bool Exclude = false) : IValueFilter<AllClientsField>;

/// <summary>One client in the All Clients table. <see cref="Live"/> is null while it is offline or not on the map yet.</summary>
public sealed record AllClientsRow(string? Mac, string? Ip, string Name, bool IsWired, bool IsOnline,
    ClientDeviceCategory Type, string? Vendor, HogClient? Live, HopType? Vpn = null, string? VpnProtocol = null)
{
    public string Key => Mac ?? Ip ?? Name;

    /// <summary>Client Performance has nothing to show for the Gateway's own VPN and Teleport clients.</summary>
    public bool OpensClientPerformance => Vpn is not (HopType.Vpn or HopType.Teleport);

    /// <summary>Neither wired nor over a tunnel.</summary>
    public bool IsWifi => !IsWired && Vpn == null;

    /// <summary>The type as shown, null when nothing says what the client is. A tunnel's kind is all that is known of its client.</summary>
    public string? TypeName => Vpn switch
    {
        HopType.Tailscale => "Tailscale",
        HopType.Teleport => "Teleport",
        HopType.Vpn => VpnProtocol ?? "VPN",
        _ => Type == ClientDeviceCategory.Unknown ? null : Type.GetDisplayName(),
    };
}

/// <summary>The All Clients table's rows, filters, and order.</summary>
public static class AllClientsTable
{
    /// <summary>
    /// One row per client: the console's list, plus clients only the LAN map has, which are those with no address
    /// yet. A client listed under two addresses keeps its online entry.
    /// </summary>
    public static List<AllClientsRow> Build(IEnumerable<ClientDashboardService.SelectableClient> clients,
        IReadOnlyDictionary<string, HogClient> live, ClientIconMap icons, Func<string, string?> vendorOf,
        IReadOnlyDictionary<string, TunnelClientRates>? tunnels = null, string? gateway = null)
    {
        var rows = new Dictionary<string, AllClientsRow>(StringComparer.OrdinalIgnoreCase);
        var listed = clients.OrderByDescending(c => c.IsOnline).ToList();
        foreach (var c in listed)
        {
            var mac = string.IsNullOrEmpty(c.Mac) ? null : ClientIconMap.NormalizeMac(c.Mac);
            var now = !c.IsOnline ? null
                : c.Vpn is { } vpn ? TunnelLive(vpn, tunnels?.GetValueOrDefault(c.Ip), tunnels != null, gateway, listed)
                : mac != null ? live.GetValueOrDefault(mac) : null;
            rows.TryAdd(mac ?? c.Ip, new AllClientsRow(mac, c.Ip, c.Name, c.IsWired && c.Vpn == null, c.IsOnline, icons.CategoryFor(mac),
                mac == null ? null : vendorOf(mac), now, c.Vpn, c.VpnProtocol));
        }
        foreach (var (mac, now) in live)
            if (string.IsNullOrEmpty(now.Ip))
                rows.TryAdd(mac, new AllClientsRow(mac, null, now.Name ?? mac, now.IsWired, true, icons.CategoryFor(mac), vendorOf(mac), now));
        return rows.Values.ToList();
    }

    /// <summary>
    /// A tunnel client's rates and what it comes through. Its own VPN and Teleport clients end at the Gateway, which
    /// sees all their flows: none is idle. A Tailscale device with none is unknown, since its traffic may be relayed.
    /// </summary>
    private static HogClient? TunnelLive(HopType vpn, TunnelClientRates? rates, bool ratesArrive, string? gateway,
        List<ClientDashboardService.SelectableClient> clients)
    {
        if (vpn == HopType.Tailscale)
            return rates == null ? null : Live(clients.FirstOrDefault(c => c.Ip == rates.ViaIp)?.Name ?? rates.Via, rates.ViaIp);
        if (ratesArrive) rates ??= new TunnelClientRates(0, 0, 0, 0);
        return rates == null && gateway == null ? null : Live(gateway, null);

        HogClient Live(string? via, string? viaIp) => new()
        {
            ViaDevice = via, ViaDeviceIp = viaIp,
            DownBps = rates?.DownBps, UpBps = rates?.UpBps,
            // Only the Gateway's own clients are at zero without an internet flow. Never zero for a Tailscale device:
            // its encrypted tunnel can hold internet traffic that no flow names.
            WanDownBps = rates?.WanDownBps ?? (rates != null && vpn != HopType.Tailscale ? 0 : null),
            WanUpBps = rates?.WanUpBps ?? (rates != null && vpn != HopType.Tailscale ? 0 : null),
        };
    }

    /// <summary>
    /// What a column's editor offers: each value with how many clients carry it under every other filter, this column's
    /// own set aside so a second value can be added. A value the other filters leave nobody with is Hidden. Never capped:
    /// the editor takes no typed value here, so a client left out could not be picked.
    /// </summary>
    public static List<LiveFacetValue> Facets(IReadOnlyList<AllClientsRow> rows, bool? wired, string? search,
        IReadOnlyCollection<AllClientsFilter> filters, AllClientsField field, bool? online = null)
    {
        var others = filters.Where(f => f.Field != field).ToList();
        return LiveTrafficStore.WithHidden(
            LiveTrafficStore.CountFacets(Filter(rows, wired, search, others, online).Select(r => FilterValueOf(r, field)), int.MaxValue),
            rows.Select(r => FilterValueOf(r, field)), int.MaxValue);
    }

    /// <summary>
    /// The rows a picked connection, online or offline, the search, and the picked values leave. A connection no client has any more
    /// filters nothing: its control would no longer show it. Picked values show as chips and always filter, values of
    /// one column adding up.
    /// </summary>
    public static List<AllClientsRow> Filter(IReadOnlyList<AllClientsRow> rows, bool? wired, string? search,
        IReadOnlyCollection<AllClientsFilter>? filters = null, bool? online = null)
    {
        wired = EffectiveWired(rows, wired);
        online = EffectiveOnline(rows, online);
        var query = string.IsNullOrWhiteSpace(search) ? null : new ClientSearch(search);
        var words = (search ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new ClientSearch(w)).ToList();
        return rows.Where(r => (wired == null || (wired.Value ? r.IsWired : r.IsWifi))
            && (online == null || r.IsOnline == online)
            && (query == null || Matches(r, query) || words.All(w => Matches(r, w)))
            && (filters == null || Passes(r, filters))).ToList();
    }

    /// <summary>The client's value in a column that filters, null when it has none.</summary>
    public static string? ValueOf(AllClientsRow r, AllClientsField field) => field switch
    {
        AllClientsField.Type => r.TypeName,
        AllClientsField.Network => r.Live?.Network,
        AllClientsField.Name => r.Name,
        AllClientsField.Band => r.Live?.Band is { Length: > 0 } band ? $"{band} GHz" : null,
        _ => r.Live?.ViaDevice,
    };

    /// <summary>As <see cref="ValueOf"/>, with a name for a client of no known type, so those can be picked too.</summary>
    private static string? FilterValueOf(AllClientsRow r, AllClientsField field) =>
        ValueOf(r, field) ?? (field == AllClientsField.Type ? ClientDeviceCategory.Unknown.GetDisplayName() : null);

    private static bool Passes(AllClientsRow r, IReadOnlyCollection<AllClientsFilter> filters) =>
        filters.GroupBy(f => (f.Field, f.Exclude)).All(g =>
            g.Any(f => string.Equals(f.Value, FilterValueOf(r, f.Field), StringComparison.OrdinalIgnoreCase)) != g.Key.Exclude);

    public static bool? EffectiveWired(IEnumerable<AllClientsRow> rows, bool? picked) =>
        picked != null && rows.Any(r => picked.Value ? r.IsWired : r.IsWifi) ? picked : null;

    public static bool? EffectiveOnline(IEnumerable<AllClientsRow> rows, bool? picked) =>
        picked != null && rows.Any(r => r.IsOnline == picked) ? picked : null;

    private static bool Matches(AllClientsRow r, ClientSearch query) =>
        query.Matches(r.Name, r.Mac, r.Vendor, r.Ip, r.TypeName,
            r.Vpn != null ? "VPN" : r.IsWired ? "Wired" : "Wi-Fi", r.IsWifi ? "Wireless WiFi" : null,
            r.Live?.Network, r.Live?.Ssid, r.Live?.ViaDevice, r.Live?.ViaPort, r.Live?.ViaPortName,
            ValueOf(r, AllClientsField.Band));

    /// <summary>Text columns start A to Z; signal, link speed, and rates start strongest or busiest first.</summary>
    public static bool StartsDescending(AllClientsSort sort) => sort >= AllClientsSort.Signal;

    /// <summary>
    /// Whether the column has anything to sort by yet. Before the first live rates, and while they all read zero after a
    /// restart, a rate column leaves every client tied and the order is only their names.
    /// A VPN client's rate says nothing about the others: it comes from the Gateway's flows, on its own.
    /// </summary>
    public static bool HasOrder(IEnumerable<AllClientsRow> rows, AllClientsSort sort) => sort switch
    {
        AllClientsSort.WanDown => rows.Any(r => r.Vpn == null && r.Live?.WanDownBps > 0),
        AllClientsSort.WanUp => rows.Any(r => r.Vpn == null && r.Live?.WanUpBps > 0),
        AllClientsSort.Down => rows.Any(r => r.Vpn == null && r.Live?.DownBps > 0),
        AllClientsSort.Up => rows.Any(r => r.Vpn == null && r.Live?.UpBps > 0),
        AllClientsSort.Via or AllClientsSort.Network or AllClientsSort.Signal or AllClientsSort.LinkSpeed => rows.Any(r => r.Live != null),
        _ => true,
    };

    /// <summary>
    /// Sorted by the column alone, then by name. A client with no value for it comes last, either way round. Never
    /// online first, as the client selector has it: the column would then run twice, once per group.
    /// </summary>
    public static List<AllClientsRow> Sort(IEnumerable<AllClientsRow> rows, AllClientsSort sort, bool descending)
    {
        IOrderedEnumerable<AllClientsRow> By<T>(Func<AllClientsRow, T?> value, IComparer<T?>? comparer = null)
        {
            var known = rows.OrderBy(r => value(r) is null);
            return descending ? known.ThenByDescending(value, comparer) : known.ThenBy(value, comparer);
        }
        var text = StringComparer.OrdinalIgnoreCase;
        var sorted = sort switch
        {
            AllClientsSort.Type => By(r => r.TypeName, text),
            AllClientsSort.Ip => By(r => r.Ip == null ? null : NetworkUtilities.IpSortKey(r.Ip), StringComparer.Ordinal),
            AllClientsSort.Via => By(r => r.Live?.ViaDevice, text),
            AllClientsSort.Network => By(r => r.Live?.Network, text),
            AllClientsSort.Signal => By(r => (double?)r.Live?.SignalDbm),
            AllClientsSort.LinkSpeed => By(r => (double?)(r.Live?.LinkDownKbps ?? r.Live?.LinkUpKbps)),
            AllClientsSort.WanDown => By(r => r.Live?.WanDownBps),
            AllClientsSort.WanUp => By(r => r.Live?.WanUpBps),
            AllClientsSort.Down => By(r => r.Live?.DownBps),
            AllClientsSort.Up => By(r => r.Live?.UpBps),
            _ => By<string>(r => r.Name, text),
        };
        return sorted.ThenBy(r => r.Name, text).ThenBy(r => r.Key, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The keys to find a page again by once the list changes: its own rows and those after, then the ones before,
    /// nearest first. Null on page 1, which is the top of whatever list there is.
    /// </summary>
    public static List<string>? Spot(IReadOnlyList<string> keys, int page, int pageSize)
    {
        var start = (Math.Clamp(page, 1, Math.Max(1, (keys.Count + pageSize - 1) / pageSize)) - 1) * pageSize;
        return start == 0 ? null : [.. keys.Skip(start), .. keys.Take(start).Reverse()];
    }

    /// <summary>The page holding the first of a <see cref="Spot"/>'s rows that is still listed; 1 when none is.</summary>
    public static int PageHolding(IReadOnlyList<string> spot, IReadOnlyList<string> keys, int pageSize)
    {
        var places = keys.Select((key, i) => (key, i)).ToDictionary(p => p.key, p => p.i);
        foreach (var key in spot)
            if (places.TryGetValue(key, out var at)) return at / pageSize + 1;
        return 1;
    }
}
