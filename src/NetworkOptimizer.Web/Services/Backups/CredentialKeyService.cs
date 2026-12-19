using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Gates;
using NetworkOptimizer.Web.Services.Identity;

namespace NetworkOptimizer.Web.Services.Backups;

/// <summary>The key's ID, and the ways the current user can verify to see it. No methods: the account has none it can use.</summary>
public sealed record CredentialKeyInfo(string? KeyId, bool ManagedExternally, IReadOnlyList<StepUpMethod> Methods);

/// <summary>The proof: a passkey assertion (JSON), an authenticator code, or a password.</summary>
public sealed record CredentialKeyProof(StepUpMethod Method, string? Value);

/// <summary>The key in its text form, with its ID.</summary>
public sealed record CredentialKeyDisclosure(string KeyId, string KeyText);

/// <summary>
/// Shows the credential key to a Global Admin who verifies again first, so it can be kept apart from backups
/// that leave it out. Disclosure runs from an HTTP endpoint: a passkey assertion needs the request.
/// </summary>
[MutatingService]
public interface ICredentialKeyService
{
    /// <summary>The key's ID and the verification methods the current user has.</summary>
    [RequireRole(Roles.Admin)]
    Task<CredentialKeyInfo> GetInfoAsync();

    /// <summary>Verifies the proof, then returns the key. A proof that does not verify throws and is audited as a failure.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.CredentialKeyDisclosed, Category = AuditCategories.Settings, TargetType = "credential_key", InstanceScoped = true)]
    Task<CredentialKeyDisclosure> DiscloseAsync(CredentialKeyProof proof);
}

/// <inheritdoc />
public sealed class CredentialKeyService : ICredentialKeyService
{
    private readonly ICallerContext _caller;
    private readonly StepUpVerifier _verifier;
    private readonly IAuditContext _auditContext;

    public CredentialKeyService(ICallerContext caller, StepUpVerifier verifier, IAuditContext auditContext)
    {
        _caller = caller;
        _verifier = verifier;
        _auditContext = auditContext;
    }

    /// <inheritdoc />
    public async Task<CredentialKeyInfo> GetInfoAsync()
    {
        var methods = await _verifier.MethodsAsync(_caller.Require());
        var key = ReadKey();
        return new CredentialKeyInfo(key == null ? null : CredentialKeyFile.KeyId(key), CredentialKeyFile.OverridePath != null, methods);
    }

    /// <inheritdoc />
    public async Task<CredentialKeyDisclosure> DiscloseAsync(CredentialKeyProof proof)
    {
        _auditContext.SetDetails(new { Method = proof.Method.ToString() });
        if (!await _verifier.VerifyAsync(_caller.Require(), proof.Method, proof.Value))
            throw new InvalidOperationException("That did not verify. Try again.");

        var key = ReadKey() ?? throw new InvalidOperationException("This install has no credential key yet.");
        var id = CredentialKeyFile.KeyId(key);
        _auditContext.SetDetails(new { Method = proof.Method.ToString(), KeyId = id });
        return new CredentialKeyDisclosure(id, CredentialKeyFile.ToText(key));
    }

    private static byte[]? ReadKey()
    {
        var path = CredentialKeyFile.ActivePath;
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }
}