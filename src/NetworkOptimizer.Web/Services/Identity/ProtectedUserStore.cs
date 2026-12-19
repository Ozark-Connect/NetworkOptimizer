using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Storage.Services;

namespace NetworkOptimizer.Web.Services.Identity;

/// <summary>
/// The Identity user store, with the authenticator secret and recovery codes encrypted under the credential key,
/// as every other saved secret is. Identity's own authenticator and recovery-code methods read and write through
/// <see cref="GetTokenAsync"/> and <see cref="SetTokenAsync"/>, so only those two change. A value saved before
/// encryption reads as it is until <see cref="TwoFactorSecretEncryption"/> encrypts it at startup.
/// </summary>
public sealed class ProtectedUserStore : UserStore<ApplicationUser, ApplicationRole, AuthDbContext, string>
{
    /// <summary>Where Identity keeps its own tokens (UserStoreBase.InternalLoginProvider).</summary>
    internal const string InternalLoginProvider = "[AspNetUserStore]";

    /// <summary>The tokens this store encrypts: the authenticator secret and the recovery codes.</summary>
    internal static readonly string[] ProtectedTokenNames = ["AuthenticatorKey", "RecoveryCodes"];

    private readonly ICredentialProtectionService _protection;

    public ProtectedUserStore(AuthDbContext context, ICredentialProtectionService protection, IdentityErrorDescriber? describer = null)
        : base(context, describer)
    {
        _protection = protection;
    }

    internal static bool IsProtected(string loginProvider, string name) =>
        loginProvider == InternalLoginProvider && ProtectedTokenNames.Contains(name, StringComparer.Ordinal);

    /// <inheritdoc />
    public override Task SetTokenAsync(ApplicationUser user, string loginProvider, string name, string? value, CancellationToken cancellationToken)
    {
        if (IsProtected(loginProvider, name) && !string.IsNullOrEmpty(value))
            value = _protection.Encrypt(value);
        return base.SetTokenAsync(user, loginProvider, name, value, cancellationToken);
    }

    /// <summary>
    /// Decrypts a protected token. One the credential key cannot open reads as absent: an authenticator that cannot
    /// produce a code, and no recovery codes. Restore Without Key clears both, so this is the only path left to it.
    /// </summary>
    public override async Task<string?> GetTokenAsync(ApplicationUser user, string loginProvider, string name, CancellationToken cancellationToken)
    {
        var value = await base.GetTokenAsync(user, loginProvider, name, cancellationToken);
        if (!IsProtected(loginProvider, name) || !_protection.IsEncrypted(value)) return value;
        var plain = _protection.Decrypt(value!);
        return string.IsNullOrEmpty(plain) ? null : plain;
    }
}

/// <summary>
/// Encrypts authenticator secrets and recovery codes saved before <see cref="ProtectedUserStore"/>. Runs at startup;
/// a second run finds nothing to do. Audited as a system action, one entry per account.
/// </summary>
public sealed class TwoFactorSecretEncryption
{
    private readonly IDbContextFactory<AuthDbContext> _db;
    private readonly ICredentialProtectionService _protection;
    private readonly NetworkOptimizer.Web.Services.Auditing.IAuditLogger _audit;
    private readonly ILogger<TwoFactorSecretEncryption> _logger;

    public TwoFactorSecretEncryption(IDbContextFactory<AuthDbContext> db, ICredentialProtectionService protection,
        NetworkOptimizer.Web.Services.Auditing.IAuditLogger audit, ILogger<TwoFactorSecretEncryption> logger)
    {
        _db = db;
        _protection = protection;
        _audit = audit;
        _logger = logger;
    }

    /// <summary>Encrypts every plain protected token; returns how many accounts it changed.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _db.CreateDbContextAsync(cancellationToken);
        var tokens = await db.UserTokens
            .Where(t => t.LoginProvider == ProtectedUserStore.InternalLoginProvider && ProtectedUserStore.ProtectedTokenNames.Contains(t.Name))
            .ToListAsync(cancellationToken);
        var plain = tokens.Where(t => !string.IsNullOrEmpty(t.Value) && !_protection.IsEncrypted(t.Value)).ToList();
        if (plain.Count == 0) return 0;

        foreach (var token in plain)
            token.Value = _protection.Encrypt(token.Value!);
        await db.SaveChangesAsync(cancellationToken);

        var userIds = plain.Select(t => t.UserId).Distinct().ToList();
        var names = await db.Users.Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.UserName, cancellationToken);
        foreach (var userId in userIds)
        {
            _audit.Log(NetworkOptimizer.Web.Services.Auditing.AuditEventBuilder.FromSystem(
                AuditCategories.Auth, AuditActions.MfaSecretsEncrypted,
                targetType: "user", targetId: userId, targetName: names.GetValueOrDefault(userId),
                details: new { Tokens = plain.Where(t => t.UserId == userId).Select(t => t.Name).ToList() }));
        }
        _logger.LogInformation("Encrypted two-factor secrets for {Count} account(s)", userIds.Count);
        return userIds.Count;
    }
}
