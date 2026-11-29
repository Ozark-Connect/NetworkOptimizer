using FluentAssertions;
using NetworkOptimizer.Web.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>Which phones and tablets get the "No reply" ping note on Client Performance.</summary>
public class ClientMobileOsTests
{
    [Theory]
    [InlineData(29, null, MobilePingOs.Apple)]              // Apple iOS Device, private MAC
    [InlineData(32, null, MobilePingOs.Android)]            // Android Device, private MAC
    [InlineData(6, "Apple, Inc.", MobilePingOs.Apple)]      // generic smartphone from Apple
    [InlineData(30, "Apple, Inc.", MobilePingOs.Apple)]     // generic tablet from Apple
    [InlineData(6, "Samsung Electronics", MobilePingOs.Android)]
    [InlineData(30, "Google, Inc.", MobilePingOs.Android)]
    public void PhonesAndTablets_GetTheirOs(int devCat, string? oui, MobilePingOs expected) =>
        ClientMobileOs.From(devCat, oui).Should().Be(expected);

    [Theory]
    [InlineData(6, null)]               // generic phone behind a private MAC: could be an iPhone, so no guess
    [InlineData(6, "")]
    [InlineData(1, "Apple, Inc.")]      // a Mac answers ping
    [InlineData(36, "Apple, Inc.")]     // a watch is not a ping target
    [InlineData(null, "Apple, Inc.")]
    public void AnythingElse_GetsNoNote(int? devCat, string? oui) =>
        ClientMobileOs.From(devCat, oui).Should().BeNull();
}
