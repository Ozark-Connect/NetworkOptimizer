using FluentAssertions;
using NetworkOptimizer.Web.Endpoints;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>Which SFP module a link alert marks on SFP Stats.</summary>
public class SfpChartLinkMarkTests
{
    private const string Link = "aa:bb:cc:dd:ee:01|5-aa:bb:cc:dd:ee:02|2";

    [Theory]
    [InlineData("aa:bb:cc:dd:ee:01:5", "5", true)]   // upstream end
    [InlineData("aa:bb:cc:dd:ee:02:2", "2", true)]   // downstream end
    [InlineData("aa:bb:cc:dd:ee:01:7", "7", false)]  // same device, other port
    [InlineData("aa:bb:cc:dd:ee:02:5", "5", false)]  // other device, the upstream's port number
    public void LinkTouches_MatchesOnlyTheModuleAtAnEnd(string moduleKey, string port, bool expected)
    {
        SfpChartEndpoints.LinkTouches(Link, moduleKey, port).Should().Be(expected);
    }

    [Fact]
    public void LinkTouches_DoesNotMatchAPortPrefix()
    {
        SfpChartEndpoints.LinkTouches("aa:bb:cc:dd:ee:01|10-aa:bb:cc:dd:ee:02|2", "aa:bb:cc:dd:ee:01:1", "1")
            .Should().BeFalse();
    }

    [Theory]
    [InlineData("{\"link_id\":\"x|1-y|2\",\"kind\":\"FabricWired\"}", "x|1-y|2")]
    [InlineData("{\"device_mac\":\"x\"}", null)]
    [InlineData("not json", null)]
    [InlineData(null, null)]
    public void LinkId_ReadsTheContext(string? context, string? expected)
    {
        SfpChartEndpoints.LinkId(context).Should().Be(expected);
    }
}
