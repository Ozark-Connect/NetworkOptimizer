using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.WiFi.Data;

/// <summary>
/// A floor's openings to the floor below: regions inside its outline bounded by a railing that no door leads into (a
/// loft's railing across a room, a balcony over a great room). A ray through one pays no loss for that floor's slab,
/// as through a stair's opening. KEEP IN SYNC: lan-flow-openings.js floorOpenings (the 3D map cuts the same holes).
/// </summary>
public static class FloorOpenings
{
    private const double CellM = 0.05;      // the grid an opening is found on
    private const double WallHalfM = 0.07;  // half a wall's or railing's width on that grid
    private const double MinM2 = 1.0;       // a region smaller than this is a gap between walls, never an opening
    private const double MaxCells = 400000; // a floor's grid is never bigger than this
    private const double EndTolM = 0.15;    // a railing this near the outline is on it (an attached run's), not inside

    private const byte Free = 0, Solid = 1, Door = 2, Rail = 3, Outside = 4;

    /// <summary>
    /// The floor's openings as lat/lng loops. The floor is cut into regions by its walls, windows, and railings (doors
    /// are walls here, so a room is its own region); a region beside a railing with no door on its edge is open. When
    /// every region beside a railing is doorless the railing settles nothing and none opens, unless a region is bounded
    /// by railing alone. A railing's <see cref="PropagationWall.OpenBelow"/> overrides that for the regions beside it.
    /// </summary>
    /// <param name="walls">The floor's walls.</param>
    /// <param name="outline">The floor's outline (FloorPlanWallMaterials.OutlinePoints), or null when it has none.</param>
    public static List<List<LatLng>> Find(IReadOnlyList<PropagationWall> walls, IReadOnlyList<(double Lat, double Lng)>? outline)
    {
        var result = new List<List<LatLng>>();
        if (outline is not { Count: >= 3 } || walls.Count == 0) return result;
        double lat0 = outline[0].Lat, lng0 = outline[0].Lng, kx = 111320 * Math.Cos(lat0 * Math.PI / 180), ky = 110540;
        (double X, double Y) M(double lat, double lng) => ((lng - lng0) * kx, (lat - lat0) * ky);
        var main = outline.Select(p => M(p.Lat, p.Lng)).ToList();

        var segs = new List<Seg>();
        var marked = new List<Seg>();
        var rails = 0;
        foreach (var w in walls)
        {
            for (var i = 0; i < w.Points.Count - 1; i++)
            {
                var mat = w.Materials != null && i < w.Materials.Count && !string.IsNullOrEmpty(w.Materials[i]) ? w.Materials[i] : w.Material;
                if (mat == "open_posts") continue;
                var kind = WallHeights.KindOf(mat);
                var a = M(w.Points[i].Lat, w.Points[i].Lng);
                var b = M(w.Points[i + 1].Lat, w.Points[i + 1].Lng);
                var mid = ((a.X + b.X) / 2, (a.Y + b.Y) / 2);
                if (kind == WallKind.Guardrail)
                {
                    if (!Inside(mid, main) || LoopDist(mid, main) <= EndTolM) continue;
                    rails++;
                    if (w.OpenBelow is "a" or "b" or "none") marked.Add(new Seg(a, b, Rail, w.OpenBelow));
                }
                segs.Add(new Seg(a, b, kind == WallKind.Door ? Door : kind == WallKind.Guardrail ? Rail : Solid, null));
            }
        }
        if (rails == 0) return result;

        double x0 = main.Min(p => p.X), y0 = main.Min(p => p.Y), x1 = main.Max(p => p.X), y1 = main.Max(p => p.Y);
        // A big floor takes coarser cells (at most MaxCells), its walls drawn at least a cell and a half wide so none leaks.
        var c = Math.Max(CellM, Math.Sqrt((x1 - x0) * (y1 - y0) / MaxCells));
        var half = Math.Max(WallHalfM, c * 0.75);
        int nx = (int)Math.Ceiling((x1 - x0) / c) + 2, ny = (int)Math.Ceiling((y1 - y0) / c) + 2;
        (double X, double Y) At(int i, int j) => (x0 + (i - 0.5) * c, y0 + (j - 0.5) * c);
        var grid = new byte[nx * ny];
        for (var j = 0; j < ny; j++)
            for (var i = 0; i < nx; i++)
                if (!Inside(At(i, j), main)) grid[j * nx + i] = Outside;
        var r = (int)Math.Ceiling(half / c);
        foreach (var s in segs)
        {
            var len = Math.Sqrt((s.B.X - s.A.X) * (s.B.X - s.A.X) + (s.B.Y - s.A.Y) * (s.B.Y - s.A.Y));
            var steps = Math.Max(1, (int)Math.Ceiling(len / (c / 2)));
            for (var t = 0; t <= steps; t++)
            {
                double px = s.A.X + (s.B.X - s.A.X) * t / steps, py = s.A.Y + (s.B.Y - s.A.Y) * t / steps;
                int ci = (int)Math.Floor((px - x0) / c + 0.5), cj = (int)Math.Floor((py - y0) / c + 0.5);
                for (var dj = -r; dj <= r; dj++)
                {
                    for (var di = -r; di <= r; di++)
                    {
                        int i = ci + di, j = cj + dj;
                        if (i < 0 || j < 0 || i >= nx || j >= ny) continue;
                        var q = At(i, j);
                        if (Math.Sqrt((q.X - px) * (q.X - px) + (q.Y - py) * (q.Y - py)) > half) continue;
                        var o = j * nx + i;
                        // A door wins its cells.
                        if (grid[o] != Outside && (grid[o] == Free || s.Kind == Door)) grid[o] = s.Kind;
                    }
                }
            }
        }

        // Regions: 4-connected free cells, each with what borders it.
        var region = Enumerable.Repeat(-1, nx * ny).ToArray();
        var info = new List<Region>();
        for (var s0 = 0; s0 < nx * ny; s0++)
        {
            if (grid[s0] != Free || region[s0] >= 0) continue;
            var g = new Region();
            info.Add(g);
            var id = info.Count - 1;
            region[s0] = id;
            var stack = new Stack<int>();
            stack.Push(s0);
            while (stack.Count > 0)
            {
                var o = stack.Pop();
                int i = o % nx, j = o / nx;
                g.Cells.Add(o);
                foreach (var (di, dj) in Neighbors)
                {
                    int ii = i + di, jj = j + dj;
                    if (ii < 0 || jj < 0 || ii >= nx || jj >= ny) continue;
                    var n = jj * nx + ii;
                    switch (grid[n])
                    {
                        case Free:
                            if (region[n] < 0) { region[n] = id; stack.Push(n); }
                            break;
                        case Rail: g.Rail = true; break;
                        case Door: g.Door = true; break;
                        default: g.Wall = true; break;
                    }
                }
            }
        }
        var beside = info.Where(g => g.Rail && g.Cells.Count * c * c >= MinM2).ToList();
        var auto = beside.All(g => !g.Door)
            ? beside.Where(g => !g.Wall && !g.Door).ToHashSet()
            : beside.Where(g => !g.Door).ToHashSet();

        // A railing's own setting: the region just off each side of its middle (stepping out past its width).
        Region? SideOf(Seg s, int sg)
        {
            double dx = s.B.X - s.A.X, dy = s.B.Y - s.A.Y, l = Math.Sqrt(dx * dx + dy * dy);
            double mx = (s.A.X + s.B.X) / 2, my = (s.A.Y + s.B.Y) / 2;
            if (l < 1e-9) return null;
            for (var d = half + c; d < half + 0.5 + c; d += c / 2)
            {
                int i = (int)Math.Floor((mx - sg * dy / l * d - x0) / c + 0.5);
                int j = (int)Math.Floor((my + sg * dx / l * d - y0) / c + 0.5);
                if (i < 0 || j < 0 || i >= nx || j >= ny) return null;
                var at = region[j * nx + i];
                if (at >= 0) return info[at];
                if (grid[j * nx + i] != Rail) return null;   // past its own width there is a wall, not a region
            }
            return null;
        }
        var forced = new HashSet<Region>();
        var closed = new HashSet<Region>();
        foreach (var s in marked)
        {
            var sa = SideOf(s, 1);
            var sb = SideOf(s, -1);
            if (s.Mode == "a") { if (sa != null) forced.Add(sa); if (sb != null) closed.Add(sb); }
            else if (s.Mode == "b") { if (sb != null) forced.Add(sb); if (sa != null) closed.Add(sa); }
            else { if (sa != null) closed.Add(sa); if (sb != null) closed.Add(sb); }
        }

        foreach (var g in forced.Concat(auto.Where(g => !closed.Contains(g))).Distinct())
        {
            var loop = Outline(g.Cells, nx, x0, y0, c, half);
            if (loop.Count < 3) continue;
            result.Add(loop.Select(p => new LatLng { Lat = lat0 + p.Y / ky, Lng = lng0 + p.X / kx }).ToList());
        }
        return result;
    }

