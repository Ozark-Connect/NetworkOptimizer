using Microsoft.JSInterop;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// What Client Performance opens to with no client named: the viewer's own device, or All Clients. Kept in the browser
/// for every site, never per site or in the user's preferences: a phone opens to its own device for walk tests while the same user's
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

    private const string StorageKey = "clientPerformanceDefaultView";

    /// <summary>False while the page is prerendering, where there is no browser to ask yet.</summary>
    public static async Task<bool> IsAllClientsAsync(IJSRuntime js)
    {
        try { return await js.InvokeAsync<string?>("localStorage.getItem", StorageKey) == "all"; }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException) { return false; }
    }

    public static ValueTask SaveAsync(IJSRuntime js, bool allClients) =>
        js.InvokeVoidAsync("localStorage.setItem", StorageKey, allClients ? "all" : "device");
}
