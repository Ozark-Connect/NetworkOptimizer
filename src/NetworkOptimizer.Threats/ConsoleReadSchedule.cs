using System.Collections.Concurrent;

namespace NetworkOptimizer.Threats;

/// <summary>
/// When threat collection reads each site's console (traffic flows, IPS events, backfill). The collection
/// loop wakes every <see cref="LocalInterval"/> for the work that does not touch the console (WAF events and
/// status, gateway-agent drops); console reads wait for the Background Collection Interval.
/// </summary>
internal sealed class ConsoleReadSchedule
{
    /// <summary>The collection loop's own cadence, for work that never calls the console.</summary>
    public static readonly TimeSpan LocalInterval = TimeSpan.FromMinutes(1);

    /// <summary>The Background Collection Interval when none is saved; matches the Settings select's default.</summary>
    public const int DefaultIntervalMinutes = 5;

    // A loop tick lands a little after a whole minute (it waits a minute after the cycle ends): without
    // the slack a 5-minute interval reads every 6 minutes.
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastRead = new();

    /// <summary>The saved Background Collection Interval in minutes, or the default when unsaved or invalid.</summary>
    public static int IntervalMinutes(string? saved) =>
        int.TryParse(saved, out var minutes) && minutes >= 1 ? minutes : DefaultIntervalMinutes;

    /// <summary>True when the site's console has not been read within <paramref name="interval"/>.</summary>
    public bool IsDue(string site, DateTimeOffset now, TimeSpan interval) =>
        !_lastRead.TryGetValue(site, out var last) || now - last >= interval - Slack;

    /// <summary>Records a console read for the site at <paramref name="now"/>.</summary>
    public void MarkRead(string site, DateTimeOffset now) => _lastRead[site] = now;
}
