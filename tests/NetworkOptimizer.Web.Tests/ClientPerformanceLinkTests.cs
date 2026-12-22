using FluentAssertions;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>Client Performance links name the Client by MAC, with its IP as the fallback.</summary>
public class ClientPerformanceLinkTests
{
    [Fact]
    public void ALinkCarriesBothTheMacAndTheIp() =>
        ClientPerformanceLink.Href("AA-BB-CC-00-00-01", "192.0.2.10", "tab=speed&range=30d")
            .Should().Be("/client-dashboard?mac=aa%3Abb%3Acc%3A00%3A00%3A01&ip=192.0.2.10&tab=speed&range=30d");

    [Fact]
    public void AnIpAloneStaysAnIpLink() =>
        ClientPerformanceLink.Href(null, "192.0.2.10").Should().Be("/client-dashboard?ip=192.0.2.10");

    [Fact]
    public void SomethingThatIsNotAMacIsLeftOut() =>
        ClientPerformanceLink.Href("not-a-mac", "192.0.2.10").Should().Be("/client-dashboard?ip=192.0.2.10");

    [Fact]
    public void NeitherIsNoLink() =>
        ClientPerformanceLink.Href(null, " ").Should().BeNull();

    [Fact]
    public void LinkName_LinksOnlyTheFirstMention_Encoded()
    {
        ClientPerformanceLink.LinkName("A&amp;B (192.0.2.10) is named by \"A&amp;B In\"", "A&B", "00:11:22:33:44:55").Should().Be(
            "<a href=\"/client-dashboard?mac=00%3A11%3A22%3A33%3A44%3A55\" data-tooltip=\"View in Client Performance\">A&amp;B</a> (192.0.2.10) is named by \"A&amp;B In\"");
    }

    [Theory]
    [InlineData(null, "00:11:22:33:44:55")]
    [InlineData("Server1", null)]
    [InlineData("Server2", "00:11:22:33:44:55")]
    public void LinkName_WithNothingToLink_LeavesTheText(string? name, string? mac) =>
        ClientPerformanceLink.LinkName("Server1 has no fixed IP", name, mac).Should().Be("Server1 has no fixed IP");
}
