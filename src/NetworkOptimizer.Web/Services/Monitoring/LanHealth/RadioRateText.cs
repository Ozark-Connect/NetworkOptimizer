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

    /// <summary>Clients named one per line; more than this read as a count and their median.</summary>
    private const int MaxNamedClients = 3;

    /// <summary>
    /// What the radio's rate did, one point per line (the cards show a list): the span it lasted (an open finding's too,
    /// once its uplink holds near normal) or since when, the backhaul and its partner links, the clients, and what
    /// changed before it started.
    /// </summary>
    public static string Body(RadioRateFinding f, FindingText text, DateTime now)
    {
        var band = f.Band.ToDisplayString();
        var lines = new List<string>
        {
            f.DropEndedAt is DateTime end
                ? $"Degraded: {text.Time(f.Start)} - {text.Time(end)} ({TimeFormatHelper.FormatDuration(end - f.Start)})"
                : $"Degraded since {text.Time(f.Start)} ({TimeFormatHelper.FormatDuration(now - f.Start)})",
        };
        if (f.UplinkLow)
        {
            var mesh = f.Band == RadioBand.Unknown ? "Mesh" : band + " mesh";
            lines.Add($"{mesh}{(f.UplinkHold != null ? " low" : "")}: {Mbps(f.UplinkKbps)}, {Pct(f.UplinkShare)} of normal {Mbps(f.UplinkNormalKbps)}");
            if (f.UplinkHold is { } hold)
                lines.Add($"{mesh} now: {Mbps(hold.Kbps)}, {Pct(hold.Share)} of normal");
            foreach (var held in f.UplinkPartnersAtNormal ?? [])
                lines.Add($"{held.ToDisplayString()} mesh: normal");
        }
        var clients = f.Clients.OrderBy(c => c.Share).ToList();
        if (clients.Count > MaxNamedClients)
            lines.Add($"{band} clients ({clients.Count}): median {Pct(clients[clients.Count / 2].Share)} of usual rate at same signal");
        else
            lines.AddRange(clients.Select(c => $"{text.ClientName(c.ClientMac) ?? c.ClientMac} ({band}): {Pct(c.Share)} of usual rate at same signal"));
        if (f.FirmwareBefore is { } fw && FirmwareVersionFormat.ShortOrNull(fw.From) is { } from && FirmwareVersionFormat.ShortOrNull(fw.To) is { } to)
        {
            var gap = f.Start - fw.At;
            // The gap in its largest unit only: "6 days after", not "6 days, 1 hour after".
            var after = gap.TotalDays >= 1 ? TimeFormatHelper.Pluralize((int)gap.TotalDays, "day") + " after"
                : gap.TotalHours >= 1 ? TimeFormatHelper.Pluralize((int)gap.TotalHours, "hour") + " after" : "After";
            lines.Add($"{after} upgrade from {from} to {to} ({text.Time(fw.At)})");
        }
        if (f.WidthBefore is int wb && f.WidthDuring is int wd && wb != wd)
            lines.Add($"Width: {wb} to {wd} MHz");
        if (f.ChannelBefore is int cb && f.ChannelDuring is int cd && cb != cd)
            lines.Add($"Channel: {cb} to {cd}");
        return string.Join("\n", lines);
    }
    private static string Mbps(long? kbps) => kbps is long k ? DisplayFormatters.FormatLinkSpeed((int)(k / 1000)) : "an unknown rate";

    private static string Pct(double? share) => share is double s ? $"{s * 100:0}%" : "an unknown share";
}
