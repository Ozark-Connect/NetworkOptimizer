using FluentAssertions;
using NetworkOptimizer.WiFi.Data;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

public class WallHeightsTests
{
    // Bands are fractions of the wall height: the standard ceiling plus the framing above it.
    private const double H = WallHeights.StandardStoreyHeightM;

    [Theory]
    [InlineData("door_wood", WallKind.Door)]
    [InlineData("DOOR_METAL", WallKind.Door)]
    [InlineData("window_2_pane", WallKind.Window)]
    [InlineData("guardrail_glass", WallKind.Guardrail)]
    [InlineData("drywall", WallKind.Wall)]
    [InlineData("exterior_shed", WallKind.Wall)]
    [InlineData(null, WallKind.Wall)]
    [InlineData("", WallKind.Wall)]
    public void KindOf_ByPrefix(string? material, WallKind expected)
    {
        WallHeights.KindOf(material).Should().Be(expected);
    }

    [Fact]
    public void Defaults_PerKind()
    {
        WallHeights.Resolve("drywall", null, null, 3).Should().Be((0d, 1d));
        WallHeights.Resolve(null, null, null, 3).Should().Be((0d, 1d));
        WallHeights.Resolve("guardrail_wood", null, null, 3).Should().Be((0d, WallHeights.GuardrailHeightM / H));
        WallHeights.Resolve("window_1_pane", null, null, 1).Should().Be((WallHeights.WindowSillM / H, WallHeights.WindowHeadM / H));
        WallHeights.Resolve("door_glass", null, null, 0.9).Should().Be((0d, WallHeights.DoorHeadM / H));
    }

    [Theory]
    [InlineData("door_metal", 2.19, WallHeights.DoorHeadM)]
    [InlineData("door_metal", 2.2, WallHeights.GarageDoorHeadM)]
    [InlineData("door_wood", 4.9, WallHeights.GarageDoorHeadM)]
    [InlineData("door_glass", 3.6, WallHeights.DoorHeadM)]
    public void GarageHead_ByWidthAndMaterial(string material, double widthM, double headM)
    {
        WallHeights.Resolve(material, null, null, widthM).Top.Should().BeApproximately(headM / H, 1e-9);
    }

    [Fact]
    public void FloorSpan_IsFromTheFloor()
    {
        var (b, t) = WallHeights.Resolve("drywall", new WallSpanValue { Top = 1.45 }, null, 3);
        b.Should().Be(0);
        t.Should().BeApproximately(1.45 / H, 1e-9);
    }

    [Fact]
    public void CeilingSpan_IsFromTheCeiling()
    {
        var (b, t) = WallHeights.Resolve("drywall", new WallSpanValue { Bottom = 2.03 }, null, 3);
        b.Should().BeApproximately(2.03 / H, 1e-9);
        t.Should().Be(1);
    }

    [Fact]
    public void BothEndsSpan_KeepsBoth()
    {
        var (b, t) = WallHeights.Resolve("window_2_pane", new WallSpanValue { Bottom = 0.75, Top = 2.0 }, null, 1);
        b.Should().BeApproximately(0.75 / H, 1e-9);
        t.Should().BeApproximately(2.0 / H, 1e-9);
    }

    [Fact]
    public void NearTheCeilingOrFloor_Snaps()
    {
        WallHeights.Resolve("drywall", new WallSpanValue { Bottom = 0.05, Top = 2.85 }, null, 3).Should().Be((0d, 1d));
    }

    [Fact]
    public void DegenerateSpan_FallsBackToTheKindDefault()
    {
        WallHeights.Resolve("drywall", new WallSpanValue { Bottom = 1.0, Top = 1.03 }, null, 3).Should().Be((0d, 1d));
        WallHeights.Resolve("guardrail_metal", new WallSpanValue { Bottom = 2.0, Top = 1.0 }, null, 3)
            .Should().Be((0d, WallHeights.GuardrailHeightM / H));
        WallHeights.Resolve("drywall", new WallSpanValue(), null, 3).Should().Be((0d, 1d));
    }

    [Fact]
    public void ImportedFloorHeight_ScalesTheBand()
    {
        // A 2.2 m ceiling stands a 2.5 m wall.
        var (b, t) = WallHeights.Resolve("door_wood", new WallSpanValue { Bottom = 0, Top = 2.0 }, 2.2, 0.9);
        b.Should().Be(0);
        t.Should().BeApproximately(2.0 / 2.5, 1e-9);
        WallHeights.Resolve("guardrail_wood", null, 2.2, 3).Top.Should().BeApproximately(WallHeights.GuardrailHeightM / 2.5, 1e-9);
    }

    [Fact]
    public void SpanToTheCeiling_FillsTheWall()
    {
        WallHeights.Resolve("drywall", new WallSpanValue { Bottom = 1.2, Top = 2.44 }, null, 3).Top.Should().Be(1);
        WallHeights.Resolve("drywall", new WallSpanValue { Top = 2.2 }, null, 3).Top.Should().BeApproximately(2.2 / H, 1e-9);
    }

    [Fact]
    public void GivenWallHeight_IsTheBandsReference()
    {
        WallHeights.Resolve("guardrail_wood", null, 2.2, 3, wallHeightM: 2.74).Top.Should().BeApproximately(WallHeights.GuardrailHeightM / 2.74, 1e-9);
    }

    [Fact]
    public void DoorWithOnlyASill_KeepsTheStandardHead()
    {
        var (b, t) = WallHeights.Resolve("door_wood", new WallSpanValue { Bottom = 1.4 }, null, 0.9);
        b.Should().BeApproximately(1.4 / H, 1e-9);
        t.Should().BeApproximately(WallHeights.DoorHeadM / H, 1e-9);
    }

    [Fact]
    public void DoorWithNoSpan_IsUnchanged()
    {
        WallHeights.Resolve("door_wood", null, null, 0.9).Should().Be((0d, WallHeights.DoorHeadM / H));
        WallHeights.Resolve("door_metal", null, null, 2.5).Top.Should().BeApproximately(WallHeights.GarageDoorHeadM / H, 1e-9);
    }

    [Fact]
    public void ImplausibleFloorHeight_UsesTheStandard()
    {
        WallHeights.Resolve("drywall", new WallSpanValue { Top = 1.45 }, 0.2, 3).Top.Should().BeApproximately(1.45 / H, 1e-9);
    }
}
