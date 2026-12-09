using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Helpers;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>
/// Firmware changes known to measure a mesh backhaul's signal on another basis. Across one, the reading steps with no
/// change in radiated power, so Mesh Signal Drop compares only after it. Any other upgrade keeps the comparison: a
/// step across it is a real drop to raise.
/// </summary>
[VendorSpecific("UniFi", "AP firmware 8.9.x reports an MLO mesh peer's signal from wideband data, 8.8.x from 20 MHz frames.")]
public static class MeshSignalBasis
{
    /// <summary>
    /// The first version on the new basis. 8.9.x reads an MLO mesh peer from its wideband data PPDUs, about 9 dB
    /// below 8.8.x's 20 MHz frames on a 160 MHz link (10*log10(160/20)). Non-MLO links did not change.
    /// </summary>
    public const string MloWidebandFrom = "8.9.0";

    /// <summary>A recorded boundary as the finding names it: "8.9" for <see cref="MloWidebandFrom"/>.</summary>
    public static string Label(string basis) => basis == MloWidebandFrom ? "8.9" : basis;

    /// <summary>Whether firmware this version reads MLO mesh signal across the link's whole width; false when unknown.</summary>
    public static bool ReadsWideband(string? version) =>
        !string.IsNullOrWhiteSpace(version) && !FirmwareVersionFormat.IsNewer(MloWidebandFrom, version);

    /// <summary>
    /// The boundary a firmware change on an MLO mesh backhaul's end crossed, either way; null when it crossed none,
    /// or when either version is unknown (an unknown change is no known basis change).
    /// </summary>
    public static string? Crossed(string? previous, string? current, bool mlo)
    {
        if (!mlo || string.IsNullOrWhiteSpace(previous) || string.IsNullOrWhiteSpace(current)) return null;
        // IsNewer(x, y): x is a later version than y. "Before" means the boundary is newer than the version.
        var wasBefore = FirmwareVersionFormat.IsNewer(MloWidebandFrom, previous);
        var isBefore = FirmwareVersionFormat.IsNewer(MloWidebandFrom, current);
        return wasBefore != isBefore ? MloWidebandFrom : null;
    }
}
