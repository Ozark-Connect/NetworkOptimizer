using System.Text.RegularExpressions;
using NetworkOptimizer.Core;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services.GuestWifi;

/// <summary>An image of the landing page.</summary>
public enum LandingPageImage { Logo, Background }

/// <summary>
/// The landing page's look, for the card an operator prints. Colors are hex values only, checked here: they go into a
/// style attribute.
/// </summary>
/// <param name="Title">Its heading. Null while it is still UniFi's own default.</param>
/// <param name="Welcome">Its welcome text. Null when it is off or still UniFi's default.</param>
/// <param name="LogoFile">The logo's file ID.</param>
/// <param name="BackgroundFile">The background image's file ID.</param>
/// <param name="BackgroundUrl">A background photo from Unsplash, which UniFi keeps as a link.</param>
public sealed partial record LandingPageStyle(string? Title, string? Welcome, string Background, string Box, string BoxText, string Accent,
    int BoxOpacity, int BoxRadius, int LogoSize, string LogoPosition, string? LogoFile, string? BackgroundFile, string? BackgroundUrl)
{
    private static readonly string[] DefaultTexts = ["UniFi Guest Hotspot", "Welcome to UniFi Guest Hotspot", "Powered by UniFi"];

    [VendorSpecific("UniFi", "guest_access portal_customized_*; a value that is missing takes UniFi Network's own default")]
    public static LandingPageStyle From(UniFiGuestAccess access)
    {
        var image = access.BackgroundImageEnabled && access.BackgroundType is "image" or "gallery" ? access.BackgroundImageFile : null;
        return new LandingPageStyle(
            Text(access.Title), access.WelcomeTextEnabled ? Text(access.WelcomeText) : null,
            Color(access.BackgroundColor, "#005ED9"), Color(access.BoxColor, "#FFFFFF"), Color(access.BoxTextColor, "#000000"), Color(access.ButtonColor, "#006FFF"),
            Math.Clamp(access.BoxOpacity ?? 100, 0, 100), Math.Clamp(access.BoxRadius ?? 25, 0, 60), Math.Clamp(access.LogoSize ?? 128, 24, 320),
            access.LogoPosition is "left" or "right" ? access.LogoPosition : "center",
            access.LogoEnabled && IsFileId(access.LogoFile) ? access.LogoFile : null,
            IsFileId(image) ? image : null,
            IsUnsplash(image) ? image : null);
    }

    private static string? Text(string? value) =>
        string.IsNullOrWhiteSpace(value) || DefaultTexts.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase) ? null : value.Trim();

    private static string Color(string? value, string fallback) => value != null && HexColor().IsMatch(value) ? value : fallback;

    private static bool IsFileId(string? value) => value != null && FileId().IsMatch(value);

    /// <summary>Only Unsplash's image host, and no character that could end a CSS url(): the setting holds whatever was saved in it.</summary>
    private static bool IsUnsplash(string? value) => value != null && UnsplashUrl().IsMatch(value);

    [GeneratedRegex("^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6})\\z")]
    private static partial Regex HexColor();

    [GeneratedRegex("^[A-Za-z0-9_-][A-Za-z0-9_.-]{0,254}\\z")]
    private static partial Regex FileId();

    [GeneratedRegex("^https://images\\.unsplash\\.com/[A-Za-z0-9_./?&=%+~-]+\\z")]
    private static partial Regex UnsplashUrl();
}
