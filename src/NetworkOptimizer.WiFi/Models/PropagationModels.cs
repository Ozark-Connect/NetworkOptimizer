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

    /// <summary>
    /// The receiver's height above the active floor in meters (null: 1.0, a client in hand). The 3D map asks for
    /// several heights per floor to color walls by height.
    /// </summary>
    public double? ReceiverHeightM { get; set; }

    /// <summary>
    /// Compute from this access point alone (null: every placed AP). The 3D map places a Wi-Fi client where its
    /// own AP's predicted signal matches the signal it reports.
    /// </summary>
    public string? ApMac { get; set; }

    /// <summary>
    /// Predict what the AP hears from a client (the signal UniFi reports per client) instead of what the client hears:
    /// the path and patterns are the same both ways, so only the transmit power changes, to
    /// <see cref="Services.PropagationService.ClientTransmitPowerDbm"/>.
    /// </summary>
    public bool Uplink { get; set; }
}

/// <summary>One stop of the signal ramp the heatmap colors on: a dBm value and its color.</summary>
public class HeatmapStop
{
    public int Dbm { get; set; }
    public string Hex { get; set; } = "";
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

    /// <summary>The band's signal ramp, strongest first (SignalClassification.GetSignalGradient), for clients to color by.</summary>
    public List<HeatmapStop>? Stops { get; set; }

    /// <summary>
    /// An uplink grid of one AP only: how much stronger the AP's own signal reaches a client than the client's reaches
    /// the AP (the AP's transmit power less the client's), so a reading as the AP hears it can be colored as the
    /// downlink heatmap paints that spot. Null otherwise.
    /// </summary>
    public double? UplinkOffsetDb { get; set; }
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

    /// <summary>Degrees a wall or pole mounted AP's face points below level (negative: above). Other mounts ignore it.</summary>
    public int TiltDeg { get; set; }

    /// <summary>This placement with one radio's power, gain, and antenna mode. A copy: placements are cached and shared.</summary>
    public PropagationAp WithRadio(int txPowerDbm, int antennaGainDbi, string? antennaMode)
    {
        var copy = (PropagationAp)MemberwiseClone();
        copy.TxPowerDbm = txPowerDbm;
        copy.AntennaGainDbi = antennaGainDbi;
        copy.AntennaMode = antennaMode;
        return copy;
    }

    /// <summary>This AP on another floor at another height. A copy: placements are cached and shared.</summary>
    public PropagationAp At(int floor, double heightM)
    {
        var copy = (PropagationAp)MemberwiseClone();
        copy.Floor = floor;
        copy.HeightM = heightM;
        return copy;
    }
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
    /// door's top, a wall's height (WallHeights). Null (list or entry) = the kind's default. RF reads every
    /// band: a ray attenuates only inside it, and past a door's or window's band it meets the wall beside it.
    /// </summary>
    public List<WallSpanValue?>? Spans { get; set; }

    /// <summary>The floor's ceiling height in meters when stored (FloorPlan.HeightM); set by the loader, never stored here.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double? FloorHeightM { get; set; }

    /// <summary>The elevation of the wall's building above the site datum (Building.ElevationM); set by the loader, never stored here.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double ElevationM { get; set; }

    /// <summary>
    /// Set by the loader on a crawl space's outline (the wall a <see cref="GradePlane"/> was fitted from): below each
    /// segment's bottom edge is earth, which a ray crossing there pays for. Never stored.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool BelowGrade { get; set; }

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

    /// <summary>
    /// Each floor's outline (its largest closed wall), keyed by floor number: the slab under that floor ends there, so
    /// a ray crossing the slab's height outside it pays no slab loss. A floor with no closed outline is absent.
    /// </summary>
    public Dictionary<int, List<LatLng>> Footprints { get; set; } = new();

    /// <summary>The building's elevation above the site datum in meters (Building.ElevationM; 0 = none).</summary>
    public double ElevationM { get; set; }

    /// <summary>
    /// The ground's slope round the building, fitted from a crawl space's wall bottoms (GradePlane.Fit); null when it
    /// has none (the ground is level with floor 1).
    /// </summary>
    public GradePlane? Grade { get; set; }

