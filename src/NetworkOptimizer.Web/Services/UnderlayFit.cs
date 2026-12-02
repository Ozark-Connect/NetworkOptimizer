using NetworkOptimizer.Web.Services.InnerSpace;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// The building outline found in a floor plan image (underlay-outline.js): the analysis canvas size and the
/// outline's convex hull in that canvas's pixels (y down).
/// </summary>
public sealed class UnderlayOutlineDetection
{
    public double Width { get; set; }
    public double Height { get; set; }
    public List<UnderlayOutlinePoint>? Hull { get; set; }
}

/// <summary>A hull point in analysis-canvas pixels.</summary>
public sealed class UnderlayOutlinePoint
{
    public double X { get; set; }
    public double Y { get; set; }
}

/// <summary>Overlay placement from a fit: axis-aligned bounds and the CSS rotation (degrees, clockwise on screen).</summary>
public readonly record struct UnderlayPlacement(double SwLat, double SwLng, double NeLat, double NeLng, double RotationDeg, double Overlap);

/// <summary>
/// Fits a floor plan image's detected outline onto a building's drawn outline, for the Signal Map underlay.
/// Returns null for any input it cannot fit with confidence; the caller then keeps the whole-image fit.
/// </summary>
public static class UnderlayFit
{
    private const double MetersPerDegree = 111320;

    /// <summary>Below this overlap of the fitted image outline with the drawn one, the fit is not trusted.</summary>
    public const double MinOverlap = 0.6;

    /// <summary>Above this aspect mismatch between the two outlines, they are not the same shape.</summary>
    public const double MaxAspectMismatch = 0.15;

    private const double AxisAlignedDeg = 1.5;
    private const int RasterSize = 128;

