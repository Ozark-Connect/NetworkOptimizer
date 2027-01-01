using FluentAssertions;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.ApAgent;
using NetworkOptimizer.Web.Services.GuestWifi;
using Xunit;

namespace NetworkOptimizer.Web.Tests.GuestWifi;

public class GuestSecurityTests
{
    private const string A = "aa:bb:cc:dd:ee:01", B = "aa:bb:cc:dd:ee:02";
    private static readonly DateTime Now = new(2026, 7, 10, 18, 0, 0, DateTimeKind.Utc);

    private static readonly GuestSecurity Security = new(
        [new("choice", "Lodge Guest", true, false), new("open", "Dock Guest", false, false, Security: "Open")],
        [new(A, "Lodge Guest", true, Now), new(B, "Lodge Guest", false, Now.AddHours(-3)), new(A, "Dock Guest", true, Now)]);

    [Theory]
    [InlineData("open", null, null, "Open")]
    [InlineData("open", false, null, "Open")]
    [InlineData("open", true, null, "Enhanced Open")]
    [InlineData("open", true, true, null)]
    [InlineData("wpapsk", true, true, "WPA2/WPA3")]
    [InlineData("wpapsk", false, null, "WPA2")]
    public void OfNetwork_IsNull_OnlyWhereEachDeviceChooses(string security, bool? wpa3, bool? transition, string? expected) =>
        GuestSecurity.OfNetwork(new UniFiWlanConfig { Security = security, Wpa3Support = wpa3, Wpa3Transition = transition }).Should().Be(expected);

    [Fact]
    public void OnATransitionNetwork_TheAccessPointsSightingDecides()
    {
        Security.Of(A, "choice", Now.AddHours(-1)).Should().Be("Enhanced Open");
        Security.Of(B, "choice", Now.AddHours(-4)).Should().Be("Open");
        Security.Of(A, "choice", Now.AddMinutes(1)).Should().Be("Enhanced Open", "the two clocks differ a little");
    }

    [Fact]
    public void WhatNothingSaw_IsNeverGuessed()
    {
        Security.Of(B, "choice", Now).Should().BeNull("it was seen on an earlier visit only");
        Security.Of(A, "choice", Now, joined: false).Should().BeNull("a failed attempt was never seen");
        Security.Of("aa:bb:cc:dd:ee:03", "choice", Now).Should().BeNull();
        Security.Of(A, null, Now).Should().BeNull();
        Security.Of(A, "gone", Now).Should().BeNull();
    }

    [Fact]
    public void ANetworkWithOneSecurity_NeedsNoSighting()
    {
        Security.Of(A, "open", Now).Should().Be("Open");
        Security.Of(B, "open", Now, joined: false).Should().Be("Open");
    }
}
