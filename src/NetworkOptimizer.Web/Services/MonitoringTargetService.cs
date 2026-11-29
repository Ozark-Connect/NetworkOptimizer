using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Gates;
using NetworkOptimizer.Web.Services.Monitoring;

namespace NetworkOptimizer.Web.Services;

/// <inheritdoc />
public class MonitoringTargetService : IMonitoringTargetService
{
    private static readonly Regex HostnamePattern = new(@"^[a-zA-Z0-9][a-zA-Z0-9.\-]*$", RegexOptions.Compiled);
    private const int MaxFieldLength = 200;

    private readonly SiteDbContextFactory _siteDb;
    private readonly SiteContextService _siteContext;
    private readonly AsnResolutionService _asnResolution;
    private readonly Monitoring.PathMap.PathRouteRecorder _routes;
    private readonly IAuditContext _audit;
    private readonly ILogger<MonitoringTargetService> _logger;
    private readonly SiteVantageDnsResolver? _dnsResolver;
    private readonly Identity.ICallerContext? _caller;

    public MonitoringTargetService(
        SiteDbContextFactory siteDb,
        SiteContextService siteContext,
        AsnResolutionService asnResolution,
        Monitoring.PathMap.PathRouteRecorder routes,
        IAuditContext audit,
        ILogger<MonitoringTargetService> logger,
        SiteVantageDnsResolver? dnsResolver = null,
        Identity.ICallerContext? caller = null)
    {
        _caller = caller;
        _siteDb = siteDb;
        _siteContext = siteContext;
        _asnResolution = asnResolution;
        _routes = routes;
        _audit = audit;
        _logger = logger;
        _dnsResolver = dnsResolver;
    }

    private NetworkOptimizerDbContext CreateDb() => _siteDb.CreateForSite(_siteContext.Slug, _siteContext.IsDefault);

    /// <inheritdoc />
    public async Task<MonitoringTarget> AddAsync(NewMonitoringTarget spec, CancellationToken ct = default)
    {
        var name = (spec.Name ?? "").Trim();
        var address = (spec.Address ?? "").Trim();
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(address))
            throw new MonitoringTargetValidationException("Name and address are required.");
        if (name.Length > MaxFieldLength || address.Length > MaxFieldLength)
            throw new MonitoringTargetValidationException($"Name and address must be under {MaxFieldLength} characters.");
        if (!IPAddress.TryParse(address, out _) && !HostnamePattern.IsMatch(address))
            throw new MonitoringTargetValidationException("Address must be a valid IP or hostname.");

        var (asnNumber, asnName) = await ResolveAsnAsync(spec.TargetType, address);
        // Settled once, here, while the user is waiting anyway. A failure leaves it unresolved
        // rather than guessed - the sweep will try again, and readers fall back meanwhile.
        var resolver = _dnsResolver;
        var slug = _siteContext.Slug;
        var (isLocal, resolvedIp) = await Monitoring.LocalTargetResolver.ResolveAsync(address, _logger, ct,
            resolver == null ? null : (host, token) => resolver.ResolveAddressesAsync(slug, host, token));
        if (isLocal != null)
            _logger.LogInformation("Local check: {Name} ({Address}) resolved to {Ip} - {Verdict}",
                name, address, resolvedIp, isLocal.Value ? "on this network" : "reached over a WAN");

        // Manual Transit/Access ISP adds are user-provided upstream hops the tracer didn't
        // find. Tag them UserProvided so upstream change-detection treats them as curated
        // (never flags them as "removed", never re-suggests them as "added") while ISP
        // Health still grades them by TargetType. Generic customs stay unmethoded (null).
        var discoveryMethod = spec.TargetType is MonitoringTargetType.Transit or MonitoringTargetType.AccessIsp
            ? (DiscoveryMethod?)DiscoveryMethod.UserProvided
            : null;

