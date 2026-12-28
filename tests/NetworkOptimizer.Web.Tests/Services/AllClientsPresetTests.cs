using FluentAssertions;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class AllClientsPresetTests
{
    private static readonly AllClientsPreset Full = new("cam & door=1", false, true,
    [
        new(AllClientsField.Type, "Camera"),
        new(AllClientsField.Type, "TV & Media"),
        new(AllClientsField.Network, "IoT", Exclude: true),
        new(AllClientsField.Via, "Office AP"),
        new(AllClientsField.Name, "Front+Back=1"),
        new(AllClientsField.Band, "2.4 GHz"),
    ]);

    [Fact]
    public void ASavedPresetComesBackWhole()
    {
        AllClientsPreset.Parse(Full.ToQuery()).Should().BeEquivalentTo(Full);
        var other = new AllClientsPreset(null, true, false, []);
        AllClientsPreset.Parse(other.ToQuery()).Should().BeEquivalentTo(other);
    }

    [Fact]
    public void NothingFilteredSavesNothing() =>
        new AllClientsPreset(" ", null, null, []).ToQuery().Should().BeEmpty();

    [Fact]
    public void UnknownPartsAreLeftOut() =>
        AllClientsPreset.Parse("vlan=20&9=x&type=&connection=other&status=&not-type=Camera")
            .Should().BeEquivalentTo(new AllClientsPreset(null, null, null, [new(AllClientsField.Type, "Camera", Exclude: true)]));

    [Fact]
    public void ThePresetReadsInTheTablesOwnWords() =>
        AllClientsPreset.Describe(Full.ToQuery()).Should().Be(
            "Wi-Fi, Online, Type Camera, Type TV & Media, Not Network IoT, Network Device Office AP, Name Front+Back=1, Band 2.4 GHz, Search \u201ccam & door=1\u201d");
}
