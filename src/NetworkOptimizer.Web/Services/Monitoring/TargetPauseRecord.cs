using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>The targets a discovery commit added, paused, and resumed, for the caller's log and audit.</summary>
public sealed class UpstreamCommitChanges
{
    public List<MonitoringTarget> Added { get; } = new();
    public List<MonitoringTarget> Paused { get; } = new();
    public List<MonitoringTarget> Resumed { get; } = new();
}

/// <summary>
/// The pause record kept on each monitoring target (<see cref="MonitoringTarget.PauseOrigin"/>): who
/// paused it and why. Every path that pauses or resumes a target writes it, so automatic runs can
/// tell their own pauses from a person's, and Latency Targets can show which is which.
/// </summary>
public static class TargetPauseRecord
{
    /// <summary>What an automatic pause is recorded as having been paused by.</summary>
    public const string SystemActor = Auditing.AuditEventBuilder.SystemActorName;

    public static string UnansweredReason(int runs) => $"no answer in {runs} discovery runs";
    public static string OffPathReason(int runs) => $"off your path in {runs} discovery runs";
    public static string CustomerPremisesReason(int runs) => $"CPE in {runs} discovery runs";
    public const string NetworkLeftPathReason = "its network left your path";
    public const string IspChangeReason = "your ISP changed";
    public const string UncheckedInReviewReason = "unchecked in Upstream Path Discovery";

    /// <summary>
    /// Records the pause origin of every target a commit paused or resumed, from the change tracker
    /// before it saves, and returns what changed. A pause a path already recorded (an off-path ASN,
    /// an ISP-change reset) keeps its origin; any other pause in an operator's commit is theirs. An
    /// automatic commit records no origin for a pause it has no reason for, so nothing undoes it.
    /// </summary>
    public static UpstreamCommitChanges StampCommit(NetworkOptimizerDbContext db, bool automatic, string pausedBy, DateTime nowUtc)
    {
        var changes = new UpstreamCommitChanges();
        foreach (var entry in db.ChangeTracker.Entries<MonitoringTarget>().ToList())
        {
            var row = entry.Entity;
            if (entry.State == EntityState.Added)
            {
                if (row.Enabled) changes.Added.Add(row);
                else if (!automatic && row.PauseOrigin == null)
                    row.MarkPaused(TargetPauseOrigin.User, pausedBy, UncheckedInReviewReason, nowUtc);
                continue;
            }
            if (entry.State != EntityState.Modified) continue;

            var wasEnabled = entry.Property(t => t.Enabled).OriginalValue;
            var originBefore = entry.Property(t => t.PauseOrigin).OriginalValue;
            if (wasEnabled && !row.Enabled)
            {
                if (row.PauseOrigin == originBefore && !automatic)
                    row.MarkPaused(TargetPauseOrigin.User, pausedBy, UncheckedInReviewReason, nowUtc);
                changes.Paused.Add(row);
            }
            else if (!wasEnabled && row.Enabled)
            {
                row.MarkResumed(byUser: !automatic);
                changes.Resumed.Add(row);
            }
            else if (row.Enabled && row.PauseOrigin != null && row.PauseOrigin != originBefore)
            {
                // Paused and put back in the same commit (an ISP-change reset, then the fresh upsert).
                // An origin from before this commit is left alone: on a live row it is an admin's hold.
                row.MarkResumed(byUser: false);
            }
        }
        return changes;
    }

    /// <summary>
    /// The Latency Targets tooltip for a paused target, or null when nothing is recorded (a pause
    /// that predates the record). Times are in the viewer's zone via <paramref name="formatTime"/>.
    /// </summary>
    public static string? Describe(MonitoringTarget target, Func<DateTime, string> formatTime)
    {
        if (target.Enabled || target.PauseOrigin == null) return null;
        var by = string.IsNullOrEmpty(target.PausedBy) ? SystemActor : target.PausedBy;
        var why = string.IsNullOrEmpty(target.PauseReason) ? "" : $": {target.PauseReason}";
        var when = target.PausedAt is { } at ? $" ({formatTime(at)})" : "";
        return $"Paused by {by}{why}{when}";
    }
}
