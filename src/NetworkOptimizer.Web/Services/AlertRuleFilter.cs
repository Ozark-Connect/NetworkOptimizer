using NetworkOptimizer.Alerts.Models;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// The Alerts &amp; Schedule - Rules filter: a rule's category from its event pattern, the categories a
/// site's rules fall into, and whether a rule matches the search, category, and Disabled toggle.
/// </summary>
public static class AlertRuleFilter
{
    /// <summary>The category for a wildcard pattern (<c>*</c>, empty) or a prefix not listed below.</summary>
    public const string OtherCategory = "Other";

    /// <summary>
    /// Category names by event prefix: the History tab's Source filter names, so one category reads
    /// the same on both tabs.
    /// </summary>
    private static readonly Dictionary<string, string> CategoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["monitoring"] = "Monitoring",
        ["rollout"] = "Firmware Rollout",
        ["change"] = "Change Control",
        ["ont"] = "ONT",
        ["threats"] = "Threats",
        ["cable_modem"] = "Cable Modem",
        ["device"] = "Device",
        ["starlink"] = "Starlink",
        ["audit"] = "Audit",
        ["wan"] = "WAN",
        ["console"] = "UniFi Console",
        ["agent"] = "Agent",
        ["cellular"] = "Cellular",
        ["speedtest"] = "Speed Test",
        ["schedule"] = "Schedule",
        ["wifi"] = "Wi-Fi",
    };

    /// <summary>The category a rule's event pattern falls under, from the text before its first dot.</summary>
    public static string CategoryOf(string? eventTypePattern)
    {
        var pattern = eventTypePattern?.Trim() ?? "";
        var dot = pattern.IndexOf('.');
        if (dot <= 0)
            return OtherCategory;
        return CategoryNames.TryGetValue(pattern[..dot], out var name) ? name : OtherCategory;
    }

    /// <summary>Each category the rules fall into with its rule count, most rules first, then by name.</summary>
    public static List<(string Category, int Count)> Categories(IEnumerable<AlertRule> rules) =>
        rules.GroupBy(r => CategoryOf(r.EventTypePattern))
            .Select(g => (Category: g.Key, Count: g.Count()))
            .OrderByDescending(c => c.Count)
            .ThenBy(c => c.Category, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// True when the rule passes all three filters: the search text appears in its name or event
    /// pattern (case ignored; blank matches all), it is in the category (null is All), and it is
    /// disabled when <paramref name="disabledOnly"/> is set.
    /// </summary>
    public static bool Matches(AlertRule rule, string? search, string? category, bool disabledOnly)
    {
        if (disabledOnly && rule.IsEnabled)
            return false;
        if (category != null && !string.Equals(CategoryOf(rule.EventTypePattern), category, StringComparison.OrdinalIgnoreCase))
            return false;
        var text = search?.Trim();
        if (string.IsNullOrEmpty(text))
            return true;
        return rule.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
            || (rule.EventTypePattern?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false);
    }
}
