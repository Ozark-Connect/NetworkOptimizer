using System.Text.Json;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Web.Services.Identity;

namespace NetworkOptimizer.Web.Services.Auditing;

/// <summary>
/// Non-blocking audit sink (design doc 05). Callers never block on audit I/O: <see cref="Log"/>
/// enqueues onto a bounded channel drained by a background writer. Events are constructed with secrets
/// already redacted (allowlist at the call site) - the logger never sees plaintext secrets.
/// </summary>
public interface IAuditLogger
{
    /// <summary>Enqueues an audit event for background persistence. Never throws, never blocks.</summary>
    void Log(AuditEvent auditEvent);
}

/// <summary>
/// Fluent construction of <see cref="AuditEvent"/>s with the actor/source/correlation stamped from the
/// ambient <see cref="ICallerContext"/>, so every emitter produces a uniform envelope and only supplies
/// the action-specific fields.
/// </summary>
public static class AuditEventBuilder
{
    /// <summary>The actor named for what the app does on its own, in the Audit Log and on a target's pause record.</summary>
    public const string SystemActorName = "Network Optimizer";

    /// <summary>Builds an event for the given category/action, filling actor fields from the caller.</summary>
    public static AuditEvent From(
        CallerInfo? caller,
        string category,
        string action,
        string outcome = AuditOutcomes.Success,
        string? targetType = null,
        string? targetId = null,
        string? targetName = null,
        string? siteSlug = null,
        object? details = null)
        => new()
        {
            TimestampUtc = DateTime.UtcNow,
            ActorUserId = caller?.UserId,
            ActorName = caller?.ActorName,
            ActorAuthMethod = caller?.AuthMethod,
            SourceIp = caller?.SourceIp,
            UserAgent = caller?.UserAgent,
            CorrelationId = caller?.CorrelationId,
            Category = category,
            Action = action,
            Outcome = outcome,
            TargetType = targetType,
            TargetId = targetId,
            TargetName = targetName,
            SiteSlug = siteSlug,
            DetailsJson = SerializeDetails(details),
        };

    /// <summary>
    /// The details as JSON. Never throws: callers build the event after the action ran, so a throw here would report a
    /// change that was made as failed. The event is still written, saying its details are missing.
    /// </summary>
    private static string? SerializeDetails(object? details)
    {
        if (details is null) return null;
        try { return JsonSerializer.Serialize(details); }
        catch (Exception ex) { return JsonSerializer.Serialize(new { detailsError = ex.GetType().Name }); }
    }

    /// <summary>
    /// Builds an event for a change the app made on its own (no caller), with Network Optimizer as the
    /// actor, so an automatic change is told apart from a user's in the audit log.
    /// </summary>
    public static AuditEvent FromSystem(
        string category,
        string action,
        string outcome = AuditOutcomes.Success,
        string? targetType = null,
        string? targetId = null,
        string? targetName = null,
        string? siteSlug = null,
        object? details = null)
    {
        var auditEvent = From(null, category, action, outcome, targetType, targetId, targetName, siteSlug, details);
        auditEvent.ActorName = SystemActorName;
        auditEvent.ActorAuthMethod = "system";
        return auditEvent;
    }
}
