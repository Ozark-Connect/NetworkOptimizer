using NetworkOptimizer.Web.Services.InnerSpace;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// The building outline found in a floor plan image (underlay-outline.js): the analysis canvas size, the
/// outline's convex hull in that canvas's pixels (y down), and the outline's wall pixels.
/// </summary>
public sealed class UnderlayOutlineDetection
{
    public double Width { get; set; }
    public double Height { get; set; }
    public List<UnderlayOutlinePoint>? Hull { get; set; }

    /// <summary>
    /// The wall network's pixels as a base64 bitmap of <see cref="InkCell"/>-pixel squares, row-major, bit k at
    /// byte k/8, bit k%8. Null from an older script: the hull's edges then stand in for the walls.
    /// </summary>
    public string? Ink { get; set; }

    /// <summary>The side of one <see cref="Ink"/> cell in canvas pixels.</summary>
    public int InkCell { get; set; }
}

/// <summary>A hull point in analysis-canvas pixels.</summary>
public sealed class UnderlayOutlinePoint
{
    public double X { get; set; }
    public double Y { get; set; }
}

/// <summary>
/// Overlay placement from a fit: axis-aligned bounds, the CSS rotation (degrees, clockwise on screen), the fit's
/// score (the share of the drawn outline that lands on the plan's walls), its stretch (the plan's width scale over
/// its height scale, 1 when the plan keeps its own proportions), and whether the image is mirrored left to right
/// before the rotation.
/// </summary>
public readonly record struct UnderlayPlacement(double SwLat, double SwLng, double NeLat, double NeLng, double RotationDeg, double Score,
    double Stretch = 1, bool Mirrored = false);

/// <summary>
/// A fit's outcome: the placement when trusted, the best score found, why it was not trusted, and for the best
/// candidate the share of its footprint near plan ink (chance) and of the plan's walls inside its outline (coverage).
/// </summary>
public readonly record struct UnderlayFitResult(UnderlayPlacement? Placement, double Score, string Reason,
    double Chance = 0, double Coverage = 0);

/// <summary>
/// Fits a floor plan image onto a building's drawn outline, for the Signal Map underlay. Candidate placements come
/// from the plan's outline rectangle against the drawn one; each is refined and scored by how much of the drawn
/// outline lands on the plan's walls. Only the outline is scored: the fit lines a plan up before the rest is drawn.
/// Extra ink (a patio, furniture, notes) costs nothing. Below <see cref="MinScore"/> nothing is fitted.
/// </summary>
public static class UnderlayFit
{
    private const double MetersPerDegree = 111320;

    /// <summary>The least share of the drawn outline that must land on the plan's walls for a fit to be used.</summary>
    public const double MinScore = 0.88;

    /// <summary>
    /// Orientations scoring within this of the best are a tie, which the image as uploaded wins over its mirror, then
    /// the smallest rotation.
    /// </summary>
    public const double OrientationTie = 0.03;

    /// <summary>
    /// Above this share of the building's footprint lying near plan ink, a hit means nothing (a hatched or
    /// noisy plan), so no fit is trusted.
    /// </summary>
    public const double MaxChance = 0.6;

    /// <summary>
    /// The least share of the plan's wall network that must lie inside the fitted outline: the network is the
    /// building, so an outline holding less of it sits on one part of the plan.
    /// </summary>
    public const double MinCoverage = 0.4;

    /// <summary>A drawn-outline sample hits when it is this close to a plan wall pixel (or 2 px, if more).</summary>
    public const double ToleranceM = 0.07;

    private const double CoverageTie = 0.1;
    private const double SampleSpacingM = 0.25;
    private const int MaxSamples = 20_000;
    private const int SearchSamples = 600;
    private const double MinTolerancePx = 2;
    private const int InkGrid = 256;
    // Each refinement gets its own budget, so the orientations refined last are never starved by the first ones;
    // the total cap is only a backstop on time.
    private const int EvaluationsPerRefine = 1500;
    private const int MaxEvaluations = 32_000;
    private const double MaxTurn = 3 * Math.PI / 180;
    private static readonly double MaxScaleDrift = Math.Log(1.15);

