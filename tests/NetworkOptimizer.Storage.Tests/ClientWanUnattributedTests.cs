using FluentAssertions;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>WAN bytes no client owns: the tag as written now, and the one earlier builds stored.</summary>
public class ClientWanUnattributedTests
{
    [Theory]
    [InlineData("unattributed", true)]
    [InlineData("abed", true)]
    [InlineData("aa:bb:cc:dd:ee:ff", false)]
    [InlineData("_coverage", false)]
    [InlineData(null, false)]
    public void IsClientWanUnattributed_MatchesTheTagAndItsOldStrippedForm(string? tag, bool expected) =>
        MonitoringInfluxClient.IsClientWanUnattributed(tag).Should().Be(expected);
}
