using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.WiFi.Data;

/// <summary>What a wall segment's material makes it: a wall, an opening, or a guardrail.</summary>
public enum WallKind { Wall, Door, Window, Guardrail }

/// <summary>
/// The vertical extent of a wall segment. A span on a door or window is the opening (the host wall fills the rest);
/// a span on any other material is the solid part (air outside it). Spans are meters above the floor, entered against
/// the floor's ceiling height; resolved bands are fractions of the wall height (ceiling plus the floor framing above
/// it), so a wall that reaches the ceiling fills to the floor above or the roof plate.
/// KEEP IN SYNC: lan-flow-buildings.js (the constants) and floorPlanEditor.js (the read and write rules).
/// </summary>
public static class WallHeights
{
    /// <summary>The ceiling height (floor to ceiling) when a floor has no stored height: 8 ft.</summary>
    public const double StandardWallHeightM = 2.44;
    /// <summary>The floor framing between a ceiling and the floor above (joists and subfloor), or the plate under a roof.</summary>
    public const double FloorFramingM = 0.30;
    /// <summary>Floor to floor: the standard ceiling plus the framing, about 9 ft.</summary>
    public const double StandardStoreyHeightM = StandardWallHeightM + FloorFramingM;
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

    /// <summary>A floor's ceiling height: its stored one (floor to ceiling), else the standard.</summary>
    public static double CeilingM(double? floorHeightM) => floorHeightM is > 0.5 ? floorHeightM.Value : StandardWallHeightM;

    /// <summary>A floor's wall height: its ceiling plus the framing above it.</summary>
    public static double WallHeightM(double? floorHeightM) => CeilingM(floorHeightM) + FloorFramingM;

    /// <summary>
    /// The segment's band as fractions (0..1) of the wall height (<paramref name="wallHeightM"/>, else
    /// <see cref="WallHeightM"/>): its span when it has a usable one, else the default for its kind. A span reaching
    /// the ceiling fills the wall. A door at least <see cref="GarageDoorMinWidthM"/> wide (metal or wood) takes the
    /// garage head.
    /// </summary>
    public static (double Bottom, double Top) Resolve(string? material, WallSpanValue? span, double? floorHeightM, double segmentLengthM,
        double? wallHeightM = null)
    {
        var c = CeilingM(floorHeightM);
        var h = wallHeightM is > 0.5 ? wallHeightM.Value : c + FloorFramingM;
        if (span != null && (span.Bottom != null || span.Top != null))
        {
            // A door with only a sill (a crawl space access door) keeps the standard head, and the gap above it.
            var spanTop = span.Top ?? (KindOf(material) == WallKind.Door ? DoorHead(material, segmentLengthM) : c);
            var b = span.Bottom is { } sb && sb > 0.03 * c ? Math.Clamp(sb / h, 0, 1) : 0;
            var t = spanTop >= 0.97 * c ? 1 : Math.Clamp(spanTop / h, 0, 1);
            if (t - b >= 0.02) return (b, t);
        }

        var (bottom, top) = KindOf(material) switch
        {
            WallKind.Guardrail => (0, GuardrailHeightM / h),
            WallKind.Window => (WindowSillM / h, WindowHeadM / h),
            WallKind.Door => (0, DoorHead(material, segmentLengthM) / h),
            _ => (0d, 1d),
        };
        bottom = Math.Clamp(bottom, 0, 1);
        top = Math.Clamp(top, 0, 1);
        if (top <= bottom) top = Math.Min(1, bottom + 0.02);
        return (bottom, top);
    }

    private static double DoorHead(string? material, double segmentLengthM) =>
        IsGarageDoor(material, segmentLengthM) ? GarageDoorHeadM : DoorHeadM;

    /// <summary>A metal or wood door at least <see cref="GarageDoorMinWidthM"/> wide.</summary>
    public static bool IsGarageDoor(string? material, double segmentLengthM) =>
        segmentLengthM >= GarageDoorMinWidthM && IsWideDoorMaterial(material);

    private static bool IsWideDoorMaterial(string? material) =>
        string.Equals(material, "door_metal", StringComparison.OrdinalIgnoreCase)
        || string.Equals(material, "door_wood", StringComparison.OrdinalIgnoreCase);
}
