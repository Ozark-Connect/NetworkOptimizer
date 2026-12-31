namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>
/// The span a LAN Health page shows, in whole hours as its rows are stored: the last <paramref name="Hours"/> hours, or
/// the hours up to <paramref name="End"/> (UTC, on the hour) for one that ended before now.
/// </summary>
public readonly record struct LanHealthWindow(int Hours, DateTime? End = null)
{
    /// <summary>The longest span one report reads, however it was picked: each hour is a row per link.</summary>
    public const int MaxHours = 24 * 30;

    /// <summary>Whether the window ended before the current hour.</summary>
    public bool IsPast => End != null;

    /// <summary>The window's end, exclusive: a live one runs through the hour in progress.</summary>
    public DateTime EndAt(DateTime now) => End ?? Floor(now).AddHours(1);

    /// <summary>The window's first hour.</summary>
    public DateTime StartAt(DateTime now) => EndAt(now).AddHours(-Hours);

    /// <summary>The Timeline's column width: the narrowest that keeps the chart to about 60 columns. Never under an hour, the finest errors are stored.</summary>
    public TimeSpan Bucket => TimeSpan.FromHours(Hours switch { <= 60 => 1, <= 180 => 3, <= 360 => 6, _ => 12 });

    /// <summary>Half a window back or forward, as the other Monitoring tabs step; never before <paramref name="earliest"/> or past now.</summary>
    public LanHealthWindow Shift(bool back, DateTime now, DateTime earliest)
    {
        var step = Math.Max(1, Hours / 2);
        var end = EndAt(now).AddHours(back ? -step : step);
        var first = Floor(earliest).AddHours(Hours);
        return At(Hours, end < first ? first : end, now);
    }

    /// <summary>
    /// The window from one instant to another, widened to whole hours and held between <paramref name="earliest"/> and now.
    /// Longer than <see cref="MaxHours"/> keeps its end. Null when the end is not after the start.
    /// </summary>
    public static LanHealthWindow? Between(DateTime from, DateTime to, DateTime now, DateTime earliest)
    {
        if (to <= from) return null;
        var start = Floor(from < earliest ? earliest : from);
        var limit = Floor(now).AddHours(1);
        var end = Floor(to.AddHours(1).AddTicks(-1));
        if (end > limit) end = limit;
        if (end <= start) end = start.AddHours(1);
        if (end > limit) (start, end) = (limit.AddHours(-1), limit);
        return At(Math.Min((int)(end - start).TotalHours, MaxHours), end, now);
    }

    /// <summary>The window held to the stored hours, for one that came from outside.</summary>
    public LanHealthWindow Bounded(DateTime now)
    {
        var hours = Math.Clamp(Hours, 1, MaxHours);
        if (End is not DateTime end) return new(hours);
        var first = Floor(now - LanHealthEngine.Retention).AddHours(hours);
        return At(hours, Floor(end) < first ? first : Floor(end), now);
    }

    // An end past the hour in progress is a live window, so it keeps moving with the clock.
    private static LanHealthWindow At(int hours, DateTime end, DateTime now) => new(hours, end > Floor(now) ? null : end);

    private static DateTime Floor(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc);
}
