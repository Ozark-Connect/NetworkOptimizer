using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

public class VantageInterfaceFollowTests
{
    private const int GatewayAgent = 1;

    private static WanContext Vantage(string? bound, string? wan = "wan") =>
        new() { Id = 1, Name = "v", AgentId = GatewayAgent, WanInterface = wan, InterfaceName = bound };

    private static Dictionary<string, string> Live(params (string Wan, string Interface)[] uplinks) =>
        uplinks.ToDictionary(u => u.Wan, u => u.Interface);

    [Theory]
    [InlineData("eth8", "eth9")]
    [InlineData("eth8", "ppp0")]
    [InlineData("ppp0", "ppp1")]
    [InlineData("ppp0", "eth9")]
    [InlineData("eth8.100", "eth9.100")]
    [InlineData("eth8", "eth8.100")]
    [InlineData("eth8.100", "eth8.200")]
    [InlineData("gre1", "gre2")]
    public void MovedWan_RebindsAndTheAgentIsSentTheNewInterface(string from, string to)
    {
        var context = Vantage(from);

        var moves = VantageInterfaceFollow.Apply(new[] { context }, Live(("wan", to)));

        moves.Should().ContainSingle().Which.Should().Be((context, from, to));
        AgentProbeResultSink.ResolveSpecSourceIp(context, GatewayAgent).Should().Be(to);
    }

    [Theory]
    [InlineData("eth8")]
    [InlineData("eth6.100")]
    [InlineData("ppp0")]
    [InlineData("gre1")]
    public void UnmovedWan_ChangesNothing(string bound) =>
        VantageInterfaceFollow.Apply(new[] { Vantage(bound) }, Live(("wan", bound))).Should().BeEmpty();

    [Theory]
    [InlineData("ppp0")]
    [InlineData("gre1")]
    [InlineData("eth6.100")]
    public void WanWithNoLiveInterface_KeepsItsBinding(string bound)
    {
        var context = Vantage(bound, "wan2");

        VantageInterfaceFollow.Apply(new[] { context }, Live(("wan", "eth4"))).Should().BeEmpty();
        context.InterfaceName.Should().Be(bound);
    }

    [Fact]
    public void SwappedWans_EachFollowItsOwn()
    {
        var first = Vantage("eth8", "wan1");
        var second = Vantage("ppp0", "wan2");

        VantageInterfaceFollow.Apply(new[] { first, second }, Live(("wan", "ppp0"), ("wan2", "eth8"))).Should().HaveCount(2);

        first.InterfaceName.Should().Be("ppp0");
        second.InterfaceName.Should().Be("eth8");
    }

    [Theory]
    [InlineData(null, "wan")]
    [InlineData("eth8", null)]
    public void VantageWithoutABindingOrAWan_IsLeftAlone(string? bound, string? wan) =>
        VantageInterfaceFollow.MovedTo(Vantage(bound, wan), Live(("wan", "eth9"))).Should().BeNull();
}
