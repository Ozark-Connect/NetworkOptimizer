using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Gates;
using NetworkOptimizer.Web.Services.Identity;

namespace NetworkOptimizer.Web.Services.Backups;

/// <summary>An identity provider the account can verify with: its scheme key and the name it shows.</summary>
public sealed record StepUpProvider(string SchemeKey, string DisplayName);

/// <summary>
/// The key's ID, how the current user can verify, and whether this page already has. No methods: the account
/// has none it can use.
/// </summary>
public sealed record CredentialKeyInfo(string? KeyId, bool ManagedExternally, IReadOnlyList<StepUpMethod> Methods,
    bool Verified = false, IReadOnlyList<StepUpProvider>? Providers = null);

/// <summary>The key in its text form, with its ID.</summary>
public sealed record CredentialKeyDisclosure(string KeyId, string KeyText);

/// <summary>
/// Shows the credential key to a Global Admin whose page has verified again (<see cref="StepUpSession"/>), so it
/// can be kept apart from backups that leave it out.
/// </summary>
[MutatingService]
public interface ICredentialKeyService
{
    /// <summary>The key's ID, the verification methods the current user has, and whether this page has verified.</summary>
    [RequireRole(Roles.Admin)]
    Task<CredentialKeyInfo> GetInfoAsync();

    /// <summary>Returns the key when this page's re-verification window is open; otherwise throws, audited as a failure.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.CredentialKeyDisclosed, Category = AuditCategories.Settings, TargetType = "credential_key", InstanceScoped = true)]
    Task<CredentialKeyDisclosure> DiscloseAsync();
}

/// <inheritdoc />
public sealed class CredentialKeyService : ICredentialKeyService
{
    private readonly ICallerContext _caller;
    private readonly StepUpVerifier _verifier;
    private readonly StepUpSession _session;
    private readonly IAuditContext _auditContext;

    public CredentialKeyService(ICallerContext caller, StepUpVerifier verifier, StepUpSession session, IAuditContext auditContext)
    {
        _caller = caller;
        _verifier = verifier;
        _session = session;
        _auditContext = auditContext;
    }

    /// <inheritdoc />
    public async Task<CredentialKeyInfo> GetInfoAsync()
    {
        var caller = _caller.Require();
        var methods = await _verifier.MethodsAsync(caller);
        var providers = methods.Contains(StepUpMethod.Sso)
            ? (await _verifier.ExternalLoginsAsync(caller)).Select(l => new StepUpProvider(l.LoginProvider, l.ProviderDisplayName ?? l.LoginProvider)).ToList()
            : [];
        var key = ReadKey();
        return new CredentialKeyInfo(key == null ? null : CredentialKeyFile.KeyId(key), CredentialKeyFile.OverridePath != null,
            methods, _session.IsOpen, providers);
    }

    /// <inheritdoc />
    public Task<CredentialKeyDisclosure> DiscloseAsync()
    {
        if (!_session.TryUse())
            throw new InvalidOperationException("Verify it's you first.");

        var key = ReadKey() ?? throw new InvalidOperationException("This install has no credential key yet.");
        var id = CredentialKeyFile.KeyId(key);
        _auditContext.SetDetails(new { KeyId = id });
        return Task.FromResult(new CredentialKeyDisclosure(id, CredentialKeyFile.ToText(key)));
    }

    private static byte[]? ReadKey()
    {
        var path = CredentialKeyFile.ActivePath;
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }
}
