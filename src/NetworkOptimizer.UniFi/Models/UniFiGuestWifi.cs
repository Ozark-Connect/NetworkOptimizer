using System.Text.Json.Serialization;
using NetworkOptimizer.Core;

namespace NetworkOptimizer.UniFi.Models;

/// <summary>
/// A Wi-Fi network with its password. Kept apart from <see cref="UniFiWlanConfig"/> on purpose: that model is cached and
/// passed around the app, and the password belongs only where a person asked to see it.
/// </summary>
public sealed class UniFiWlanWithPassword : UniFiWlanConfig
{
    [JsonPropertyName("x_passphrase")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Passphrase { get; set; }

    [JsonPropertyName("wpa_mode")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? WpaMode { get; set; }

    /// <summary>WPA2/WPA3 on a password network, Enhanced Open with Transition on an open one.</summary>
    [JsonPropertyName("wpa3_transition")]
    [JsonConverter(typeof(FlexibleNullableBoolConverter))]
    public bool? Wpa3Transition { get; set; }
}

/// <summary>The <c>guest_access</c> setting: the landing page, how guests sign in on it, and its style.</summary>
[VendorSpecific("UniFi", "rest/setting guest_access: portal_*, portal_customized_*, x_password")]
public sealed class UniFiGuestAccess
{
    [JsonPropertyName("portal_enabled")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool PortalEnabled { get; set; }

    /// <summary>"none" (no sign-in step), "hotspot" (the enabled methods below), "custom" (an external portal), and older single methods.</summary>
    [JsonPropertyName("auth")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Auth { get; set; }

    [JsonPropertyName("password_enabled")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool PasswordEnabled { get; set; }

    [JsonPropertyName("x_password")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Password { get; set; }

    [JsonPropertyName("voucher_enabled")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool VoucherEnabled { get; set; }

    [JsonPropertyName("payment_enabled")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool PaymentEnabled { get; set; }

    [JsonPropertyName("radius_enabled")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool RadiusEnabled { get; set; }

    [JsonPropertyName("facebook_enabled")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool FacebookEnabled { get; set; }

    /// <summary>How long a sign-in lasts, in minutes.</summary>
    [JsonPropertyName("expire")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? ExpireMinutes { get; set; }

    /// <summary>With <see cref="ExpireUnit"/>, the same time as the console shows it; newer consoles can send only these.</summary>
    [JsonPropertyName("expire_number")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? ExpireNumber { get; set; }

    /// <summary>Minutes in one <see cref="ExpireNumber"/>: 1, 60, or 1440.</summary>
    [JsonPropertyName("expire_unit")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? ExpireUnit { get; set; }

    [JsonPropertyName("portal_customized_title")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Title { get; set; }

    [JsonPropertyName("portal_customized_welcome_text")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? WelcomeText { get; set; }

    [JsonPropertyName("portal_customized_welcome_text_enabled")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool WelcomeTextEnabled { get; set; }

    [JsonPropertyName("portal_customized_logo_enabled")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool LogoEnabled { get; set; }

    [JsonPropertyName("portal_customized_logo_filename")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? LogoFile { get; set; }

    /// <summary>The logo's width on the landing page, in pixels.</summary>
    [JsonPropertyName("portal_customized_logo_size")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? LogoSize { get; set; }

    [JsonPropertyName("portal_customized_logo_position")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? LogoPosition { get; set; }

    /// <summary>"color", "image", or "gallery" (an Unsplash photo by URL).</summary>
    [JsonPropertyName("portal_customized_bg_type")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? BackgroundType { get; set; }

    [JsonPropertyName("portal_customized_bg_color")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? BackgroundColor { get; set; }

    [JsonPropertyName("portal_customized_bg_image_enabled")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool BackgroundImageEnabled { get; set; }

    [JsonPropertyName("portal_customized_bg_image_filename")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? BackgroundImageFile { get; set; }

    [JsonPropertyName("portal_customized_box_color")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? BoxColor { get; set; }

    [JsonPropertyName("portal_customized_box_text_color")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? BoxTextColor { get; set; }

    /// <summary>0 to 100.</summary>
    [JsonPropertyName("portal_customized_box_opacity")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? BoxOpacity { get; set; }

    [JsonPropertyName("portal_customized_box_radius")]
    [JsonConverter(typeof(FlexibleIntConverter))]
    public int? BoxRadius { get; set; }

    [JsonPropertyName("portal_customized_button_color")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? ButtonColor { get; set; }
}

/// <summary>One landing page sign-in, from <c>stat/guest</c>. It names no Wi-Fi network.</summary>
[VendorSpecific("UniFi", "stat/guest")]
public sealed class UniFiGuestAuthorization
{
    [JsonPropertyName("_id")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Id { get; set; }

    [JsonPropertyName("mac")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Mac { get; set; }

    [JsonPropertyName("name")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Name { get; set; }

    [JsonPropertyName("hostname")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Hostname { get; set; }

    [JsonPropertyName("ap_mac")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? ApMac { get; set; }

    /// <summary>Epoch seconds.</summary>
    [JsonPropertyName("start")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? Start { get; set; }

    /// <summary>Epoch seconds: when the access ends, or when it was ended early.</summary>
    [JsonPropertyName("end")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? End { get; set; }

    [JsonPropertyName("expired")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool Expired { get; set; }

    [JsonPropertyName("bytes")]
    [JsonConverter(typeof(FlexibleLongConverter))]
    public long Bytes { get; set; }

    [JsonPropertyName("is_returning")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool IsReturning { get; set; }
}

/// <summary>One page of <c>wifi-connectivity/events</c>, newest first.</summary>
public sealed class UniFiWifiEventPage
{
    [JsonPropertyName("data")]
    [JsonConverter(typeof(FlexibleObjectListConverter<UniFiWifiEvent>))]
    public List<UniFiWifiEvent>? Data { get; set; }

    [JsonPropertyName("has_next")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool HasNext { get; set; }

    /// <summary>The oldest event's time on this page; the next page holds the events before it.</summary>
    [JsonPropertyName("last_event_cursor")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? LastEventCursor { get; set; }
}

/// <summary>One connection attempt, successful or not.</summary>
[VendorSpecific("UniFi", "v2 wifi-connectivity/events connection rows; roams carry from_endpoint/to_endpoint instead and are not read")]
public sealed class UniFiWifiEvent
{
    public const string SuccessType = "SUCCESS_CONNECTION";
    public const string FailedType = "FAILED_CONNECTION";

    [JsonPropertyName("id")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Id { get; set; }

    /// <summary>Epoch milliseconds.</summary>
    [JsonPropertyName("time")]
    [JsonConverter(typeof(FlexibleLongConverter))]
    public long Time { get; set; }

    [JsonPropertyName("type")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Type { get; set; }

    /// <summary>SUCCESS, or what failed: WPA_AUTHENTICATION_FAILURE, DHCP_TIMEOUT, and so on.</summary>
    [JsonPropertyName("status")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Status { get; set; }

    [JsonPropertyName("client")]
    [JsonConverter(typeof(FlexibleObjectConverter<UniFiWifiEventClient>))]
    public UniFiWifiEventClient? Client { get; set; }

    [JsonPropertyName("endpoint")]
    [JsonConverter(typeof(FlexibleObjectConverter<UniFiWifiEventEndpoint>))]
    public UniFiWifiEventEndpoint? Endpoint { get; set; }
}

/// <summary>The device that tried to connect.</summary>
public sealed class UniFiWifiEventClient
{
    [JsonPropertyName("mac")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Mac { get; set; }

    [JsonPropertyName("name")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Name { get; set; }

    [JsonPropertyName("hostname")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Hostname { get; set; }

    [JsonPropertyName("ip")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? Ip { get; set; }
}

/// <summary>The AP radio and Wi-Fi network it tried to connect to.</summary>
public sealed class UniFiWifiEventEndpoint
{
    [JsonPropertyName("device_mac")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? DeviceMac { get; set; }

    [JsonPropertyName("device_name")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? DeviceName { get; set; }

    [JsonPropertyName("wlan_id")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? WlanId { get; set; }

    [JsonPropertyName("wlan_name")]
    [JsonConverter(typeof(FlexibleScalarStringConverter))]
    public string? WlanName { get; set; }
}
