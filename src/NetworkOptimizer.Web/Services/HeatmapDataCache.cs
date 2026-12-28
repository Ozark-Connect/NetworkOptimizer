using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Models;
using NetworkOptimizer.WiFi.Data;
using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Caches pre-loaded heatmap data (buildings, walls, APs) to avoid re-querying
/// the database on every pan/zoom. Invalidated when underlying data changes.
/// </summary>
public sealed class HeatmapDataCache
{
    private volatile CachedData? _cached;
    private volatile int _version;

    public void Invalidate() => Interlocked.Increment(ref _version);

    /// <summary>
    /// Invalidate and eagerly reload the cache so the next heatmap request is instant.
    /// </summary>
    public async Task InvalidateAndReloadAsync(
        FloorPlanService floorSvc,
        ApMapService apMapSvc,
        PlannedApService plannedApSvc)
    {
        Invalidate();
        await GetOrLoadAsync(floorSvc, apMapSvc, plannedApSvc);
    }

    public async Task<CachedData> GetOrLoadAsync(
        FloorPlanService floorSvc,
        ApMapService apMapSvc,
        PlannedApService plannedApSvc)
    {
        var current = _cached;
        if (current != null && current.Version == _version)
            return current;

        // Reload all data (version changed via Invalidate())
        var snapshotVersion = _version;

        var allBuildings = await floorSvc.GetBuildingsAsync();
        var apMarkers = await apMapSvc.GetApMapMarkersAsync();
        var plannedAps = await plannedApSvc.GetAllAsync();

        // Pre-parse walls from JSON (avoid re-deserializing on every request)
        var (wallsByFloor, buildingFloorInfos) = BuildingData(allBuildings);

        var radioFingerprint = ComputeRadioFingerprint(apMarkers);
        var data = new CachedData(snapshotVersion, allBuildings, wallsByFloor, apMarkers, plannedAps, buildingFloorInfos, radioFingerprint);
        _cached = data;
        return data;
    }

