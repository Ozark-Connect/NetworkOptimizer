using FluentAssertions;
using NetworkOptimizer.Web.Services.InnerSpace;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.InnerSpace;

public class InnerSpaceGuardrailMappingTests
{
    private static InnerSpaceMaterials With(params InnerSpaceWallType[] types) => new(types);

    private static InnerSpaceWallType Custom(string id, string name, double db, double? bottom = null, double? top = null, bool? autoFill = null) =>
        new() { Id = id, Name = name, Attenuation = db, BottomHeight = bottom, TopHeight = top, AutoFillEnabled = autoFill };

    [Theory]
    [InlineData("Deck Railing", "guardrail_wood")]
    [InlineData("Stair banister", "guardrail_wood")]
    [InlineData("Glass Balustrade", "guardrail_glass")]
    [InlineData("Steel guard rail", "guardrail_metal")]
    [InlineData("Cable Rail", "guardrail_metal")]
    [InlineData("Aluminum Railing", "guardrail_metal")]
    [InlineData("Guardrail (Glass)", "guardrail_glass")]
    public void RailingNamedCustomType_MapsToAGuardrail_ByFinish(string name, string expected)
    {
        var r = With(Custom("t1", name, 1)).Resolve("drywall", "t1", false);
        r.Material.Should().Be(expected);
        r.Span.Should().BeNull();   // no band: the guardrail default height applies
    }

    [Fact]
    public void RailingWithABand_KeepsTheBand()
    {
        var r = With(Custom("t1", "Loft Railing", 1, top: 1.07)).Resolve("drywall", "t1", false);
        r.Material.Should().Be("guardrail_wood");
        r.Span.Should().Be(new WallSpan(null, 1.07));
    }

    [Fact]
    public void BandedCustomWall_WithoutAutoFill_KeepsItsBand()
    {
        var r = With(Custom("t1", "Half Wall", 3, top: 1.2, autoFill: false)).Resolve("drywall", "t1", false);
        r.Material.Should().NotStartWith("guardrail_");
        r.Span.Should().Be(new WallSpan(null, 1.2));
    }

    [Fact]
    public void BandedCustomWall_WithAutoFill_IsFullHeight()
    {
        var r = With(Custom("t1", "Half Wall", 3, top: 1.2, autoFill: true)).Resolve("drywall", "t1", false);
        r.Span.Should().BeNull();
    }

    [Fact]
    public void BandedCustomDoor_WithAutoFill_KeepsItsOpening()
    {
        var r = With(Custom("t1", "Door (Wood)", 5, bottom: 0, top: 2.1, autoFill: true)).Resolve("drywall", "t1", false);
        r.Material.Should().Be("door_wood");
        r.Span.Should().Be(new WallSpan(0, 2.1));
    }

    [Fact]
    public void OverrideNamedAsARailing_MapsToAGuardrail()
    {
        var over = new InnerSpaceWallType { Id = "o1", Name = "Porch Railing", OverridesVariant = "glass", Attenuation = 1 };
        With(over).Resolve("glass", null, false).Material.Should().Be("guardrail_wood");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void NearestLoss_NeverPicksAGuardrailOrAShedWall(double db)
    {
        var key = InnerSpaceMaterials.Nearest(db);
        key.Should().NotStartWith("guardrail_");
        key.Should().NotBe("exterior_shed");
    }

    [Fact]
    public void RailingByName_IgnoresOtherNames()
    {
        InnerSpaceMaterials.RailingByName("Interior Wall").Should().BeNull();
        InnerSpaceMaterials.RailingByName(null).Should().BeNull();
    }
}