    /// <summary>
    /// The most the plan may stretch on one of its axes against the other (1.2 = 20%), so a roughly drawn outline
    /// still fits. Only for a plan drawn square to its image: stretching a tilted one would shear it.
    /// </summary>
    public const double MaxStretch = 1.2;
    private static readonly double MaxLogR = Math.Log(MaxStretch) / 2;
    private const double AxisAlignedDeg = 1.5;

    /// <summary>The trusted placement, or null. See <see cref="Evaluate"/>.</summary>
    public static UnderlayPlacement? Fit(UnderlayOutlineDetection? detection, IReadOnlyList<(double Lat, double Lng)>? target,
        IReadOnlyList<bool>? garageDoors = null) =>
        Evaluate(detection, target, garageDoors).Placement;

    /// <summary>
    /// Fits the detected plan onto <paramref name="target"/>: the floor's drawn outline as an ordered ring (or the
    /// hull of the wall points when no outline is closed), which is also what is scored. <paramref name="garageDoors"/>
    /// flags the ring's sides that are garage doors (side i runs from point i to the next): a plan draws one as a gap,
    /// so those sides are not scored. A narrower door stays scored: skipping it frees a whole side of a small
    /// outline, and a wrong plan then slides through it. The placement is null when an input is missing or malformed
    /// or the best score is below <see cref="MinScore"/>. Never throws.
    /// </summary>
    public static UnderlayFitResult Evaluate(UnderlayOutlineDetection? detection, IReadOnlyList<(double Lat, double Lng)>? target,
        IReadOnlyList<bool>? garageDoors = null)
    {
        try
        {
            return EvaluateCore(detection, target, garageDoors);
        }
        catch (Exception ex)
        {
            return new UnderlayFitResult(null, 0, "error: " + ex.GetType().Name);
        }
    }

    private static UnderlayFitResult Reject(string reason, double score = 0) => new(null, score, reason);

