namespace NetworkOptimizer.Web.Services.LanFlowMap;

/// <summary>
/// How the 3D LAN Flow Map takes the mouse and fingers, chosen per user in its Controls panel.
/// Map (the default): drag pans across the ground, right-drag or two fingers rotate.
/// Orbit: drag rotates around the view, right-drag or two fingers pan.
/// </summary>
public static class MapControlMode
{
    public const string Map = "map";
    public const string Orbit = "orbit";

    /// <summary>The preference key. Not site-scoped: the choice is how the viewer moves, on every site.</summary>
    public const string Key = "lanMap3d.controlMode";

    /// <summary>The stored or requested mode as one of the two names; anything else is the default, Map.</summary>
    public static string Normalize(string? mode) =>
        string.Equals(mode?.Trim(), Orbit, StringComparison.OrdinalIgnoreCase) ? Orbit : Map;
}
