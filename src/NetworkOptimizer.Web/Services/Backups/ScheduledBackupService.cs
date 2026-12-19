using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Web.Services.Gates;
using NetworkOptimizer.Web.Services.Ssh;

namespace NetworkOptimizer.Web.Services.Backups;

/// <summary>
/// The scheduled backup as the Settings page sees it: the settings with every secret removed, whether
/// each secret is set, and the last run.
/// </summary>
public sealed record ScheduledBackupView(
    ScheduledBackupSettings Settings,
    bool HasSftpPassword,
    bool HasSftpPrivateKey,
    bool HasS3SecretKey,
    bool IsRunning,
    ScheduledBackupStatus Status);

/// <summary>
/// What the Settings page sends to save or test. A null secret keeps the stored one; an empty one clears it.
/// The protected members of <see cref="Settings"/> are ignored. <paramref name="ForgetSftpHostKey"/> drops the
/// pinned host key for the same server, so the next test or run pins the key the server presents then.
/// </summary>
public sealed record ScheduledBackupForm(ScheduledBackupSettings Settings, string? SftpPassword, string? S3SecretKey, bool ForgetSftpHostKey = false)
{
    /// <summary>A new private key (PEM) for the SFTP destination. Null keeps the stored key and its passphrase; empty clears both.</summary>
    public string? SftpPrivateKey { get; init; }

    /// <summary>
    /// The passphrase of <see cref="SftpPrivateKey"/>, or alone, a new passphrase for the saved key. Null keeps
    /// the saved one.
    /// </summary>
    public string? SftpPrivateKeyPassphrase { get; init; }
}

/// <summary>Result of a destination test. <paramref name="SftpHostKey"/> is the fingerprint to pin.</summary>
public sealed record BackupTestResult(bool Success, string Message, string? SftpHostKey);

