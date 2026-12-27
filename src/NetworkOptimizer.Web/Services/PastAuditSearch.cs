using System.Text.RegularExpressions;
using NetworkOptimizer.Core.Helpers;

namespace NetworkOptimizer.Web.Services;

/// <summary>Finds a past audit by its date and time, typed the way people write them.</summary>
public static partial class PastAuditSearch
{
    /// <summary>
    /// The ways to write this moment, joined for <see cref="Matches"/>: "dec 3 2026 2:05 pm", "3 december",
    /// "thursday", "12/3/2026", "2026-12-03". A slash date follows the viewer's own order.
    /// </summary>
    public static string Terms(DateTime local, DisplayFormat format)
    {
        var slash = format.Order == DateOrder.DayFirst ? "d/M/yyyy" : "M/d/yyyy";
        var slashPadded = format.Order == DateOrder.DayFirst ? "dd/MM/yyyy" : "MM/dd/yyyy";
        string[] forms =
        [
            format.DateTime, format.DayTime, format.LongDateTime, "dddd", "ddd MMM d", "dddd MMMM d",
            $"MMM d yyyy {format.Time}", $"MMMM d {format.Time}", $"d MMM yyyy {format.Time}", $"d MMMM yyyy {format.Time}",
            slash, slashPadded, "yyyy-MM-dd",
        ];
        return string.Join('|', forms.Select(f => " " + Normalize(local.ToString(f, DisplayFormat.Culture))));
    }

    /// <summary>Whether the text starts at a word in one of the ways to write the moment. Empty text matches all.</summary>
    public static bool Matches(string terms, string search)
    {
        var text = Normalize(search);
        return text.Length == 0 || terms.Contains(" " + text, StringComparison.Ordinal);
    }

    private static string Normalize(string text) => Separators().Replace(text, " ").Trim().ToLowerInvariant();

    [GeneratedRegex(@"[\s,|]+")]
    private static partial Regex Separators();
}
