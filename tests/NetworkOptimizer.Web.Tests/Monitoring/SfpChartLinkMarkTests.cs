using FluentAssertions;
using NetworkOptimizer.Web.Endpoints;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>
/// Which SFP module a link alert marks on SFP Stats. Ids are built through LanLinkBuilder, never written
/// by hand, so a change to the stored link_id format fails here instead of silently dropping the marks.
/// </summary>
public class SfpChartLinkMarkTests
{
    private const string Up = "aa:bb:cc:dd:ee:01";
    private const string Down = "aa:bb:cc:dd:ee:02";
    private static readonly string Link = LanLinkBuilder.WiredId(Up, 5, Down, 2);

    private static string ModuleKey(string mac, string port) => $"{mac}:{port}";

    [Theory]
    [InlineData(Up, "5", true)]     // upstream end
    [InlineData(Down, "2", true)]   // downstream end
    [InlineData(Up, "7", false)]    // same device, other port
    [InlineData(Down, "5", false)]  // other device, the upstream's port number
    public void LinkTouches_MatchesOnlyTheModuleAtAnEnd(string mac, string port, bool expected)
    {
        SfpChartEndpoints.LinkTouches(Link, ModuleKey(mac, port), port).Should().Be(expected);
    }

    [Fact]
    public void LinkTouches_DoesNotMatchAPortPrefix()
    {
        SfpChartEndpoints.LinkTouches(LanLinkBuilder.WiredId(Up, 10, Down, 2), ModuleKey(Up, "1"), "1")
            .Should().BeFalse();
    }

    [Fact]
    public void LinkTouches_MatchesAnAccessPort()
    {
        SfpChartEndpoints.LinkTouches(LanLinkBuilder.AccessId(Up, 9), ModuleKey(Up, "9"), "9")
            .Should().BeTrue();
    }

    [Fact]
    public void LinkTouches_NeverMatchesAMeshLink()
    {
        SfpChartEndpoints.LinkTouches(LanLinkBuilder.MeshId(Up, Down), ModuleKey(Up, "1"), "1")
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
