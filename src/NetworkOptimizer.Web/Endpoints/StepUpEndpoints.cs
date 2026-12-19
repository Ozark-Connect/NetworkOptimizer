using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Web.Services.Auditing;
using NetworkOptimizer.Web.Services.Authorization;
using NetworkOptimizer.Web.Services.Identity;

namespace NetworkOptimizer.Web.Endpoints;

/// <summary>
/// Re-verification for a Global Admin before the credential key can leave the install: passkey options, local
/// verifications, and the identity provider round trip. Each success answers with a single-use grant the page
/// redeems to open its window (<see cref="StepUpSession"/>). Endpoints because a passkey assertion and a
/// provider redirect need the HTTP request.
/// </summary>
public static class StepUpEndpoints
{
    /// <summary>What the sign-in page says for a locked-out account, reused so both read the same.</summary>
    internal const string LockedOutMessage = "Too many attempts. Try again in a few minutes.";

    private const string CallbackRoute = "/api/step-up/sso-callback";

    /// <summary>Where a provider's answer finishes: with an assertion grant, a failure reason, or (OIDC) the external cookie.</summary>
    internal static string CallbackPath(string scheme, string? assertion, string? failure, string? returnUrl, bool oidc = false)
    {
        var query = new Dictionary<string, string?> { ["provider"] = scheme, ["returnUrl"] = SsoStepUp.LocalReturn(returnUrl) };
        if (assertion != null) query["assertion"] = assertion;
        if (failure != null) query["failed"] = failure;
        if (oidc) query["oidc"] = "1";
        return QueryHelpers.AddQueryString(CallbackRoute, query);
    }

    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/step-up").RequireAuthorization(Policies.RequireAdmin);

        group.MapGet("/passkey-options", async (HttpContext ctx, StepUpVerifier verifier) =>
        {
            if (!SecureContext.IsSecure(ctx)) return Results.BadRequest(new { error = "Passkeys need HTTPS." });
            var options = await verifier.PasskeyOptionsAsync(ctx.User, ctx);
            return options == null
                ? Results.BadRequest(new { error = "No account to verify." })
                : Results.Content(options, "application/json");
        });

        group.MapPost("/verifications", async (StepUpProof proof, StepUpVerifier verifier, StepUpGrants grants,
            ICallerContext callerContext, IAuditLogger audit) =>
        {
            var caller = callerContext.Require();
            var outcome = await verifier.VerifyAsync(caller, proof.Method, proof.Value);
            audit.Log(AuditEventBuilder.From(caller, AuditCategories.Auth, AuditActions.StepUpVerified,
                outcome switch
                {
                    StepUpOutcome.Verified => AuditOutcomes.Success,
                    StepUpOutcome.LockedOut => AuditOutcomes.Denied,
                    _ => AuditOutcomes.Failure,
                },
                targetType: "user", targetId: caller.UserId, targetName: caller.ActorName,
                details: new { Method = proof.Method.ToString(), LockedOut = outcome == StepUpOutcome.LockedOut }));

            return outcome switch
            {
                StepUpOutcome.Verified => Results.Ok(new { grant = caller.AuthenticationDisabled ? "" : grants.Issue(caller.UserId!, StepUpGrantPurpose.Window) }),
                StepUpOutcome.LockedOut => Results.BadRequest(new { error = LockedOutMessage }),
                _ => Results.BadRequest(new { error = "That did not verify. Try again." }),
            };
        }).RequireRateLimiting("Authentication");

        // Sends the user to the provider to sign in again. Only for a provider that is on and can run.
        group.MapGet("/sso/{scheme}", async (string scheme, string? returnUrl, HttpContext ctx,
            IFederationProviderService providers, ISamlServiceProvider saml) =>
        {
            var back = SsoStepUp.LocalReturn(returnUrl);
            var provider = await providers.GetBySchemeAsync(scheme);
            if (provider is null || !provider.Enabled)
                return Results.Redirect(CallbackPath(scheme, null, "provider is off", back));

            if (provider.Type == FederationProviderType.Saml)
                return await saml.ChallengeAsync(provider, ctx, back, rememberMe: false, stepUp: true);

            if (ConfigureOidcOptions.ConfigurationProblem(provider) is not null)
                return Results.Redirect(CallbackPath(scheme, null, "provider is misconfigured", back));
            var props = new OpenIdConnectChallengeProperties
            {
                RedirectUri = CallbackPath(scheme, null, null, back, oidc: true),
                Prompt = "login",
                MaxAge = TimeSpan.Zero,
            };
            props.Items[SsoStepUp.Marker] = "1";
            return Results.Challenge(props, [ConfigureOidcOptions.Prefix + scheme]);
        }).RequireRateLimiting("Authentication");

        // The provider's answer, matched to the signed-in account. Returns to the page with a grant or stepup=failed.
        group.MapGet("/sso-callback", async (string provider, string? assertion, string? failed, string? oidc, string? returnUrl,
            HttpContext ctx, IFederationProviderService providers, SsoStepUp stepUp, ICallerContext callerContext) =>
        {
            var federation = await providers.GetBySchemeAsync(provider);
            var name = federation?.DisplayName ?? provider;
            if (oidc == "1" && failed == null)
            {
                (assertion, failed) = await ReadOidcAnswerAsync(ctx, federation, stepUp);
                await ctx.SignOutAsync(IdentityConstants.ExternalScheme);
            }
            return Results.Redirect(await stepUp.CompleteAsync(callerContext.Require(), name, assertion, failed, returnUrl));
        }).RequireRateLimiting("Authentication");
    }

    // The OIDC handler left the provider's answer in the external cookie. Only a ticket this re-verification
    // started (the marker) counts, so the cookie of an ordinary sign-in cannot stand in for one.
    private static async Task<(string? Assertion, string? Failure)> ReadOidcAnswerAsync(HttpContext ctx,
        FederationProvider? provider, SsoStepUp stepUp)
    {
        if (provider is null || !provider.Enabled) return (null, "provider is off");
        var result = await ctx.AuthenticateAsync(IdentityConstants.ExternalScheme);
        if (!result.Succeeded || result.Principal is null) return (null, "no answer from the provider");
        var scheme = result.Properties?.Items.TryGetValue(".AuthScheme", out var s) == true ? s : null;
        if (scheme != ConfigureOidcOptions.Prefix + provider.Scheme || result.Properties?.Items.ContainsKey(SsoStepUp.Marker) != true)
            return (null, "not a re-verification answer");
        return await stepUp.AssertAsync(provider, result.Principal);
    }
}

/// <summary>The proof: a passkey assertion (JSON), an authenticator code, or a password.</summary>
public sealed record StepUpProof(StepUpMethod Method, string? Value);
