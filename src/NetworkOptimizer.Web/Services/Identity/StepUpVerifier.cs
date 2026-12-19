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
    Password
}

/// <summary>
/// Verifies a signed-in user again. Identity infrastructure: it reads the account's passkeys, authenticator,
/// and password, which product code never touches directly. A passkey assertion needs the HTTP request.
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
    /// alone is weaker than either. The password only for an account with neither. None when sign-in is off.
    /// </summary>
    internal static IReadOnlyList<StepUpMethod> AllowedMethods(bool authenticationDisabled, bool hasPasskey,
        bool hasAuthenticator, bool hasPassword)
    {
        if (authenticationDisabled) return [StepUpMethod.None];
        var methods = new List<StepUpMethod>();
        if (hasPasskey) methods.Add(StepUpMethod.Passkey);
        if (hasAuthenticator) methods.Add(StepUpMethod.Code);
        if (methods.Count == 0 && hasPassword) methods.Add(StepUpMethod.Password);
        return methods;
    }

    /// <summary>The methods the caller may verify with. Empty for an unknown account.</summary>
    public async Task<IReadOnlyList<StepUpMethod>> MethodsAsync(CallerInfo caller)
    {
        if (caller.AuthenticationDisabled) return AllowedMethods(true, false, false, false);
        var user = caller.UserId == null ? null : await _users.FindByIdAsync(caller.UserId);
        return user == null ? [] : await MethodsAsync(user);
    }

    /// <summary>Verifies the proof, by a method <see cref="MethodsAsync(CallerInfo)"/> allows the caller.</summary>
    public async Task<bool> VerifyAsync(CallerInfo caller, StepUpMethod method, string? value)
    {
        if (caller.AuthenticationDisabled) return method == StepUpMethod.None;
        var user = caller.UserId == null ? null : await _users.FindByIdAsync(caller.UserId);
        if (user == null || method == StepUpMethod.None || string.IsNullOrWhiteSpace(value)) return false;
        if (!(await MethodsAsync(user)).Contains(method)) return false;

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

    /// <summary>WebAuthn request options limited to the signed-in user's passkeys, or null with no account.</summary>
    public async Task<string?> PasskeyOptionsAsync(ClaimsPrincipal principal, HttpContext http)
    {
        var user = await _users.GetUserAsync(principal);
        return user == null ? null : await _passkeys.RequestOptionsAsync(user, http);
    }

    private async Task<IReadOnlyList<StepUpMethod>> MethodsAsync(ApplicationUser user)
    {
        var hasPasskey = (await _users.GetPasskeysAsync(user)).Count > 0;
        var hasAuthenticator = await _users.GetTwoFactorEnabledAsync(user)
            && !string.IsNullOrEmpty(await _users.GetAuthenticatorKeyAsync(user));
        return AllowedMethods(false, hasPasskey, hasAuthenticator, await _users.HasPasswordAsync(user));
    }
}
