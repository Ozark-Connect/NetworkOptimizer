using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services.ChangeControl.SiteHealth;

/// <summary>
/// Whether a site's current trouble is new for that site: offline or unhealthy now, after a clean day. A site
/// that drops every few hours, or was never online, has no clean day, so its trouble is never new.
/// </summary>
public static class NewTrouble
{
    /// <summary>
    /// Shorter outages are ignored, as trouble and as a break in the clean day. Deliberate: every restart of this
    /// server records a gap of about a minute on every site.
    /// </summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan CleanBefore = TimeSpan.FromHours(24);

    /// <summary>How far back callers read gaps and hours. Trouble older than this less the clean day is not new.</summary>
    public static readonly TimeSpan Lookback = TimeSpan.FromDays(7);

    /// <summary>When the current trouble started, or null when there is none or it is not new.</summary>
    /// <param name="siteCreatedAt">A site added inside the clean day has not had one: a planned site is offline from the start.</param>
    public static DateTime? Since(IEnumerable<ChangeDetectionGap> gaps, IEnumerable<SiteHealthHour> hours, DateTime siteCreatedAt, DateTime now)
    {
        var spans = gaps
            .Where(g => g.EndedAt == null || g.EndedAt - g.StartedAt >= Settle)
            .Select(g => (Start: g.StartedAt, End: g.EndedAt ?? now)).ToList();

        // The latest scored hour stands until the next one is scored, as the Sites card reads it.
        var scored = hours.Where(h => h.Health != null).OrderBy(h => h.HourStart).ToList();
        spans.AddRange(scored.Where(h => SiteHealthSeriesBuilder.Level(h.Health) == "down")
            .Select(h => (h.HourStart, ReferenceEquals(h, scored[^1]) ? now : h.HourStart.AddHours(1))));
        if (spans.Count == 0) return null;

        // Joined across a short recovery, so a site that flaps during an outage stays in one outage.
        var troubles = new List<(DateTime Start, DateTime End)>();
        foreach (var s in spans.OrderBy(s => s.Start))
        {
            if (troubles.Count > 0 && s.Start <= troubles[^1].End + Settle)
                troubles[^1] = (troubles[^1].Start, s.End > troubles[^1].End ? s.End : troubles[^1].End);
            else
                troubles.Add(s);
        }

        var (start, end) = troubles[^1];
        if (end < now || now - start < Settle) return null;
        var cleanFrom = start - CleanBefore;
        if (siteCreatedAt > cleanFrom || cleanFrom < now - Lookback) return null;
        return troubles.Count > 1 && troubles[^2].End > cleanFrom ? null : start;
    }
}