    private static UnderlayFitResult EvaluateCore(UnderlayOutlineDetection? detection, IReadOnlyList<(double Lat, double Lng)>? target,
        IReadOnlyList<bool>? garageDoors)
    {
        if (detection?.Hull == null) return Reject("no outline");
        if (target == null || target.Count < 3) return Reject("no drawn outline");
        var w = detection.Width;
        var h = detection.Height;
        if (!Finite(w) || !Finite(h) || w < 16 || h < 16 || w > 4096 || h > 4096) return Reject("bad canvas size");
        if (detection.Hull.Count < 3 || detection.Hull.Count > 20_000) return Reject("bad outline");
        if (target.Count > 100_000) return Reject("drawn outline too large");
        foreach (var p in detection.Hull)
            if (!Finite(p.X) || !Finite(p.Y) || p.X < -1 || p.Y < -1 || p.X > w + 1 || p.Y > h + 1) return Reject("bad outline");
        foreach (var (lat, lng) in target)
            if (!ValidLatLng(lat, lng)) return Reject("bad drawn outline");

        // Target in local meters (x east, y north) around its mean.
        var refLat = target.Average(p => p.Lat);
        var refLng = target.Average(p => p.Lng);
        var cosLat = Math.Cos(refLat * Math.PI / 180);
        if (cosLat < 0.01) return Reject("bad drawn outline");
        Vec2 ToM(double lat, double lng) => new((lng - refLng) * cosLat * MetersPerDegree, (lat - refLat) * MetersPerDegree);
        var ring = target.Select(p => ToM(p.Lat, p.Lng)).ToList();
        var targetHull = PlanGeometry.ConvexHull(ring);
        if (targetHull.Count < 3 || PlanGeometry.Area(targetHull) < 1) return Reject("drawn outline too small");
        var tRect = MinAreaRect(targetHull);
        if (tRect == null) return Reject("drawn outline too small");
        var (tCenter, tw, th, tAngle) = tRect.Value;
        var tMax = Math.Max(tw, th);

        // Flags that do not match the ring (a stale or partial list) are ignored rather than trusted.
        var skip = garageDoors != null && garageDoors.Count == ring.Count ? garageDoors : null;
        var samples = Sample(ring.Select((p, i) => (p, ring[(i + 1) % ring.Count])).Where((_, i) => skip == null || !skip[i]).ToList());
        if (samples.Length < 8) return Reject("drawn outline too short");
        var stride = Math.Max(1, samples.Length / SearchSamples);
        var searchSamples = samples.Where((_, i) => i % stride == 0).ToArray();

        // Image hull around the image center, y flipped to point up like the meters.
        var imgHull = PlanGeometry.ConvexHull(detection.Hull.Select(p => new Vec2(p.X - w / 2, -(p.Y - h / 2))));
        if (imgHull.Count < 3 || PlanGeometry.Area(imgHull) < 1) return Reject("outline too small");
        if (MinAreaRect(imgHull) == null) return Reject("outline too small");

        var ink = InkMap.Build(detection, imgHull, w, h);
        if (ink == null) return Reject("no plan walls");

        var scorer = new Scorer(ink, w, h);
        var candidates = new List<(int K, Pose Pose)>();
        // Orientations 0-3 rotate the image as uploaded; 4-7 rotate its mirror (a plan printed or drawn reversed).
        foreach (var mirrored in new[] { false, true })
        {
            var shown = mirrored ? PlanGeometry.ConvexHull(imgHull.Select(p => new Vec2(-p.X, p.Y))) : imgHull;
            var iRect = MinAreaRect(shown);
            if (iRect == null) continue;
            var (iCenter, iw, ih, iAngle) = iRect.Value;

            // A plan drawn square to its image may stretch along the image's axes; its rectangle's width runs along the
            // image's x when the rectangle sits nearer 0 than 90 degrees.
            var tilt = Math.Abs(Math.IEEERemainder(iAngle, Math.PI / 2)) * 180 / Math.PI;
            var allowStretch = tilt < AxisAlignedDeg;
            var widthAlongX = Math.Abs(Math.Cos(iAngle)) >= Math.Abs(Math.Sin(iAngle));

            for (var k = 0; k < 4; k++)
            {
                var phi = tAngle + k * Math.PI / 2 - iAngle;   // y-up rotation applied to the image
                var eu = k % 2 == 0 ? tw : th;                 // target extent the image rectangle's width lands on
                var ev = k % 2 == 0 ? th : tw;
                var poses = new List<(double LogS, double LogR)>();
                foreach (var s in new[] { eu / iw, ev / ih, Math.Sqrt(eu * ev / (iw * ih)) })
                    if (Finite(s) && s > 0) poses.Add((Math.Log(s), 0));
                if (allowStretch)
                {
                    // Each rectangle side scaled onto its target side, within the stretch limit.
                    double su = eu / iw, sv = ev / ih;
                    var (sx, sy) = widthAlongX ? (su, sv) : (sv, su);
                    if (Finite(sx) && Finite(sy) && sx > 0 && sy > 0)
                        poses.Add((Math.Log(sx * sy) / 2, Math.Clamp(Math.Log(sx / sy) / 2, -MaxLogR, MaxLogR)));
                }
                foreach (var (logS, logR) in poses)
                {
                    var s = Math.Exp(logS);
                    foreach (var c in Anchors(iCenter, iw, ih, iAngle, tCenter, tw, th, tAngle, s, phi))
                        candidates.Add((k + (mirrored ? 4 : 0), new Pose(c.X, c.Y, logS, phi, logR, mirrored, allowStretch)));
                }
            }
        }
        if (candidates.Count == 0) return Reject("no candidate");

        // Pre-score every candidate with a wide capture, refine the best two of each orientation.
        var capture = Math.Max(0.5, 0.05 * tMax);
        var refined = new List<(int K, Pose Pose, double Score, double Soft)>();
        foreach (var group in candidates.GroupBy(c => c.K))
        {
            var top = group.OrderByDescending(c => scorer.Soft(searchSamples, c.Pose, capture)).Take(2);
            foreach (var (k, pose) in top)
            {
                var p = Refine(scorer, searchSamples, pose, tMax, capture, pose.AllowStretch);
                refined.Add((k, p, scorer.Hits(samples, p), scorer.Soft(samples, p, ToleranceM)));
            }
        }

        // An orientation whose outline leaves most of the plan's walls outside it sits on part of the plan (one room
        // of it) and cannot win, however well its edges land on interior walls.
        var perOrientation = refined.GroupBy(r => r.K)
            .Select(g => g.OrderByDescending(r => r.Score).ThenByDescending(r => r.Soft).First())
            .Select(r => (r.K, r.Pose, r.Score, r.Soft, Coverage: scorer.Coverage(r.Pose, ring)))
            .OrderByDescending(r => r.Score).ThenByDescending(r => r.Soft)
            .ToList();
        var covering = perOrientation.Where(r => r.Coverage >= MinCoverage).ToList();
        if (covering.Count == 0)
        {
            var top = perOrientation[0];
            return Reject($"outline covers {top.Coverage:0.00} of the plan", top.Score) with { Coverage = top.Coverage };
        }
        // Ties (a symmetric outline) go to the image as uploaded, then to the smallest rotation: a mirror is chosen
        // only when it fits clearly better. A symmetric tie holds the same share of the plan; one holding much less is
        // a smaller fit onto part of the plan, never a tie.
        var top0 = covering[0];
        var best = top0;
        foreach (var r in covering.Skip(1))
        {
            if (top0.Score - r.Score > OrientationTie || Math.Abs(r.Coverage - top0.Coverage) > CoverageTie) continue;
            var preferred = r.Pose.Mirrored != best.Pose.Mirrored
                ? !r.Pose.Mirrored
                : Math.Abs(RotationDeg(r.Pose.Phi)) < Math.Abs(RotationDeg(best.Pose.Phi));
            if (preferred) best = r;
        }

        var chance = scorer.Chance(best.Pose, tCenter, tw, th, tAngle);
        var diag = new UnderlayFitResult(null, best.Score, "", chance, best.Coverage);
        if (best.Score < MinScore) return diag with { Reason = $"score {best.Score:0.00}" };
        if (chance > MaxChance) return diag with { Reason = $"plan walls too dense ({chance:0.00})" };

        var widthM = best.Pose.Sx * w;
        var heightM = best.Pose.Sy * h;
        if (Math.Max(widthM, heightM) > 50 * tMax || Math.Max(widthM, heightM) < 0.5 * tMax) return diag with { Reason = "implausible size" };
        var latHalf = heightM / 2 / MetersPerDegree;
        var lngHalf = widthM / 2 / (MetersPerDegree * cosLat);
        var cLat = refLat + best.Pose.Cy / MetersPerDegree;
        var cLng = refLng + best.Pose.Cx / (MetersPerDegree * cosLat);
        var placement = new UnderlayPlacement(cLat - latHalf, cLng - lngHalf, cLat + latHalf, cLng + lngHalf,
            Math.Round(RotationDeg(best.Pose.Phi), 1), Math.Round(best.Score, 3), Math.Round(best.Pose.Sx / best.Pose.Sy, 3),
            best.Pose.Mirrored);
        if (!Finite(placement.SwLat) || !Finite(placement.SwLng) || !Finite(placement.NeLat) || !Finite(placement.NeLng)
            || !Finite(placement.RotationDeg))
            return diag with { Reason = "bad placement" };
        return diag with { Placement = placement, Reason = "fitted" };
    }