/// <summary>
/// Install-wide scheduled backup. Every call reads or writes the whole install's backup, which holds
/// every credential, so the surface is Admin-only like the export it schedules.
/// </summary>
[MutatingService]
public interface IScheduledBackupService
{
    /// <summary>The settings without secrets, and the last run.</summary>
    [RequireRole(Roles.Admin)]
    Task<ScheduledBackupView> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>Saves the settings and works out the next run.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.SettingsChanged, Category = AuditCategories.Settings, TargetType = "scheduled_backup", InstanceScoped = true)]
    Task<ScheduledBackupView> SaveAsync(ScheduledBackupForm form, CancellationToken cancellationToken = default);

    /// <summary>Writes, lists, and deletes a small test file at the destination in the form, saved or not.</summary>
    [RequireRole(Roles.Admin)]
    Task<BackupTestResult> TestAsync(ScheduledBackupForm form, CancellationToken cancellationToken = default);

    /// <summary>Runs a Full backup to the saved destination now.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.DbExported, Category = AuditCategories.Settings, TargetType = "config_archive", InstanceScoped = true)]
    Task<ScheduledBackupStatus> RunNowAsync(CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class ScheduledBackupService : IScheduledBackupService
{
    private readonly ScheduledBackupStore _store;
    private readonly ScheduledBackupRunner _runner;
    private readonly IAuditContext _auditContext;

    public ScheduledBackupService(ScheduledBackupStore store, ScheduledBackupRunner runner, IAuditContext auditContext)
    {
        _store = store;
        _runner = runner;
        _auditContext = auditContext;
    }

    /// <inheritdoc />
    public async Task<ScheduledBackupView> GetAsync(CancellationToken cancellationToken = default)
    {
        var settings = await _store.LoadSettingsAsync(cancellationToken);
        var status = await _store.LoadStatusAsync(cancellationToken);
        return View(settings, status);
    }

    /// <inheritdoc />
    public async Task<ScheduledBackupView> SaveAsync(ScheduledBackupForm form, CancellationToken cancellationToken = default)
    {
        var stored = await _store.LoadSettingsAsync(cancellationToken);
        var next = Merge(form, stored);
        Validate(next);
        if (next.Enabled && next.Destination == BackupDestinationType.Sftp && next.SftpAuth == SftpAuthMethod.ManagedKey
            && !await _store.HasManagedKeyAsync(cancellationToken))
            throw new InvalidOperationException("Generate or upload a Managed SSH Key before turning on scheduled backups.");

        await _store.SaveSettingsAsync(next, cancellationToken);
        var status = await _store.LoadStatusAsync(cancellationToken);
        status.NextRunAt = ScheduledBackupSchedule.NextRun(next, DateTime.UtcNow);
        await _store.SaveStatusAsync(status, cancellationToken);

        _auditContext.SetDetails(new
        {
            next.Enabled,
            Frequency = next.Frequency.ToString(),
            Time = $"{next.Hour:00}:{next.Minute:00}",
            next.TimeZoneId,
            Destination = next.Destination.ToString(),
            next.Keep,
            SftpAuth = next.SftpAuth.ToString(),
            SftpPasswordChanged = form.SftpPassword != null,
            SftpPrivateKeyChanged = form.SftpPrivateKey != null,
            SftpPrivateKeyPassphraseChanged = form.SftpPrivateKeyPassphrase != null,
            next.IncludeCredentialKey,
            S3SecretKeyChanged = form.S3SecretKey != null,
        });
        return View(next, status);
    }

    /// <inheritdoc />
    public async Task<BackupTestResult> TestAsync(ScheduledBackupForm form, CancellationToken cancellationToken = default)
    {
        try
        {
            var settings = Merge(form, await _store.LoadSettingsAsync(cancellationToken));
            var secrets = await _store.SecretsForAsync(settings, cancellationToken);
            using var destination = BackupDestinationFactory.Create(settings, secrets);
            await destination.WriteAsync(BackupDestinationFactory.TestFileName, "Network Optimizer backup test"u8.ToArray(), cancellationToken);
            var found = (await destination.ListAsync(cancellationToken)).Contains(BackupDestinationFactory.TestFileName);
            await destination.DeleteAsync(BackupDestinationFactory.TestFileName, cancellationToken);

            var hostKey = (destination as SftpBackupDestination)?.SeenHostKey;
            return found
                ? new BackupTestResult(true, $"Wrote and deleted a test file in {destination.Describe}", hostKey)
                : new BackupTestResult(false, $"Wrote a test file to {destination.Describe} but could not list it back", hostKey);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new BackupTestResult(false, ex.Message, null);
        }
    }

    /// <inheritdoc />
    public async Task<ScheduledBackupStatus> RunNowAsync(CancellationToken cancellationToken = default)
    {
        var status = await _runner.RunAsync(scheduled: false, cancellationToken);
        var settings = await _store.LoadSettingsAsync(cancellationToken);
        _auditContext.SetDetails(new
        {
            Scheduled = false,
            settings.IncludeCredentialKey,
            Succeeded = status.LastSucceeded == true,
            File = status.LastFileName,
            status.LastSizeBytes,
            Error = status.LastError,
        });
        if (status.LastSucceeded != true)
            throw new InvalidOperationException(status.LastError ?? "The backup failed.");
        return status;
    }

    /// <summary>
    /// The form over the stored settings: a null secret keeps the stored one, and a changed SFTP host or
    /// port drops the pinned host key unless the form brings the one its test saw. A blank key on the same
    /// server keeps the stored pin (a run may have pinned it since the page loaded) unless the form forgets it.
    /// </summary>
    /// <exception cref="InvalidOperationException">A new private key does not parse, or its passphrase is wrong.</exception>
    internal ScheduledBackupSettings Merge(ScheduledBackupForm form, ScheduledBackupSettings stored)
    {
        var next = form.Settings.Clone();
        next.Keep = Math.Clamp(next.Keep, 1, 365);
        next.SftpPasswordProtected = form.SftpPassword switch
        {
            null => stored.SftpPasswordProtected,
            "" => null,
            var password => _store.Protect(password)
        };
        if (form.SftpPrivateKey == null)
        {
            next.SftpPrivateKeyProtected = stored.SftpPrivateKeyProtected;
            next.SftpPrivateKeyPassphraseProtected = stored.SftpPrivateKeyPassphraseProtected;
            // A new passphrase alone corrects the saved key's: checked against that key, so a wrong one is refused.
            if (!string.IsNullOrEmpty(form.SftpPrivateKeyPassphrase) && _store.Decrypt(stored.SftpPrivateKeyProtected) is { } storedKey)
            {
                try
                {
                    SshKeyService.DerivePublicHalf(storedKey, form.SftpPrivateKeyPassphrase);
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException("That passphrase does not open the saved key.", ex);
                }
                next.SftpPrivateKeyPassphraseProtected = _store.Protect(form.SftpPrivateKeyPassphrase);
            }
        }
        else if (string.IsNullOrWhiteSpace(form.SftpPrivateKey))
        {
            next.SftpPrivateKeyProtected = null;
            next.SftpPrivateKeyPassphraseProtected = null;
        }
        else
        {
            // Parsed as the Managed SSH Key upload parses it, so a key saved here is one SFTP can sign in with.
            SshKeyService.DerivePublicHalf(form.SftpPrivateKey, form.SftpPrivateKeyPassphrase);
            next.SftpPrivateKeyProtected = _store.Protect(form.SftpPrivateKey);
            next.SftpPrivateKeyPassphraseProtected = string.IsNullOrEmpty(form.SftpPrivateKeyPassphrase)
                ? null
                : _store.Protect(form.SftpPrivateKeyPassphrase);
        }
        next.S3SecretKeyProtected = form.S3SecretKey switch
        {
            null => stored.S3SecretKeyProtected,
            "" => null,
            var secret => _store.Protect(secret)
        };

        var sameServer = string.Equals(next.SftpHost?.Trim(), stored.SftpHost?.Trim(), StringComparison.OrdinalIgnoreCase)
            && next.SftpPort == stored.SftpPort;
        if (string.IsNullOrWhiteSpace(next.SftpHostKey))
            next.SftpHostKey = sameServer && !form.ForgetSftpHostKey ? stored.SftpHostKey : null;
        else if (!sameServer && next.SftpHostKey == stored.SftpHostKey)
            next.SftpHostKey = null;
        return next;
    }

    /// <summary>Refuses a schedule that is on but has nowhere to go.</summary>
    internal static void Validate(ScheduledBackupSettings settings)
    {
        if (!settings.Enabled) return;
        var missing = settings.Destination switch
        {
            BackupDestinationType.Folder when string.IsNullOrWhiteSpace(settings.FolderPath) => "a folder path",
            BackupDestinationType.Sftp when string.IsNullOrWhiteSpace(settings.SftpHost) => "the SFTP host",
            BackupDestinationType.Sftp when string.IsNullOrWhiteSpace(settings.SftpUsername) => "the SFTP username",
            BackupDestinationType.Sftp when settings.SftpAuth == SftpAuthMethod.Password && string.IsNullOrEmpty(settings.SftpPasswordProtected) => "the SFTP password",
            BackupDestinationType.Sftp when settings.SftpAuth == SftpAuthMethod.PrivateKey && string.IsNullOrEmpty(settings.SftpPrivateKeyProtected) => "the private key",
            BackupDestinationType.S3 when string.IsNullOrWhiteSpace(settings.S3Bucket) => "the bucket name",
            BackupDestinationType.S3 when string.IsNullOrWhiteSpace(settings.S3AccessKeyId) => "the access key ID",
            BackupDestinationType.S3 when string.IsNullOrEmpty(settings.S3SecretKeyProtected) => "the secret access key",
            _ => null
        };
        if (missing != null)
            throw new InvalidOperationException($"Enter {missing} before turning on scheduled backups.");
    }

    private ScheduledBackupView View(ScheduledBackupSettings settings, ScheduledBackupStatus status)
    {
        var safe = settings.Clone();
        safe.SftpPasswordProtected = null;
        safe.SftpPrivateKeyProtected = null;
        safe.SftpPrivateKeyPassphraseProtected = null;
        safe.S3SecretKeyProtected = null;
        return new ScheduledBackupView(
            safe,
            !string.IsNullOrEmpty(settings.SftpPasswordProtected),
            !string.IsNullOrEmpty(settings.SftpPrivateKeyProtected),
            !string.IsNullOrEmpty(settings.S3SecretKeyProtected),
            _runner.IsRunning,
            status);
    }
}
