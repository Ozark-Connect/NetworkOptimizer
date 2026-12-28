using System.Text.Json;
using NetworkOptimizer.Web.Services.Identity;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// The sites the current user hid on the Dashboard's Sites card, each with when it was hidden. The time matters:
/// trouble that was already there when the site was hidden never brings it back, and a site added later under
/// the same slug is not hidden.
/// </summary>
public sealed class DashboardHiddenSites
{
    private const string PreferenceKey = "dashboard.sites.hidden";

    private readonly Dictionary<string, DateTime> _hidden;

    private DashboardHiddenSites(Dictionary<string, DateTime> hidden) => _hidden = hidden;

    /// <summary>Nothing hidden.</summary>
    public static DashboardHiddenSites None => new(new(StringComparer.OrdinalIgnoreCase));

    /// <summary>The current user's hidden sites. An unreadable value reads as none hidden.</summary>
    public static async Task<DashboardHiddenSites> LoadAsync(IUserPreferences preferences)
    {
        var json = await preferences.GetAsync(PreferenceKey);
        if (string.IsNullOrWhiteSpace(json)) return None;
        try
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(json) ?? [];
            return new(new(stored, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return None;
        }
    }

    /// <summary>When the user hid the site, or null when it is not hidden.</summary>
    public DateTime? HiddenAt(string slug, DateTime siteCreatedAt) =>
        _hidden.TryGetValue(slug, out var at) && at >= siteCreatedAt ? at : null;

    /// <summary>Hides a site, or hides it again after new trouble brought it back.</summary>
    public static Task<DashboardHiddenSites> HideAsync(IUserPreferences preferences, string slug) =>
        ChangeAsync(preferences, hidden => hidden[slug] = DateTime.UtcNow);

    /// <summary>Shows a hidden site again.</summary>
    public static Task<DashboardHiddenSites> ShowAsync(IUserPreferences preferences, string slug) =>
        ChangeAsync(preferences, hidden => hidden.Remove(slug));

    // Reads the stored value first: another tab can have changed it since this page loaded.
    private static async Task<DashboardHiddenSites> ChangeAsync(IUserPreferences preferences, Action<Dictionary<string, DateTime>> change)
    {
        var sites = await LoadAsync(preferences);
        change(sites._hidden);
        await preferences.SetAsync(PreferenceKey, JsonSerializer.Serialize(sites._hidden));
        return sites;
    }
}
