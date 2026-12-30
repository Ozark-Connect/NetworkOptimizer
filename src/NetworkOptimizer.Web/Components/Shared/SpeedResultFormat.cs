using Microsoft.AspNetCore.Components;
using NetworkOptimizer.Core.Helpers;

namespace NetworkOptimizer.Web.Components.Shared;

/// <summary>The figures in speed test results and client link rates.</summary>
public static class SpeedResultFormat
{
    /// <summary>
    /// Formats a speed value, showing a dash for a missing direction (a
    /// one-directional test leaves the other direction at zero) rather than "0".
    /// </summary>
    public static string Speed(double mbps, string format) =>
        mbps > 0 ? mbps.ToString(format) : "-";

    /// <summary>The compact form of <see cref="Speed"/>: whole Mbps from 10, one decimal below.</summary>
    public static string SpeedCompact(double mbps) =>
        mbps > 0 ? DisplayFormatters.FormatMbpsCompact(mbps) : "-";

    /// <summary>An AP link rate in Mbps with its unit, in the direction's color.</summary>
    public static MarkupString Rate(long? rateKbps, string colorClass)
    {
        // The dash sits in the value's own box, so it lands where the figure would.
        if (!rateKbps.HasValue || rateKbps == 0)
            return new MarkupString($"<span class=\"{colorClass} rate-empty\">-</span>");
        return new MarkupString($"<span class=\"{colorClass}\">{rateKbps.Value / 1000.0:F0}</span> Mbps");
    }

    /// <summary>The figure of <see cref="Rate"/> alone, for a column too narrow for the unit.</summary>
    public static MarkupString RateShort(long? rateKbps, string colorClass) =>
        !rateKbps.HasValue || rateKbps == 0
            ? new MarkupString("-")
            : new MarkupString($"<span class=\"{colorClass}\">{rateKbps.Value / 1000.0:F0}</span>");
}