    /// <summary>The top floor's height, its ceiling framing included (WallHeights.WallHeightM): where the roof sits.</summary>
    public double TopFloorHeightM { get; set; } = Data.WallHeights.StandardStoreyHeightM;

    private BuildingGeometry? _geometry;

    /// <summary>The outlines a ray is tested against, built on first use from the properties above.</summary>
    internal BuildingGeometry Geometry => _geometry ??= new BuildingGeometry(this);
}

/// <summary>
/// A building's floors, lowest first, each with the outline a ray enters it through: its own, else another floor's, else
/// the building's bounds (walls drawn without closing the outline).
/// </summary>
internal sealed class BuildingGeometry
{
    public readonly (int Number, List<LatLng> Outline)[] Floors;
    private readonly double _swLat, _swLng, _neLat, _neLng;

    public BuildingGeometry(BuildingFloorInfo b)
    {
        var bounds = new List<LatLng>
        {
            new() { Lat = b.SwLat, Lng = b.SwLng }, new() { Lat = b.SwLat, Lng = b.NeLng },
            new() { Lat = b.NeLat, Lng = b.NeLng }, new() { Lat = b.NeLat, Lng = b.SwLng },
        };
        var drawn = b.Footprints.Where(f => f.Value.Count >= 4).OrderBy(f => f.Key).Select(f => f.Value).ToList();
        Floors = b.FloorMaterials.Keys.OrderBy(n => n)
            .Select(n => (n, b.Footprints.TryGetValue(n, out var own) && own.Count >= 4 ? own : drawn.FirstOrDefault() ?? bounds))
            .ToArray();
        var points = Floors.SelectMany(f => f.Outline).DefaultIfEmpty(bounds[0]).ToList();
        (_swLat, _swLng) = (points.Min(p => p.Lat), points.Min(p => p.Lng));
        (_neLat, _neLng) = (points.Max(p => p.Lat), points.Max(p => p.Lng));
    }

    /// <summary>A cheap first test: whether the ray meets the building's bounds.</summary>
    public bool MayCross(in Services.PropagationService.Ray r)
    {
        if (Math.Max(r.ApLat, r.RxLat) < _swLat || Math.Min(r.ApLat, r.RxLat) > _neLat
            || Math.Max(r.ApLng, r.RxLng) < _swLng || Math.Min(r.ApLng, r.RxLng) > _neLng)
            return false;
        // All four corners on one side of the ray's line: it passes beside them.
        var (dLat, dLng) = (r.RxLat - r.ApLat, r.RxLng - r.ApLng);
        var a = dLng * (_swLat - r.ApLat) - dLat * (_swLng - r.ApLng);
        var b = dLng * (_swLat - r.ApLat) - dLat * (_neLng - r.ApLng);
        var c = dLng * (_neLat - r.ApLat) - dLat * (_swLng - r.ApLng);
        var d = dLng * (_neLat - r.ApLat) - dLat * (_neLng - r.ApLng);
        return !(a > 0 && b > 0 && c > 0 && d > 0) && !(a < 0 && b < 0 && c < 0 && d < 0);
    }

    /// <summary>Whether a point is inside any floor's outline, whatever its height.</summary>
    public bool InPlan(double lat, double lng)
    {
        foreach (var f in Floors)
            if (Data.StairFootprint.Contains(f.Outline, lat, lng)) return true;
        return false;
    }
}

/// <summary>
/// The grade round a building as a plane: its height relative to floor 1's level in meters (negative is below) at a
/// point, from a crawl space's outline wall bottoms. The 3D map fits the same plane (lan-flow-buildings.js
/// _crawlSpace). KEEP IN SYNC: its rules for which outline and segments count.
/// </summary>
public class GradePlane
{
    public double CenterLat { get; set; }
    public double CenterLng { get; set; }
    /// <summary>Height at the center, meters relative to floor 1's level.</summary>
    public double C0 { get; set; }
    /// <summary>Slope per meter east and per meter north.</summary>
    public double PerEast { get; set; }
    public double PerNorth { get; set; }
    /// <summary>The fitted heights stay within the crawl space's floor and just under its ceiling.</summary>
    public double Lo { get; set; }
    public double Hi { get; set; }

