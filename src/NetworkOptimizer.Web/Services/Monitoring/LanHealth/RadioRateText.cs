using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>
/// The words of a radio rate finding (Mesh Rate Drop, MLO Link Rate Drop, AP Rate Drop), built once so LAN Health and Wi-Fi Optimizer show the same finding the same way.
/// Times come through <see cref="FindingText"/>, on the viewer's clock.
/// </summary>
public static class RadioRateText
{
    /// <summary>A single-radio mesh backhaul below its normal rate. The title is "{class}: {link name}".</summary>
    public const string MeshClass = "Mesh Rate Drop";

    /// <summary>One MLO backhaul link below its normal rate while the other holds.</summary>
    public const string MloClass = "MLO Link Rate Drop";

    /// <summary>Clients alone confirm it: the backhaul is fine, or the AP is wired. A wired AP's title is "{class}: {AP name}".</summary>
    public const string ApClass = "AP Rate Drop";

    /// <summary>Every class one radio rate finding can take.</summary>
    public static readonly IReadOnlySet<string> Classes = new HashSet<string>(StringComparer.Ordinal) { MeshClass, MloClass, ApClass };

    /// <summary>The class names what confirmed it: the backhaul (one radio or one MLO link), else the AP's clients.</summary>
    public static string ClassFor(RadioRateFinding f, bool mlo) => !f.UplinkLow ? ApClass : mlo ? MloClass : MeshClass;

    /// <summary>What the radio's rate did, since when (or the span it lasted), and what changed before it started.</summary>
    public static string Body(RadioRateFinding f, FindingText text)
    {
        var band = f.Band.ToDisplayString();
        var past = f.ClearedAt != null;
        var parts = new List<string>();
        if (f.UplinkLow)
        {
            parts.Add($"The {(f.Band == RadioBand.Unknown ? "" : band + " ")}backhaul {(past ? "ran" : "runs")} at {Mbps(f.UplinkKbps)}, {Pct(f.UplinkShare)} of its normal {Mbps(f.UplinkNormalKbps)}.");
            if (f.UplinkPartnersAtNormal is { Count: > 0 } held)
                parts.Add($"The {string.Join(" and ", held.Select(b => b.ToDisplayString()))} {(held.Count == 1 ? "link" : "links")} {(past ? (held.Count == 1 ? "was" : "were") : (held.Count == 1 ? "is" : "are"))} at {(held.Count == 1 ? "its" : "their")} normal.");
        }
        if (f.Clients.Count > 0)
        {
            var share = f.Clients.OrderBy(c => c.Share).ElementAt(f.Clients.Count / 2).Share;
            parts.Add(f.Clients.Count == 1
                ? $"A client on {band} {(past ? "got" : "gets")} {Pct(share)} of the rate it gets at the same signal on other access points."
                : $"{f.Clients.Count} clients on {band} {(past ? "got" : "get")} {Pct(share)} of the rate they get at the same signal on other access points.");
        }
        parts.Add(f.ClearedAt is DateTime end
            ? $"Back to normal: {text.Time(f.Start)} - {text.Time(end)} ({TimeFormatHelper.FormatDuration(end - f.Start)})."
            : $"Since {text.Time(f.Start)}.");
        if (f.FirmwareBefore is { } fw && FirmwareVersionFormat.ShortOrNull(fw.From) is { } from && FirmwareVersionFormat.ShortOrNull(fw.To) is { } to)
            parts.Add($"Started after the firmware upgrade from {from} to {to} on {text.Time(fw.At)}.");
        if (f.WidthBefore is int wb && f.WidthDuring is int wd && wb != wd)
            parts.Add($"The channel width changed from {wb} MHz to {wd} MHz.");
        if (f.ChannelBefore is int cb && f.ChannelDuring is int cd && cb != cd)
            parts.Add($"The channel changed from {cb} to {cd}.");
        return string.Join(" ", parts);
    }

    private static string Mbps(long? kbps) => kbps is long k ? DisplayFormatters.FormatLinkSpeed((int)(k / 1000)) : "an unknown rate";

    private static string Pct(double? share) => share is double s ? $"{s * 100:0}%" : "an unknown share";
}