    // A placement: where the image center lands (meters), the log of meters per canvas pixel (the geometric mean of
    // the two axes), the y-up rotation, half the log of the x scale over the y scale (0 keeps the proportions), and
    // whether the image is mirrored (x negated) before the scale and rotation. AllowStretch rides along for Refine.
    private readonly record struct Pose(double Cx, double Cy, double LogS, double Phi, double LogR = 0, bool Mirrored = false,
        bool AllowStretch = false)
    {
        public double Sx => Math.Exp(LogS + LogR);
        public double Sy => Math.Exp(LogS - LogR);
    }

    // Where the image center lands with the image rectangle's center on the target's, and with each image rectangle
    // corner on the matching target corner (so a plan with extra on one side still lines its house corner up).
    private static IEnumerable<Vec2> Anchors(Vec2 iCenter, double iw, double ih, double iAngle,
        Vec2 tCenter, double tw, double th, double tAngle, double s, double phi)
    {
        var mc = (iCenter * s).Rotate(phi);
        yield return tCenter - mc;
        var uT = new Vec2(Math.Cos(tAngle), Math.Sin(tAngle));
        var vT = new Vec2(-Math.Sin(tAngle), Math.Cos(tAngle));
        foreach (var (su, sv) in new[] { (1, 1), (1, -1), (-1, 1), (-1, -1) })
        {
            var corner = iCenter + new Vec2(su * iw / 2, sv * ih / 2).Rotate(iAngle);
            var m = (corner * s).Rotate(phi);
            var d = m - mc;
            var du = Math.Sign(d.X * uT.X + d.Y * uT.Y);
            var dv = Math.Sign(d.X * vT.X + d.Y * vT.Y);
            var t = tCenter + uT * (du * tw / 2) + vT * (dv * th / 2);
            yield return t - m;
        }
    }

