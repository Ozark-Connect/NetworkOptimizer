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
    // image center, the bounds give meters per pixel, and the CSS rotation is clockwise on screen.
    private static Vec2 Land(UnderlayPlacement p, double w, double h, double x, double y)
    {
        var center = Meters(((p.SwLat + p.NeLat) / 2, (p.SwLng + p.NeLng) / 2));
        var sx = (p.NeLng - p.SwLng) * M * CosLat / w;
        var sy = (p.NeLat - p.SwLat) * M / h;
        var q = new Vec2((x - w / 2) * sx, -(y - h / 2) * sy);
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

        var p = UnderlayFit.Fit(Detection(800, 800, hull), target);

        p.Should().NotBeNull();
        p!.Value.RotationDeg.Should().BeApproximately(-90, 0.5);
        ShouldLandOn(p.Value, 800, 800, lImage, target, 0.2);
    }

    [Fact]
    public void A_shape_with_a_different_aspect_is_not_fitted()
    {
        // A 3:2 outline in the image against a square building: something else was detected.
        UnderlayFit.Fit(Detection(1000, 800, Building), Rect(25, 25, 0)).Should().BeNull();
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