    /// <summary>The walls on each floor number and each building's floors, as the propagation model reads them.</summary>
    internal static (Dictionary<int, List<PropagationWall>> WallsByFloor, List<BuildingFloorInfo> Buildings) BuildingData(
        List<NetworkOptimizer.Storage.Models.Building> allBuildings)
    {
        var wallsByFloor = new Dictionary<int, List<PropagationWall>>();
        var grades = new Dictionary<NetworkOptimizer.Storage.Models.Building, GradePlane>();
        var footprints = new Dictionary<NetworkOptimizer.Storage.Models.Building, Dictionary<int, List<LatLng>>>();
        foreach (var building in allBuildings)
        {
            // The lowest floor below 1 may be a crawl space whose wall bottoms give the grade's slope.
            var lowest = building.Floors.Where(f => f.FloorNumber < 1).OrderBy(f => f.FloorNumber).FirstOrDefault();
            foreach (var f in building.Floors)
            {
                var floorWalls = new List<PropagationWall>();
                if (!string.IsNullOrEmpty(f.WallsJson))
                {
                    try
                    {
                        floorWalls.AddRange(System.Text.Json.JsonSerializer.Deserialize<List<PropagationWall>>(
                            f.WallsJson,
                            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new());
                    }
                    catch { /* ignore bad JSON */ }
                }
                // The floor's slab ends at its outline (before cabinets join the walls: a run is a closed loop too).
                if (LargestClosedWall(floorWalls) is { } outlineWall)
                {
                    if (!footprints.TryGetValue(building, out var byFloor)) footprints[building] = byFloor = new();
                    byFloor[f.FloorNumber] = outlineWall.Points!;
                }
                if (f == lowest)
                {
                    var levelsBelow = building.Floors.Count(o => o.FloorNumber >= f.FloorNumber && o.FloorNumber < 1);
                    if (CrawlGrade(floorWalls, f.HeightM, levelsBelow) is { } grade)
                    {
                        // Earth under the outline's raised bottoms only for a whole crawl space.
                        grade.Outline.BelowGrade = grade.Whole;
                        grades[building] = grade.Plane;
                    }
                }
                floorWalls.AddRange(CabinetWalls(f.CabinetsJson, f.HeightM));
                if (floorWalls.Count == 0) continue;
                // A wall's height band is a share of its floor's height (WallHeights.Resolve).
                foreach (var w in floorWalls)
                {
                    w.FloorHeightM = f.HeightM;
                    w.ElevationM = building.ElevationM ?? 0;
                }
                if (!wallsByFloor.ContainsKey(f.FloorNumber))
                    wallsByFloor[f.FloorNumber] = new List<PropagationWall>();
                wallsByFloor[f.FloorNumber].AddRange(floorWalls);
            }
        }

        var buildingFloorInfos = allBuildings.Select(building =>
        {
            var floors = building.Floors;
            if (floors.Count == 0) return null;
            return new BuildingFloorInfo
            {
                SwLat = floors.Min(f => f.SwLatitude),
                SwLng = floors.Min(f => f.SwLongitude),
                NeLat = floors.Max(f => f.NeLatitude),
                NeLng = floors.Max(f => f.NeLongitude),
                FloorMaterials = floors.ToDictionary(f => f.FloorNumber, f => f.FloorMaterial),
                Openings = SlabOpenings(floors),
                Footprints = footprints.GetValueOrDefault(building) ?? new(),
                ElevationM = building.ElevationM ?? 0,
                Grade = grades.GetValueOrDefault(building),
                TopFloorHeightM = WallHeights.WallHeightM(floors.MaxBy(f => f.FloorNumber)!.HeightM),
            };
        }).OfType<BuildingFloorInfo>().ToList();
        return (wallsByFloor, buildingFloorInfos);
    }

    /// <summary>
    /// A crawl space's grade: its outline (the largest closed wall) when every segment's bottom edge is raised (its
    /// walls reach the ceiling from a raised bottom, its doors have a sill; windows do not count), as the plane through
    /// those bottoms relative to floor 1's level. levelsBelow: how many floors from this one up to floor 1 (compacted:
    /// no floor 0 means floor -1 sits directly under 1). A partial crawl space (three or more raised segments, the rest
    /// on the floor) gives the plane through its raised bottoms, with Whole false. Null otherwise.
    /// KEEP IN SYNC: lan-flow-buildings.js _crawlSpace and _hangingGrade.
    /// </summary>
    internal static (GradePlane Plane, PropagationWall Outline, bool Whole)? CrawlGrade(List<PropagationWall> walls, double? floorHeightM, int levelsBelow)
    {
        var outline = LargestClosedWall(walls);
        if (outline == null) return null;

        var wallH = WallHeights.WallHeightM(floorHeightM);
        var samples = new List<(double, double, double, double)>();
        var lift = new List<(double, double, double, double, double, bool Full)>();
        var whole = true;
        var pts = outline.Points;
        for (var i = 0; i < pts.Count - 1; i++)
        {
            var lenM = NetworkOptimizer.WiFi.Services.PropagationService.HaversineDistance(pts[i].Lat, pts[i].Lng, pts[i + 1].Lat, pts[i + 1].Lng);
            if (lenM < 0.01) continue;
            var mat = outline.Materials != null && i < outline.Materials.Count && outline.Materials[i] != null ? outline.Materials[i] : outline.Material;
            var span = outline.Spans != null && i < outline.Spans.Count ? outline.Spans[i] : null;
            var (bottom, top) = WallHeights.Resolve(mat, span, floorHeightM, lenM);
            var kind = WallHeights.KindOf(mat);
            if (kind == WallKind.Window) continue;
            var raised = kind == WallKind.Door ? bottom > 0.02
                : kind == WallKind.Wall && bottom > 0.02 && top >= 0.98;
            // A full-height wall is where the ground may bury the basement; a hanging wall or a walk-out door is evidence.
            lift.Add((pts[i].Lat, pts[i].Lng, pts[i + 1].Lat, pts[i + 1].Lng, lenM, !raised && kind == WallKind.Wall));
            if (!raised) { whole = false; continue; }
            samples.Add(((pts[i].Lat + pts[i + 1].Lat) / 2, (pts[i].Lng + pts[i + 1].Lng) / 2, bottom * wallH - levelsBelow * WallHeights.StandardStoreyHeightM, lenM));
        }
        var lo = -levelsBelow * WallHeights.StandardStoreyHeightM;
        var plane = GradePlane.Fit(samples, lo, lo + wallH * 0.95);
        if (plane != null && !whole && lift.Any(s => s.Full)) plane.Lift = lift;
        return plane == null ? null : (plane, outline, whole);
    }

    /// <summary>A floor's outline: its closed wall (four or more points, ends within 5 cm) of the largest area, or null.</summary>
    internal static PropagationWall? LargestClosedWall(List<PropagationWall> walls)
    {
        PropagationWall? outline = null;
        var best = 0.0;
        foreach (var w in walls)
        {
            var p = w.Points;
            if (p is not { Count: >= 4 } || p.Any(q => q == null)) continue;
            if (NetworkOptimizer.WiFi.Services.PropagationService.HaversineDistance(p[0].Lat, p[0].Lng, p[^1].Lat, p[^1].Lng) > 0.05) continue;
            var area = Math.Abs(ShoelaceDeg(p));
            if (area > best) { best = area; outline = w; }
        }
        return outline;
    }

    // Twice the signed area in square degrees: only compared between loops of one floor.
    private static double ShoelaceDeg(List<LatLng> p)
    {
        var s = 0.0;
        for (var i = 0; i < p.Count - 1; i++) s += p[i].Lng * p[i + 1].Lat - p[i + 1].Lng * p[i].Lat;
        return s;
    }

    /// <summary>
    /// Each cabinet as a closed wood wall at its kind's height (CabinetKinds.Band), so a ray pays for it only where it
    /// passes through the cabinet.
    /// </summary>
    internal static List<PropagationWall> CabinetWalls(string? cabinetsJson, double? floorHeightM)
    {
        var result = new List<PropagationWall>();
        if (string.IsNullOrWhiteSpace(cabinetsJson)) return result;
        List<PropagationCabinet>? cabinets;
        try
        {
            cabinets = System.Text.Json.JsonSerializer.Deserialize<List<PropagationCabinet>>(cabinetsJson,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (System.Text.Json.JsonException) { return result; }
        var ceiling = floorHeightM ?? WallHeights.StandardWallHeightM;
        foreach (var c in cabinets ?? new())
        {
            // Stored JSON is whatever a client PUT: a null entry or corner skips that run, never the site's heatmap.
            if (c?.Points is not { Count: 4 } || c.Points.Any(p => p == null)) continue;
            var (bottom, top) = CabinetKinds.Band(c.Kind?.Trim().ToLowerInvariant(), ceiling);
            var span = new WallSpanValue { Bottom = bottom > 0 ? bottom : null, Top = top };
            result.Add(new PropagationWall
            {
                Points = c.Points.Append(c.Points[0]).Select(p => new LatLng { Lat = p.Lat, Lng = p.Lng }).ToList(),
                Material = "wood",
                Spans = Enumerable.Repeat<WallSpanValue?>(span, 4).ToList(),
            });
        }
        return result;
    }

    /// <summary>
    /// Every opening in a building's slabs, keyed by the floor whose slab each opens: its stairs' (<see cref="StairOpenings"/>)
    /// and each floor's open-to-below regions behind a railing (<see cref="FloorOpenings"/>).
    /// </summary>
    internal static Dictionary<int, List<List<LatLng>>> SlabOpenings(IEnumerable<FloorPlan> floors)
    {
        var list = floors.ToList();
        var result = StairOpenings(list);
        var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        foreach (var f in list)
        {
            if (string.IsNullOrWhiteSpace(f.WallsJson) || !list.Any(o => o.FloorNumber < f.FloorNumber)) continue;
            List<PropagationWall>? walls;
            try { walls = System.Text.Json.JsonSerializer.Deserialize<List<PropagationWall>>(f.WallsJson, opts); }
            catch (System.Text.Json.JsonException) { continue; }
            var open = FloorOpenings.Find(walls?.Where(w => w?.Points is { Count: >= 2 } && w.Points.All(p => p != null)).ToList() ?? new(),
                FloorPlanWallMaterials.OutlinePoints(f.WallsJson));
            if (open.Count == 0) continue;
            if (!result.TryGetValue(f.FloorNumber, out var into)) result[f.FloorNumber] = into = new();
            into.AddRange(open);
        }
        return result;
    }

    /// <summary>
    /// The slab openings a building's stairs cut, keyed by the floor whose slab each opens: the upper floor of the
    /// stair's pair (the next existing floor that way; floor 0 often does not exist). A stair with no floor at its
    /// other end opens nothing.
    /// </summary>
    internal static Dictionary<int, List<List<LatLng>>> StairOpenings(IEnumerable<FloorPlan> floors)
    {
        var result = new Dictionary<int, List<List<LatLng>>>();
        var numbers = floors.Select(f => f.FloorNumber).OrderBy(n => n).ToList();
        var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        foreach (var f in floors)
        {
            if (string.IsNullOrWhiteSpace(f.StairsJson)) continue;
            List<PropagationStair>? stairs;
            try { stairs = System.Text.Json.JsonSerializer.Deserialize<List<PropagationStair>>(f.StairsJson, opts); }
            catch (System.Text.Json.JsonException) { continue; }
            foreach (var s in stairs ?? new())
            {
                if (s?.Points == null || s.Points.Any(p => p == null)) continue;
                var up = !string.Equals(s.To, "down", StringComparison.OrdinalIgnoreCase);
                int? upper = up ? numbers.Where(n => n > f.FloorNumber).Select(n => (int?)n).FirstOrDefault() : f.FloorNumber;
                if (up && upper == null) continue;
                if (!up && !numbers.Any(n => n < f.FloorNumber)) continue;
                if (!result.TryGetValue(upper!.Value, out var list)) result[upper.Value] = list = new();
                list.AddRange(StairFootprint.Polygons(s));
            }
        }
        return result;
    }

    /// <summary>
    /// Compute a fingerprint of propagation-relevant AP radio fields.
    /// Changes to antenna mode, TX power, or channel trigger a heatmap recompute.
    /// </summary>
    private static string ComputeRadioFingerprint(List<ApMapMarker> markers)
    {
        // Build a stable string from propagation-relevant fields, sorted by MAC for consistency
        var parts = markers
            .OrderBy(m => m.Mac, StringComparer.OrdinalIgnoreCase)
            .Select(m =>
            {
                var radios = string.Join("|", m.Radios
                    .OrderBy(r => r.Band)
                    .Select(r => $"{r.Band}:{r.TxPowerDbm}:{r.AntennaMode}:{r.Channel}:{r.ChannelWidth}"));
                return $"{m.Mac}={radios}";
            });
        return string.Join(";", parts);
    }

    public sealed record CachedData(
        int Version,
        List<NetworkOptimizer.Storage.Models.Building> Buildings,
        Dictionary<int, List<PropagationWall>> WallsByFloor,
        List<ApMapMarker> ApMarkers,
        List<NetworkOptimizer.Storage.Models.PlannedAp> PlannedAps,
        List<BuildingFloorInfo> BuildingFloorInfos,
        string RadioFingerprint = "");
}