    // Coordinate descent over translation, scale, and rotation, coarse to fine, within a few degrees and percent.
    private static Pose Refine(Scorer scorer, Vec2[] samples, Pose start, double tMax, double capture, bool allowStretch)
    {
        var best = start;
        var dt = Math.Max(0.05, 0.03 * tMax);
        var ds = 0.03;
        var dphi = 1.0 * Math.PI / 180;
        var width = capture;
        var budget = Math.Min(scorer.Evaluations + EvaluationsPerRefine, MaxEvaluations);
        while (dt > 0.01 && scorer.Evaluations < budget)
        {
            var bestScore = scorer.Soft(samples, best, width);
            for (var iter = 0; iter < 25 && scorer.Evaluations < budget; iter++)
            {
                var improved = false;
                foreach (var next in Neighbors(best, dt, ds, dphi, allowStretch))
                {
                    if (Math.Abs(next.Phi - start.Phi) > MaxTurn || Math.Abs(next.LogS - start.LogS) > MaxScaleDrift
                        || Math.Abs(next.LogR) > MaxLogR + 1e-9) continue;
                    var sc = scorer.Soft(samples, next, width);
                    if (sc > bestScore + 1e-9) { bestScore = sc; best = next; improved = true; }
                }
                if (!improved) break;
            }
            dt /= 2; ds /= 2; dphi /= 2;
            width = Math.Max(ToleranceM, width / 2);
        }
        return best;
    }

    private static IEnumerable<Pose> Neighbors(Pose p, double dt, double ds, double dphi, bool allowStretch)
    {
        yield return p with { Cx = p.Cx + dt };
        yield return p with { Cx = p.Cx - dt };
        yield return p with { Cy = p.Cy + dt };
        yield return p with { Cy = p.Cy - dt };
        yield return p with { LogS = p.LogS + ds };
        yield return p with { LogS = p.LogS - ds };
        yield return p with { Phi = p.Phi + dphi };
        yield return p with { Phi = p.Phi - dphi };
        if (!allowStretch) yield break;
        yield return p with { LogR = p.LogR + ds / 2 };
        yield return p with { LogR = p.LogR - ds / 2 };
    }

