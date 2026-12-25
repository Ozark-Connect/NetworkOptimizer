using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Enums;

namespace NetworkOptimizer.Web.Services.ClientIcons;

/// <summary>How deep the 3D map extrudes a client's icon into a body.</summary>
public enum ClientBodyDepth
{
    /// <summary>A panel: a phone, a tablet, a TV.</summary>
    Thin = 0,
    /// <summary>A small box: a speaker, a console, a camera.</summary>
    Mid = 1,
    /// <summary>A deep box: a tower, an appliance.</summary>
    Deep = 2,
}

/// <summary>A client's body on the 3D map.</summary>
/// <param name="SizeM">Its longest side in metres when the camera is closest.</param>
/// <param name="Depth">How deep the icon is extruded.</param>
/// <param name="WallFlat">A client that hangs on or stands against a wall (a TV, a sound bar, a big appliance): the map turns it parallel to the nearest one.</param>
public sealed record ClientBody(double SizeM, ClientBodyDepth Depth, bool WallFlat = false);

/// <summary>
/// The 3D map's body for each kind of client. The scale is compressed from the bottom only: a small
/// client is drawn larger than life so it can be found (network devices draw at twice real size),
/// and a big one is drawn near its real size. A TV drawn smaller than an access point reads as wrong.
/// </summary>
public static class ClientBodyClass
{
    /// <summary>
    /// An undetected client, and the smallest a client of unsure size draws: where a wrong guess costs least. Only a
    /// thermostat, whose size is known, draws smaller.
    /// </summary>
    public static readonly ClientBody Small = new(0.3, ClientBodyDepth.Thin);

    private static readonly ClientBody SmallBox = new(0.3, ClientBodyDepth.Mid);
    private static readonly ClientBody MediumPanel = new(0.45, ClientBodyDepth.Thin);
    private static readonly ClientBody MediumBox = new(0.45, ClientBodyDepth.Mid);
    private static readonly ClientBody Tower = new(0.5, ClientBodyDepth.Deep);
    // The size is known, so both draw at twice real size, as network devices do: 19.7 cm across, and 12.7 for the 2024 Mac mini.
    private static readonly ClientBody SmallMac = new(0.4, ClientBodyDepth.Deep);
    private static readonly ClientBody MacMini2024 = new(0.25, ClientBodyDepth.Deep);
    // Half again as wide as the speakers it would otherwise be filed with, and along the wall like the TV above it.
    private static readonly ClientBody SoundBar = new(0.7, ClientBodyDepth.Thin, WallFlat: true);
    // A washer, dryer, range, or fridge stands against a wall: turned parallel to it like the TV.
    private static readonly ClientBody BigAppliance = new(0.85, ClientBodyDepth.Deep, WallFlat: true);
    private static readonly ClientBody Television = new(1.1, ClientBodyDepth.Thin, WallFlat: true);
    // A wall thermostat is about 9 cm across: drawn a little larger so it can be found, flat on its wall. At Small it drew
    // over three times its size.
    private static readonly ClientBody Thermostat = new(0.12, ClientBodyDepth.Thin, WallFlat: true);

    // UniFi fingerprint types the audit files under SmartThermostat that are heaters, not a thermostat on a wall.
    private static readonly HashSet<int> NotAThermostat = [70, 253, 277, 279];

    // UniFi fingerprint types the audit files under SmartTV that are not a television.
    private static readonly HashSet<int> NotATelevision = [38, 143, 188, 203, 254, 259];

    // UniFi fingerprint types the audit files under SmartAppliance that are floor-standing.
    private static readonly HashSet<int> FloorAppliance = [74, 118, 131, 137, 140, 177];

    private static readonly string[] FloorApplianceWords =
        ["washer", "washing machine", "dryer", "dishwasher", "oven", "range", "stove", "fridge", "refrigerator", "freezer"];

    // UniFi files streaming sticks and players under the SmartTV type: its product name tells them from a television.
    private static readonly string[] StreamingProductWords =
        ["streaming", "stick", "chromecast", "apple tv", "fire tv cube", "shield", "roku express", "roku ultra", "roku premiere"];

