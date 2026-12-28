using Microsoft.AspNetCore.WebUtilities;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// What an All Clients filter preset holds: the search, both connection tabs, and the picked values. Saved as a query
/// string, which FilterPresets compares part by part. The sort and the time range are not filters and stay as they are.
/// </summary>
public sealed record AllClientsPreset(string? Search, bool? Wired, bool? Online, IReadOnlyList<AllClientsFilter> Filters)
{
    /// <summary>The column's name on screen. Via filters by the AP or switch each client is on.</summary>
    public static string FieldLabel(AllClientsField field) => field == AllClientsField.Via ? "Network Device" : field.ToString();

    /// <summary>Empty when nothing filters.</summary>
    public string ToQuery()
    {
        var parts = Filters.Select(f => $"{(f.Exclude ? "not-" : "")}{f.Field.ToString().ToLowerInvariant()}={Uri.EscapeDataString(f.Value)}").ToList();
        if (Wired is { } wired) parts.Add($"connection={(wired ? "wired" : "wifi")}");
        if (Online is { } online) parts.Add($"status={(online ? "online" : "offline")}");
        if (!string.IsNullOrWhiteSpace(Search)) parts.Add($"q={Uri.EscapeDataString(Search)}");
        return string.Join("&", parts);
    }

    /// <summary>Reads a saved preset, leaving out any part it does not know.</summary>
    public static AllClientsPreset Parse(string saved)
    {
        var query = QueryHelpers.ParseQuery(saved);
        var filters = new List<AllClientsFilter>();
        foreach (var (key, values) in query)
        {
            var exclude = key.StartsWith("not-", StringComparison.OrdinalIgnoreCase);
            if (!Enum.TryParse<AllClientsField>(exclude ? key[4..] : key, true, out var field) || !Enum.IsDefined(field)) continue;
            foreach (var value in values.Where(v => !string.IsNullOrWhiteSpace(v)))
                ValueFilters<AllClientsField>.Add(filters, new AllClientsFilter(field, value!, exclude));
        }
        string? Value(string key) => query.TryGetValue(key, out var v) ? v.ToString() : null;
        return new AllClientsPreset(
            Value("q"),
            Value("connection") switch { "wired" => true, "wifi" => false, _ => null },
            Value("status") switch { "online" => true, "offline" => false, _ => null },
            filters);
    }

    /// <summary>A saved preset in words, for its slot's tooltip: "Wi-Fi, Online, Type Camera, Not Network IoT".</summary>
    public static string Describe(string saved)
    {
        var preset = Parse(saved);
        var parts = new List<string>();
        if (preset.Wired is { } wired) parts.Add(wired ? "Wired" : "Wi-Fi");
        if (preset.Online is { } online) parts.Add(online ? "Online" : "Offline");
        parts.AddRange(preset.Filters.Select(f => $"{(f.Exclude ? "Not " : "")}{FieldLabel(f.Field)} {f.Value}"));
        if (!string.IsNullOrWhiteSpace(preset.Search)) parts.Add($"Search \u201c{preset.Search}\u201d");
        return string.Join(", ", parts);
    }
}
