using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Web.Services.Gates;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Exports and imports the instance's configuration/database archive. Every operation here reads or
/// replaces the whole install, so the entire surface is Admin-only and audited (design doc 06, gate 9;
/// the import is the <c>db.restored</c> event from the doc-05 coverage list).
/// </summary>
[MutatingService]
public interface IConfigTransferService
{
    /// <summary>
    /// Builds the export archive for the selected scope. Without the credential key it also leaves out the
    /// Data Protection key ring and the mounted SSH key files, and records the key's ID so a restore can ask for it.
    /// </summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.DbExported, Category = AuditCategories.Settings, TargetType = "config_archive")]
    Task<byte[]> ExportAsync(ExportType type, bool includeCredentialKey = true);

    /// <summary>Validates an uploaded archive and stages it, returning what the import would change.</summary>
    [RequireRole(Roles.Admin)]
    Task<ImportPreview> ValidateImportAsync(Stream uploadStream);

    /// <summary>
    /// Applies the staged import and restarts the app. A backup that left out a key this install lacks needs
    /// <paramref name="credentialKey"/> (its text form), or <paramref name="withoutCredentialKey"/> to restore
    /// without it.
    /// </summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.DbRestored, Category = AuditCategories.Settings, TargetType = "config_archive")]
    Task ApplyImportAsync(string? credentialKey = null, bool withoutCredentialKey = false);

    /// <summary>
    /// Discards a staged import without applying it.
    ///
    /// Returns a Task despite doing no I/O: the gate interceptor only intercepts Task-returning
    /// members asynchronously, so a void gated method has its role lookup blocked on synchronously -
    /// inside a Blazor circuit's synchronization context, which is a deadlock rather than a wrong
    /// answer. Enforced by architecture test A2.
    /// </summary>
    [RequireRole(Roles.Admin)]
    Task CancelPendingImportAsync();
}