    /// <summary>
    /// The body for a client. The audit's category is too coarse on its own: it files a smart clock
    /// under SmartTV and a kettle under SmartAppliance, so the fingerprint type and the name split those.
    /// </summary>
    /// <param name="category">The Security Audit detector's category.</param>
    /// <param name="devTypeId">UniFi's fingerprint device type, when the client has one.</param>
    /// <param name="name">The client's name, for an appliance the fingerprint does not type.</param>
    /// <param name="productName">UniFi's fingerprint product name ("Roku Streaming Stick Plus"), when the client has one.</param>
    [VendorSpecific("UniFi", "fingerprint dev_type_ids: 38 dashboard, 143 picture frame, 188 digital canvas, 203 smart display, 254 smart clock, 259 collaboration display; 74 machine wash, 118 dryer, 131 washing machine, 137 cooktop, 140 dishwasher, 177 oven; 70 smart heating device, 253 smart heater, 277 heat pump, 279 smart radiator; streaming sticks and players carry the SmartTV type")]
    public static ClientBody For(ClientDeviceCategory category, int? devTypeId = null, string? name = null, string? productName = null) => category switch
    {
        // By name, whatever the detector made of it: a sound bar is a speaker or a media player to the audit.
        _ when NamesASoundBar(name) => SoundBar,
        // UniFi types a Nest Thermostat as a generic Smart Device (51), so the audit files it as IoT: its product name, or
        // the client's own name, still says thermostat.
        _ when NamesAThermostat(productName) || NamesAThermostat(name) => Thermostat,
        // Ahead of Desktop and Server: as a tower, a Mac mini drew larger than the switch it plugs into.
        _ when NamesASmallMac(productName) => productName!.Contains("2024", StringComparison.Ordinal) ? MacMini2024 : SmallMac,
        ClientDeviceCategory.SmartTV when NamesAStreamingPlayer(productName) => SmallBox,
        ClientDeviceCategory.SmartTV =>
            devTypeId is { } type && NotATelevision.Contains(type) ? MediumPanel : Television,
        ClientDeviceCategory.SmartAppliance =>
            (devTypeId is { } type && FloorAppliance.Contains(type)) || NamesAFloorAppliance(name) ? BigAppliance : MediumBox,
        ClientDeviceCategory.SmartThermostat => devTypeId is { } heater && NotAThermostat.Contains(heater) ? Small : Thermostat,
        ClientDeviceCategory.Desktop or ClientDeviceCategory.Server => Tower,
        ClientDeviceCategory.Tablet or ClientDeviceCategory.Laptop => MediumPanel,
        ClientDeviceCategory.SmartSpeaker or ClientDeviceCategory.GameConsole or ClientDeviceCategory.Printer
            or ClientDeviceCategory.Scanner or ClientDeviceCategory.NAS or ClientDeviceCategory.RoboticVacuum
            or ClientDeviceCategory.MediaPlayer => MediumBox,
        ClientDeviceCategory.SmartLighting or ClientDeviceCategory.SmartPlug or ClientDeviceCategory.SmartHub
            or ClientDeviceCategory.Camera or ClientDeviceCategory.CloudCamera
            or ClientDeviceCategory.SecuritySystem or ClientDeviceCategory.CloudSecuritySystem
            or ClientDeviceCategory.StreamingDevice or ClientDeviceCategory.VoIP => SmallBox,
        _ => Small,
    };

    private static bool NamesAThermostat(string? name) =>
        !string.IsNullOrEmpty(name) && name.Contains("thermostat", StringComparison.OrdinalIgnoreCase);

    // The product name only: a client's own name ("Mac mini rack") can be on anything.
    private static bool NamesASmallMac(string? productName) =>
        !string.IsNullOrEmpty(productName)
        && (productName.Contains("Mac Mini", StringComparison.OrdinalIgnoreCase) || productName.Contains("Mac Studio", StringComparison.OrdinalIgnoreCase));

    private static bool NamesASoundBar(string? name) =>
        !string.IsNullOrEmpty(name)
        && (name.Contains("soundbar", StringComparison.OrdinalIgnoreCase) || name.Contains("sound bar", StringComparison.OrdinalIgnoreCase));

    // "Roku TV" and "Fire TV Edition" televisions name no player word; a TV-maker's stick ("Fire TV Stick") does.
    private static bool NamesAStreamingPlayer(string? productName) =>
        !string.IsNullOrEmpty(productName) && StreamingProductWords.Any(w => productName.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static bool NamesAFloorAppliance(string? name) =>
        !string.IsNullOrEmpty(name) && FloorApplianceWords.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));
}