    // Points every SampleSpacingM along each segment, ends included; the spacing widens on a very large plan.
    private static Vec2[] Sample(List<(Vec2 A, Vec2 B)> segments)
    {
        var total = segments.Sum(s => (s.B - s.A).Length);
        if (!Finite(total) || total <= 0) return Array.Empty<Vec2>();
        var spacing = Math.Max(SampleSpacingM, total / MaxSamples);
        var pts = new List<Vec2>();
        foreach (var (a, b) in segments)
        {
            var len = (b - a).Length;
            if (len < 1e-6) continue;
            var n = Math.Max(1, (int)Math.Ceiling(len / spacing));
            for (var i = 0; i <= n; i++) pts.Add(a + (b - a) * ((double)i / n));
        }
        return pts.ToArray();
    }

    private static double RotationDeg(double phi)
    {
        var deg = -phi * 180 / Math.PI;
        return ((deg + 180) % 360 + 360) % 360 - 180;
    }

    /// <summary>
    /// Minimum-area rectangle of a convex hull: center, width along the angle, height across it, and the
    /// angle in radians counterclockwise from +x. Null for a degenerate hull.
    /// </summary>
    public static (Vec2 Center, double Width, double Height, double Angle)? MinAreaRect(IReadOnlyList<Vec2> hull)
    {
        (Vec2 Center, double Width, double Height, double Angle)? best = null;
        var bestArea = double.MaxValue;
        for (var i = 0; i < hull.Count; i++)
        {
            var d = hull[(i + 1) % hull.Count] - hull[i];
            var len = d.Length;
            if (len < 1e-9) continue;
            var ux = d.X / len;
            var uy = d.Y / len;
            double minU = double.MaxValue, maxU = double.MinValue, minV = double.MaxValue, maxV = double.MinValue;
            foreach (var p in hull)
            {
                var pu = p.X * ux + p.Y * uy;
                var pv = -p.X * uy + p.Y * ux;
                minU = Math.Min(minU, pu); maxU = Math.Max(maxU, pu);
                minV = Math.Min(minV, pv); maxV = Math.Max(maxV, pv);
            }
            var area = (maxU - minU) * (maxV - minV);
            if (area >= bestArea || area <= 0) continue;
            bestArea = area;
            var cu = (minU + maxU) / 2;
            var cv = (minV + maxV) / 2;
            best = (new Vec2(cu * ux - cv * uy, cu * uy + cv * ux), maxU - minU, maxV - minV, Math.Atan2(uy, ux));
        }
        return best;
    }

    // The plan's wall pixels on a coarse grid, with each cell's distance (in cells) to the nearest wall cell.
    private sealed class InkMap
    {
        public required int Cell { get; init; }
        public required int Gw { get; init; }
        public required int Gh { get; init; }
        public required float[] Distance { get; init; }
        public required int[] Cells { get; init; }

        public static InkMap? Build(UnderlayOutlineDetection detection, IReadOnlyList<Vec2> imgHull, double w, double h)
        {
            var wi = (int)Math.Ceiling(w);
            var hi = (int)Math.Ceiling(h);
            int cell;
            bool[] wall;
            int gw, gh;
            if (detection.Ink != null)
            {
                cell = detection.InkCell;
                if (cell < 1 || cell > 64) return null;
                gw = (wi + cell - 1) / cell;
                gh = (hi + cell - 1) / cell;
                if ((long)gw * gh > 1 << 20) return null;
                byte[] bytes;
                try { bytes = Convert.FromBase64String(detection.Ink); }
                catch (FormatException) { return null; }
                if (bytes.Length != (gw * gh + 7) / 8) return null;
                wall = new bool[gw * gh];
                for (var k = 0; k < wall.Length; k++) wall[k] = (bytes[k >> 3] & (1 << (k & 7))) != 0;
            }
            else
            {
                // The hull's edges stand in for the walls: an outline that matches still scores, extra ink cannot.
                cell = Math.Max(1, (int)Math.Ceiling(Math.Max(w, h) / InkGrid));
                gw = (wi + cell - 1) / cell;
                gh = (hi + cell - 1) / cell;
                wall = new bool[gw * gh];
                for (var i = 0; i < imgHull.Count; i++)
                {
                    var a = imgHull[i];
                    var b = imgHull[(i + 1) % imgHull.Count];
                    var n = Math.Max(1, (int)Math.Ceiling((b - a).Length / (cell / 2.0)));
                    for (var j = 0; j <= n; j++)
                    {
                        var p = a + (b - a) * ((double)j / n);
                        var gx = (int)Math.Floor((p.X + w / 2) / cell);
                        var gy = (int)Math.Floor((h / 2 - p.Y) / cell);
                        if (gx >= 0 && gy >= 0 && gx < gw && gy < gh) wall[gy * gw + gx] = true;
                    }
                }
            }
            var cells = Enumerable.Range(0, wall.Length).Where(k => wall[k]).ToArray();
            if (cells.Length == 0) return null;
            return new InkMap { Cell = cell, Gw = gw, Gh = gh, Distance = Chamfer(wall, gw, gh), Cells = cells };
        }