        var entity = new MonitoringTarget
        {
            TargetId = $"custom-{Guid.NewGuid():N}"[..24],
            Name = name,
            Address = address,
            TargetType = spec.TargetType,
            ProbeMode = spec.ProbeMode,
            Port = spec.ProbeMode == ProbeMode.Tcp ? spec.Port : null,
            PollIntervalSeconds = spec.PollIntervalSeconds,
            PingCount = 5,
            Enabled = true,
            AutoDiscovered = false,
            DiscoveryMethod = discoveryMethod,
            VantagePoint = "server",
            CreatedAt = DateTime.UtcNow,
            AsnNumber = asnNumber,
            AsnName = asnName,
            IsLocal = isLocal
        };

        // Same stamping the reassign path uses, so a target carries both keys from its first poll:
        // the context that routes the probe and the WAN the readings are filed under. Added against
        // no context, it is unpinned and says so.
        string? contextWanInterface = null;
        if (spec.WanContextId is int newContextId)
        {
            await using var contextDb = CreateDb();
            var context = await contextDb.WanContexts.FindAsync(new object?[] { newContextId }, ct);
            if (context == null)
                throw new MonitoringTargetValidationException("That WAN context no longer exists.");
            contextWanInterface = context.WanInterface;
        }
        Monitoring.WanContextTargetStamping.ApplyAssignment(entity, spec.WanContextId, contextWanInterface);

        await using (var db = CreateDb())
        {
            db.MonitoringTargets.Add(entity);
            await db.SaveChangesAsync(ct);
        }

        _audit.SetTarget(entity.TargetId, entity.Name);
        _audit.SetDetails(new
        {
            address = entity.Address,
            targetType = entity.TargetType.ToString(),
            probeMode = entity.ProbeMode.ToString(),
            entity.Port,
            entity.PollIntervalSeconds,
            entity.AsnNumber,
            entity.WanContextId
        });

        // Trace-on-save: an Internet/Custom target only absolves the ISP/transit hops it crosses
        // once it has trace ancestry. Kick off an immediate trace so it can act as a witness now,
        // instead of waiting for the next upstream discovery cycle. The slug is read here, in the
        // request's site context, so the fire-and-forget never races a scoped context.
        if (spec.TargetType is MonitoringTargetType.InternetService or MonitoringTargetType.Custom)
            _ = TraceOnSaveForAncestryAsync(entity.Id, _siteContext.Slug);

