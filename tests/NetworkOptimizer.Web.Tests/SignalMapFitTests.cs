using FluentAssertions;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Components.Shared.WiFi;
using NetworkOptimizer.Web.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>What the Signal Map's fit frames.</summary>
public class SignalMapFitTests
{
    private static readonly ApMapMarker[] Placed = [new() { Latitude = 10, Longitude = 20 }, new()];
    private static readonly PlannedAp[] Planned = [new() { Latitude = 11, Longitude = 22 }, new()];

    private static MapBoundsHelper.GeoBounds? Fit(ApMapMarker[] placed, bool showPlanned) =>
        MapBoundsHelper.ComputeAllContentBounds(FloorPlanEditor.FitApPoints(placed, Planned, showPlanned), [], []);

    [Fact]
    public void ShownPlannedAps_AreFramedWithThePlacedOnes() =>
        Fit(Placed, showPlanned: true).Should().Be(new MapBoundsHelper.GeoBounds(10, 20, 11, 22));

    [Fact]
    public void HiddenPlannedAps_AreNotFramed() =>
        Fit(Placed, showPlanned: false).Should().Be(new MapBoundsHelper.GeoBounds(10, 20, 10, 20));

    [Fact]
    public void APlanWithNothingPlacedYet_IsFramed()
    {
        Fit([], showPlanned: true).Should().Be(new MapBoundsHelper.GeoBounds(11, 22, 11, 22));
        Fit([], showPlanned: false).Should().BeNull();
    }
}
