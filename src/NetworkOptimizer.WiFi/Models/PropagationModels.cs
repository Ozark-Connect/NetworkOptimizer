namespace NetworkOptimizer.WiFi.Models;

/// <summary>
/// Request for RF propagation heatmap computation.
/// </summary>
public class HeatmapRequest
{
    /// <summary>Active floor number for propagation (1 = 1st floor, 2 = 2nd, etc.)</summary>
    public int ActiveFloor { get; set; } = 1;

    /// <summary>RF band: "2.4", "5", or "6"</summary>
    public string Band { get; set; } = "5";

    /// <summary>Grid resolution in meters (default 1m)</summary>
    public double GridResolutionMeters { get; set; } = 1.0;

    /// <summary>Per-AP TX power overrides keyed by MAC address (dBm values)</summary>
    public Dictionary<string, int>? TxPowerOverrides { get; set; }

    /// <summary>Per-AP antenna mode overrides keyed by MAC address (e.g., "OMNI", "Internal")</summary>
    public Dictionary<string, string>? AntennaModeOverrides { get; set; }

    /// <summary>MAC addresses of APs to exclude from simulation (disabled by user)</summary>
    public List<string>? DisabledMacs { get; set; }

    /// <summary>When true, exclude all planned APs from the heatmap computation</summary>
    public bool ExcludePlannedAps { get; set; }

    /// <summary>Viewport bounds from the map</summary>
    public double? SwLat { get; set; }
    public double? SwLng { get; set; }
    public double? NeLat { get; set; }
    public double? NeLng { get; set; }

    /// <summary>Optional real-world signal measurements for IDW adjustment of the simulated heatmap</summary>
    public List<SignalMeasurement>? SignalMeasurements { get; set; }
}

/// <summary>
/// Response containing computed RF propagation heatmap data.
/// </summary>
public class HeatmapResponse
{
    /// <summary>Grid width in cells</summary>
    public int Width { get; set; }

    /// <summary>Grid height in cells</summary>
    public int Height { get; set; }

    /// <summary>Southwest corner latitude</summary>
    public double SwLat { get; set; }

    /// <summary>Southwest corner longitude</summary>
    public double SwLng { get; set; }

    /// <summary>Northeast corner latitude</summary>
    public double NeLat { get; set; }

    /// <summary>Northeast corner longitude</summary>
    public double NeLng { get; set; }

    /// <summary>Flat array of signal strength values in dBm (row-major, SW corner is [0,0])</summary>
    public float[] Data { get; set; } = Array.Empty<float>();
}

/// <summary>
/// An AP positioned on a floor for propagation computation.
/// </summary>
public class PropagationAp
{
    public string Mac { get; set; } = "";
    public string Model { get; set; } = "";
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public int Floor { get; set; } = 1;
    public int TxPowerDbm { get; set; } = 20;
    public int AntennaGainDbi { get; set; } = 3;
    public int OrientationDeg { get; set; }
    public string MountType { get; set; } = "ceiling";

    /// <summary>
    /// The AP's height above its floor in meters, when it was set on the 3D map; null = by mount type
    /// (PropagationService.ResolveApHeight).
    /// </summary>
    public double? HeightM { get; set; }

    /// <summary>
    /// Active antenna mode (e.g., "OMNI", "Internal"). Null for standard indoor APs.
    /// Used to select variant antenna pattern (e.g., "U7-Outdoor:omni").
    /// </summary>
    public string? AntennaMode { get; set; }
}

/// <summary>
/// A wall segment for propagation computation.
/// </summary>
public class PropagationWall
{
    public List<LatLng> Points { get; set; } = new();
    public string Material { get; set; } = "drywall";

    /// <summary>
    /// Per-segment materials. Materials[i] is the material for the segment between
    /// Points[i] and Points[i+1]. If null, all segments use <see cref="Material"/>.
    /// </summary>
    public List<string>? Materials { get; set; }

    /// <summary>
    /// Per-segment height bands, parallel to <see cref="Materials"/>: a window's sill and head, a
    /// door's top, a wall's height (WallHeights). Null (list or entry) = the kind's default. RF reads a
    /// band on a wall or guardrail (a ray attenuates only inside it); doors and windows keep full loss.
    /// </summary>
    public List<WallSpanValue?>? Spans { get; set; }

    /// <summary>The floor's ceiling height in meters when stored (FloorPlan.HeightM); set by the loader, never stored here.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double? FloorHeightM { get; set; }

    /// <summary>
    /// Per-segment wall colors, parallel to <see cref="Materials"/>. Drawn by the 3D map only; RF ignores them.
    /// </summary>
    public List<WallColorValue?>? Colors { get; set; }

    /// <summary>
    /// On a railing inside the floor, which side of it is open to the floor below (<see cref="Data.FloorOpenings"/>):
    /// "a" (left of its travel, as <see cref="Colors"/> take sides), "b", or "none"; null = found from the floor.
    /// </summary>
    public string? OpenBelow { get; set; }

