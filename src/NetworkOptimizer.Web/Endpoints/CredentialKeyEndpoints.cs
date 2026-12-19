using NetworkOptimizer.Web.Services.Authorization;
using NetworkOptimizer.Web.Services.Backups;
using NetworkOptimizer.Web.Services.Identity;

namespace NetworkOptimizer.Web.Endpoints;

/// <summary>
/// The credential key for a Global Admin who verifies again: passkey options for the current user, then the
/// disclosure, which takes the proof. Endpoints because a passkey assertion needs the HTTP request.
/// </summary>
public static class CredentialKeyEndpoints
{
    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/credential-key").RequireAuthorization(Policies.RequireAdmin);

        group.MapGet("/verification-options", async (HttpContext ctx, StepUpVerifier verifier) =>
        {
            if (!SecureContext.IsSecure(ctx)) return Results.BadRequest(new { error = "Passkeys need HTTPS." });
            var options = await verifier.PasskeyOptionsAsync(ctx.User, ctx);
            return options == null
                ? Results.BadRequest(new { error = "No account to verify." })
                : Results.Content(options, "application/json");
        });

        group.MapPost("/disclosures", async (CredentialKeyProof proof, ICredentialKeyService keys) =>
        {
            try
            {
                return Results.Ok(await keys.DiscloseAsync(proof));
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireRateLimiting("Authentication");
    }
}
