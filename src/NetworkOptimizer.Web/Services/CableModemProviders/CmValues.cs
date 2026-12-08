using System.Globalization;
using System.Text.RegularExpressions;

namespace NetworkOptimizer.Web.Services.CableModemProviders;

/// <summary>
/// Number parsing shared by the cable modem providers. Modem status pages and APIs write values as
/// text with a unit ("3.1 dBmV", "5120 Ksym/sec", "567000000 Hz"); these strip the unit and read
/// the number with the invariant culture.
/// </summary>
internal static partial class CmValues
{
    // Order matters: a longer unit is cut before a shorter one it contains ("dBmV" before "dB",
    // "MHz" before "Hz").
    private static readonly string[] Units = ["Ksym/sec", "Msym/sec", "dBmV", "dB", "MHz", "GHz", "Hz"];

    /// <summary>The text before the first known unit, trimmed; "" for blank input.</summary>
    internal static string StripUnits(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        var cleaned = text.Trim();
        foreach (var unit in Units)
        {
            var index = cleaned.IndexOf(unit, StringComparison.OrdinalIgnoreCase);
            if (index >= 0)
            {
                cleaned = cleaned[..index];
                break;
            }
        }

        return cleaned.Trim();
    }

    /// <summary>An integer with its unit stripped; 0 when unreadable.</summary>
    internal static int ParseInt(string? text) =>
        int.TryParse(StripUnits(text), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    /// <summary>A long with its unit stripped; 0 when unreadable.</summary>
    internal static long ParseLong(string? text) =>
        long.TryParse(StripUnits(text), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    /// <summary>A decimal with its unit stripped; null when unreadable ("-inf", "---").</summary>
    internal static double? ParseDouble(string? text) =>
        double.TryParse(StripUnits(text), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>
    /// A channel frequency in Hz. A unit suffix is honored ("567 MHz", "0.567 GHz", "567000000 Hz");
    /// a bare value above 100,000 is already Hz, anything smaller is MHz ("567.0"). 0 when unreadable
    /// or not positive, which the UI shows as blank.
    /// </summary>
    internal static long ParseFrequencyHz(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        // Some firmware pads values to a fixed width (" 623.6").
        text = text.Trim();
        var match = LeadingNumberRx().Match(text);
        if (!match.Success || !double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            return 0;
        var unit = text[(match.Index + match.Length)..].Trim().ToLowerInvariant();
        var hz = unit switch
        {
            var u when u.StartsWith("ghz", StringComparison.Ordinal) => value * 1e9,
            var u when u.StartsWith("mhz", StringComparison.Ordinal) => value * 1e6,
            var u when u.StartsWith("khz", StringComparison.Ordinal) => value * 1e3,
            var u when u.StartsWith("hz", StringComparison.Ordinal) => value,
            _ => value > 100_000 ? value : value * 1e6,
        };
        return hz > 0 && double.IsFinite(hz) ? (long)Math.Round(hz) : 0;
    }

    [GeneratedRegex(@"^[-+]?\d+(\.\d+)?")]
    private static partial Regex LeadingNumberRx();

    /// <summary>
    /// A QAM order in the shared spelling: "QAM256" stays, and "256QAM", "256 QAM", "256-QAM" and
    /// "qam_256" become "QAM256". Anything else is uppercased with separators removed.
    /// </summary>
    internal static string FormatModulation(string? raw)
    {
        var value = (raw ?? "").Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal)
            .Replace("_", "", StringComparison.Ordinal).ToUpperInvariant();
        return value.EndsWith("QAM", StringComparison.Ordinal) && value.Length > 3 ? "QAM" + value[..^3] : value;
    }

    /// <summary>
    /// Uptime as modem status pages write it ("38 days 23h:34m:40s", "12 day(s) 19h:53m:41s",
    /// "0 days 00h:27m:21s", "05h:10m:03s"), in seconds; null for any other shape.
    /// </summary>
    internal static long? ParseUptimeSeconds(string? text)
    {
        var match = UptimeRx().Match(text?.Trim() ?? "");
        if (!match.Success)
            return null;

        var days = match.Groups[1].Success ? long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        return days * 86400
            + long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) * 3600
            + long.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) * 60
            + long.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"^(?:(\d+)\s*day(?:s|\(s\))?\s*)?(\d+)\s*h\s*:\s*(\d+)\s*m\s*:\s*(\d+)\s*s$", RegexOptions.IgnoreCase)]
    private static partial Regex UptimeRx();

    /// <summary>
    /// The number a value starts with ("1.1 dBmV" -> 1.1, "-3.5dB" -> -3.5); null when it does not
    /// start with one.
    /// </summary>
    internal static double? LeadingNumber(string? raw)
    {
        var value = raw?.Trim() ?? "";
        if (value.Length == 0)
            return null;

        var end = 0;
        while (end < value.Length && (char.IsAsciiDigit(value[end]) || value[end] is '-' or '+' or '.'))
            end++;

        return double.TryParse(value[..end], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }
}
