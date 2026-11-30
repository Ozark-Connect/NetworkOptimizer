using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.WiFi.Data;

/// <summary>What a wall segment's material makes it: a wall, an opening, or a guardrail.</summary>
public enum WallKind { Wall, Door, Window, Guardrail }

/// <summary>
/// The vertical extent of a wall segment. A span on a door or window is the opening (the host wall fills the rest);
/// a span on any other material is the solid part (air outside it). Resolved bands are fractions of the floor's wall
/// height, so a door keeps the share of the wall it has in the real room.
/// KEEP IN SYNC: lan-flow-buildings.js (the seven constants) and floorPlanEditor.js (the read and write rules).
/// </summary>
public static class WallHeights
{
    /// <summary>The wall height every consumer draws and models when a floor has no stored height.</summary>
    public const double StandardWallHeightM = 2.9;
    public const double GuardrailHeightM = 0.91;     // 36 in
    public const double DoorHeadM = 2.03;            // 6 ft 8 in
    public const double GarageDoorHeadM = 2.13;      // 7 ft
    public const double GarageDoorMinWidthM = 2.2;
    public const double WindowSillM = 0.9;
    public const double WindowHeadM = 2.1;

    /// <summary>The kind a material key makes a segment (case-insensitive; null is a wall).</summary>
    public static WallKind KindOf(string? material)
    {
        if (string.IsNullOrEmpty(material)) return WallKind.Wall;
        if (material.StartsWith("door_", StringComparison.OrdinalIgnoreCase)) return WallKind.Door;
        if (material.StartsWith("window_", StringComparison.OrdinalIgnoreCase)) return WallKind.Window;
        if (material.StartsWith("guardrail_", StringComparison.OrdinalIgnoreCase)) return WallKind.Guardrail;
        return WallKind.Wall;
    }

    /// <summary>
    /// The segment's band as fractions (0..1) of the floor's wall height: its span when it has a usable one, else the
    /// default for its kind. A door at least <see cref="GarageDoorMinWidthM"/> wide (metal or wood) takes the garage head.
    /// </summary>
    public static (double Bottom, double Top) Resolve(string? material, WallSpanValue? span, double? floorHeightM, double segmentLengthM)
    {
        var h = floorHeightM is > 0.5 ? floorHeightM.Value : StandardWallHeightM;
        if (span != null && (span.Bottom != null || span.Top != null))
        {
            var b = Math.Clamp((span.Bottom ?? 0) / h, 0, 1);
            var t = Math.Clamp((span.Top ?? h) / h, 0, 1);
            if (t >= 0.97) t = 1;
            if (b <= 0.03) b = 0;
            if (t - b >= 0.02) return (b, t);
        }

        var (bottom, top) = KindOf(material) switch
        {
            WallKind.Guardrail => (0, GuardrailHeightM / h),
            WallKind.Window => (WindowSillM / h, WindowHeadM / h),
            WallKind.Door => (0, (segmentLengthM >= GarageDoorMinWidthM && IsWideDoorMaterial(material) ? GarageDoorHeadM : DoorHeadM) / h),
            _ => (0d, 1d),
        };
        bottom = Math.Clamp(bottom, 0, 1);
        top = Math.Clamp(top, 0, 1);
        if (top <= bottom) top = Math.Min(1, bottom + 0.02);
        return (bottom, top);
    }

    private static bool IsWideDoorMaterial(string? material) =>
        string.Equals(material, "door_metal", StringComparison.OrdinalIgnoreCase)
        || string.Equals(material, "door_wood", StringComparison.OrdinalIgnoreCase);
}
