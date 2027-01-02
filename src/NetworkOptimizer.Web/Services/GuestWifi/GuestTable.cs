using Microsoft.AspNetCore.WebUtilities;
using NetworkOptimizer.Web.Services.Monitoring.LiveTraffic;

namespace NetworkOptimizer.Web.Services.GuestWifi;

/// <summary>The Guests table's columns.</summary>
public enum GuestSort { Guest, Network, Status, AccessPoint, SignedIn, AccessEnds, Data, GuestType, Security }

/// <summary>What the Guests table filters by value.</summary>
// New fields go last: a tab saves its filters by number, and one added earlier would shift them.
public enum GuestField { Guest, Network, Status, AccessPoint, GuestType, Security }

/// <summary>One picked value: keep only matching guests, or with <see cref="Exclude"/>, drop them.</summary>
public sealed record GuestFilter(GuestField Field, string Value, bool Exclude = false) : IValueFilter<GuestField>;

/// <summary>The Guests table's filters and order.</summary>
public static class GuestTable
{
    /// <summary>The column's name on screen.</summary>
    public static string FieldLabel(GuestField field) => field switch
    {
        GuestField.Network => "Wi-Fi Network",
        GuestField.AccessPoint => "Access Point",
        GuestField.GuestType => "Guest Type",
        _ => field.ToString(),
    };

    public static string? ValueOf(GuestRow row, GuestField field) => field switch
    {
        GuestField.Guest => row.Name,
        GuestField.Network => row.Network,
        GuestField.Status => row.StatusName,
        GuestField.AccessPoint => row.AccessPoint,
        GuestField.Security => row.Security,
        _ => row.GuestType,
    };

    /// <summary>The rows the search and the picked values leave. Values of one column add up.</summary>
    public static List<GuestRow> Filter(IEnumerable<GuestRow> rows, string? search, IReadOnlyCollection<GuestFilter> filters)
    {
        var query = string.IsNullOrWhiteSpace(search) ? null : new ClientSearch(search);
        var words = (search ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(w => new ClientSearch(w)).ToList();
        return rows.Where(r => (query == null || Matches(r, query) || words.All(w => Matches(r, w)))
            && filters.GroupBy(f => (f.Field, f.Exclude)).All(g =>
                g.Any(f => ValueFilters<GuestField>.Same(f.Value, ValueOf(r, f.Field) ?? "")) != g.Key.Exclude)).ToList();
    }

    private static bool Matches(GuestRow r, ClientSearch query) =>
        query.Matches(r.Name, r.Mac, null, r.Ip, r.Network, r.StatusName, r.AccessPoint, r.GuestType, r.Security);

    /// <summary>What a column's editor offers, each value counted under the other columns' filters.</summary>
    public static List<LiveFacetValue> Facets(IReadOnlyList<GuestRow> rows, string? search, IReadOnlyCollection<GuestFilter> filters, GuestField field) =>
        LiveTrafficStore.WithHidden(
            LiveTrafficStore.CountFacets(Filter(rows, search, filters.Where(f => f.Field != field).ToList()).Select(r => ValueOf(r, field)), int.MaxValue),
            rows.Select(r => ValueOf(r, field)), int.MaxValue);

    /// <summary>Times start newest first and data busiest first; text starts A to Z.</summary>
    public static bool StartsDescending(GuestSort sort) => sort is GuestSort.SignedIn or GuestSort.AccessEnds or GuestSort.Data;

    /// <summary>Sorted by the column, then by name. A guest with no value for it comes last, either way round.</summary>
    public static List<GuestRow> Sort(IEnumerable<GuestRow> rows, GuestSort sort, bool descending)
    {
        IOrderedEnumerable<GuestRow> By<T>(Func<GuestRow, T?> value, IComparer<T?>? comparer = null)
        {
            var known = rows.OrderBy(r => value(r) is null);
            return descending ? known.ThenByDescending(value, comparer) : known.ThenBy(value, comparer);
        }
        var text = StringComparer.OrdinalIgnoreCase;
        var sorted = sort switch
        {
            GuestSort.Network => By(r => r.Network, text),
            GuestSort.Status => By<string>(r => r.StatusName, text),
            GuestSort.AccessPoint => By(r => r.AccessPoint, text),
            // Never last for having no sign-in: the guest who cannot get on is the one an operator came to find.
            GuestSort.SignedIn => By(r => (DateTime?)(r.SignedInAt ?? r.LastSeenAt)),
            GuestSort.AccessEnds => By(r => r.AccessEnds ?? (r.NoLimit ? DateTime.MaxValue : null)),
            GuestSort.Data => By(r => r.Bytes),
            GuestSort.Security => By(r => r.Security, text),
            GuestSort.GuestType => By<string>(r => r.GuestType, text),
            _ => By<string>(r => r.Name, text),
        };
        return sorted.ThenBy(r => r.Name, text).ThenBy(r => r.Key, StringComparer.Ordinal).ToList();
    }
}

/// <summary>What a Guests filter preset holds, saved as a query string, as <see cref="AllClientsPreset"/> is.</summary>
public sealed record GuestPreset(string? Search, IReadOnlyList<GuestFilter> Filters)
{
    /// <summary>Empty when nothing filters.</summary>
    public string ToQuery()
    {
        var parts = Filters.Select(f => $"{(f.Exclude ? "not-" : "")}{f.Field.ToString().ToLowerInvariant()}={Uri.EscapeDataString(f.Value)}").ToList();
        if (!string.IsNullOrWhiteSpace(Search)) parts.Add($"q={Uri.EscapeDataString(Search)}");
        return string.Join("&", parts);
    }

    /// <summary>Reads a saved preset, leaving out any part it does not know.</summary>
    public static GuestPreset Parse(string saved)
    {
        var query = QueryHelpers.ParseQuery(saved);
        var filters = new List<GuestFilter>();
        foreach (var (key, values) in query)
        {
            var exclude = key.StartsWith("not-", StringComparison.OrdinalIgnoreCase);
            if (!Enum.TryParse<GuestField>(exclude ? key[4..] : key, true, out var field) || !Enum.IsDefined(field)) continue;
            foreach (var value in values.Where(v => !string.IsNullOrWhiteSpace(v)))
                ValueFilters<GuestField>.Add(filters, new GuestFilter(field, value!, exclude));
        }
        return new GuestPreset(query.TryGetValue("q", out var q) ? q.ToString() : null, filters);
    }

    /// <summary>A saved preset in words, for its slot's tooltip.</summary>
    public static string Describe(string saved)
    {
        var preset = Parse(saved);
        var parts = preset.Filters.Select(f => $"{(f.Exclude ? "Not " : "")}{GuestTable.FieldLabel(f.Field)} {f.Value}").ToList();
        if (!string.IsNullOrWhiteSpace(preset.Search)) parts.Add($"Search \u201c{preset.Search}\u201d");
        return string.Join(", ", parts);
    }
}
