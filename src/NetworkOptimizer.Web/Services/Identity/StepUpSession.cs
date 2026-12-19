using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace NetworkOptimizer.Web.Services.Identity;

/// <summary>What a grant may be redeemed for, so one kind cannot stand in for another.</summary>
public enum StepUpGrantPurpose
{
    /// <summary>Opens the re-verification window in the page that asked (verification happens over HTTP).</summary>
    Window,

    /// <summary>One backup download with the credential key, minted by a page whose window is open.</summary>
    Download,

    /// <summary>A fresh identity provider sign-in for an account, waiting to be matched to the signed-in caller.</summary>
    SsoAssertion
}

/// <summary>
/// Single-use, short-lived tokens that carry a verification across the line between HTTP requests and a
/// Blazor circuit: a passkey or identity provider verifies over HTTP, the page redeems the grant, and a page
/// mints one for a download the browser fetches. Bound to the user; lost on restart.
/// </summary>
public sealed class StepUpGrants
{
    /// <summary>How long a grant waits to be redeemed.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, (string UserId, StepUpGrantPurpose Purpose, DateTimeOffset Expires)> _grants = new();
    private readonly TimeProvider _time;

    public StepUpGrants(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>Issues a grant for <paramref name="userId"/>.</summary>
    public string Issue(string userId, StepUpGrantPurpose purpose)
    {
        var now = _time.GetUtcNow();
        foreach (var expired in _grants.Where(g => g.Value.Expires <= now).Select(g => g.Key).ToList())
            _grants.TryRemove(expired, out _);

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _grants[token] = (userId, purpose, now + Lifetime);
        return token;
    }

    /// <summary>Consumes a grant: true once, for the user and purpose it was issued for, before it expires.</summary>
    public bool Redeem(string? token, string userId, StepUpGrantPurpose purpose)
    {
        if (string.IsNullOrEmpty(token) || !_grants.TryRemove(token, out var grant)) return false;
        return grant.UserId == userId && grant.Purpose == purpose && grant.Expires > _time.GetUtcNow();
    }
}

/// <summary>
/// The re-verification window of one page (one Blazor circuit, so one browser tab): open for 15 minutes after
/// a verification, and each gated action it allows restarts the clock. Another tab, device, or sign-in has
/// its own. With sign-in off there is no account to verify, so it is always open.
/// </summary>
public sealed class StepUpSession
{
    /// <summary>How long the window stays open without a gated action.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly ICallerContext _caller;
    private readonly StepUpGrants _grants;
    private readonly TimeProvider _time;
    private string? _userId;
    private DateTimeOffset _lastUse;

    public StepUpSession(ICallerContext caller, StepUpGrants grants, TimeProvider? time = null)
    {
        _caller = caller;
        _grants = grants;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Whether the window is open for the current caller, without restarting its clock.</summary>
    public bool IsOpen
    {
        get
        {
            var caller = _caller.Current;
            if (caller is null) return false;
            if (caller.AuthenticationDisabled) return true;
            return _userId != null && caller.UserId == _userId && _time.GetUtcNow() - _lastUse < Window;
        }
    }

    /// <summary>Opens the window with a grant issued by a verification. False for a spent, expired, or foreign grant.</summary>
    public bool Redeem(string? grant)
    {
        var caller = _caller.Require();
        if (caller.AuthenticationDisabled) return true;
        if (caller.UserId is not { } userId || !_grants.Redeem(grant, userId, StepUpGrantPurpose.Window)) return false;
        _userId = userId;
        _lastUse = _time.GetUtcNow();
        return true;
    }

    /// <summary>For a gated action: true and the clock restarts when the window is open, false when it is not.</summary>
    public bool TryUse()
    {
        if (!IsOpen) return false;
        _lastUse = _time.GetUtcNow();
        return true;
    }

    /// <summary>A download grant for the current caller, or null when the window is closed.</summary>
    public string? IssueDownloadGrant()
    {
        var caller = _caller.Require();
        if (caller.AuthenticationDisabled || caller.UserId is not { } userId || !TryUse()) return null;
        return _grants.Issue(userId, StepUpGrantPurpose.Download);
    }
}
