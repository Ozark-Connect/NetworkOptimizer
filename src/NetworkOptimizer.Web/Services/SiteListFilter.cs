using NetworkOptimizer.Web.Services.Licensing;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// The Sites page filter: a search over each site card's text and a Needs Attention toggle, shown once
/// there are more sites than fit at a glance. Matches the Dashboard Device Status filter's behavior.
/// </summary>
public static class SiteListFilter
{
    /// <summary>Up to this many sites the page shows no filter.</summary>
    public const int ShowAbove = 10;

    /// <summary>What a site card shows that the filter reads. <c>ConsoleName</c> is the card's console line: name or host, and gateway model.</summary>
    public sealed record SiteFacts(
        string Name,
        string Slug,
        string? ConsoleName,
        bool HasConsole,
        bool ConsoleConnected,
        int AgentCount,
        int OnlineAgentCount,
        SiteLicenseState? LicenseState,
        string? HealthLevel);

    /// <summary>True when the page has enough sites to show the filter.</summary>
    public static bool ShowsFilter(int siteCount) => siteCount > ShowAbove;

    /// <summary>
    /// True when the card shows a problem: its UniFi Console is not connected, an enabled On-Site Agent
    /// is offline, its license is in grace or restricted, or its Site Health is down.
    /// </summary>
    public static bool NeedsAttention(SiteFacts site) =>
        (site.HasConsole && !site.ConsoleConnected)
        || site.OnlineAgentCount < site.AgentCount
        || site.LicenseState is SiteLicenseState.Grace or SiteLicenseState.Restricted
        || site.HealthLevel == "down";

    /// <summary>
    /// The sites the page shows. Below the threshold nothing filters, and the toggle stops filtering
    /// once no site needs attention, so the grid never empties behind a control that is gone.
    /// </summary>
    public static List<T> Visible<T>(IReadOnlyList<T> sites, Func<T, SiteFacts> facts, string? query, bool attentionOnly)
    {
        if (!ShowsFilter(sites.Count))
            return sites.ToList();
        var attention = attentionOnly && sites.Any(s => NeedsAttention(facts(s)));
        return sites.Where(s =>
        {
            var f = facts(s);
            return Matches(f, query) && (!attention || NeedsAttention(f));
        }).ToList();
    }

    /// <summary>
    /// True when every whitespace-separated word of <paramref name="query"/> appears in the site's name,
    /// slug, or console line (case ignored). A blank query matches every site.
    /// </summary>
    public static bool Matches(SiteFacts site, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;
        foreach (var token in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Contains(site.Name, token) && !Contains(site.Slug, token) && !Contains(site.ConsoleName, token))
                return false;
        }
        return true;
    }

    private static bool Contains(string? value, string token) =>
        !string.IsNullOrEmpty(value) && value.Contains(token, StringComparison.OrdinalIgnoreCase);
}