        // Two-pass chamfer distance (1 and sqrt 2 steps) to the nearest wall cell.
        private static float[] Chamfer(bool[] wall, int gw, int gh)
        {
            const float Diag = 1.41421356f;
            var d = new float[gw * gh];
            for (var i = 0; i < d.Length; i++) d[i] = wall[i] ? 0 : float.MaxValue / 4;
            for (var y = 0; y < gh; y++)
                for (var x = 0; x < gw; x++)
                {
                    var i = y * gw + x;
                    var v = d[i];
                    if (x > 0) v = Math.Min(v, d[i - 1] + 1);
                    if (y > 0)
                    {
                        v = Math.Min(v, d[i - gw] + 1);
                        if (x > 0) v = Math.Min(v, d[i - gw - 1] + Diag);
                        if (x < gw - 1) v = Math.Min(v, d[i - gw + 1] + Diag);
                    }
                    d[i] = v;
                }
            for (var y = gh - 1; y >= 0; y--)
                for (var x = gw - 1; x >= 0; x--)
                {
                    var i = y * gw + x;
                    var v = d[i];
                    if (x < gw - 1) v = Math.Min(v, d[i + 1] + 1);
                    if (y < gh - 1)
                    {
                        v = Math.Min(v, d[i + gw] + 1);
                        if (x < gw - 1) v = Math.Min(v, d[i + gw + 1] + Diag);
                        if (x > 0) v = Math.Min(v, d[i + gw - 1] + Diag);
                    }
                    d[i] = v;
                }
            return d;
        }
    }

    // Scores a pose by mapping drawn-outline samples (meters) into the plan's ink grid.
    private sealed class Scorer
    {
        private readonly InkMap _ink;
        private readonly double _w;
        private readonly double _h;
        public int Evaluations { get; private set; }

        public Scorer(InkMap ink, double w, double h) { _ink = ink; _w = w; _h = h; }

        // A sample's tolerance in cells: the meters tolerance at this scale, at least 2 px, plus half a cell diagonal.
        private double TolCells(double scale) => Math.Max(MinTolerancePx, ToleranceM / scale) / _ink.Cell + 0.71;

        private double DistanceCells(Vec2 p, Pose pose, double cos, double sin, double scale)
        {
            var dx = p.X - pose.Cx;
            var dy = p.Y - pose.Cy;
            var vx = (dx * cos + dy * sin) / pose.Sx;
            var vy = (-dx * sin + dy * cos) / pose.Sy;
            if (pose.Mirrored) vx = -vx;
            var gx = (int)Math.Floor((vx + _w / 2) / _ink.Cell);
            var gy = (int)Math.Floor((_h / 2 - vy) / _ink.Cell);
            if (gx < 0 || gy < 0 || gx >= _ink.Gw || gy >= _ink.Gh) return double.MaxValue;
            return _ink.Distance[gy * _ink.Gw + gx];
        }