    private static readonly (int, int)[] Neighbors = { (1, 0), (-1, 0), (0, 1), (0, -1) };

    private sealed record Seg((double X, double Y) A, (double X, double Y) B, byte Kind, string? Mode);

    private sealed class Region
    {
        public List<int> Cells { get; } = new();
        public bool Rail { get; set; }
        public bool Door { get; set; }
        public bool Wall { get; set; }
    }

    // A region's outline from its cells: the cell edges between it and the rest, chained into loops, the longest kept,
    // its staircase simplified (Douglas-Peucker, half a wall's width).
    private static List<(double X, double Y)> Outline(List<int> cells, int nx, double x0, double y0, double c, double tol)
    {
        var inR = cells.ToHashSet();
        var next = new Dictionary<(int, int), (int, int)>();
        foreach (var o in cells)
        {
            int i = o % nx, j = o / nx;
            if (!inR.Contains(o - nx)) next[(i, j)] = (i + 1, j);
            if (!inR.Contains(o + 1)) next[(i + 1, j)] = (i + 1, j + 1);
            if (!inR.Contains(o + nx)) next[(i + 1, j + 1)] = (i, j + 1);
            if (!inR.Contains(o - 1)) next[(i, j + 1)] = (i, j);
        }
        var best = new List<(int, int)>();
        var seen = new HashSet<(int, int)>();
        foreach (var start in next.Keys)
        {
            if (seen.Contains(start)) continue;
            var loop = new List<(int, int)>();
            for (var k = start; next.ContainsKey(k) && seen.Add(k); k = next[k]) loop.Add(k);
            if (loop.Count > best.Count) best = loop;
        }
        var pts = best.Select(k => (X: x0 + (k.Item1 - 1) * c, Y: y0 + (k.Item2 - 1) * c)).ToList();
        if (pts.Count < 4) return pts;
        // Split at the point farthest from the first, so each half simplifies as an open line.
        var fi = 0;
        var fd = 0.0;
        for (var i = 1; i < pts.Count; i++)
        {
            var d = Math.Sqrt((pts[i].X - pts[0].X) * (pts[i].X - pts[0].X) + (pts[i].Y - pts[0].Y) * (pts[i].Y - pts[0].Y));
            if (d > fd) { fd = d; fi = i; }
        }
        var h1 = Simplify(pts.GetRange(0, fi + 1), tol);
        var h2 = Simplify(pts.GetRange(fi, pts.Count - fi).Append(pts[0]).ToList(), tol);
        return h1.Take(h1.Count - 1).Concat(h2.Take(h2.Count - 1)).ToList();
    }

