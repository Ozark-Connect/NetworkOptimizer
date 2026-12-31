using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Web.Services.Gates;
using NetworkOptimizer.Web.Services.Identity;

namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>A score and grade for the LAN Health tile, as the ISP Health tile shows its own.</summary>
public sealed record LanHealthTileScore(double? Score, bool Ready, int Findings);

/// <summary>
/// Monitoring - LAN Health for the site in context. Reads are open to any role; exclusions are
/// Site Admin and audited. The detectors change nothing, so they need no audit entries.
/// </summary>
[MutatingService(SiteScoped = true)]
public interface ILanHealthService
{
    /// <summary>The report over the last <paramref name="hours"/> hours, findings on the viewer's clock.</summary>
    [RequireRole(Roles.Viewer)]
    Task<LanHealthReport> GetReportAsync(int hours, TimeZoneInfo zone, DisplayFormat format, CancellationToken ct = default);

    /// <summary>The report over a window that may have ended before now, findings on the viewer's clock.</summary>
    [RequireRole(Roles.Viewer)]
    Task<LanHealthReport> GetWindowReportAsync(LanHealthWindow window, TimeZoneInfo zone, DisplayFormat format, CancellationToken ct = default);

    /// <summary>One link's evaluation over the window, or null when the link is not on the site.</summary>
    [RequireRole(Roles.Viewer)]
    Task<LinkHealth?> GetLinkAsync(string linkId, int hours, TimeZoneInfo zone, DisplayFormat format, CancellationToken ct = default);

    /// <summary>The tile's score: the latest roll-up, refreshed live while someone watches.</summary>
    [RequireRole(Roles.Viewer)]
    Task<LanHealthTileScore> GetTileAsync(CancellationToken ct = default);

    /// <summary>The link each switch or gateway port is on, keyed "{mac}:{port index}" as SFP Stats keys a module.</summary>
    [RequireRole(Roles.Viewer)]
    Task<Dictionary<string, string>> GetPortLinksAsync(CancellationToken ct = default);

    /// <summary>The ids of the site's mesh links, for pages that link to one; empty until the topology is known.</summary>
    [RequireRole(Roles.Viewer)]
    Task<HashSet<string>> GetMeshLinkIdsAsync(CancellationToken ct = default);

    /// <summary>A link's hourly scores over the last <paramref name="hours"/> hours, oldest first, ending on its live score.</summary>
    [RequireRole(Roles.Viewer)]
    Task<IReadOnlyList<(DateTime Hour, double Score)>> GetLinkScoreHistoryAsync(string linkId, int hours, double? liveScore, CancellationToken ct = default);

    /// <summary>A mesh link's link speed and signal over the window, per band and sending end; empty on any other link or with no data.</summary>
    [RequireRole(Roles.Viewer)]
    Task<IReadOnlyList<MeshBackhaulLine>> GetMeshBackhaulAsync(string linkId, LanHealthWindow window, CancellationToken ct = default);

    /// <summary>A device's mesh links over a window, its uplink first, for its Device Details charts; empty with no mesh link.</summary>
    [RequireRole(Roles.Viewer)]
    Task<IReadOnlyList<DeviceMeshHistory>> GetDeviceMeshAsync(string mac, DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>The site's exclusions.</summary>
    [RequireRole(Roles.Viewer)]
    Task<List<LanHealthExclusion>> GetExclusionsAsync(CancellationToken ct = default);

    /// <summary>Adds or changes an exclusion (lanh-44). A fabric link can only be muted.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.LanHealthExclusionSaved, Category = AuditCategories.Settings, TargetType = "lan_health_exclusion")]
    Task SaveExclusionAsync(string scope, string key, ExclusionLevel level, string? label, CancellationToken ct = default);

    /// <summary>
    /// Marks a link repaired now, for a Link Errors, Link Flapping, or Packet Loss finding with no alert to resolve: the finding reads
    /// Resolved after a clean day under its usual traffic, as after resolving its alert.
    /// </summary>
    [RequireRole(Roles.Operator)]
    [AuditAction(AuditActions.LanHealthRepairMarked, TargetType = "lan_health_link")]
    Task MarkRepairedAsync(string linkId, string linkName, CancellationToken ct = default);

    /// <summary>Removes an exclusion.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.LanHealthExclusionRemoved, Category = AuditCategories.Settings, TargetType = "lan_health_exclusion")]
    Task RemoveExclusionAsync(string scope, string key, CancellationToken ct = default);
}

/// <inheritdoc cref="ILanHealthService" />
public sealed class LanHealthService : ILanHealthService
{
    private static readonly HashSet<string> Scopes = ["profile", "port", "device", "access-all"];

    private readonly LanHealthRegistry _registry;
    private readonly SiteContextService _site;
    private readonly NetworkOptimizerDbContext _db;

    private readonly ICallerContext _caller;
    private readonly IAuditContext _audit;

    public LanHealthService(LanHealthRegistry registry, SiteContextService site, NetworkOptimizerDbContext db, ICallerContext caller, IAuditContext audit)
    {
        _caller = caller;
        _audit = audit;
        _registry = registry;
        _site = site;
        _db = db;
    }

    private LanHealthEngine Engine => _registry.GetFor(_site.Slug);

    /// <inheritdoc />
    public Task<LanHealthReport> GetReportAsync(int hours, TimeZoneInfo zone, DisplayFormat format, CancellationToken ct = default) =>
        Engine.GetReportAsync(Math.Clamp(hours, 1, LanHealthWindow.MaxHours), zone, format, ct);

