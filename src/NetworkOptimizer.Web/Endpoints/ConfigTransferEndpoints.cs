using ApexCharts;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Audit;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Services;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web;
using NetworkOptimizer.Web.Endpoints;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Authorization;
using NetworkOptimizer.Web.Services.Gates;
using NetworkOptimizer.Web.Services.Identity;
using NetworkOptimizer.Web.Services.CableModemProviders;
using NetworkOptimizer.Web.Services.Licensing;
using NetworkOptimizer.Web.Services.OntProviders;
using NetworkOptimizer.Web.Services.Ssh;
using NetworkOptimizer.WiFi.Models;
using Serilog;
using Serilog.Events;

namespace NetworkOptimizer.Web.Endpoints;

/// <summary>
/// Export, validate, and restore the instance configuration archive.
/// </summary>
public static class ConfigTransferEndpoints
{
    /// <summary>
    /// A keyless backup needs no verification. One with the key needs a download grant the page minted from its
    /// open re-verification window, spent here; with sign-in off there is no account to verify.
    /// </summary>
    internal static bool MayExport(CallerInfo caller, bool includeCredentialKey, string? grant, StepUpGrants grants) =>
        !includeCredentialKey || caller.AuthenticationDisabled
        || (caller.UserId is { } userId && grants.Redeem(grant, userId, StepUpGrantPurpose.Download));

    public static void Map(WebApplication app)
    {
        // Gate 2 (design doc 06): the whole group carries authorization metadata, which is what
        // architecture test A1 checks. The policy short-circuits when the install has
        // authentication disabled (GlobalRoleHandler).
        var group = app.MapGroup("").RequireAuthorization(Policies.RequireAdmin);

        // --- Config Backup/Restore API ---

        group.MapGet("/api/config/backups", async (string type, bool? key, string? grant, IConfigTransferService service,
            IAuditContext audit, ICallerContext callerContext, StepUpGrants grants, NetworkOptimizer.Web.Services.Auditing.IAuditLogger auditLog) =>
        {
            var exportType = type?.Equals("settings", StringComparison.OrdinalIgnoreCase) == true
                ? ExportType.SettingsOnly
                : ExportType.Full;

            // With the key, the archive holds every credential in a form anyone can open, so the page must have
            // verified again: it mints a single-use grant for this download. Keyless backups need none.
            var caller = callerContext.Require();
            if (!MayExport(caller, key ?? true, grant, grants))
            {
                auditLog.Log(NetworkOptimizer.Web.Services.Auditing.AuditEventBuilder.From(caller,
                    NetworkOptimizer.Storage.Models.Identity.AuditCategories.Settings, NetworkOptimizer.Storage.Models.Identity.AuditActions.DbExported,
                    NetworkOptimizer.Storage.Models.Identity.AuditOutcomes.Denied, targetType: "config_archive",
                    details: new { ExportType = exportType.ToString(), IncludeCredentialKey = true, Reason = "not verified again" }));
                return Results.Json(new { error = "Verify it's you before backing up with the credential key." }, statusCode: StatusCodes.Status403Forbidden);
            }

            // key=false leaves the credential key out; absent keeps the archive as it has always been.
            // The service is a singleton with no audit context of its own: the gate drains these details from this request.
            audit.SetDetails(new { ExportType = exportType.ToString(), IncludeCredentialKey = key ?? true });
            var bytes = await service.ExportAsync(exportType, key ?? true);
            var label = exportType == ExportType.Full ? "full" : "settings";
            var fileName = $"NetworkOptimizer-{label}-{DateTime.UtcNow:yyyyMMdd}.nopt";
            return Results.File(bytes, "application/octet-stream", fileName);
        });

        group.MapPost("/api/config/backups", async (HttpContext context, IConfigTransferService service) =>
        {
            var form = await context.Request.ReadFormAsync();
            var file = form.Files.GetFile("file");
            if (file == null || file.Length == 0)
                return Results.BadRequest(new { error = "No file provided" });

            try
            {
                using var stream = file.OpenReadStream();
                var preview = await service.ValidateImportAsync(stream);
                return Results.Ok(preview);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = $"Invalid file: {ex.Message}" });
            }
        });

        // A backup without its credential key takes the key in a header (never the URL, which access logs keep),
        // or withoutCredentialKey=true to restore without the saved credentials.
        group.MapPut("/api/config", async (IConfigTransferService service, IAuditContext audit, HttpRequest request, bool? withoutCredentialKey) =>
        {
            try
            {
                var credentialKey = request.Headers["X-Credential-Key"].FirstOrDefault();
                audit.SetDetails(ConfigTransferService.RestoreAuditDetails(credentialKey, withoutCredentialKey == true));
                await service.ApplyImportAsync(credentialKey, withoutCredentialKey == true);
                return Results.Ok(new { message = "Config restored. Restarting..." });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        group.MapDelete("/api/config/backups/pending", async (IConfigTransferService service) =>
        {
            await service.CancelPendingImportAsync();
            return Results.Ok(new { message = "Pending backup cancelled" });
        });
    }
}
