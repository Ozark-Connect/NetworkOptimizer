using System.Text.Json;
using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services.ChangeControl;

/// <summary>Finds the stored Security Audit that shows what a change, plan, or snapshot did, for links to it. One site, one use.</summary>
public sealed class StoredAuditFinder(IAuditRepository audits)
{
    /// <summary>
    /// An audit that finished sooner than this after a change can have read the config from before it, or before UniFi
    /// settled. The audits Change Control runs start this long after a change.
    /// </summary>
    internal static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Audits searched for a finding. Never the whole history: the same finding can return weeks later from another
    /// change, and the link would then open an audit that has nothing to do with this one.
    /// </summary>
    internal const int SearchLimit = 5;

    private List<StoredAudit>? _stored;
    private readonly Dictionary<int, List<AuditIssue>> _findings = [];

    /// <summary>Runs a lookup against a site's stored audits.</summary>
    public static async Task<T> UseAsync<T>(IServiceScopeFactory scopes, string siteSlug, Func<StoredAuditFinder, Task<T>> work)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(siteSlug);
        return await work(new StoredAuditFinder(scope.ServiceProvider.GetRequiredService<IAuditRepository>()));
    }

    /// <summary>The Security Audit page on one audit, at a finding when given.</summary>
    public static string Url(int auditId, string? findingId = null) =>
        findingId == null ? $"/audit?audit={auditId}" : $"/audit?audit={auditId}&finding={findingId}";

    /// <summary>
    /// The audit that shows an impact line: for a new issue the first after the change that has it, for a fixed one the
    /// last before it. Null when none does.
    /// </summary>
    public async Task<string?> LinkAsync(ImpactLine line, DateTime changedAt, CancellationToken ct = default)
    {
        var stored = await StoredAsync(ct);
        var near = line.Kind == "Regression"
            ? stored.Where(a => a.AuditDate > changedAt).OrderBy(a => a.AuditDate)
            : stored.Where(a => a.AuditDate <= changedAt).OrderByDescending(a => a.AuditDate);
        foreach (var audit in near.Take(SearchLimit))
            if ((await FindingsAsync(audit.Id, ct)).FirstOrDefault(i => Matches(i, line.Key)) is { } issue)
                return Url(audit.Id, AuditService.GetFindingId(issue));
        return null;
    }

    /// <summary>The first audit that read the config a plan's apply left, or null while none has.</summary>
    public async Task<StoredAudit?> FirstAfterAsync(DateTime appliedAt, CancellationToken ct = default) =>
        (await StoredAsync(ct)).Where(a => a.AuditDate >= appliedAt + SettleTime).MinBy(a => a.AuditDate);

    /// <summary>
    /// The audit closest to a time that ran on the config in place then: after the change before it, and before the
    /// change after it. Null when no audit ran between the two.
    /// </summary>
    /// <param name="at">When the snapshot was taken, or now for the live config.</param>
    /// <param name="snapshotId">The snapshot, whose own changes are known by ID; null for the live config.</param>
    /// <param name="changes">Every config change on the site.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<StoredAudit?> OnConfigAsync(DateTime at, int? snapshotId, IReadOnlyList<ConfigChangeTime> changes, CancellationToken ct = default)
    {
        DateTime? from = null, to = null;
        foreach (var change in changes)
        {
            // A change is recorded at the time UniFi gives it, which can fall on the wrong side of the snapshot that first holds it.
            var held = snapshotId != null && change.SnapshotId == snapshotId
                || (snapshotId == null || change.PreviousSnapshotId != snapshotId) && change.OccurredAt <= at;
            if (held) from = from == null || change.OccurredAt > from ? change.OccurredAt : from;
            else to = to == null || change.OccurredAt < to ? change.OccurredAt : to;
        }
        return (await StoredAsync(ct))
            .Where(a => (from == null || a.AuditDate >= from + SettleTime) && (to == null || a.AuditDate < to))
            .MinBy(a => (a.AuditDate - at).Duration());
    }

    /// <summary>
    /// Whether a stored finding is the one an impact line names. A wireless client's finding names its Access Point, so
    /// it is matched by the client's MAC: a roam between the change and the audit would lose it otherwise.
    /// </summary>
    internal static bool Matches(AuditIssue issue, string key) =>
        ImpactAnalyzer.IssueKey(issue) == key
        || issue.DeviceMac == null && !string.IsNullOrEmpty(issue.ClientMac)
            && key.StartsWith($"{issue.Title}|", StringComparison.Ordinal)
            && key.EndsWith($"|{issue.Port}|{issue.CurrentNetwork}|{issue.ClientMac}", StringComparison.Ordinal);

    private async Task<List<StoredAudit>> StoredAsync(CancellationToken ct) => _stored ??= await audits.GetStoredAuditsAsync(ct);

    private async Task<List<AuditIssue>> FindingsAsync(int auditId, CancellationToken ct)
    {
        if (_findings.TryGetValue(auditId, out var known)) return known;
        var json = await audits.GetAuditFindingsAsync(auditId, ct);
        return _findings[auditId] = string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<AuditIssue>>(json) ?? [];
    }
}