        /// <summary>The share of samples within tolerance of a wall.</summary>
        public double Hits(Vec2[] samples, Pose pose)
        {
            Evaluations++;
            var scale = Math.Exp(pose.LogS);
            var tol = TolCells(scale);
            double cos = Math.Cos(pose.Phi), sin = Math.Sin(pose.Phi);
            var hits = 0;
            foreach (var p in samples)
                if (DistanceCells(p, pose, cos, sin, scale) <= tol) hits++;
            return (double)hits / samples.Length;
        }

        /// <summary>Hits, with partial credit fading out over <paramref name="widthM"/> past the tolerance: a slope to climb.</summary>
        public double Soft(Vec2[] samples, Pose pose, double widthM)
        {
            Evaluations++;
            var scale = Math.Exp(pose.LogS);
            var tol = TolCells(scale);
            var width = Math.Max(widthM / scale / _ink.Cell, 0.5);
            double cos = Math.Cos(pose.Phi), sin = Math.Sin(pose.Phi);
            var sum = 0.0;
            foreach (var p in samples)
            {
                var d = DistanceCells(p, pose, cos, sin, scale);
                sum += d <= tol ? 1 : Math.Max(0, 1 - (d - tol) / width);
            }
            return sum / samples.Length;
        }

        /// <summary>The share of the plan's wall cells inside the drawn outline, or within tolerance of it.</summary>
        public double Coverage(Pose pose, IReadOnlyList<Vec2> ring)
        {
            var cells = _ink.Cells;
            if (cells.Length == 0) return 0;
            var scale = Math.Exp(pose.LogS);
            var tolM = TolCells(scale) * _ink.Cell * scale;
            double cos = Math.Cos(pose.Phi), sin = Math.Sin(pose.Phi);
            var stride = Math.Max(1, cells.Length / 20_000);
            int inside = 0, total = 0;
            for (var i = 0; i < cells.Length; i += stride)
            {
                var k = cells[i];
                var vx = ((k % _ink.Gw + 0.5) * _ink.Cell - _w / 2) * pose.Sx * (pose.Mirrored ? -1 : 1);
                var vy = (_h / 2 - (k / _ink.Gw + 0.5) * _ink.Cell) * pose.Sy;
                var m = new Vec2(pose.Cx + vx * cos - vy * sin, pose.Cy + vx * sin + vy * cos);
                total++;
                if (PlanGeometry.Contains(ring, m) || NearRing(ring, m, tolM)) inside++;
            }
            return (double)inside / total;
        }

        private static bool NearRing(IReadOnlyList<Vec2> ring, Vec2 p, double tol)
        {
            for (var i = 0; i < ring.Count; i++)
            {
                var a = ring[i];
                var ab = ring[(i + 1) % ring.Count] - a;
                var len2 = ab.X * ab.X + ab.Y * ab.Y;
                var t = len2 < 1e-12 ? 0 : Math.Clamp(((p.X - a.X) * ab.X + (p.Y - a.Y) * ab.Y) / len2, 0, 1);
                if ((a + ab * t - p).Length <= tol) return true;
            }
            return false;
        }

        /// <summary>The share of the target rectangle's footprint within tolerance of a wall: what a random line would score.</summary>
        public double Chance(Pose pose, Vec2 tCenter, double tw, double th, double tAngle)
        {
            const int N = 40;
            var scale = Math.Exp(pose.LogS);
            var tol = TolCells(scale);
            double cos = Math.Cos(pose.Phi), sin = Math.Sin(pose.Phi);
            int near = 0, total = 0;
            for (var i = 0; i < N; i++)
                for (var j = 0; j < N; j++)
                {
                    var local = new Vec2(((i + 0.5) / N - 0.5) * tw, ((j + 0.5) / N - 0.5) * th);
                    var p = tCenter + local.Rotate(tAngle);
                    total++;
                    if (DistanceCells(p, pose, cos, sin, scale) <= tol) near++;
                }
            return (double)near / total;
        }
    }

    private static bool ValidLatLng(double lat, double lng) => Finite(lat) && Finite(lng) && Math.Abs(lat) <= 89 && Math.Abs(lng) <= 180;

    private static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
}