    /// <summary>
    /// The placement that lands the detected outline on <paramref name="target"/> (lat/lng points of the
    /// floor's outline, or of all its walls). Null when either side is missing, malformed, or the best of the
    /// four 90-degree orientations overlaps the target less than <see cref="MinOverlap"/>. Never throws.
    /// </summary>
    public static UnderlayPlacement? Fit(UnderlayOutlineDetection? detection, IReadOnlyList<(double Lat, double Lng)>? target)
    {
        try
        {
            return FitCore(detection, target);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static UnderlayPlacement? FitCore(UnderlayOutlineDetection? detection, IReadOnlyList<(double Lat, double Lng)>? target)
    {
        if (detection?.Hull == null || target == null || target.Count < 3) return null;
        var w = detection.Width;
        var h = detection.Height;
        if (!Finite(w) || !Finite(h) || w < 16 || h < 16 || w > 100_000 || h > 100_000) return null;
        if (detection.Hull.Count < 3 || detection.Hull.Count > 20_000) return null;
        if (target.Count > 100_000) return null;
        foreach (var p in detection.Hull)
            if (!Finite(p.X) || !Finite(p.Y) || p.X < -1 || p.Y < -1 || p.X > w + 1 || p.Y > h + 1) return null;
        foreach (var (lat, lng) in target)
            if (!Finite(lat) || !Finite(lng) || Math.Abs(lat) > 89 || Math.Abs(lng) > 180) return null;

        // Target in local meters (x east, y north) around its mean.
        var refLat = target.Average(p => p.Lat);
        var refLng = target.Average(p => p.Lng);
        var cosLat = Math.Cos(refLat * Math.PI / 180);
        if (cosLat < 0.01) return null;
        var targetHull = PlanGeometry.ConvexHull(target.Select(p =>
            new Vec2((p.Lng - refLng) * cosLat * MetersPerDegree, (p.Lat - refLat) * MetersPerDegree)));
        if (targetHull.Count < 3 || PlanGeometry.Area(targetHull) < 1) return null;
        var tRect = MinAreaRect(targetHull);
        if (tRect == null) return null;
        var (tCenter, tw, th, tAngle) = tRect.Value;

        // Image hull around the image center, y flipped to point up like the meters.
        var q = detection.Hull.Select(p => new Vec2(p.X - w / 2, -(p.Y - h / 2))).ToList();
        var imgHull = PlanGeometry.ConvexHull(q);
        if (imgHull.Count < 3 || PlanGeometry.Area(imgHull) < 1) return null;
        var iRect = MinAreaRect(imgHull);
        if (iRect == null) return null;
        var (iCenter, iw, ih, iAngle) = iRect.Value;
        // Bring the image rectangle's axis within +-45 degrees; a quarter turn swaps its sides.
        while (iAngle > Math.PI / 4) { iAngle -= Math.PI / 2; (iw, ih) = (ih, iw); }
        while (iAngle <= -Math.PI / 4) { iAngle += Math.PI / 2; (iw, ih) = (ih, iw); }
        var axisAligned = Math.Abs(iAngle) * 180 / Math.PI < AxisAlignedDeg;

        UnderlayPlacement? best = null;
        double bestRotAbs = double.MaxValue;
        for (var k = 0; k < 4; k++)
        {
            var phi = tAngle + k * Math.PI / 2 - iAngle;   // y-up rotation applied to the image
            var eu = k % 2 == 0 ? tw : th;                 // target extent the image's width lands on
            var ev = k % 2 == 0 ? th : tw;
            if (Math.Abs(Math.Log(eu / ev / (iw / ih))) > Math.Log(1 + MaxAspectMismatch)) continue;
            double sx, sy;
            if (axisAligned)
            {
                sx = eu / iw;
                sy = ev / ih;
            }
            else
            {
                // A tilted rectangle scaled per axis before the rotation shears: one scale only.
                sx = sy = Math.Sqrt(eu * ev / (iw * ih));
            }
            if (!Finite(sx) || !Finite(sy) || sx <= 0 || sy <= 0) continue;

            Vec2 Map(Vec2 v) => new Vec2(v.X * sx, v.Y * sy).Rotate(phi);
            var center = tCenter - Map(iCenter);   // overlay center: where the image center lands
            var mapped = imgHull.Select(v => center + Map(v)).ToList();
            var overlap = Overlap(mapped, targetHull);

            var rotDeg = -phi * 180 / Math.PI;
            rotDeg = ((rotDeg + 180) % 360 + 360) % 360 - 180;
            rotDeg = Math.Round(rotDeg, 1);
            var widthM = sx * w;
            var heightM = sy * h;
            var latHalf = heightM / 2 / MetersPerDegree;
            var lngHalf = widthM / 2 / (MetersPerDegree * cosLat);
            var cLat = refLat + center.Y / MetersPerDegree;
            var cLng = refLng + center.X / (MetersPerDegree * cosLat);
            var placement = new UnderlayPlacement(cLat - latHalf, cLng - lngHalf, cLat + latHalf, cLng + lngHalf, rotDeg, overlap);

            // Ties (a symmetric outline) go to the smallest rotation: the plan's top stays north.
            var better = best == null
                || overlap > best.Value.Overlap + 0.02
                || (Math.Abs(overlap - best.Value.Overlap) <= 0.02 && Math.Abs(rotDeg) < bestRotAbs);
            if (better)
            {
                best = placement;
                bestRotAbs = Math.Abs(rotDeg);
            }
        }

        if (best == null || best.Value.Overlap < MinOverlap) return null;
        var b = best.Value;
        if (!Finite(b.SwLat) || !Finite(b.SwLng) || !Finite(b.NeLat) || !Finite(b.NeLng) || !Finite(b.RotationDeg)) return null;
        // The whole image is at least the outline and, for a sane plan, not absurdly larger.
        var tMax = Math.Max(tw, th);
        var oW = (b.NeLng - b.SwLng) * MetersPerDegree * cosLat;
        var oH = (b.NeLat - b.SwLat) * MetersPerDegree;
        if (oW <= 0 || oH <= 0 || Math.Max(oW, oH) > 50 * tMax || Math.Max(oW, oH) < 0.5 * tMax) return null;
        return b;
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

    // Intersection over union of two polygons, rasterized over their joint bounds.
    private static double Overlap(IReadOnlyList<Vec2> a, IReadOnlyList<Vec2> b)
    {
        var (min, max) = PlanGeometry.Bounds(a.Concat(b));
        var spanX = max.X - min.X;
        var spanY = max.Y - min.Y;
        if (spanX <= 0 || spanY <= 0) return 0;
        int inter = 0, union = 0;
        for (var iy = 0; iy < RasterSize; iy++)
        {
            for (var ix = 0; ix < RasterSize; ix++)
            {
                var p = new Vec2(min.X + (ix + 0.5) * spanX / RasterSize, min.Y + (iy + 0.5) * spanY / RasterSize);
                var inA = PlanGeometry.Contains(a, p);
                var inB = PlanGeometry.Contains(b, p);
                if (inA && inB) inter++;
                if (inA || inB) union++;
            }
        }
        return union == 0 ? 0 : (double)inter / union;
    }

    private static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
}