    /// <summary>
    /// Per-segment wood door styles, parallel to <see cref="Materials"/> (<see cref="DoorStyles"/>); null = Auto. Drawn by
    /// the 3D map only; RF ignores them.
    /// </summary>
    public List<string?>? Styles { get; set; }

    /// <summary>
    /// An attached run's roof (<see cref="ExtensionKinds.Roofs"/>); null = Auto. Drawn by the 3D map only; RF ignores it.
    /// </summary>
    public string? Roof { get; set; }

    /// <summary>
    /// An attached run's floor surface (<see cref="ExtensionKinds.Surfaces"/>); null = Auto. Drawn by the 3D map only;
    /// RF ignores it.
    /// </summary>
    public string? Surface { get; set; }

    /// <summary>
    /// An attached run's height above its floor in meters (up to <see cref="ExtensionKinds.OffsetMaxM"/> either way);
    /// null = at the floor's level. Drawn by the 3D map only; RF ignores it.
    /// </summary>
    public double? OffsetM { get; set; }
}

/// <summary>
/// An attached run's roof, floor, and offset on the 3D map. KEEP IN SYNC: lan-flow-openings.js EXT_ROOFS, EXT_SURFACES,
/// EXT_OFFSET_MAX_M, floorPlanEditor.js _extRowsHtml.
/// </summary>
public static class ExtensionKinds
{
    public static readonly IReadOnlySet<string> Roofs = new HashSet<string>(StringComparer.Ordinal) { "lean-to", "metal", "gable", "none" };
    public static readonly IReadOnlySet<string> Surfaces = new HashSet<string>(StringComparer.Ordinal) { "concrete", "deck" };
    public const double OffsetMaxM = 2.9;
}

/// <summary>
/// A cabinet run drawn on a floor (FloorPlan.CabinetsJson): a rectangle, its kind, style, color, countertop, and the
/// edge that faces the room.
/// </summary>
public class PropagationCabinet
{
    /// <summary>The rectangle's four corners in drawn order.</summary>
    public List<LatLng> Points { get; set; } = new();
    /// <summary><see cref="CabinetKinds"/>: base, upper, or tall.</summary>
    public string Kind { get; set; } = "base";
    /// <summary><see cref="CabinetKinds.Styles"/>.</summary>
    public string? Style { get; set; }
    /// <summary>The cabinets' paint, #rrggbb; null = the default.</summary>
    public string? Color { get; set; }
    /// <summary><see cref="CabinetKinds.Countertops"/> (base only); null = stone.</summary>
    public string? Counter { get; set; }
    /// <summary>The edge (Points[i] to Points[i+1]) facing the room; null = Auto.</summary>
    public int? Front { get; set; }
}

/// <summary>Cabinet kinds, styles, countertops, and heights. KEEP IN SYNC: lan-flow-openings.js CABINET_*, floorPlanEditor.js.</summary>
public static class CabinetKinds
{
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { "base", "upper", "tall" };
    public static readonly IReadOnlySet<string> Styles = new HashSet<string>(StringComparer.Ordinal) { "shaker", "flat", "raised", "glass" };
    public static readonly IReadOnlySet<string> Countertops = new HashSet<string>(StringComparer.Ordinal) { "stone", "wood", "laminate" };

    /// <summary>A kind's carcass band in meters above the floor, capped 0.05 m under the ceiling.</summary>
    public static (double Bottom, double Top) Band(string? kind, double ceilingM)
    {
        var (b, t) = kind switch { "upper" => (1.37, 2.13), "tall" => (0.0, 2.13), _ => (0.0, 0.87) };
        return (b, Math.Min(t, ceilingM - 0.05));
    }
}

/// <summary>A building's roof on the 3D map. KEEP IN SYNC: lan-flow-buildings.js ROOF_SHAPES, floorPlanEditor building panel.</summary>
public static class RoofShapes
{
    public static readonly IReadOnlySet<string> Shapes = new HashSet<string>(StringComparer.Ordinal) { "gable", "lean-to", "flat" };
    public static readonly IReadOnlySet<string> Coverings = new HashSet<string>(StringComparer.Ordinal) { "shingles", "architectural-shingles", "glass" };
    /// <summary>Gutters and downspouts; null = Auto (on a residential exterior). KEEP IN SYNC: lan-flow-buildings.js _buildRoof.</summary>
    public static readonly IReadOnlySet<string> Gutters = new HashSet<string>(StringComparer.Ordinal) { "on", "off" };
}

/// <summary>Wood door styles for the 3D map. KEEP IN SYNC: lan-flow-openings.js DOOR_STYLES, floorPlanEditor.js _doorStyles.</summary>
public static class DoorStyles
{
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        "six-panel", "shaker", "two-panel", "flat", "louvered", "glass", "barn", "shed", "shed-glass", "deck-gate",
    };
}

/// <summary>Stair materials for the 3D map. KEEP IN SYNC: lan-flow-openings.js STAIR_MATERIALS, floorPlanEditor.js _stairMaterials.</summary>
public static class StairMaterials
{
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { "painted", "wood", "metal", "concrete" };
}

