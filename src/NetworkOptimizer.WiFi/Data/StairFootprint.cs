using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.WiFi.Data;

/// <summary>
/// The plan footprint of a stair: the opening it cuts in the floor above, as lat/lng polygons (one per flight and per
/// landing; one rectangle for a whole switchback, its well included).
/// KEEP IN SYNC: lan-flow-openings.js layoutStairs (footprints), which the 3D map cuts the floor with.
/// </summary>
public static class StairFootprint
{
    private const double Well = 0.1;

    /// <summary>
    /// Which way a new stair drawn on <paramref name="floorNumber"/> goes by default: "down" when the building has a
    /// floor below it and none above (a top floor over a basement), else "up".
    /// </summary>
    public static string DefaultDirection(IEnumerable<int> buildingFloorNumbers, int floorNumber)
    {
        var floors = buildingFloorNumbers.ToList();
        return !floors.Any(f => f > floorNumber) && floors.Any(f => f < floorNumber) ? "down" : "up";
    }

    public static List<List<LatLng>> Polygons(PropagationStair stair)
    {
        var result = new List<List<LatLng>>();
        if (stair.Points.Count < 2) return result;
        var w = Math.Clamp(stair.WidthM > 0 ? stair.WidthM : 0.91, 0.6, 3.0);
        var ordered = stair.FloorEnd == 1 ? Enumerable.Reverse(stair.Points).ToList() : stair.Points.ToList();
        // Local meters about the first point: x east, z north.
        var o = ordered[0];
        var ky = 110540.0;
        var kx = 111320.0 * Math.Cos(o.Lat * Math.PI / 180);
        var pts = ordered.Select(p => new V((p.Lng - o.Lng) * kx, (p.Lat - o.Lat) * ky)).ToList();
        List<LatLng> ToLatLng(IEnumerable<V> poly) => poly.Select(v => new LatLng { Lat = o.Lat + v.Z / ky, Lng = o.Lng + v.X / kx }).ToList();

        if (string.Equals(stair.Shape, "switchback", StringComparison.OrdinalIgnoreCase) && pts.Count == 2)
        {
            var (p0, p1) = (pts[0], pts[1]);
            var u = (p1 - p0).Unit;
            var r = u.Right;
            var s = string.Equals(stair.Turn, "left", StringComparison.OrdinalIgnoreCase) ? r * -1 : r;
            var len = (p1 - p0).Length;
            var c0 = p1 - s * (w / 2);
            var c1 = p1 + s * (w + Well + w / 2);
            result.Add(ToLatLng(new[] { c0 - u * len, c1 - u * len, c1 + u * w, c0 + u * w }));
            return result;
        }

        // Segments; an interior one shorter than 1.5 w is level and joins the landings at its ends.
        var segs = new List<(V A, V B, V U, double L, bool Level)>();
        for (var i = 0; i < pts.Count - 1; i++)
        {
            var d = pts[i + 1] - pts[i];
            if (d.Length < 1e-6) continue;
            var interior = i > 0 && i < pts.Count - 2;
            segs.Add((pts[i], pts[i + 1], d.Unit, d.Length, interior && d.Length < 1.5 * w));
        }
        for (var i = 0; i < segs.Count; i++)
        {
            var g = segs[i];
            if (g.Level) continue;
            var trimA = i > 0 ? w / 2 : 0;
            var trimB = i < segs.Count - 1 ? w / 2 : 0;
            if (g.L - trimA - trimB < 0.1) { segs[i] = g with { Level = true }; continue; }
            result.Add(ToLatLng(Rect(g.A + g.U * trimA, g.B - g.U * trimB, w)));
        }
        for (var i = 0; i < segs.Count - 1; i++)
        {
            var g = segs[i];
            var next = segs[i + 1];
            if (g.Level) continue;
            if (next.Level)
            {
                result.Add(ToLatLng(Rect(next.A - next.U * (w / 2), next.B + next.U * (w / 2), w)));
                continue;
            }
            result.Add(ToLatLng(Rect(g.B - g.U * (w / 2), g.B + g.U * (w / 2), w)));
        }
        return result;
    }

    /// <summary>True when the point is inside the polygon (ray parity, on lat/lng: footprints are meters across).</summary>
    public static bool Contains(List<LatLng> poly, double lat, double lng)
    {
        var inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var a = poly[i];
            var b = poly[j];
            if ((a.Lat > lat) != (b.Lat > lat) && lng < (b.Lng - a.Lng) * (lat - a.Lat) / (b.Lat - a.Lat) + a.Lng)
                inside = !inside;
        }
        return inside;
    }

    private static V[] Rect(V a, V b, double w)
    {
        var r = (b - a).Unit.Right * (w / 2);
        return new[] { a + r, b + r, b - r, a - r };
    }

    // Plan vector: X east, Z north. Right of a direction is (Z, -X) (east to south).
    private readonly record struct V(double X, double Z)
    {
        public static V operator +(V a, V b) => new(a.X + b.X, a.Z + b.Z);
        public static V operator -(V a, V b) => new(a.X - b.X, a.Z - b.Z);
        public static V operator *(V a, double k) => new(a.X * k, a.Z * k);
        public double Length => Math.Sqrt(X * X + Z * Z);
        public V Unit => Length > 0 ? this * (1 / Length) : this;
        public V Right => new(Z, -X);
    }
}
