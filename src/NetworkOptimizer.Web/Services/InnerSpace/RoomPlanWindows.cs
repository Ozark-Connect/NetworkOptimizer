using System.IO.Compression;
using System.Text.Json;

namespace NetworkOptimizer.Web.Services.InnerSpace;

/// <summary>A window or door measured by the scan, in the plan's meter frame (InnerSpace shape frame / ppm).</summary>
public sealed record ScannedOpening(Vec2 Center, double WidthM, double SillM, double HeadM, bool IsDoor);

/// <summary>A cabinet box the scan found: its footprint's four corners in the plan's meter frame, and its kind.</summary>
public sealed record ScannedCabinet(List<Vec2> Corners, string Kind);

/// <summary>
/// Reads the windows, doors, and cabinets InnerSpace drops from a LiDAR scan. They exist only in the RoomPlan
/// capture inside the scan's zip; its frame maps to the plan through the glTF model's AlignNode.
/// </summary>
public static class RoomPlanWindows
{
    private static readonly JsonSerializerOptions Opts = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Openings from <c>scan.zip</c> and <c>scan.gltf</c>. Returns empty when either is missing or
    /// unreadable: scanned openings are a bonus, never a reason to fail an import.
    /// </summary>
    public static List<ScannedOpening> Read(byte[]? zip, string? gltfJson) => ReadScan(zip, gltfJson).Openings;

    /// <summary>The scan's openings, cabinets, and story (floor level), as far as the archive holds them.</summary>
    public static ScanInfo ReadScan(byte[]? zip, string? gltfJson)
    {
        var align = AlignMatrix(gltfJson);
        var capture = Capture(zip);
        if (capture == null) return new ScanInfo(new(), null);
        return align == null
            ? new ScanInfo(new(), capture.Story)
            : new ScanInfo(FromCapture(capture, align), capture.Story, CabinetsFromCapture(capture, align));
    }

    // Kind from a box's height band above the floor. RoomPlan stands most boxes on the floor, so height decides.
    private const double UpperBottomM = 1.0;
    private const double TallTopM = 1.5;

    /// <summary>
    /// Cabinets from an already parsed capture: storage boxes RoomPlan tags as cabinets, and sinks and dishwashers,
    /// which sit in a base run. Each box's footprint maps through the AlignNode matrix like the openings.
    /// </summary>
    public static List<ScannedCabinet> CabinetsFromCapture(RoomPlanCapture capture, IReadOnlyList<double> align)
    {
        var floorY = FloorY(capture);
        var result = new List<ScannedCabinet>();
        foreach (var o in capture.Objects)
        {
            if (o.Transform.Count != 16 || o.Dimensions.Count < 3) continue;
            var cabinet = o.Kind switch
            {
                "storage" => string.Equals(o.Attribute("StorageType"), "cabinet", StringComparison.OrdinalIgnoreCase),
                "sink" or "dishwasher" => true,
                _ => false,
            };
            if (!cabinet) continue;
            double w = o.Dimensions[0], h = o.Dimensions[1], d = o.Dimensions[2];
            if (w < 0.1 || d < 0.1 || h < 0.1) continue;
            var bottom = o.Transform[13] - h / 2 - floorY;
            var top = bottom + h;
            var kind = bottom > UpperBottomM ? "upper" : top >= TallTopM ? "tall" : "base";

            // The box's local x and z axes in the capture's floor plane, then its four corners.
            double cx = o.Transform[12], cz = o.Transform[14];
            double xx = o.Transform[0], xz = o.Transform[2], zx = o.Transform[8], zz = o.Transform[10];
            var corners = new List<Vec2>();
            foreach (var (sx, sz) in new[] { (-1, -1), (1, -1), (1, 1), (-1, 1) })
            {
                var (x, z) = Apply(align, cx + sx * w / 2 * xx + sz * d / 2 * zx, cz + sx * w / 2 * xz + sz * d / 2 * zz);
                corners.Add(new Vec2(x, -z));
            }
            result.Add(new ScannedCabinet(corners, kind));
        }
        return result;
    }

    private static double FloorY(RoomPlanCapture capture) =>
        capture.Floors.FirstOrDefault(f => f.Transform.Count == 16)?.Transform[13]
            ?? capture.Walls.Where(w => w.Transform.Count == 16 && w.Dimensions.Count >= 2)
                .Select(w => w.Transform[13] - w.Dimensions[1] / 2).DefaultIfEmpty(0).Min();

    /// <summary>Openings from an already parsed capture, mapped through a column-major AlignNode matrix.</summary>
    public static List<ScannedOpening> FromCapture(RoomPlanCapture capture, IReadOnlyList<double> align)
    {
        var floorY = FloorY(capture);

        var result = new List<ScannedOpening>();
        void Add(IEnumerable<RoomPlanSurface> items, bool isDoor)
        {
            foreach (var w in items)
            {
                if (w.Transform.Count != 16 || w.Dimensions.Count < 2) continue;
                var (x, z) = Apply(align, w.Transform[12], w.Transform[14]);
                var h = w.Dimensions[1];
                var cy = w.Transform[13] - floorY;
                result.Add(new ScannedOpening(new Vec2(x, -z), w.Dimensions[0],
                    Math.Max(0, cy - h / 2), cy + h / 2, isDoor));
            }
        }
        Add(capture.Windows, false);
        Add(capture.Doors, true);
        return result;
    }

    private static (double X, double Z) Apply(IReadOnlyList<double> m, double x, double z) =>
        (m[0] * x + m[8] * z + m[12], m[2] * x + m[10] * z + m[14]);

    private static IReadOnlyList<double>? AlignMatrix(string? gltfJson)
    {
        if (string.IsNullOrEmpty(gltfJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(gltfJson);
            if (!doc.RootElement.TryGetProperty("nodes", out var nodes)) return null;
            foreach (var n in nodes.EnumerateArray())
            {
                if (n.TryGetProperty("name", out var name) && name.GetString() == "AlignNode"
                    && n.TryGetProperty("matrix", out var m) && m.GetArrayLength() == 16)
                    return m.EnumerateArray().Select(v => v.GetDouble()).ToArray();
            }
            // No AlignNode: the capture frame is already the plan frame.
            return new double[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static RoomPlanCapture? Capture(byte[]? zip)
    {
        if (zip == null || zip.Length == 0) return null;
        try
        {
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            var entry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("draft.json", StringComparison.OrdinalIgnoreCase));
            if (entry == null || entry.Length > 20_000_000) return null;
            using var s = entry.Open();
            return JsonSerializer.Deserialize<RoomPlanCapture>(s, Opts);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException)
        {
            return null;
        }
    }
}
