using FluentAssertions;
using NetworkOptimizer.Web.Services.Monitoring.LiveTraffic;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class DestinationCardTests
{
    [Fact]
    public void PublicAddress_GetsAddressNameAndThreatsLink()
    {
        var card = LiveTrafficLinks.DestinationCard("203.0.113.7", "Example Resolver");

        card.Should().NotBeNull();
        card!["data-dest-ip"].Should().Be("203.0.113.7");
        card["data-dest-name"].Should().Be("Example Resolver");
        card["data-dest-link"].Should().Be("/threats?tab=drilldown&ip=203.0.113.7");
    }

    [Fact]
    public void ThreatsLinkOff_LeavesItOut()
    {
        var card = LiveTrafficLinks.DestinationCard("203.0.113.7", threatsLink: false);

        card.Should().NotBeNull();
        card!.Should().NotContainKey("data-dest-link");
    }

    [Fact]
    public void TraceFrom_RidesTheCard_OnlyWhenGiven()
    {
        LiveTrafficLinks.DestinationCard("203.0.113.7", traceFrom: "agent:4:7")!
            .Should().Contain("data-dest-from", "agent:4:7");
        LiveTrafficLinks.DestinationCard("203.0.113.7")!.Should().NotContainKey("data-dest-from");
    }

    [Theory]
    [InlineData("192.168.1.10")]
    [InlineData("10.0.0.1")]
    [InlineData("100.64.0.5")]
    [InlineData("fd00::1")]
    [InlineData("")]
    [InlineData(null)]
    public void PrivateOrMissingAddress_GetsNoCard(string? address)
    {
        LiveTrafficLinks.DestinationCard(address).Should().BeNull();
    }

    [Fact]
    public void Hostname_GetsTheCardWithoutAThreatsLink()
    {
        var card = LiveTrafficLinks.DestinationCard("dns.example.com");

        card.Should().NotBeNull();
        card!["data-dest-ip"].Should().Be("dns.example.com");
        card.Should().NotContainKey("data-dest-link");
    }

    [Theory]
    [InlineData("Example Networks LLC")]
    [InlineData("localhost")]
    [InlineData("-")]
    public void NotAHostName_GetsNoCard(string text)
    {
        LiveTrafficLinks.DestinationCard(text).Should().BeNull();
    }

    [Fact]
    public void HostnameParts_NameTheInterfaceAndTheTokenThatPlacedTheHop()
    {
        var placed = new NetworkOptimizer.Web.Services.Monitoring.HopLocationView("US", "San Antonio, United States", "",
            "San Antonio", 29.42, -98.49, NetworkOptimizer.Web.Services.Monitoring.HopLocationSource.Hostname) { HostnameToken = "sn6" };

        var parts = LiveTrafficLinks.HostnameParts("ae1013-0.icr01.sn6.example.net", placed);
        var card = LiveTrafficLinks.DestinationCard("203.0.113.7", "ae1013-0.icr01.sn6.example.net", parts: parts);

        card!["data-dest-parts"].Should().Be("ae1013-0\tLink bundle\nsn6\tSan Antonio (Location)");
    }

    [Fact]
    public void HostnameParts_NoLocationLine_WhenAnotherSourcePlacedTheHop()
    {
        var geo = new NetworkOptimizer.Web.Services.Monitoring.HopLocationView("US", "Seattle, United States", "",
            "Seattle", 47.61, -122.33, NetworkOptimizer.Web.Services.Monitoring.HopLocationSource.GeoLite2);

        LiveTrafficLinks.HostnameParts("be5.ibr02.example.net", geo).Should().Equal([("be5", "Link bundle")]);
        LiveTrafficLinks.DestinationCard("203.0.113.7", parts: []).Should().NotContainKey("data-dest-parts");
    }

    [Fact]
    public void NameEqualToAddress_IsNotRepeated()
    {
        var card = LiveTrafficLinks.DestinationCard("203.0.113.7", "203.0.113.7");

        card!.Should().NotContainKey("data-dest-name");
    }
}
