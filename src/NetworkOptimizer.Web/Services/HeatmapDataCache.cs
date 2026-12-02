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
        var wallsByFloor = new Dictionary<int, List<PropagationWall>>();
        foreach (var building in allBuildings)
        {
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
                floorWalls.AddRange(CabinetWalls(f.CabinetsJson, f.HeightM));
                if (floorWalls.Count == 0) continue;
                // A wall's height band is a share of its floor's height (WallHeights.Resolve).
                foreach (var w in floorWalls) w.FloorHeightM = f.HeightM;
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
                ElevationM = building.ElevationM ?? 0,
            };
        }).OfType<BuildingFloorInfo>().ToList();

        var radioFingerprint = ComputeRadioFingerprint(apMarkers);
        var data = new CachedData(snapshotVersion, allBuildings, wallsByFloor, apMarkers, plannedAps, buildingFloorInfos, radioFingerprint);
        _cached = data;
        return data;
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
