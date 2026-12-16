using FluentAssertions;
using NetworkOptimizer.WiFi.Helpers;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests.Helpers;

public class SatisfactionClassificationTests
{
    [Theory]
    [InlineData(100, "excellent")]
    [InlineData(80, "excellent")]
    [InlineData(79, "good")]
    [InlineData(60, "good")]
    [InlineData(59, "fair")]
    [InlineData(40, "fair")]
    [InlineData(39, "poor")]
    [InlineData(0, "poor")]
    public void Tier_UsesTheSharedBoundaries(int satisfaction, string expected)
    {
        SatisfactionClassification.Tier(satisfaction).Should().Be(expected);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(95, true)]
    public void HasScore_RejectsMissingAndNegative(int? satisfaction, bool expected)
    {
        SatisfactionClassification.HasScore(satisfaction).Should().Be(expected);
    }
}