        return entity;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(int id, CancellationToken ct = default)
    {
        await using var db = CreateDb();
        var row = await db.MonitoringTargets.FindAsync(new object?[] { id }, ct);
        if (row == null)
        {
            _audit.SuppressNoChange();
            return false;
        }

        _audit.SetTarget(row.TargetId, row.Name);

        // A target that was probed has points filed under its TargetId, and this row is the only
        // thing that maps that id to a name, an address and a device. Destroying it leaves the
        // series unlabelled and unfindable, so it is hidden instead. Never probed means nothing to
        // orphan, and a mistyped address should not be undeletable.
        if (row.LastVerified != null)
        {
            _audit.SetDetails(new { hidden = true, address = row.Address, targetType = row.TargetType.ToString() });
            row.HiddenAt = DateTime.UtcNow;
            row.Enabled = false;
        }
        else
        {
            _audit.SetDetails(new { deleted = true, address = row.Address, targetType = row.TargetType.ToString() });
            db.MonitoringTargets.Remove(row);
        }

        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <inheritdoc />
    public Task<bool> SetHiddenAsync(int id, bool hidden, CancellationToken ct = default) =>
        UpdateAsync(id, ct, row =>
        {
            if (row.IsHidden == hidden) return null;
            row.HiddenAt = hidden ? DateTime.UtcNow : null;
            // Probing follows the listing, in both directions: removing a target stopped it, so
            // putting it back starts it again rather than leaving a restored row silently paused.
            // A retired one stays dark regardless - the probe paths gate on RetiredAt. Recorded as the
            // user's, so no counter resumes a removed row or reads a stale origin off a restored one.
            if (hidden) row.MarkPaused(TargetPauseOrigin.User, CallerName(_caller), null, DateTime.UtcNow);
            else row.MarkResumed(byUser: true);
            return new { field = "HiddenAt", hidden };
        });

    /// <inheritdoc />
    public Task<bool> SetNameAsync(int id, string name, CancellationToken ct = default)
    {
        // Validated the way AddAsync validates it, so a rename cannot put a name on a target that
        // adding one would have refused.
        var trimmed = (name ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new MonitoringTargetValidationException("Name is required.");
        if (trimmed.Length > MaxFieldLength)
            throw new MonitoringTargetValidationException($"Name must be under {MaxFieldLength} characters.");

        return UpdateAsync(id, ct, row =>
        {
            if (MonitoringTargetNaming.IsConsoleNamed(row))
                throw new MonitoringTargetValidationException("This target takes its name from the UniFi Console. Rename the device there.");
            if (row.Name == trimmed) return null;
            var before = row.Name;
            row.Name = trimmed;
            return new { field = "Name", from = before, to = trimmed };
        });
    }

    /// <inheritdoc />
    public Task<bool> SetEnabledAsync(int id, bool enabled, CancellationToken ct = default) =>
        UpdateAsync(id, ct, row =>
        {
            if (row.Enabled == enabled) return null;
            var before = row.Enabled;
            var overridden = row.PauseOrigin;
            // A person's pause or resume, recorded on the row so automatic runs never undo it.
            if (enabled) row.MarkResumed(byUser: true);
            else row.MarkPaused(TargetPauseOrigin.User, CallerName(_caller), reason: null, DateTime.UtcNow);
            return new { field = "Enabled", from = before, to = enabled, resumedOver = enabled ? overridden?.ToString() : null };
        });

    /// <inheritdoc />
    public async Task<bool> SetEnabledOnAllWansAsync(int id, bool enabled, CancellationToken ct = default)
    {
        await using var db = CreateDb();
        var row = await db.MonitoringTargets.FindAsync(new object?[] { id }, ct);
        if (row == null)
        {
            _audit.SuppressNoChange();
            return false;
        }

        var sameHost = PathEndTwins.IsPathEnd(row)
            ? await db.MonitoringTargets.Where(t => t.Address == row.Address).ToListAsync(ct)
            : new List<MonitoringTarget>();
        var rows = SetEnabledOnAllWans(row, sameHost, enabled, CallerName(_caller), DateTime.UtcNow);
        if (rows.Count == 0)
        {
            _audit.SuppressNoChange();
            return true;
        }
        await db.SaveChangesAsync(ct);
        _audit.SetTarget(row.TargetId, row.Name);
        _audit.SetDetails(new { field = "Enabled", to = enabled, allWans = true, wans = rows.Select(r => r.WanInterface).ToList() });
        return true;
    }

    /// <summary>
    /// Pauses or resumes the row and the same path-end host's rows on the other WANs, each recorded as
    /// the person's (so automatic runs never undo it). Returns the rows it changed.
    /// </summary>
    internal static List<MonitoringTarget> SetEnabledOnAllWans(MonitoringTarget row, IEnumerable<MonitoringTarget> sameHost,
        bool enabled, string by, DateTime nowUtc)
    {
        var rows = new[] { row }.Concat(PathEndTwins.Of(row, sameHost)).Where(r => r.Enabled != enabled).ToList();
        foreach (var r in rows)
        {
            if (enabled) r.MarkResumed(byUser: true);
            else r.MarkPaused(TargetPauseOrigin.User, by, reason: null, nowUtc);
        }
        return rows;
    }

    /// <summary>The person a pause is recorded against: the caller's name ("local" with auth off), else "a user".</summary>
    internal static string CallerName(Identity.ICallerContext? caller) =>
        caller?.Current is { IsSystem: false, ActorName: { Length: > 0 } name } ? name : "a user";

    /// <inheritdoc />
    public Task<bool> SetPollIntervalAsync(int id, int seconds, CancellationToken ct = default) =>
        UpdateAsync(id, ct, row =>
        {
            if (row.PollIntervalSeconds == seconds) return null;
            var before = row.PollIntervalSeconds;
            row.PollIntervalSeconds = seconds;
            return new { field = "PollIntervalSeconds", from = before, to = seconds };
        });

    /// <inheritdoc />
    public Task<bool> DismissLanFlakyHintAsync(int id, CancellationToken ct = default) =>
        UpdateAsync(id, ct, row =>
        {
            if (row.LanFlakyHintDismissedAt != null) return null;
            row.LanFlakyHintDismissedAt = DateTime.UtcNow;
            return new { field = "LanFlakyHintDismissedAt", dismissed = true };
        });

    /// <inheritdoc />
    public async Task<bool> SetWanContextAsync(int id, int? wanContextId, CancellationToken ct = default)
    {
        // The context's WAN rides along with the assignment: WanContextId routes the probes and
        // WanInterface says which WAN the data describes, and every per-WAN reader scopes on the
        // latter - an assignment that moved only the routing would keep grading the data under
        // the old WAN. Moving off a context makes it unpinned (see WanContextTargetStamping).
        string? contextWanInterface = null;
        if (wanContextId is int contextId)
        {
            await using var db = CreateDb();
            contextWanInterface = (await db.WanContexts.FindAsync(new object?[] { contextId }, ct))?.WanInterface;
        }
        return await UpdateAsync(id, ct, row =>
        {
            if (row.WanContextId == wanContextId) return null;
            var before = row.WanContextId;
            Monitoring.WanContextTargetStamping.ApplyAssignment(row, wanContextId, contextWanInterface);
            return new { field = "WanContextId", from = before, to = wanContextId };
        });
    }

    /// <summary>
    /// Applies a single-field edit and records what actually changed. A mutate that returns null
    /// made no change, so nothing is saved and the event is suppressed outright - re-selecting the
    /// interval a target already has is not a configuration change, and an Audit Log full of
    /// entries that changed nothing is the thing that makes the real ones hard to find.
    /// </summary>
    private async Task<bool> UpdateAsync(int id, CancellationToken ct, Func<MonitoringTarget, object?> mutate)
    {
        await using var db = CreateDb();
        var row = await db.MonitoringTargets.FindAsync(new object?[] { id }, ct);
        if (row == null)
        {
            _audit.SuppressNoChange();
            return false;
        }

        var change = mutate(row);
        if (change == null)
        {
            _audit.SuppressNoChange();
            return true;
        }

        await db.SaveChangesAsync(ct);
        _audit.SetTarget(row.TargetId, row.Name);
        _audit.SetDetails(change);
        return true;
    }

    private async Task<(int? AsnNumber, string? AsnName)> ResolveAsnAsync(MonitoringTargetType targetType, string address)
    {
        if (targetType is not (MonitoringTargetType.Transit or MonitoringTargetType.AccessIsp))
            return (null, null);

        var ip = address;
        if (!IPAddress.TryParse(address, out _))
        {
            try
            {
                var entries = await Dns.GetHostAddressesAsync(address);
                ip = entries.FirstOrDefault()?.ToString();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not resolve {Address} for ASN lookup; adding the target without one", address);
                ip = null;
            }
        }
        if (ip == null) return (null, null);

        var asn = await _asnResolution.ResolveAsync(ip);
        if (asn == null) return (null, null);

        // Apply the same industry-suffix cleanup auto-discovery uses
        // (UpstreamTracerService.CleanAsnName), so a manually-added transit hop
        // stores "Level 3", not "Level 3 Parent" / "Lumen", matching discovery.
        return (asn.Asn, NetworkOptimizer.Core.Helpers.NetworkFormatHelpers.CleanOrgName(asn.Name));
    }

    /// <summary>
    /// Traces a just-added Internet/Custom target from the vantage and bind that measure it and persists
    /// its hop ancestry as an UpstreamDiscovery row, so ISP Health can immediately use it as a
    /// routes-through witness. Best-effort; fire-and-forget (reads no request state).
    /// </summary>
    private async Task TraceOnSaveForAncestryAsync(int targetId, string slug)
    {
        try
        {
            await _routes.TraceAsync(slug, targetId);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Trace-on-save for target {TargetId} failed; ancestry will fill in on the next discovery", targetId);
        }
    }
}
