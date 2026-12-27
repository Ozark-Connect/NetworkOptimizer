using Microsoft.JSInterop;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// What Client Performance opens to with no client named: the viewer's own device, or All Clients. Kept in the browser
/// per site, never in the user's preferences: a phone opens to its own device for walk tests while the same user's
/// desktop opens to the list.
/// </summary>
public static class ClientPerformanceDefaultView
{
    public const string AllClientsUrl = "/client-dashboard/all";

    /// <summary>
    /// The viewer's own device whatever the setting says. Every link that means "my device" uses this, never the bare
    /// page: with All Clients as the default, that would open the list.
    /// </summary>
    public const string OwnDeviceUrl = "/client-dashboard?view=device";

    private static string KeyFor(SiteContextService site) => site.ScopeStorageKey("clientPerformanceDefaultView");

    /// <summary>False while the page is prerendering, where there is no browser to ask yet.</summary>
    public static async Task<bool> IsAllClientsAsync(IJSRuntime js, SiteContextService site)
    {
        try { return await js.InvokeAsync<string?>("localStorage.getItem", KeyFor(site)) == "all"; }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException) { return false; }
    }

    public static ValueTask SaveAsync(IJSRuntime js, SiteContextService site, bool allClients) =>
        js.InvokeVoidAsync("localStorage.setItem", KeyFor(site), allClients ? "all" : "device");
}
