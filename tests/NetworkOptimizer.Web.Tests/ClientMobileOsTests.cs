using FluentAssertions;
using NetworkOptimizer.Web.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>Which phones and tablets get the "No reply" ping note on Client Performance.</summary>
public class ClientMobileOsTests
{
    [Fact]
    public void AnIPhoneAsUniFiNetworkReportsIt_IsApple() =>
        // dev_cat 44 (Handheld), dev_family 9 (Smartphone), os_name 24 (Apple iOS), behind a private MAC.
        ClientMobileOs.From(44, 9, 24, null, null).Should().Be(MobilePingOs.Apple);

    [Theory]
    [InlineData(30, 10, null, 15, null)]           // tablet, os_class Apple iOS
    [InlineData(29, 12, null, null, null)]         // Apple iOS Device category, no OS id
    [InlineData(6, 9, null, null, "Apple, Inc.")]  // generic smartphone from Apple
    public void IPhonesAndIPads_AreApple(int? devCat, int? devFamily, int? osName, int? osClass, string? oui) =>
        ClientMobileOs.From(devCat, devFamily, osName, osClass, oui).Should().Be(MobilePingOs.Apple);

    [Theory]
    [InlineData(44, 9, 77, null, null)]                    // handheld, Android 10
    [InlineData(6, 9, null, 5, null)]                      // smartphone, os_class Android
    [InlineData(32, 22, null, null, null)]                 // Android Device category
    [InlineData(30, 10, null, null, "Samsung Electronics")]
    public void AndroidPhonesAndTablets_AreAndroid(int? devCat, int? devFamily, int? osName, int? osClass, string? oui) =>
        ClientMobileOs.From(devCat, devFamily, osName, osClass, oui).Should().Be(MobilePingOs.Android);

    [Theory]
    [InlineData(6, 9, null, null, null)]          // generic phone behind a private MAC: could be an iPhone, so no guess
    [InlineData(null, null, 56, null, null)]      // Android, but not a phone or tablet (an Android TV box)
    [InlineData(null, null, 24, null, null)]      // Apple iOS id on something that is not a phone or tablet
    [InlineData(1, null, null, null, "Apple, Inc.")] // a Mac answers ping
    [InlineData(null, null, null, null, null)]
    public void AnythingElse_GetsNoNote(int? devCat, int? devFamily, int? osName, int? osClass, string? oui) =>
        ClientMobileOs.From(devCat, devFamily, osName, osClass, oui).Should().BeNull();
}
