using System.Text.Json;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Default wall materials for the Signal Map floor plan editor's Draw Layout: the building's outline
/// material until a floor has its outline, then the building's last interior material.
/// </summary>
public static class FloorPlanWallMaterials
{
    /// <summary>Default outline material when a building has none picked or saved.</summary>
    public const string DefaultExterior = "exterior_residential";

    /// <summary>Default interior material when a building has none picked.</summary>
    public const string DefaultInterior = "drywall";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed class Wall
    {
        public List<Point> Points { get; set; } = new();
        public string Material { get; set; } = DefaultInterior;
        public List<string>? Materials { get; set; }
    }

    private sealed class Point
    {
        public double Lat { get; set; }
        public double Lng { get; set; }
    }

    /// <summary>
    /// True when the floor has its outline: any closed shape, whatever its material, so a metal shed
    /// or a wood outbuilding counts, including one drawn in pieces whose ends meet (<see cref="Loops"/>).
    /// Until then, drawing stays on the building's outline material so an outline drawn in pieces keeps it.
    /// </summary>
    public static bool HasOutline(string? wallsJson) => Loops(Parse(wallsJson)).Any();

    /// <summary>
    /// The building's outline material: the one picked this session, else the most common outline
    /// material across its saved floors, else residential exterior.
    /// </summary>
    public static string BuildingOutlineMaterial(string? picked, IEnumerable<string?> floorWallsJson)
    {
        if (!string.IsNullOrEmpty(picked)) return picked;
        return floorWallsJson
            .Select(OutlineMaterial)
            .OfType<string>()
            .GroupBy(m => m)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault() ?? DefaultExterior;
    }

    /// <summary>
    /// The exterior material for a new building on a site: whichever of residential and commercial
    /// exterior is more common on the site's existing outlines, residential on a tie or with neither.
    /// </summary>
    public static string SiteExteriorMaterial(IEnumerable<string?> siteFloorWallsJson)
    {
        int residential = 0, commercial = 0;
        foreach (var json in siteFloorWallsJson)
        {
            var outline = Loops(Parse(json)).OrderByDescending(Area).FirstOrDefault();
            if (outline == null) continue;
            foreach (var m in SegmentMaterials(outline))
            {
                if (m.Equals("exterior_commercial", StringComparison.OrdinalIgnoreCase)) commercial++;
                else if (m.Equals("exterior_residential", StringComparison.OrdinalIgnoreCase)) residential++;
            }
        }
        return commercial > residential ? "exterior_commercial" : DefaultExterior;
    }

    /// <summary>A floor's outline (its largest closed shape) as lat/lng points, or null when it has none.</summary>
    public static List<(double Lat, double Lng)>? OutlinePoints(string? wallsJson) =>
        Loops(Parse(wallsJson)).OrderByDescending(Area)
            .Select(w => w.Points.Take(w.Points.Count - 1).Select(p => (p.Lat, p.Lng)).ToList())
            .FirstOrDefault();

    /// <summary>
    /// For each side of <see cref="OutlinePoints"/> (point i to point i + 1, the last back to the first), whether it
    /// is a garage door (<see cref="WiFi.Data.WallHeights.IsGarageDoor"/>). Null when the floor has no outline.
    /// </summary>
    public static List<bool>? OutlineGarageDoors(string? wallsJson) =>
        Loops(Parse(wallsJson)).OrderByDescending(Area)
            .Select(w => SegmentMaterials(w)
                .Select((m, i) => WiFi.Data.WallHeights.IsGarageDoor(m, DistanceM(w.Points[i], w.Points[i + 1])))
                .ToList())
            .FirstOrDefault();

    /// <summary>
    /// A floor's shape to fit an import onto: its outline, or when editing has opened it (deleting
    /// one outline wall splits the loop), the convex hull of all its wall points. Null with fewer
    /// than three points.
    /// </summary>
    public static List<(double Lat, double Lng)>? OutlineOrHull(string? wallsJson)
    {
        var outline = OutlinePoints(wallsJson);
        if (outline is { Count: >= 3 }) return outline;
        var pts = Parse(wallsJson).SelectMany(w => w.Points)
            .Select(p => new NetworkOptimizer.Web.Services.InnerSpace.Vec2(p.Lng, p.Lat));
        // A hull is unchanged by the lat/lng scaling, so it can be taken in degrees.
        var hull = NetworkOptimizer.Web.Services.InnerSpace.PlanGeometry.ConvexHull(pts);
        return hull.Count >= 3 ? hull.Select(v => (v.Y, v.X)).ToList() : null;
    }

    /// <summary>The material Draw Layout starts on for a floor.</summary>
    public static string DrawStartMaterial(string? floorWallsJson, string buildingOutline, string? lastInterior) =>
        HasOutline(floorWallsJson) ? (lastInterior ?? DefaultInterior) : buildingOutline;

    /// <summary>
    /// The material a new line takes from the wall it starts on (startOn), while no material was picked in this building: on the outline once the floor has one, the
    /// interior material (the building's last, else drywall); on the outline of a floor still being drawn, that
    /// exterior; on an interior wall or a guardrail, that wall's material. Null on a door, window, or open posts (no
    /// change).
    /// </summary>
    public static string? LineStartMaterial(string startOn, bool hasOutline, string? lastInterior)
    {
        if (string.IsNullOrEmpty(startOn)) return null;
        var kind = WiFi.Data.WallHeights.KindOf(startOn);
        if (kind is WiFi.Data.WallKind.Door or WiFi.Data.WallKind.Window || startOn == "open_posts") return null;
        if (startOn.StartsWith("exterior", StringComparison.OrdinalIgnoreCase))
            return hasOutline ? lastInterior ?? DefaultInterior : startOn;
        return startOn;
    }