    private static List<(double X, double Y)> Simplify(List<(double X, double Y)> p, double tol)
    {
        if (p.Count < 3) return p;
        var a = p[0];
        var b = p[^1];
        double dx = b.X - a.X, dy = b.Y - a.Y, l = Math.Sqrt(dx * dx + dy * dy);
        if (l < 1e-12) l = 1;
        var far = 0.0;
        var at = 0;
        for (var i = 1; i < p.Count - 1; i++)
        {
            var d = Math.Abs((p[i].X - a.X) * dy - (p[i].Y - a.Y) * dx) / l;
            if (d > far) { far = d; at = i; }
        }
        if (far <= tol) return new List<(double X, double Y)> { a, b };
        var left = Simplify(p.GetRange(0, at + 1), tol);
        var right = Simplify(p.GetRange(at, p.Count - at), tol);
        return left.Take(left.Count - 1).Concat(right).ToList();
    }

    private static bool Inside((double X, double Y) p, List<(double X, double Y)> loop)
    {
        var inside = false;
        for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++)
        {
            var (ax, ay) = loop[i];
            var (bx, by) = loop[j];
            if ((ay > p.Y) != (by > p.Y) && p.X < (bx - ax) * (p.Y - ay) / (by - ay) + ax) inside = !inside;
        }
        return inside;
    }

    private static double LoopDist((double X, double Y) p, List<(double X, double Y)> loop)
    {
        var best = double.MaxValue;
        for (var i = 0; i < loop.Count; i++)
        {
            var a = loop[i];
            var b = loop[(i + 1) % loop.Count];
            double dx = b.X - a.X, dy = b.Y - a.Y, l2 = dx * dx + dy * dy;
            var t = l2 > 0 ? Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / l2, 0, 1) : 0;
            double ex = p.X - a.X - t * dx, ey = p.Y - a.Y - t * dy;
            best = Math.Min(best, Math.Sqrt(ex * ex + ey * ey));
        }
        return best;
    }
}
