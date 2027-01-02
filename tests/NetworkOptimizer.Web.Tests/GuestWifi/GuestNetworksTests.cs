using FluentAssertions;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.GuestWifi;
using Xunit;

namespace NetworkOptimizer.Web.Tests.GuestWifi;

public class GuestNetworksTests
{
    private static UniFiWlanWithPassword Wlan(string security, bool guest = true, bool? wpa3 = null, bool? transition = null, string? password = null) =>
        new() { Id = "w1", Name = "Lodge; Guest", Enabled = true, IsGuest = guest, Security = security, Wpa3Support = wpa3, Wpa3Transition = transition, Passphrase = password };

    private static UniFiGuestAccess Hotspot(string auth = "hotspot") =>
        new() { PortalEnabled = true, Auth = auth, PasswordEnabled = true, Password = "page-pass", VoucherEnabled = true, ExpireNumber = 2, ExpireUnit = 1440 };

    [Theory]
    [InlineData("open", null, null, "Open", false)]
    [InlineData("open", true, null, "Enhanced Open (OWE)", true)]
    [InlineData("open", true, true, "Enhanced Open with Transition", true)]
    [InlineData("wpapsk", null, null, "WPA2", true)]
    [InlineData("wpapsk", true, true, "WPA2/WPA3", true)]
    [InlineData("wpapsk", true, false, "WPA3", true)]
    [InlineData("wpaeap", null, null, "WPA2 Enterprise", true)]
    public void Security_IsNamedAsTheConsoleNamesIt(string security, bool? wpa3, bool? transition, string name, bool encrypted)
    {
        var details = GuestNetworks.Details(Wlan(security, wpa3: wpa3, transition: transition), null);
        details.Security.Should().Be(name);
        details.Encrypted.Should().Be(encrypted);
    }

    [Fact]
    public void AHotspot_ShowsTheLandingPagePassword_AndTheOtherWaysIn()
    {
        var details = GuestNetworks.Details(Wlan("open"), Hotspot());
        details.LandingPagePassword.Should().Be("page-pass");
        details.OtherSignIns.Should().Be("Voucher");
        details.AccessLasts.Should().Be(TimeSpan.FromDays(2));
        details.QrText.Should().Be(@"WIFI:T:nopass;S:Lodge\; Guest;;");
    }

    [Theory]
    [InlineData("2880", 48)]
    [InlineData("\"2880\"", 48)]
    [InlineData("480", 8)]
    [InlineData("\"custom\"", 72)]
    [InlineData("null", 72)]
    public void AccessLasts_IsThePresetTime_AndTheNumberAndUnitOnlyWhenUserDefined(string expire, int hours)
    {
        var access = System.Text.Json.JsonSerializer.Deserialize<UniFiGuestAccess>(
            $$"""{"portal_enabled":true,"auth":"hotspot","expire":{{expire}},"expire_number":3,"expire_unit":1440}""")!;
        GuestNetworks.Details(Wlan("open"), access).AccessLasts.Should().Be(TimeSpan.FromHours(hours));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("custom")]
    public void AStoredLandingPagePassword_IsLeftOut_WhereNothingAsksForIt(string auth) =>
        GuestNetworks.Details(Wlan("open"), Hotspot(auth)).LandingPagePassword.Should().BeNull();

    [Fact]
    public void OnlyUniFisOwnGuestNetworks_HaveTheLandingPage()
    {
        var details = GuestNetworks.Details(Wlan("wpapsk", guest: false, password: "a:b\"c"), Hotspot());
        details.Network.HasLandingPage.Should().BeFalse();
        details.LandingPagePassword.Should().BeNull();
        details.AccessLasts.Should().BeNull();
        details.QrText.Should().Be("""WIFI:T:WPA;S:Lodge\; Guest;P:a\:b\"c;;""");
    }

    [Fact]
    public void ANetworkWithManyPasswords_HasNoQrCode()
    {
        var wlan = Wlan("wpapsk", password: "shared");
        wlan.PrivatePresharedKeysEnabled = true;
        GuestNetworks.Details(wlan, null).Should().BeEquivalentTo(new { QrText = (string?)null, WifiPassword = (string?)null });
        GuestNetworks.Details(Wlan("wpaeap"), null).Should().BeEquivalentTo(new { QrText = (string?)null, PasswordMissing = false });
        GuestNetworks.Details(Wlan("wpapsk"), null).PasswordMissing.Should().BeTrue();
    }

    [Fact]
    public void AHiddenNetwork_SaysSoInItsQrCode() =>
        WifiQrCode.WithPassword("Guest", "pass", hidden: true).Should().Be("WIFI:T:WPA;S:Guest;P:pass;H:true;;");

    [Fact]
    public void Style_KeepsOnlyValuesThatAreSafeInAStyleAttribute()
    {
        var style = LandingPageStyle.From(new UniFiGuestAccess
        {
            Title = "Welcome to the Lodge", BackgroundColor = "#14505f", BoxColor = "red;background:url(//x)", BoxOpacity = 400,
            LogoEnabled = true, LogoFile = "../../etc/passwd", BackgroundImageEnabled = true, BackgroundType = "gallery",
            BackgroundImageFile = "https://images.unsplash.com/photo-1?a=1');color:red",
        });
        style.Title.Should().Be("Welcome to the Lodge");
        style.Background.Should().Be("#14505f");
        style.Box.Should().Be("#FFFFFF");
        style.BoxOpacity.Should().Be(100);
        style.LogoFile.Should().BeNull();
        style.BackgroundUrl.Should().BeNull();
        style.BackgroundFile.Should().BeNull();
    }

    [Fact]
    public void Style_TakesUploadedImagesAndGalleryPhotos_AndDropsUniFisDefaultWords()
    {
        var access = new UniFiGuestAccess
        {
            Title = "UniFi Guest Hotspot", WelcomeText = "Welcome to UniFi Guest Hotspot", WelcomeTextEnabled = true, LogoEnabled = true, LogoFile = "66aa77bb",
            BackgroundImageEnabled = true, BackgroundType = "gallery", BackgroundImageFile = "https://images.unsplash.com/photo-1?ixid=a%3D&w=1920",
        };
        LandingPageStyle.From(access).Should().BeEquivalentTo(new { Title = (string?)null, Welcome = (string?)null, LogoFile = "66aa77bb", BackgroundUrl = access.BackgroundImageFile });
        access.BackgroundType = "color";
        LandingPageStyle.From(access).BackgroundUrl.Should().BeNull();
    }

    [Fact]
    public void AnSvgOrPage_IsNeverServedAsAnImage()
    {
        GuestWifiService.ImageType("<svg xmlns=\"http://www.w3.org/2000/svg\">"u8).Should().BeNull();
        GuestWifiService.ImageType("<!DOCTYPE html>"u8).Should().BeNull();
        GuestWifiService.ImageType([0x89, 0x50, 0x4E, 0x47, 0x0D]).Should().Be("image/png");
        GuestWifiService.ImageType("RIFF0000WEBPVP8 "u8).Should().Be("image/webp");
    }
}