    /// <summary>
    /// A partial crawl space's outline segments (ends, length, and whether it is a full-height wall): near a full-height
    /// wall far from the hanging walls and walk-out doors, the grade rises to floor 1's level, fading out 2 to 6 m from the
    /// outline; and from 6 to 18 m off those hanging walls and doors the grade rises to it everywhere. Null leaves the plane alone. KEEP IN SYNC: lan-flow-buildings.js _hangingGrade.
    /// </summary>
    public List<(double LatA, double LngA, double LatB, double LngB, double LenM, bool Full)>? Lift { get; set; }

    private const double LiftSoftM = 0.5, LiftNearM = 2, LiftFarM = 6, EvidenceNearM = 6, EvidenceFarM = 18;

    /// <summary>The grade at a point, meters relative to floor 1's level: the plane clamped to [Lo, Hi], then lifted.</summary>
    public double At(double lat, double lng)
    {
        var (e, n) = Offset(lat, lng);
        var y = Math.Clamp(C0 + PerEast * e + PerNorth * n, Lo, Hi);
        if (Lift is not { Count: > 0 } || y >= 0) return y;
        double wf = 0, we = 0, d = double.MaxValue, de = double.MaxValue;
        foreach (var s in Lift)
        {
            var (ae, an) = Offset(s.LatA, s.LngA);
            var (be, bn) = Offset(s.LatB, s.LngB);
            double dx = be - ae, dy = bn - an, l2 = dx * dx + dy * dy;
            var u = l2 > 0 ? Math.Clamp(((e - ae) * dx + (n - an) * dy) / l2, 0, 1) : 0;
            var dq = Math.Sqrt(Math.Pow(e - ae - u * dx, 2) + Math.Pow(n - an - u * dy, 2));
            var w = s.LenM / (dq * dq + LiftSoftM * LiftSoftM);
            if (s.Full) wf += w; else { we += w; de = Math.Min(de, dq); }
            d = Math.Min(d, dq);
        }
        var t = Math.Clamp((LiftFarM - d) / (LiftFarM - LiftNearM), 0, 1);
        y += (0 - y) * (wf / (wf + we)) * t * t * (3 - 2 * t);
        // Far from every sign of a slope (no hanging wall or walk-out door within reach), the ground is at grade.
        var f = Math.Clamp((de - EvidenceNearM) / (EvidenceFarM - EvidenceNearM), 0, 1);
        return y + (0 - y) * f * f * (3 - 2 * f);
    }

    private (double East, double North) Offset(double lat, double lng) =>
        ((lng - CenterLng) * 111_320 * Math.Cos(CenterLat * Math.PI / 180), (lat - CenterLat) * 110_540);

    /// <summary>
    /// Fits the plane by weighted least squares through samples (lat, lng, height, weight). Null with fewer than three.
    /// </summary>
    public static GradePlane? Fit(IReadOnlyList<(double Lat, double Lng, double Height, double Weight)> samples, double lo, double hi)
    {
        if (samples.Count < 3) return null;
        var w = samples.Sum(s => s.Weight);
        if (w <= 0) return null;
        var plane = new GradePlane
        {
            CenterLat = samples.Sum(s => s.Weight * s.Lat) / w,
            CenterLng = samples.Sum(s => s.Weight * s.Lng) / w,
            Lo = lo,
            Hi = hi,
        };
        var my = samples.Sum(s => s.Weight * s.Height) / w;
        double sxx = 0, sxz = 0, szz = 0, sxy = 0, szy = 0;
        foreach (var s in samples)
        {
            var (dx, dz) = plane.Offset(s.Lat, s.Lng);
            var dy = s.Height - my;
            sxx += s.Weight * dx * dx; sxz += s.Weight * dx * dz; szz += s.Weight * dz * dz;
            sxy += s.Weight * dx * dy; szy += s.Weight * dz * dy;
        }
        var det = sxx * szz - sxz * sxz;
        plane.C0 = my;
        plane.PerEast = Math.Abs(det) > 1e-9 ? (sxy * szz - szy * sxz) / det : 0;
        plane.PerNorth = Math.Abs(det) > 1e-9 ? (szy * sxx - sxy * sxz) / det : 0;
        return plane;
    }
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