    /// <summary>
    /// True when a save closes the floor's first outline: drawing then switches to the building's
    /// last interior material.
    /// </summary>
    public static bool OutlineJustClosed(string? wallsJsonBefore, string? wallsJsonAfter) =>
        !HasOutline(wallsJsonBefore) && HasOutline(wallsJsonAfter);

    // A floor's outline is its largest closed shape (interior rooms can be closed too); its material
    // is the shape's most common segment material, so a door or window cut into it does not count.
    private static string? OutlineMaterial(string? wallsJson) =>
        Loops(Parse(wallsJson))
            .OrderByDescending(Area)
            .Select(w => SegmentMaterials(w).GroupBy(m => m).OrderByDescending(g => g.Count()).First().Key)
            .FirstOrDefault();

    /// <summary>Outline walls whose ends meet within this many meters close one outline.</summary>
    private const double OutlineJoinM = 0.05;

    /// <summary>
    /// The floor's closed shapes: each closed wall, and the outline drawn in pieces, as one closed wall: a loop of
    /// exterior segments (and the doors and windows beside them), wherever they sit in their walls (an outline side
    /// can be the start of a wall that runs on indoors), whose ends meet within <see cref="OutlineJoinM"/>.
    /// KEEP IN SYNC: lan-flow-openings.js floorMainLoop's outline in pieces.
    /// </summary>
    private static IEnumerable<Wall> Loops(List<Wall> walls)
    {
        foreach (var w in walls.Where(IsClosed)) yield return w;
        // The outline's segments: exterior ones, and an opening with an exterior segment beside it in its wall.
        var segs = new List<(Point A, Point B, string Mat)>();
        foreach (var w in walls.Where(w => !IsClosed(w) && w.Points.Count >= 2))
        {
            var mats = SegmentMaterials(w).ToList();
            bool Ext(int i) => i >= 0 && i < mats.Count && mats[i].StartsWith("exterior", StringComparison.OrdinalIgnoreCase);
            for (var i = 0; i < mats.Count; i++)
            {
                var kind = WiFi.Data.WallHeights.KindOf(mats[i]);
                var opening = kind is WiFi.Data.WallKind.Door or WiFi.Data.WallKind.Window;
                if (!Ext(i) && !(opening && (Ext(i - 1) || Ext(i + 1)))) continue;
                if (Near(w.Points[i], w.Points[i + 1], 0.01)) continue;   // a doubled point
                segs.Add((w.Points[i], w.Points[i + 1], mats[i]));
            }
        }
        var used = new bool[segs.Count];
        for (var s0 = 0; s0 < segs.Count; s0++)
        {
            if (used[s0]) continue;
            var taken = new List<int> { s0 };
            var points = new List<Point> { segs[s0].A, segs[s0].B };
            var materials = new List<string> { segs[s0].Mat };
            var closes = false;
            while (true)
            {
                var end = points[^1];
                if (taken.Count > 2 && Near(end, points[0])) { closes = true; break; }
                var next = -1;
                for (var j = 0; j < segs.Count && next < 0; j++)
                    if (!used[j] && !taken.Contains(j) && (Near(segs[j].A, end) || Near(segs[j].B, end))) next = j;
                if (next < 0) break;
                var forward = Near(segs[next].A, end);
                points.Add(forward ? segs[next].B : segs[next].A);
                materials.Add(segs[next].Mat);
                taken.Add(next);
            }
            if (!closes) continue;
            points[^1] = new Point { Lat = points[0].Lat, Lng = points[0].Lng };
            foreach (var j in taken) used[j] = true;
            yield return new Wall { Points = points, Material = materials[0], Materials = materials };
        }
    }

    // Plan distance between two lat/lng points, in meters (flat over a building's size).
    private static bool Near(Point a, Point b, double withinM = OutlineJoinM) => DistanceM(a, b) <= withinM;

    private static double DistanceM(Point a, Point b)
    {
        var dy = (a.Lat - b.Lat) * 110540;
        var dx = (a.Lng - b.Lng) * 111320 * Math.Cos(a.Lat * Math.PI / 180);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static bool IsClosed(Wall w) =>
        w.Points.Count >= 4
        && Math.Abs(w.Points[0].Lat - w.Points[^1].Lat) < 1e-9
        && Math.Abs(w.Points[0].Lng - w.Points[^1].Lng) < 1e-9;

    private static double Area(Wall w)
    {
        double a = 0;
        for (var i = 0; i < w.Points.Count - 1; i++)
            a += w.Points[i].Lng * w.Points[i + 1].Lat - w.Points[i + 1].Lng * w.Points[i].Lat;
        return Math.Abs(a) / 2;
    }

    private static List<Wall> Parse(string? wallsJson)
    {
        if (string.IsNullOrEmpty(wallsJson) || wallsJson == "[]") return new();
        try { return JsonSerializer.Deserialize<List<Wall>>(wallsJson, JsonOpts) ?? new(); }
        catch (JsonException) { return new(); }
    }

    private static IEnumerable<string> SegmentMaterials(Wall w)
    {
        for (var i = 0; i < w.Points.Count - 1; i++)
            yield return w.Materials != null && i < w.Materials.Count && !string.IsNullOrEmpty(w.Materials[i])
                ? w.Materials[i]
                : w.Material;
    }
}
