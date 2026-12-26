using NetworkOptimizer.WiFi.Models;

namespace NetworkOptimizer.WiFi.Providers;

/// <summary>
/// Fills the start of an hourly client history with daily points, for a console that no longer holds the
/// hours of its oldest days (Network 10's stat/report). Network 11 needs none: past its hourly range it
/// answers the whole span in 8 hour points.
/// </summary>
public static class DailyHistoryFill
{
    // A day is one point, so a shorter gap has nothing to draw.
    private static readonly TimeSpan MinGap = TimeSpan.FromDays(1);

    /// <summary>Where the daily points stop: at the first hour, or null when the hours reach the start.</summary>
    public static DateTimeOffset? End(IReadOnlyCollection<ClientWiFiMetrics> hours, DateTimeOffset start, DateTimeOffset end)
    {
        var first = hours.Count > 0 ? hours.Min(h => h.Timestamp) : end;
        return first - start > MinGap ? first : null;
    }

    /// <summary>The days before <paramref name="fillEnd"/>, marked as daily, then the hours.</summary>
    public static List<ClientWiFiMetrics> Prepend(
        List<ClientWiFiMetrics> hours, IEnumerable<ClientWiFiMetrics> days, DateTimeOffset fillEnd)
    {
        var filled = days.Where(d => d.Timestamp < fillEnd).OrderBy(d => d.Timestamp).ToList();
        foreach (var day in filled) day.IsDailyFill = true;
        filled.AddRange(hours);
        return filled;
    }
}
