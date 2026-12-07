using FluentAssertions;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class FloorPlanWallMaterialsTests
{
    // A closed square of the given side, starting at (0,0): five points, last equals first.
    private static string Square(string material, double side = 1, string? materials = null) =>
        "{\"points\":[{\"lat\":0,\"lng\":0},{\"lat\":0,\"lng\":" + side + "},{\"lat\":" + side + ",\"lng\":" + side + "}," +
        "{\"lat\":" + side + ",\"lng\":0},{\"lat\":0,\"lng\":0}],\"material\":\"" + material + "\"" +
        (materials == null ? "" : ",\"materials\":" + materials) + "}";

    // Three sides of the same square: not closed.
    private static string Open(string material) =>
        "{\"points\":[{\"lat\":0,\"lng\":0},{\"lat\":0,\"lng\":1},{\"lat\":1,\"lng\":1},{\"lat\":1,\"lng\":0}],\"material\":\"" + material + "\"}";

    private static string Floor(params string[] walls) => "[" + string.Join(",", walls) + "]";

    [Fact]
    public void Outline_garage_doors_flag_only_the_wide_door_sides()
    {
        // About 11 m sides: a 1.1 m front door in the west side, an 11 m metal door across the north side.
        var floor = "[{\"points\":[{\"lat\":0,\"lng\":0},{\"lat\":0.00005,\"lng\":0},{\"lat\":0.00006,\"lng\":0}," +
            "{\"lat\":0.0001,\"lng\":0},{\"lat\":0.0001,\"lng\":0.0001},{\"lat\":0,\"lng\":0.0001},{\"lat\":0,\"lng\":0}]," +
            "\"material\":\"exterior_residential\",\"materials\":[\"exterior_residential\",\"door_wood\",\"exterior_residential\"," +
            "\"door_metal\",\"exterior_residential\",\"exterior_residential\"]}]";

        FloorPlanWallMaterials.OutlinePoints(floor).Should().HaveCount(6);
        FloorPlanWallMaterials.OutlineGarageDoors(floor).Should().Equal(false, false, false, true, false, false);
    }

    [Fact]
    public void A_floor_without_an_outline_has_no_garage_door_flags() =>
        FloorPlanWallMaterials.OutlineGarageDoors(Floor(Open("exterior_residential"))).Should().BeNull();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("not json")]
    public void Empty_or_unreadable_walls_have_no_outline(string? json) =>
        FloorPlanWallMaterials.HasOutline(json).Should().BeFalse();

    [Fact]
    public void A_closed_exterior_shape_is_an_outline() =>
        FloorPlanWallMaterials.HasOutline(Floor(Square("exterior_commercial"))).Should().BeTrue();

    [Fact]
    public void A_shed_outline_of_any_material_is_an_outline() =>
        FloorPlanWallMaterials.HasOutline(Floor(Square("metal"))).Should().BeTrue();

    [Fact]
    public void An_outline_drawn_in_pieces_is_not_an_outline_until_closed() =>
        FloorPlanWallMaterials.HasOutline(Floor(Open("exterior_residential"))).Should().BeFalse();

    // A wall through the given (lat, lng) points: building-sized (1e-4 degrees is about 11 m).
    private static string Line(string material, params (double Lat, double Lng)[] pts) =>
        "{\"points\":[" + string.Join(",", pts.Select(p => FormattableString.Invariant($"{{\"lat\":{p.Lat},\"lng\":{p.Lng}}}"))) +
        "],\"material\":\"" + material + "\"}";

    private const double S = 1e-4;

    [Fact]
    public void An_outline_in_two_walls_meeting_end_to_end_is_an_outline() =>
        FloorPlanWallMaterials.HasOutline(Floor(
            Line("exterior_residential", (0, 0), (0, S), (S, S)),
            Line("exterior_commercial", (S, S), (S, 0), (0, 0)))).Should().BeTrue();

    [Fact]
    public void An_outline_piece_ending_a_little_short_still_closes_it() =>
        // 1.5 cm short of the corner it closes on, as one drawn by hand.
        FloorPlanWallMaterials.HasOutline(Floor(
            Line("exterior_residential", (0, 0), (0, S), (S, S)),
            Line("exterior_residential", (S, S), (S, 0), (1.35e-7, 0)))).Should().BeTrue();

    [Fact]
    public void An_outline_piece_drawn_the_other_way_still_closes_it() =>
        FloorPlanWallMaterials.HasOutline(Floor(
            Line("exterior_residential", (0, 0), (0, S), (S, S)),
            Line("exterior_residential", (0, 0), (S, 0), (S, S)))).Should().BeTrue();

    [Fact]
    public void Outline_pieces_with_a_gap_are_not_an_outline() =>
        // About 22 cm apart: a gap, not a joint.
        FloorPlanWallMaterials.HasOutline(Floor(
            Line("exterior_residential", (0, 0), (0, S), (S, S)),
            Line("exterior_residential", (S, S), (S, 0), (2e-6, 0)))).Should().BeFalse();

    // A wall through points with a material per segment.
    private static string Mixed(string[] materials, params (double Lat, double Lng)[] pts) =>
        "{\"points\":[" + string.Join(",", pts.Select(p => FormattableString.Invariant($"{{\"lat\":{p.Lat},\"lng\":{p.Lng}}}"))) +
        "],\"material\":\"" + materials[0] + "\",\"materials\":[" + string.Join(",", materials.Select(m => "\"" + m + "\"")) + "]}";

    [Fact]
    public void An_outline_side_that_runs_on_indoors_still_closes_the_outline() =>
        // The last two sides start a wall that carries on through the house as drywall, a door in it.
        FloorPlanWallMaterials.HasOutline(Floor(
            Mixed(new[] { "exterior_residential", "door_metal", "exterior_residential", "exterior_commercial" },
                (S, 0), (S, S / 4), (S, S / 2), (S, S), (0, S)),
            Mixed(new[] { "exterior_residential", "exterior_residential", "drywall", "door_wood" },
                (0, S), (0, 0), (S, 0), (S / 2, S / 2), (S / 4, S / 4)))).Should().BeTrue();

    [Fact]
    public void Interior_walls_meeting_in_a_loop_are_not_the_outline_in_pieces() =>
        FloorPlanWallMaterials.HasOutline(Floor(
            Line("drywall", (0, 0), (0, S), (S, S)),
            Line("drywall", (S, S), (S, 0), (0, 0)))).Should().BeFalse();

    [Fact]
    public void Railing_pieces_meeting_end_to_end_are_not_an_outline() =>
        FloorPlanWallMaterials.HasOutline(Floor(
            Line("guardrail_wood", (0, 0), (0, S), (S, S)),
            Line("guardrail_wood", (S, S), (S, 0), (0, 0)))).Should().BeFalse();

    [Fact]
    public void An_outline_in_pieces_switches_drawing_to_the_interior_material() =>
        FloorPlanWallMaterials.DrawStartMaterial(Floor(
            Line("exterior_residential", (0, 0), (0, S), (S, S)),
            Line("exterior_residential", (S, S), (S, 0), (0, 0))), "exterior_residential", null).Should().Be("drywall");

    [Fact]
    public void A_picked_outline_material_wins_over_saved_floors() =>
        FloorPlanWallMaterials.BuildingOutlineMaterial("metal", new[] { Floor(Square("exterior_residential")) })
            .Should().Be("metal");

    [Fact]
    public void A_new_floor_takes_the_outline_material_saved_on_the_building()
    {
        FloorPlanWallMaterials.BuildingOutlineMaterial(null, new[] { Floor(Square("exterior_commercial")), null, "[]" })
            .Should().Be("exterior_commercial");
        FloorPlanWallMaterials.BuildingOutlineMaterial(null, new[] { Floor(Square("metal")) })
            .Should().Be("metal");
    }

    [Fact]
    public void The_outline_is_the_largest_closed_shape_not_an_interior_room()
    {
        // Three small drywall rooms inside a large metal outline: the outline material is metal.
        var floor = Floor(Square("metal", 10), Square("drywall", 1), Square("drywall", 2), Square("drywall", 3));
        FloorPlanWallMaterials.BuildingOutlineMaterial(null, new[] { floor }).Should().Be("metal");
    }

    [Fact]
    public void A_door_or_window_cut_into_the_outline_does_not_change_its_material()
    {
        var floor = Floor(Square("exterior_residential", 1, "[\"exterior_residential\",\"window\",\"exterior_residential\",\"door_wood\"]"));
        FloorPlanWallMaterials.BuildingOutlineMaterial(null, new[] { floor }).Should().Be("exterior_residential");
    }

    [Fact]
    public void The_most_common_outline_material_across_floors_wins() =>
        FloorPlanWallMaterials.BuildingOutlineMaterial(null, new[]
        {
            Floor(Square("exterior_commercial")), Floor(Square("exterior_commercial")), Floor(Square("exterior_residential"))
        }).Should().Be("exterior_commercial");

    [Fact]
    public void A_building_with_no_outline_defaults_to_residential_exterior() =>
        FloorPlanWallMaterials.BuildingOutlineMaterial(null, new[] { Floor(Open("metal")), null })
            .Should().Be("exterior_residential");

    [Fact]
    public void Draw_Layout_starts_on_the_outline_material_until_the_outline_exists()
    {
        FloorPlanWallMaterials.DrawStartMaterial(null, "metal", "window").Should().Be("metal");
        FloorPlanWallMaterials.DrawStartMaterial(Floor(Open("metal")), "metal", "window").Should().Be("metal");
    }

    [Fact]
    public void Draw_Layout_starts_on_the_last_interior_material_once_the_outline_exists()
    {
        FloorPlanWallMaterials.DrawStartMaterial(Floor(Square("metal")), "metal", "door_wood").Should().Be("door_wood");
        FloorPlanWallMaterials.DrawStartMaterial(Floor(Square("exterior_residential")), "exterior_residential", null).Should().Be("drywall");
    }

    [Fact]
    public void Closing_the_outline_switches_to_interior_whatever_its_material()
    {
        FloorPlanWallMaterials.OutlineJustClosed(Floor(Open("metal")), Floor(Square("metal"))).Should().BeTrue();
        FloorPlanWallMaterials.OutlineJustClosed("[]", Floor(Square("exterior_residential"))).Should().BeTrue();
    }

    // An existing outbuilding saved before this change: one closed wood-paneling outline with two metal
    // doors cut in, the shape found on a real garage. It was not recognized as having an outline, so
    // Draw Layout started on an exterior type instead of the interior material.
    private const string ExistingGarage =
        "[{\"points\":[{\"lat\":0,\"lng\":0},{\"lat\":0,\"lng\":1},{\"lat\":0,\"lng\":1.4},{\"lat\":0,\"lng\":3}," +
        "{\"lat\":2,\"lng\":3},{\"lat\":2,\"lng\":1.5},{\"lat\":2,\"lng\":1.2},{\"lat\":2,\"lng\":0},{\"lat\":0,\"lng\":0}]," +
        "\"material\":\"wood_paneling\",\"materials\":[\"wood_paneling\",\"door_metal\",\"wood_paneling\",\"wood_paneling\"," +
        "\"wood_paneling\",\"door_metal\",\"wood_paneling\",\"wood_paneling\"]}]";

    [Fact]
    public void An_existing_wood_paneling_garage_has_its_outline() =>
        FloorPlanWallMaterials.HasOutline(ExistingGarage).Should().BeTrue();

    [Fact]
    public void Draw_Layout_on_an_existing_garage_starts_on_the_interior_material()
    {
        var outline = FloorPlanWallMaterials.BuildingOutlineMaterial(null, new[] { ExistingGarage });
        FloorPlanWallMaterials.DrawStartMaterial(ExistingGarage, outline, null).Should().Be("drywall");
        FloorPlanWallMaterials.DrawStartMaterial(ExistingGarage, outline, "door_metal").Should().Be("door_metal");
    }

    [Fact]
    public void A_new_floor_on_an_existing_garage_starts_on_wood_paneling()
    {
        var outline = FloorPlanWallMaterials.BuildingOutlineMaterial(null, new[] { ExistingGarage });
        outline.Should().Be("wood_paneling");
        FloorPlanWallMaterials.DrawStartMaterial("[]", outline, "door_metal").Should().Be("wood_paneling");
    }

    [Fact]
    public void A_save_after_the_outline_exists_does_not_switch_again() =>
        FloorPlanWallMaterials.OutlineJustClosed(Floor(Square("metal")), Floor(Square("metal"), Square("drywall", 0.5)))
            .Should().BeFalse();

    [Theory]
    // The outline is done: a line starting on it is an interior wall, the building's last interior else drywall.
    [InlineData("exterior_residential", true, null, "drywall")]
    [InlineData("exterior_shed", true, "wood_paneling", "wood_paneling")]
    // The outline is still being drawn: a line starting on it continues it.
    [InlineData("exterior_commercial", false, "drywall", "exterior_commercial")]
    // An interior wall or a guardrail: the new line matches it.
    [InlineData("brick", true, "drywall", "brick")]
    [InlineData("guardrail_metal", true, null, "guardrail_metal")]
    public void A_line_starting_on_a_wall_takes_its_material_from_it(string startOn, bool hasOutline, string? lastInterior, string expected) =>
        FloorPlanWallMaterials.LineStartMaterial(startOn, hasOutline, lastInterior).Should().Be(expected);

    [Theory]
    [InlineData("door_wood")]
    [InlineData("window_2_pane")]
    [InlineData("open_posts")]
    [InlineData("")]
    public void A_line_starting_on_an_opening_changes_nothing(string startOn) =>
        FloorPlanWallMaterials.LineStartMaterial(startOn, true, "brick").Should().BeNull();
}
