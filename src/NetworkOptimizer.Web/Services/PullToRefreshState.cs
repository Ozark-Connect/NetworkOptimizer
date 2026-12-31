using Microsoft.AspNetCore.Components;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Scoped service that lets pages register what pull-to-refresh does on them. A page with nothing registered gets a
/// full page reload.
/// </summary>
public class PullToRefreshState
{
    private readonly NavigationManager _navigation;
    private Registration? _registered;

    public PullToRefreshState(NavigationManager navigation) => _navigation = navigation;

    /// <summary>
    /// Registers a page's refresh under that page's own route. The route is what ends it: a pull on any other page never
    /// runs it, and a page the user left while it was still loading registers nothing over the one that is open.
    /// </summary>
    public void Register(string route, Func<Task> refresh, Action stateChanged)
    {
        if (IsOpen(route))
            _registered = new Registration(route, refresh, stateChanged);
    }

    /// <summary>Ends a registration early, for a tab that closes while its page stays open.</summary>
    public void Unregister(Func<Task> refresh)
    {
        if (_registered?.Refresh == refresh)
            _registered = null;
    }

    /// <summary>Runs the open page's refresh. False when it has none.</summary>
    public async Task<bool> RefreshAsync()
    {
        if (_registered is not { } page || !IsOpen(page.Route))
            return false;

        await page.Refresh();
        page.StateChanged();
        return true;
    }

    private bool IsOpen(string route) =>
        string.Equals(_navigation.ToBaseRelativePath(_navigation.Uri).Split('?', '#')[0].Trim('/'), route.Trim('/'),
            StringComparison.OrdinalIgnoreCase);

    private sealed record Registration(string Route, Func<Task> Refresh, Action StateChanged);
}