    /// <inheritdoc />
    public Task<LanHealthReport> GetWindowReportAsync(LanHealthWindow window, TimeZoneInfo zone, DisplayFormat format, CancellationToken ct = default)
    {
        var w = window.Bounded(DateTime.UtcNow);
        return Engine.GetReportAsync(w.Hours, zone, format, ct, end: w.End);
    }

    /// <inheritdoc />
    public Task<Dictionary<string, string>> GetPortLinksAsync(CancellationToken ct = default) => Engine.GetPortLinksAsync(ct);

    /// <inheritdoc />
    public Task<HashSet<string>> GetMeshLinkIdsAsync(CancellationToken ct = default) => Engine.GetMeshLinkIdsAsync(ct);
    public async Task<IReadOnlyList<(DateTime Hour, double Score)>> GetLinkScoreHistoryAsync(string linkId, int hours, double? liveScore, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var hourNow = new DateTime(now.Ticks / TimeSpan.TicksPerHour * TimeSpan.TicksPerHour, DateTimeKind.Utc);
        var list = await Engine.GetLinkScoreHoursAsync(linkId, hourNow.AddHours(-hours), hourNow, ct);
        // The hour in progress is not stored yet: the live score stands for it, as the site's Score History does.
        if (liveScore is double s) list.Add((hourNow, s));
        return list;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<MeshBackhaulLine>> GetMeshBackhaulAsync(string linkId, LanHealthWindow window, CancellationToken ct = default)
    {
        var w = window.Bounded(DateTime.UtcNow);
        return Engine.GetMeshBackhaulAsync(linkId, w.Hours, ct, w.End);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DeviceMeshHistory>> GetDeviceMeshAsync(string mac, DateTime from, DateTime to, CancellationToken ct = default) =>
        Engine.GetDeviceMeshAsync(mac, from, to, ct);

    /// <inheritdoc />
    public Task<LinkHealth?> GetLinkAsync(string linkId, int hours, TimeZoneInfo zone, DisplayFormat format, CancellationToken ct = default) =>
        Engine.GetLinkAsync(linkId, Math.Clamp(hours, 1, 24 * 30), zone, format, ct);

    /// <inheritdoc />
    public async Task<LanHealthTileScore> GetTileAsync(CancellationToken ct = default)
    {
        var report = await Engine.GetReportAsync(48, TimeZoneInfo.Utc, DisplayFormat.Fallback, ct);
        return new LanHealthTileScore(report.Score, report.Ready, report.Findings.Count(f => f.Points > 0));
    }

    /// <inheritdoc />
    public Task<List<LanHealthExclusion>> GetExclusionsAsync(CancellationToken ct = default) =>
        _db.LanHealthExclusions.AsNoTracking().OrderBy(e => e.Scope).ThenBy(e => e.Label).ToListAsync(ct);

    /// <inheritdoc />
    public async Task SaveExclusionAsync(string scope, string key, ExclusionLevel level, string? label, CancellationToken ct = default)
    {
        if (!Scopes.Contains(scope)) throw new ArgumentException($"Unknown exclusion scope {scope}", nameof(scope));
        key = scope == "access-all" ? "" : key.Trim();
        // A fabric fault hits everyone behind it: fabric links can be muted, never excluded.
        if (scope == "port" && level == ExclusionLevel.ExcludeFromScore && !key.EndsWith("-access", StringComparison.Ordinal))
            level = ExclusionLevel.MuteAlerts;
        var row = await _db.LanHealthExclusions.FirstOrDefaultAsync(e => e.Scope == scope && e.Key == key, ct);
        if (row == null)
        {
            row = new LanHealthExclusion { Scope = scope, Key = key, CreatedAt = DateTime.UtcNow };
            _db.LanHealthExclusions.Add(row);
        }
        row.Level = (int)level;
        row.Label = label is { Length: > 200 } l ? l[..200] : label;
        await _db.SaveChangesAsync(ct);
        await Engine.InvalidateAsync(ct);
    }

    /// <inheritdoc />
    public async Task MarkRepairedAsync(string linkId, string linkName, CancellationToken ct = default)
    {
        var key = LanHealthEngine.RepairKeyPrefix + linkId;
        if (key.Length > 100) throw new ArgumentException("Link id too long", nameof(linkId));
        var row = await _db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
        var marks = LanHealthEngine.ReadRepairMarks(row?.Value);
        // The latest few only: a repair older than the report window changes nothing, and the column is short.
        marks.Add(new LanHealthEngine.RepairMark(DateTime.UtcNow, _caller.Current?.ActorName is { Length: > 0 } n ? n : "unknown"));
        var value = System.Text.Json.JsonSerializer.Serialize(marks.TakeLast(5).ToList());
        if (row == null) _db.SystemSettings.Add(new SystemSetting { Key = key, Value = value, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        else { row.Value = value; row.UpdatedAt = DateTime.UtcNow; }
        await _db.SaveChangesAsync(ct);
        await Engine.InvalidateAsync(ct);
        _audit.SetTarget(linkId, linkName);
    }

    /// <inheritdoc />
    public async Task RemoveExclusionAsync(string scope, string key, CancellationToken ct = default)
    {
        var rows = await _db.LanHealthExclusions.Where(e => e.Scope == scope && e.Key == key).ToListAsync(ct);
        _db.LanHealthExclusions.RemoveRange(rows);
        await _db.SaveChangesAsync(ct);
        await Engine.InvalidateAsync(ct);
    }
}