/// <summary>
/// A stair drawn on a floor (FloorPlan.StairsJson): its center line, the end on this floor, and where the other end
/// goes. A switchback is two flights per floor with a landing at half the rise; the drawn line is its first flight.
/// </summary>
public class PropagationStair
{
    /// <summary>The run's center line, two or more points; each interior point is a landing.</summary>
    public List<LatLng> Points { get; set; } = new();
    /// <summary>Clear width in meters (0.6 to 3.0).</summary>
    public double WidthM { get; set; } = 0.91;
    /// <summary>Which end is on this floor: 0 = the first point, 1 = the last.</summary>
    public int FloorEnd { get; set; }
    /// <summary>"up" or "down": where the other end goes.</summary>
    public string To { get; set; } = "up";
    /// <summary>"straight" or "switchback" (a two-point stair only).</summary>
    public string Shape { get; set; } = "straight";
    /// <summary>"right" or "left": the side the switchback's return flight is on, seen from the floor end.</summary>
    public string Turn { get; set; } = "right";
    /// <summary>False for a stair with no handrails (one enclosed by walls); null or true = handrails. 3D map only.</summary>
    public bool? Rails { get; set; }
    /// <summary>The stair's material (<see cref="StairMaterials"/>); null = Auto. 3D map only.</summary>
    public string? Material { get; set; }
}

/// <summary>Vertical extent of a wall segment in metres above the floor; null = the floor or the ceiling.</summary>
public class WallSpanValue
{
    public double? Bottom { get; set; }
    public double? Top { get; set; }
}

/// <summary>
/// A wall segment's color per side, as <c>#rrggbb</c>, or <see cref="Unfinished"/> (open framing over bare sheathing,
/// on a framed wall); null = the material's own look. <see cref="A"/> is the side on the left walking from the
/// segment's first point to its second on the map, <see cref="B"/> the other side.
/// </summary>
public class WallColorValue
{
    /// <summary>The finish value that shows a side unfinished. KEEP IN SYNC: lan-flow-buildings.js, floorPlanEditor.js.</summary>
    public const string Unfinished = "unfinished";

    public string? A { get; set; }
    public string? B { get; set; }
}

/// <summary>
/// A latitude/longitude coordinate pair.
/// </summary>
public class LatLng
{
    public double Lat { get; set; }
    public double Lng { get; set; }
}

/// <summary>
/// Building footprint and per-floor material data for propagation.
/// </summary>
public class BuildingFloorInfo
{
    public double SwLat { get; set; }
    public double SwLng { get; set; }
    public double NeLat { get; set; }
    public double NeLng { get; set; }

    /// <summary>Floor number to material key (e.g. "floor_wood", "floor_concrete")</summary>
    public Dictionary<int, string> FloorMaterials { get; set; } = new();

    /// <summary>
    /// Openings in a floor's slab, keyed by that floor's number (the upper floor of a stair's pair): stair footprints
    /// (StairFootprint). A ray through one pays no loss for that slab.
    /// </summary>
    public Dictionary<int, List<List<LatLng>>> Openings { get; set; } = new();

    /// <summary>The building's elevation above the site datum in meters (Building.ElevationM; 0 = none).</summary>
    public double ElevationM { get; set; }
}

/// <summary>
/// Spatial context for AP interference checking.
/// Contains AP placements, walls, and buildings from the floor plan map.
/// </summary>
public class ApPropagationContext
{
    /// <summary>PropagationAp data keyed by MAC address (lowercase)</summary>
    public required Dictionary<string, PropagationAp> ApsByMac { get; init; }

    /// <summary>Walls grouped by floor number</summary>
    public required Dictionary<int, List<PropagationWall>> WallsByFloor { get; init; }

    /// <summary>Building floor info for cross-floor attenuation</summary>
    public List<BuildingFloorInfo>? Buildings { get; init; }
}

/// <summary>
/// A real-world signal strength measurement at a GPS location.
/// </summary>
public class SignalMeasurement
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public int SignalDbm { get; set; }
    /// <summary>RF band: "ng" (2.4 GHz), "na" (5 GHz), or "6e" (6 GHz). Used to filter measurements to the active heatmap band.</summary>
    public string? Band { get; set; }
    /// <summary>MAC address of the AP the client was connected to when this measurement was taken.</summary>
    public string? ApMac { get; set; }
}

/// <summary>
/// Antenna pattern data for a single AP model and band.
/// </summary>
public class AntennaPattern
{
    /// <summary>360 gain values indexed by azimuth angle (0-359 degrees)</summary>
    public float[] Azimuth { get; set; } = Array.Empty<float>();

    /// <summary>359 gain values indexed by elevation angle (0-358 degrees). Elevation 90 deg cut from .ant files.</summary>
    public float[] Elevation { get; set; } = Array.Empty<float>();

    /// <summary>359 gain values for the Elevation 0 deg cut, digitized from Ubiquiti reference images.
    /// Used for wall-mounted AP 2D floor plan rendering where the Elevation 90 deg cut is incorrect.</summary>
    public float[]? Elevation0 { get; set; }
}
