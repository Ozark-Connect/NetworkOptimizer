using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Web.Services.ClientIcons;
using NetworkOptimizer.Web.Services.Monitoring.BandwidthHogs;

namespace NetworkOptimizer.Web.Services;

/// <summary>The All Clients table's sortable columns.</summary>
public enum AllClientsSort { Name, Type, Ip, Via, Network, Signal, WanDown, WanUp, Down, Up }

/// <summary>One client in the All Clients table. <see cref="Live"/> is null while it is offline or not on the map yet.</summary>
public sealed record AllClientsRow(string? Mac, string? Ip, string Name, bool IsWired, bool IsOnline,
    ClientDeviceCategory Type, string? Vendor, HogClient? Live)
{
    public string Key => Mac ?? Ip ?? Name;

    /// <summary>The device type as shown, null when nothing says what the client is.</summary>
    public string? TypeName => Type == ClientDeviceCategory.Unknown ? null : Type.GetDisplayName();
}

/// <summary>The All Clients table's rows, filters, and order.</summary>
public static class AllClientsTable
{
    /// <summary>
    /// One row per client: the client selector's list, plus clients only the LAN map has, which are those with no
    /// address yet. The selector lists by address, so a client whose address changed is in it twice: its online
    /// entry is the one kept.
    /// </summary>
    public static List<AllClientsRow> Build(IEnumerable<ClientDashboardService.SelectableClient> clients,
        IReadOnlyDictionary<string, HogClient> live, ClientIconMap icons, Func<string, string?> vendorOf)
    {
        var rows = new Dictionary<string, AllClientsRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in clients.OrderByDescending(c => c.IsOnline))
        {
            var mac = string.IsNullOrEmpty(c.Mac) ? null : ClientIconMap.NormalizeMac(c.Mac);
            var now = c.IsOnline && mac != null ? live.GetValueOrDefault(mac) : null;
            rows.TryAdd(mac ?? c.Ip, new AllClientsRow(mac, c.Ip, c.Name, c.IsWired, c.IsOnline, icons.CategoryFor(mac),
                mac == null ? null : vendorOf(mac), now));
        }
        foreach (var (mac, now) in live)
            if (string.IsNullOrEmpty(now.Ip))
                rows.TryAdd(mac, new AllClientsRow(mac, null, now.Name ?? mac, now.IsWired, true, icons.CategoryFor(mac), vendorOf(mac), now));
        return rows.Values.ToList();
    }

    /// <summary>The device types present, by name with Unknown last, each with its count.</summary>
    public static List<(ClientDeviceCategory Type, int Count)> PresentTypes(IEnumerable<AllClientsRow> rows) =>
        rows.GroupBy(r => r.Type)
            .Select(g => (Type: g.Key, Count: g.Count()))
            .OrderBy(t => t.Type == ClientDeviceCategory.Unknown)
            .ThenBy(t => t.Type.GetDisplayName(), StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// The rows a picked connection, a picked type, and the search leave. A pick no client has any more filters
    /// nothing, so a refresh never strands the table on an empty list.
    /// </summary>
    public static List<AllClientsRow> Filter(IReadOnlyList<AllClientsRow> rows, bool? wired, ClientDeviceCategory? type, string? search)
    {
        wired = EffectiveWired(rows, wired);
        type = EffectiveType(rows, type);
        var query = string.IsNullOrWhiteSpace(search) ? null : new ClientSearch(search);
        var words = (search ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new ClientSearch(w)).ToList();
        return rows.Where(r => (wired == null || r.IsWired == wired) && (type == null || r.Type == type)
            && (query == null || Matches(r, query) || words.All(w => Matches(r, w)))).ToList();
    }

    public static bool? EffectiveWired(IEnumerable<AllClientsRow> rows, bool? picked) =>
        picked != null && rows.Any(r => r.IsWired == picked) ? picked : null;

    public static ClientDeviceCategory? EffectiveType(IEnumerable<AllClientsRow> rows, ClientDeviceCategory? picked) =>
        picked != null && rows.Any(r => r.Type == picked) ? picked : null;

    private static bool Matches(AllClientsRow r, ClientSearch query) =>
        query.Matches(r.Name, r.Mac, r.Vendor, r.Ip, r.TypeName, r.IsWired ? "Wired" : "Wi-Fi", r.IsWired ? null : "Wireless WiFi",
            r.Live?.Network, r.Live?.Ssid, r.Live?.ViaDevice, r.Live?.ViaPort,
            r.Live?.Band is { } band ? $"{band} GHz" : null);

    /// <summary>Text columns start A to Z; signal and rates start strongest or busiest first.</summary>
    public static bool StartsDescending(AllClientsSort sort) => sort >= AllClientsSort.Signal;

    /// <summary>Sorted, with online clients first and a client with no value for the column after those with one, either way round.</summary>
    public static List<AllClientsRow> Sort(IEnumerable<AllClientsRow> rows, AllClientsSort sort, bool descending)
    {
        var online = rows.OrderByDescending(r => r.IsOnline);
        IOrderedEnumerable<AllClientsRow> By<T>(Func<AllClientsRow, T?> value, IComparer<T?>? comparer = null)
        {
            var known = online.ThenBy(r => value(r) is null);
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
            AllClientsSort.WanDown => By(r => r.Live?.WanDownBps),
            AllClientsSort.WanUp => By(r => r.Live?.WanUpBps),
            AllClientsSort.Down => By(r => r.Live?.DownBps),
            AllClientsSort.Up => By(r => r.Live?.UpBps),
            _ => By<string>(r => r.Name, text),
        };
        return sorted.ThenBy(r => r.Name, text).ThenBy(r => r.Key, StringComparer.Ordinal).ToList();
    }
}
