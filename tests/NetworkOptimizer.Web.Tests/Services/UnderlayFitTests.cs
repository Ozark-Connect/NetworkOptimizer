using FluentAssertions;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.InnerSpace;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class UnderlayFitTests
{
    private const double M = 111320;
    private const double RefLat = 38.0, RefLng = -92.0;
    private static readonly double CosLat = Math.Cos(RefLat * Math.PI / 180);

    private static (double Lat, double Lng) LatLng(Vec2 meters) =>
        (RefLat + meters.Y / M, RefLng + meters.X / (M * CosLat));

    private static Vec2 Meters((double Lat, double Lng) p) =>
        new((p.Lng - RefLng) * M * CosLat, (p.Lat - RefLat) * M);

    // A target outline: the given local-meter polygon turned counterclockwise by degrees about the origin.
    private static List<(double Lat, double Lng)> Target(double deg, params (double X, double Y)[] pts) =>
        pts.Select(p => LatLng(new Vec2(p.X, p.Y).Rotate(deg * Math.PI / 180))).ToList();

    private static List<(double, double)> Rect(double w, double h, double deg) =>
        Target(deg, (-w / 2, -h / 2), (w / 2, -h / 2), (w / 2, h / 2), (-w / 2, h / 2));

    private static UnderlayOutlineDetection Detection(double w, double h, params (double X, double Y)[] hull) => new()
    {
        Width = w,
        Height = h,
        Hull = hull.Select(p => new UnderlayOutlinePoint { X = p.X, Y = p.Y }).ToList()
    };

    // Where an image pixel lands on the map under a placement, as the overlay renders it: the bounds' center is the
    // image center, the bounds give meters per pixel, the mirror flips x first, and the CSS rotation is clockwise.
    private static Vec2 Land(UnderlayPlacement p, double w, double h, double x, double y)
    {
        var center = Meters(((p.SwLat + p.NeLat) / 2, (p.SwLng + p.NeLng) / 2));
        var sx = (p.NeLng - p.SwLng) * M * CosLat / w;
        var sy = (p.NeLat - p.SwLat) * M / h;
        var q = new Vec2((p.Mirrored ? -1 : 1) * (x - w / 2) * sx, -(y - h / 2) * sy);
        return center + q.Rotate(-p.RotationDeg * Math.PI / 180);
    }

    private static void ShouldLandOn(UnderlayPlacement p, double w, double h, (double X, double Y)[] imagePts,
        List<(double Lat, double Lng)> target, double toleranceM)
    {
        var targetM = target.Select(Meters).ToList();
        foreach (var (x, y) in imagePts)
        {
            var landed = Land(p, w, h, x, y);
            targetM.Min(t => (t - landed).Length).Should().BeLessThan(toleranceM, $"image point ({x}, {y}) lands on a target corner");
        }
    }

    private static readonly (double, double)[] Building = { (200, 200), (800, 200), (800, 600), (200, 600) };

    // The closed ring through the points, as segments.
    private static ((double X, double Y) A, (double X, double Y) B)[] Ring(params (double X, double Y)[] pts) =>
        pts.Select((p, i) => (p, pts[(i + 1) % pts.Length])).ToArray();

    // The detection with wall ink drawn along the segments, encoded as underlay-outline.js encodes it.
    private static UnderlayOutlineDetection WithInk(UnderlayOutlineDetection d, params ((double X, double Y) A, (double X, double Y) B)[] segs) =>
        WithInkCells(d, (set, cell) =>
        {
            foreach (var (a, b) in segs)
            {
                var len = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                var n = Math.Max(1, (int)Math.Ceiling(len * 2));
                for (var i = 0; i <= n; i++) set(a.X + (b.X - a.X) * i / n, a.Y + (b.Y - a.Y) * i / n);
            }
        });

    private static UnderlayOutlineDetection WithInkCells(UnderlayOutlineDetection d, Action<Action<double, double>, int> draw)
    {
        var cell = Math.Max(1, (int)Math.Ceiling(Math.Max(d.Width, d.Height) / 256));
        var gw = (int)Math.Ceiling(d.Width / cell);
        var gh = (int)Math.Ceiling(d.Height / cell);
        var bytes = new byte[(gw * gh + 7) / 8];
        draw((x, y) =>
        {
            var gx = (int)Math.Floor(Math.Min(x, d.Width - 1) / cell);
            var gy = (int)Math.Floor(Math.Min(y, d.Height - 1) / cell);
            if (gx < 0 || gy < 0) return;
            var k = gy * gw + gx;
            bytes[k >> 3] |= (byte)(1 << (k & 7));
        }, cell);
        d.Ink = Convert.ToBase64String(bytes);
        d.InkCell = cell;
        return d;
    }

    [Fact]
    public void The_outline_inside_the_margins_lands_on_the_target_not_the_image_edges()
    {
        var target = Rect(30, 20, 0);
        var p = UnderlayFit.Fit(Detection(1000, 800, Building), target);

        p.Should().NotBeNull();
        p!.Value.RotationDeg.Should().Be(0);
        ShouldLandOn(p.Value, 1000, 800, Building, target, 0.05);
        // The whole image is bigger than the building: 1000 px over a 600 px building of 30 m.
        ((p.Value.NeLng - p.Value.SwLng) * M * CosLat).Should().BeApproximately(50, 0.1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public void A_roughly_drawn_outline_stretches_the_plan_onto_it(double deg)
    {
        // The plan's building is 3:2; the drawn outline is 12% too deep for it.
        var target = Rect(30, 22.4, deg);
        var p = UnderlayFit.Fit(Detection(1000, 800, Building), target);

        p.Should().NotBeNull();
        ShouldLandOn(p!.Value, 1000, 800, Building, target, 0.2);
        p.Value.Stretch.Should().BeApproximately(20 / 22.4, 0.02);
    }

    [Fact]
    public void An_outline_off_by_more_than_the_stretch_limit_is_not_fitted()
    {
        // 35% too deep: past MaxStretch, so no fit lands the plan on it.
        UnderlayFit.Fit(Detection(1000, 800, Building), Rect(30, 27, 0)).Should().BeNull();
    }

    [Fact]
    public void A_plan_matching_the_outline_is_not_stretched()
    {
        var p = UnderlayFit.Fit(Detection(1000, 800, Building), Rect(30, 20, 0));

        p.Should().NotBeNull();
        p!.Value.Stretch.Should().BeApproximately(1, 0.01);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(-55)]
    [InlineData(80)]
    public void A_rotated_target_turns_the_image_onto_it(double deg)
    {
        var target = Rect(30, 20, deg);
        var p = UnderlayFit.Fit(Detection(1000, 800, Building), target);

        p.Should().NotBeNull();
        ShouldLandOn(p!.Value, 1000, 800, Building, target, 0.2);
    }

    [Fact]
    public void A_symmetric_outline_keeps_the_smallest_rotation()
    {
        var p = UnderlayFit.Fit(Detection(1000, 800, Building), Rect(30, 20, 0));
        p!.Value.RotationDeg.Should().Be(0, "a half turn covers the same rectangle but puts the plan upside down");
        p.Value.Mirrored.Should().BeFalse("the mirror covers the same rectangle, so the plan as uploaded wins the tie");
    }

    [Fact]
    public void A_tilted_outline_in_the_image_fits_with_one_scale()
    {
        // The building drawn tilted 20 degrees in the image.
        var c = new Vec2(500, 400);
        var tilted = new[] { (-300.0, -200.0), (300.0, -200.0), (300.0, 200.0), (-300.0, 200.0) }
            .Select(v => c + new Vec2(v.Item1, v.Item2).Rotate(20 * Math.PI / 180))
            .Select(v => (v.X, v.Y)).ToArray();
        var target = Rect(30, 20, 0);
        var p = UnderlayFit.Fit(Detection(1000, 800, tilted), target);

        p.Should().NotBeNull();
        ShouldLandOn(p!.Value, 1000, 800, tilted, target, 0.2);
    }

    [Fact]
    public void An_l_shape_picks_the_orientation_its_shape_matches()
    {
        // L in the image (y down): the notch is at the top right.
        (double, double)[] lImage = { (100, 100), (400, 100), (400, 300), (700, 300), (700, 700), (100, 700) };
        // The same L in meters (y up, 0.05 m per px), turned a quarter counterclockwise on the map.
        var lMeters = lImage.Select(v => ((v.Item1 - 400) * 0.05, -(v.Item2 - 400) * 0.05)).ToArray();
        var target = Target(90, lMeters);
        var hull = PlanGeometry.ConvexHull(lImage.Select(v => new Vec2(v.Item1, v.Item2)))
            .Select(v => (v.X, v.Y)).ToArray();

        var p = UnderlayFit.Fit(WithInk(Detection(800, 800, hull), Ring(lImage)), target);

        p.Should().NotBeNull();
        p!.Value.RotationDeg.Should().BeApproximately(-90, 0.5);
        p.Value.Mirrored.Should().BeFalse();
        ShouldLandOn(p.Value, 800, 800, lImage, target, 0.2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(-35)]
    public void A_plan_drawn_reversed_fits_mirrored(double deg)
    {
        // L in the image (y down) with the notch at the top right; the building is its mirror, notch at the top left.
        (double, double)[] lImage = { (100, 100), (400, 100), (400, 300), (700, 300), (700, 700), (100, 700) };
        var lMeters = lImage.Select(v => (-(v.Item1 - 400) * 0.05, -(v.Item2 - 400) * 0.05)).ToArray();
        var target = Target(deg, lMeters);
        var hull = PlanGeometry.ConvexHull(lImage.Select(v => new Vec2(v.Item1, v.Item2)))
            .Select(v => (v.X, v.Y)).ToArray();

        var p = UnderlayFit.Fit(WithInk(Detection(800, 800, hull), Ring(lImage)), target);

        p.Should().NotBeNull();
        p!.Value.Mirrored.Should().BeTrue("no rotation of the L matches its mirror");
        ShouldLandOn(p.Value, 800, 800, lImage, target, 0.2);
    }

    // The plan's building with a 400 px gap in its bottom wall, as a plan draws a garage door.
    private static UnderlayOutlineDetection GaragePlan() =>
        WithInk(Detection(1000, 800, Building),
            ((200, 200), (800, 200)), ((800, 200), (800, 600)), ((800, 600), (700, 600)),
            ((300, 600), (200, 600)), ((200, 600), (200, 200)));

    [Fact]
    public void A_garage_door_on_the_drawn_outline_is_not_scored()
    {
        // Rect's first side is the south one, which lands on the plan's bottom wall.
        var target = Rect(30, 20, 0);
        var flagged = UnderlayFit.Evaluate(GaragePlan(), target, new[] { true, false, false, false });
        var unflagged = UnderlayFit.Evaluate(GaragePlan(), target);

        flagged.Placement.Should().NotBeNull();
        flagged.Placement!.Value.RotationDeg.Should().Be(0);
        ShouldLandOn(flagged.Placement.Value, 1000, 800, Building, target, 0.2);
        flagged.Score.Should().BeGreaterThan(unflagged.Score);
    }

    [Fact]
    public void Garage_door_flags_that_do_not_match_the_outline_are_ignored()
    {
        var target = Rect(30, 20, 0);
        UnderlayFit.Evaluate(GaragePlan(), target, new[] { true }).Score
            .Should().Be(UnderlayFit.Evaluate(GaragePlan(), target).Score);
    }

    [Fact]
    public void A_shape_with_a_different_aspect_is_not_fitted()
    {
        // A 3:2 outline in the image against a square building: no placement puts the whole square on its walls.
        var r = UnderlayFit.Evaluate(WithInk(Detection(1000, 800, Building), Ring(Building)), Rect(25, 25, 0));
        r.Placement.Should().BeNull();
        r.Score.Should().BeLessThan(UnderlayFit.MinScore);
    }

    [Fact]
    public void A_plan_with_a_patio_fits_the_house_and_keeps_its_scale()
    {
        // A 400 px house with a 200 px patio on its right; the hull takes in both, the drawn outline is the house.
        (double, double)[] house = { (200, 200), (600, 200), (600, 600), (200, 600) };
        (double, double)[] patio = { (600, 300), (800, 300), (800, 500), (600, 500) };
        (double, double)[] hull = { (200, 200), (600, 200), (800, 300), (800, 500), (600, 600), (200, 600) };
        var target = Rect(20, 20, 0);
        var r = UnderlayFit.Evaluate(WithInk(Detection(1000, 800, hull), Ring(house).Concat(Ring(patio)).ToArray()), target);

        r.Placement.Should().NotBeNull(r.Reason);
        r.Score.Should().BeGreaterThan(0.95);
        ShouldLandOn(r.Placement!.Value, 1000, 800, house, target, 0.15);
        ((r.Placement.Value.NeLng - r.Placement.Value.SwLng) * M * CosLat).Should().BeApproximately(50, 0.5, "20 m over 400 px");
    }

    [Fact]
    public void A_patio_plan_on_a_rotated_target_fits_the_house()
    {
        (double, double)[] house = { (200, 200), (600, 200), (600, 500), (200, 500) };
        (double, double)[] patio = { (100, 250), (200, 250), (200, 450), (100, 450) };
        (double, double)[] hull = { (100, 250), (200, 200), (600, 200), (600, 500), (200, 500), (100, 450) };
        var target = Rect(20, 15, 35);
        var r = UnderlayFit.Evaluate(WithInk(Detection(800, 700, hull), Ring(house).Concat(Ring(patio)).ToArray()), target);

        r.Placement.Should().NotBeNull(r.Reason);
        ShouldLandOn(r.Placement!.Value, 800, 700, house, target, 0.2);
    }

    [Fact]
    public void A_symmetric_outline_with_interior_ink_keeps_the_smallest_rotation()
    {
        // Only the outline is scored, so interior ink off center does not turn the plan.
        var ink = Ring(Building).Append(((300.0, 200.0), (300.0, 600.0))).Append(((200.0, 300.0), (300.0, 300.0))).ToArray();
        var p = UnderlayFit.Fit(WithInk(Detection(1000, 800, Building), ink), Rect(30, 20, 0));
        p.Should().NotBeNull();
        p!.Value.RotationDeg.Should().BeApproximately(0, 0.5);
    }

    [Fact]
    public void Interior_walls_drawn_on_the_floor_change_nothing()
    {
        static string Wall(string material, params (double X, double Y)[] m) =>
            "{\"material\":\"" + material + "\",\"points\":[" + string.Join(",", m.Select(p =>
            {
                var (lat, lng) = LatLng(new Vec2(p.X, p.Y));
                return FormattableString.Invariant($"{{\"lat\":{lat},\"lng\":{lng}}}");
            })) + "]}";
        var outline = Wall("exterior_residential", (-15, -10), (15, -10), (15, 10), (-15, 10), (-15, -10));
        var outlineOnly = "[" + outline + "]";
        var withInterior = "[" + outline + "," + Wall("drywall", (-5, -10), (-5, 10)) + "," + Wall("drywall", (-15, 2), (-5, 2)) + "]";
        var d = WithInk(Detection(1000, 800, Building), Ring(Building));

        var a = UnderlayFit.Fit(d, FloorPlanWallMaterials.OutlineOrHull(outlineOnly));
        var b = UnderlayFit.Fit(d, FloorPlanWallMaterials.OutlineOrHull(withInterior));

        a.Should().NotBeNull();
        b.Should().Be(a);
    }

    [Fact]
    public void Random_ink_is_not_fitted()
    {
        var rng = new Random(7);
        var d = WithInkCells(Detection(1000, 800, Building), (set, _) =>
        {
            for (var i = 0; i < 2500; i++) set(rng.NextDouble() * 1000, rng.NextDouble() * 800);
        });
        var r = UnderlayFit.Evaluate(d, Rect(30, 20, 0));
        r.Placement.Should().BeNull();
    }

    [Fact]
    public void Ink_that_covers_the_building_is_not_fitted()
    {
        // Hatching everywhere: every line scores, so a score means nothing.
        var d = WithInkCells(Detection(1000, 800, Building), (set, cell) =>
        {
            for (var y = 0.0; y < 800; y += cell)
                for (var x = 0.0; x < 1000; x += cell)
                    if (((int)(x / cell) + (int)(y / cell)) % 2 == 0) set(x, y);
        });
        UnderlayFit.Evaluate(d, Rect(30, 20, 0)).Placement.Should().BeNull();
    }

    [Fact]
    public void Malformed_ink_is_not_fitted()
    {
        var d = Detection(1000, 800, Building);
        d.Ink = "not base64!";
        d.InkCell = 4;
        UnderlayFit.Fit(d, Rect(30, 20, 0)).Should().BeNull();
        d.Ink = Convert.ToBase64String(new byte[10]);
        UnderlayFit.Fit(d, Rect(30, 20, 0)).Should().BeNull("the bitmap is the wrong size");
        d = WithInk(Detection(1000, 800, Building), Ring(Building));
        d.InkCell = 0;
        UnderlayFit.Fit(d, Rect(30, 20, 0)).Should().BeNull();
    }

    [Fact]
    public void A_fit_runs_well_inside_the_upload_budget()
    {
        (double, double)[] house = { (100, 100), (700, 100), (700, 600), (100, 600) };
        (double, double)[] patio = { (700, 200), (1000, 200), (1000, 500), (700, 500) };
        (double, double)[] hull = { (100, 100), (700, 100), (1000, 200), (1000, 500), (700, 600), (100, 600) };
        var d = WithInk(Detection(1024, 700, hull), Ring(house).Concat(Ring(patio)).ToArray());
        var target = Rect(24, 20, 20);
        UnderlayFit.Evaluate(d, target);   // warm up the JIT

        // Best of three: a shared CI runner can stall one run past the budget on its own.
        var best = long.MaxValue;
        var r = UnderlayFit.Evaluate(d, target);
        for (var i = 0; i < 3; i++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            r = UnderlayFit.Evaluate(d, target);
            sw.Stop();
            best = Math.Min(best, sw.ElapsedMilliseconds);
        }

        r.Placement.Should().NotBeNull(r.Reason);
        best.Should().BeLessThan(250);
    }

    [Fact]
    public void A_detection_without_an_outline_is_not_fitted()
    {
        UnderlayFit.Fit(null, Rect(30, 20, 0)).Should().BeNull();
        UnderlayFit.Fit(new UnderlayOutlineDetection { Width = 1000, Height = 800, Hull = null }, Rect(30, 20, 0)).Should().BeNull();
        UnderlayFit.Fit(Detection(1000, 800, (1, 1), (2, 2)), Rect(30, 20, 0)).Should().BeNull();
    }

    [Theory]
    [InlineData(double.NaN, 800)]
    [InlineData(1000, double.PositiveInfinity)]
    [InlineData(1, 1)]
    [InlineData(0, 0)]
    [InlineData(-5, 800)]
    public void A_malformed_image_size_is_not_fitted(double w, double h) =>
        UnderlayFit.Fit(Detection(w, h, Building), Rect(30, 20, 0)).Should().BeNull();

    [Fact]
    public void Malformed_hull_points_are_not_fitted()
    {
        UnderlayFit.Fit(Detection(1000, 800, (200, 200), (double.NaN, 200), (800, 600)), Rect(30, 20, 0)).Should().BeNull();
        UnderlayFit.Fit(Detection(1000, 800, (200, 200), (5000, 200), (800, 600)), Rect(30, 20, 0)).Should().BeNull();
        UnderlayFit.Fit(Detection(1000, 800, (200, 200), (400, 200), (600, 200)), Rect(30, 20, 0)).Should().BeNull("collinear");
    }

    [Fact]
    public void A_missing_or_malformed_target_is_not_fitted()
    {
        var d = Detection(1000, 800, Building);
        UnderlayFit.Fit(d, null).Should().BeNull();
        UnderlayFit.Fit(d, new List<(double, double)>()).Should().BeNull();
        UnderlayFit.Fit(d, new List<(double, double)> { (38, -92), (38.0001, -92) }).Should().BeNull();
        UnderlayFit.Fit(d, new List<(double, double)> { (double.NaN, -92), (38, -92.0001), (38.0001, -92) }).Should().BeNull();
        UnderlayFit.Fit(d, new List<(double, double)> { (38, -92), (38, -92), (38, -92) }).Should().BeNull("all one point");
    }

    [Fact]
    public void Min_area_rect_of_a_tilted_rectangle_is_that_rectangle()
    {
        var pts = new[] { new Vec2(-3, -2), new Vec2(3, -2), new Vec2(3, 2), new Vec2(-3, 2) }
            .Select(v => v.Rotate(0.3) + new Vec2(10, 5)).ToList();
        var r = UnderlayFit.MinAreaRect(PlanGeometry.ConvexHull(pts));

        r.Should().NotBeNull();
        (r!.Value.Width * r.Value.Height).Should().BeApproximately(24, 1e-6);
        r.Value.Center.X.Should().BeApproximately(10, 1e-6);
        r.Value.Center.Y.Should().BeApproximately(5, 1e-6);
    }
}
