using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Identity;
using NetworkOptimizer.Storage.Models.Identity;

namespace NetworkOptimizer.Web.Services.Identity;

/// <summary>How a signed-in user proves again that it is them, before a sensitive action.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StepUpMethod
{
    /// <summary>Authentication is off for the install: there is no account to verify.</summary>
    None,
    Passkey,

    /// <summary>A code from the user's authenticator app.</summary>
    Code,

    /// <summary>The account password, only for an account with no passkey and no authenticator.</summary>
    Password,

    /// <summary>A fresh sign-in at the account's linked identity provider, for an account with no local method.</summary>
    Sso
}

/// <summary>The result of a verification attempt.</summary>
public enum StepUpOutcome
{
    Verified,
    Failed,

    /// <summary>Too many failures: the account is locked out, for verification and sign-in alike.</summary>
    LockedOut
}

/// <summary>
/// Verifies a signed-in user again. Identity infrastructure: it reads the account's passkeys, authenticator,
/// and password, which product code never touches directly. A passkey assertion needs the HTTP request.
/// Failures count toward the same lockout as sign-in, so guessing codes here is no cheaper than at sign-in.
/// </summary>
public sealed class StepUpVerifier
{
    private readonly UserManager<ApplicationUser> _users;
    private readonly SignInManager<ApplicationUser> _signIn;
    private readonly IPasskeyService _passkeys;

    public StepUpVerifier(UserManager<ApplicationUser> users, SignInManager<ApplicationUser> signIn, IPasskeyService passkeys)
    {
        _users = users;
        _signIn = signIn;
        _passkeys = passkeys;
    }

    /// <summary>
    /// The methods an account may verify with. A passkey or an authenticator, when it has one: the password
    /// alone is weaker than either. The password only for an account with neither. A linked identity provider
    /// only for an account with no local method. None when sign-in is off.
    /// </summary>
    internal static IReadOnlyList<StepUpMethod> AllowedMethods(bool authenticationDisabled, bool hasPasskey,
        bool hasAuthenticator, bool hasPassword, bool hasExternalLogin = false)
    {
        if (authenticationDisabled) return [StepUpMethod.None];
        var methods = new List<StepUpMethod>();
        if (hasPasskey) methods.Add(StepUpMethod.Passkey);
        if (hasAuthenticator) methods.Add(StepUpMethod.Code);
        if (methods.Count == 0 && hasPassword) methods.Add(StepUpMethod.Password);
        if (methods.Count == 0 && hasExternalLogin) methods.Add(StepUpMethod.Sso);
        return methods;
    }

    /// <summary>The methods the caller may verify with. Empty for an unknown account.</summary>
    public async Task<IReadOnlyList<StepUpMethod>> MethodsAsync(CallerInfo caller)
    {
        if (caller.AuthenticationDisabled) return AllowedMethods(true, false, false, false);
        var user = caller.UserId == null ? null : await _users.FindByIdAsync(caller.UserId);
        return user == null ? [] : await MethodsAsync(user);
    }

    /// <summary>The identity provider logins (scheme key, provider key) linked to the caller's account.</summary>
    public async Task<IReadOnlyList<UserLoginInfo>> ExternalLoginsAsync(CallerInfo caller)
    {
        var user = caller.UserId == null ? null : await _users.FindByIdAsync(caller.UserId);
        return user == null ? [] : [.. await _users.GetLoginsAsync(user)];
    }

    /// <summary>
    /// Verifies a passkey, code, or password, by a method <see cref="MethodsAsync(CallerInfo)"/> allows the
    /// caller. A locked-out account is refused before the proof is read; each failure counts toward lockout.
    /// </summary>
    public async Task<StepUpOutcome> VerifyAsync(CallerInfo caller, StepUpMethod method, string? value)
    {
        if (caller.AuthenticationDisabled) return method == StepUpMethod.None ? StepUpOutcome.Verified : StepUpOutcome.Failed;
        var user = caller.UserId == null ? null : await _users.FindByIdAsync(caller.UserId);
        if (user == null) return StepUpOutcome.Failed;
        if (await _users.IsLockedOutAsync(user)) return StepUpOutcome.LockedOut;

        var verified = !string.IsNullOrWhiteSpace(value) && method is not (StepUpMethod.None or StepUpMethod.Sso)
            && (await MethodsAsync(user)).Contains(method)
            && await CheckAsync(user, method, value!);

        if (verified)
        {
            await _users.ResetAccessFailedCountAsync(user);
            return StepUpOutcome.Verified;
        }

        await _users.AccessFailedAsync(user);
        return await _users.IsLockedOutAsync(user) ? StepUpOutcome.LockedOut : StepUpOutcome.Failed;
    }

    /// <summary>Whether the caller's account is locked out now.</summary>
    public async Task<bool> IsLockedOutAsync(CallerInfo caller)
    {
        var user = caller.UserId == null ? null : await _users.FindByIdAsync(caller.UserId);
        return user != null && await _users.IsLockedOutAsync(user);
    }

    /// <summary>WebAuthn request options limited to the signed-in user's passkeys, or null with no account.</summary>
    public async Task<string?> PasskeyOptionsAsync(ClaimsPrincipal principal, HttpContext http)
    {
        var user = await _users.GetUserAsync(principal);
        return user == null ? null : await _passkeys.RequestOptionsAsync(user, http);
    }

    private async Task<bool> CheckAsync(ApplicationUser user, StepUpMethod method, string value)
    {
        switch (method)
        {
            case StepUpMethod.Passkey:
                var assertion = await _signIn.PerformPasskeyAssertionAsync(value);
                return assertion.Succeeded && assertion.User?.Id == user.Id;
            case StepUpMethod.Code:
                var code = value.Replace(" ", "").Replace("-", "");
                return await _users.VerifyTwoFactorTokenAsync(user, _users.Options.Tokens.AuthenticatorTokenProvider, code);
            case StepUpMethod.Password:
                return await _users.CheckPasswordAsync(user, value);
            default:
                return false;
        }
    }

    private async Task<IReadOnlyList<StepUpMethod>> MethodsAsync(ApplicationUser user)
    {
        var hasPasskey = (await _users.GetPasskeysAsync(user)).Count > 0;
        var hasAuthenticator = await _users.GetTwoFactorEnabledAsync(user)
            && !string.IsNullOrEmpty(await _users.GetAuthenticatorKeyAsync(user));
        var hasExternalLogin = (await _users.GetLoginsAsync(user)).Count > 0;
        return AllowedMethods(false, hasPasskey, hasAuthenticator, await _users.HasPasswordAsync(user), hasExternalLogin);
    }
}
