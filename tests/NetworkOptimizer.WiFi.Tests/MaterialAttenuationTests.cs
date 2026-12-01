using FluentAssertions;
using NetworkOptimizer.WiFi.Data;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

public class MaterialAttenuationTests
{
    [Fact]
    public void EveryMaterial_HasALabelAndAColor()
    {
        MaterialAttenuation.MaterialLabels.Keys.Should().BeEquivalentTo(MaterialAttenuation.Materials.Keys);
        MaterialAttenuation.MaterialColors.Keys.Should().BeEquivalentTo(MaterialAttenuation.Materials.Keys);
    }

    [Theory]
    [InlineData("guardrail_wood", "Guardrail (Wood)")]
    [InlineData("guardrail_metal", "Guardrail (Metal)")]
    [InlineData("guardrail_glass", "Guardrail (Glass)")]
    [InlineData("exterior_shed", "Exterior (Shed)")]
    public void NewMaterials_AreListed(string key, string label)
    {
        MaterialAttenuation.MaterialLabels[key].Should().Be(label);
        MaterialAttenuation.GetAttenuation(key, "5").Should().BeLessThan(5);
    }

    [Fact]
    public void Paintable_AreAllKnownMaterials()
    {
        MaterialAttenuation.Paintable.Should().OnlyContain(k => MaterialAttenuation.Materials.ContainsKey(k));
        MaterialAttenuation.Paintable.Should().NotContain(new[] { "glass", "metal", "guardrail_glass", "window_1_pane" });
    }
}
