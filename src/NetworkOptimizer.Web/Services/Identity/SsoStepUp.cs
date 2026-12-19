using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.WebUtilities;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Web.Services.Auditing;

namespace NetworkOptimizer.Web.Services.Identity;

/// <summary>
/// Re-verification through the identity provider, for an account whose only sign-in is federated. The provider
/// is asked to sign the user in again (OIDC <c>prompt=login</c> and <c>max_age=0</c>, SAML <c>ForceAuthn</c>), and
/// the answer counts only when it names the signed-in account and its sign-in time is under 5 minutes old: a
/// provider that ignores the request and answers from its own session fails the age check.
/// </summary>
public sealed class SsoStepUp
{
    /// <summary>The oldest sign-in at the provider that still counts.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    /// <summary>The query parameter that carries the grant back to the page.</summary>
    public const string GrantParameter = "stepup";

    /// <summary>Where a challenge marks itself as re-verification (OIDC properties item, SAML RelayState key).</summary>
    public const string Marker = "netopt:stepup";

    /// <summary>Where a challenge keeps the page to return to.</summary>
    public const string ReturnItem = "netopt:stepupReturn";

    private const string SamlAuthnInstant = "http://schemas.microsoft.com/ws/2008/06/identity/claims/authenticationinstant";

    private readonly IExternalLoginService _externalLogin;
    private readonly StepUpGrants _grants;
    private readonly StepUpVerifier _verifier;
    private readonly IAuditLogger _audit;
    private readonly ILogger<SsoStepUp> _logger;
    private readonly TimeProvider _time;

    public SsoStepUp(IExternalLoginService externalLogin, StepUpGrants grants, StepUpVerifier verifier, IAuditLogger audit,
        ILogger<SsoStepUp> logger, TimeProvider? time = null)
    {
        _externalLogin = externalLogin;
        _grants = grants;
        _verifier = verifier;
        _audit = audit;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>When the provider signed the user in: OIDC <c>auth_time</c> (Unix seconds) or the SAML AuthnInstant.</summary>
    internal static DateTimeOffset? SignedInAt(ClaimsPrincipal external)
    {
        if (external.FindFirst("auth_time")?.Value is { } authTime
            && long.TryParse(authTime, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        if (external.FindFirst(SamlAuthnInstant)?.Value is { } instant
            && DateTimeOffset.TryParse(instant, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            return at;
        return null;
    }

    /// <summary>True for a sign-in under <see cref="MaxAge"/> old. A small clock skew into the future is allowed.</summary>
    internal static bool IsFresh(DateTimeOffset? signedInAt, DateTimeOffset now) =>
        signedInAt is { } at && now - at < MaxAge && at - now < TimeSpan.FromMinutes(1);

    /// <summary>A page path on this site, or "/" for anything else, so the redirect cannot leave the site.</summary>
    internal static string LocalReturn(string? returnUrl) =>
        !string.IsNullOrEmpty(returnUrl) && returnUrl.StartsWith('/') && !returnUrl.StartsWith("//", StringComparison.Ordinal)
            && !returnUrl.StartsWith("/\\", StringComparison.Ordinal)
            ? returnUrl
            : "/";

    /// <summary>
    /// Reads the provider's answer, which may arrive without the app's sign-in cookie (a SAML response is a
    /// cross-site POST). Linked to an enabled account and fresh: a single-use assertion grant bound to that
    /// account, which <see cref="CompleteAsync"/> checks against the signed-in caller. Otherwise null and why.
    /// </summary>
    public async Task<(string? Assertion, string? Reason)> AssertAsync(FederationProvider provider, ClaimsPrincipal external)
    {
        if (await _externalLogin.LinkedUserIdAsync(provider, external) is not { } userId) return (null, "no linked account");
        if (!IsFresh(SignedInAt(external), _time.GetUtcNow())) return (null, "provider did not sign in again");
        return (_grants.Issue(userId, StepUpGrantPurpose.SsoAssertion), null);
    }

    /// <summary>
    /// Finishes with the signed-in caller. Verified: the page to return to, carrying a window grant. Not
    /// verified: the page with <c>stepup=failed</c>. Audited either way.
    /// </summary>
    public async Task<string> CompleteAsync(CallerInfo caller, string providerName, string? assertion, string? failure, string? returnUrl)
    {
        var back = LocalReturn(returnUrl);
        var reason = failure;
        if (reason == null)
        {
            if (caller.UserId is null) reason = "not signed in";
            else if (!_grants.Redeem(assertion, caller.UserId, StepUpGrantPurpose.SsoAssertion)) reason = "a different account";
            else if (await _verifier.IsLockedOutAsync(caller)) reason = "locked out";
            else if (!(await _verifier.MethodsAsync(caller)).Contains(StepUpMethod.Sso)) reason = "account has another method";
        }

        _audit.Log(AuditEventBuilder.From(caller, AuditCategories.Auth, AuditActions.StepUpVerified,
            reason == null ? AuditOutcomes.Success : AuditOutcomes.Failure,
            targetType: "user", targetId: caller.UserId, targetName: caller.ActorName,
            details: new { Method = nameof(StepUpMethod.Sso), Provider = providerName, Reason = reason }));

        if (reason != null)
        {
            _logger.LogInformation("Re-verification through {Provider} failed: {Reason}", providerName, reason);
            return QueryHelpers.AddQueryString(back, GrantParameter, "failed");
        }
        return QueryHelpers.AddQueryString(back, GrantParameter, _grants.Issue(caller.UserId!, StepUpGrantPurpose.Window));
    }
}