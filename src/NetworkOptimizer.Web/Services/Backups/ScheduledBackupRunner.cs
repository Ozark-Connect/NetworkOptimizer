using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Auditing;

namespace NetworkOptimizer.Web.Services.Backups;

/// <summary>
/// Reads and writes the scheduled backup settings and status in the main database's SystemSettings,
/// and decrypts the secrets a destination needs. Install-wide: the main database, never a site's.
/// </summary>
public sealed class ScheduledBackupStore
{
    internal const string SettingsKey = "backup.schedule.v1";
    internal const string StatusKey = "backup.status.v1";

    private readonly IDbContextFactory<NetworkOptimizerDbContext> _dbFactory;
    private readonly ICredentialProtectionService _protection;

    public ScheduledBackupStore(IDbContextFactory<NetworkOptimizerDbContext> dbFactory, ICredentialProtectionService protection)
    {
        _dbFactory = dbFactory;
        _protection = protection;
    }

    public async Task<ScheduledBackupSettings> LoadSettingsAsync(CancellationToken ct = default) =>
        await ReadAsync<ScheduledBackupSettings>(SettingsKey, ct) ?? new ScheduledBackupSettings();

    public Task SaveSettingsAsync(ScheduledBackupSettings settings, CancellationToken ct = default) =>
        WriteAsync(SettingsKey, settings, ct);

    public async Task<ScheduledBackupStatus> LoadStatusAsync(CancellationToken ct = default) =>
        await ReadAsync<ScheduledBackupStatus>(StatusKey, ct) ?? new ScheduledBackupStatus();

    public Task SaveStatusAsync(ScheduledBackupStatus status, CancellationToken ct = default) =>
        WriteAsync(StatusKey, status, ct);

    public string Protect(string plaintext) => _protection.Encrypt(plaintext);

    /// <summary>The decrypted secrets for the settings' destination. The Managed SSH Key only when SFTP uses it.</summary>
    public async Task<BackupSecrets> SecretsForAsync(ScheduledBackupSettings settings, CancellationToken ct = default)
    {
        string? keyPem = null, keyPassphrase = null;
        if (settings.Destination == BackupDestinationType.Sftp && settings.SftpAuth == SftpAuthMethod.PrivateKey)
        {
            keyPem = Decrypt(settings.SftpPrivateKeyProtected);
            keyPassphrase = Decrypt(settings.SftpPrivateKeyPassphraseProtected);
        }
        else if (settings.Destination == BackupDestinationType.Sftp && settings.SftpAuth == SftpAuthMethod.ManagedKey)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var key = await db.SshKeys.AsNoTracking().FirstOrDefaultAsync(ct);
            if (key != null)
            {
                keyPem = _protection.Decrypt(key.PrivateKeyProtected);
                keyPassphrase = string.IsNullOrEmpty(key.PassphraseProtected) ? null : _protection.Decrypt(key.PassphraseProtected);
            }
        }

        return new BackupSecrets(
            Decrypt(settings.SftpPasswordProtected),
            keyPem,
            keyPassphrase,
            Decrypt(settings.S3SecretKeyProtected));
    }

    /// <summary>Whether the main site has a Managed SSH Key for SFTP to sign in with.</summary>
    public async Task<bool> HasManagedKeyAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.SshKeys.AsNoTracking().AnyAsync(ct);
    }

    /// <summary>Decrypts a stored secret. Null for none.</summary>
    public string? Decrypt(string? protectedValue) =>
        string.IsNullOrEmpty(protectedValue) ? null : _protection.Decrypt(protectedValue);

    private async Task<T?> ReadAsync<T>(string key, CancellationToken ct) where T : class
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, ct);
        if (string.IsNullOrEmpty(row?.Value)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(row.Value);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task WriteAsync<T>(string key, T value, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var json = JsonSerializer.Serialize(value);
        var row = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (row == null)
            db.SystemSettings.Add(new SystemSetting { Key = key, Value = json });
        else
        {
            row.Value = json;
            row.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Runs one Full backup to the configured destination, prunes old ones, and records the result. One run
/// at a time, whether the scheduler or Back Up Now started it.
/// </summary>
public sealed class ScheduledBackupRunner
{
    private readonly ConfigTransferService _transfer;
    private readonly ScheduledBackupStore _store;
    private readonly IAlertEventBus _alerts;
    private readonly IAuditLogger _audit;
    private readonly ILogger<ScheduledBackupRunner> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ScheduledBackupRunner(
        ConfigTransferService transfer,
        ScheduledBackupStore store,
        IAlertEventBus alerts,
        IAuditLogger audit,
        ILogger<ScheduledBackupRunner> logger)
    {
        _transfer = transfer;
        _store = store;
        _alerts = alerts;
        _audit = audit;
        _logger = logger;
    }

    public bool IsRunning => _gate.CurrentCount == 0;

    /// <summary>
    /// Backs up now. <paramref name="scheduled"/> marks a run nobody asked for: it raises the schedule alerts
    /// and is audited as the system, since no gated call is behind it.
    /// </summary>
    /// <exception cref="InvalidOperationException">A backup is already running.</exception>
    public async Task<ScheduledBackupStatus> RunAsync(bool scheduled, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct))
            throw new InvalidOperationException("A backup is already running.");

        try
        {
            var settings = await _store.LoadSettingsAsync(ct);
            var status = await _store.LoadStatusAsync(ct);
            var started = DateTime.UtcNow;
            var name = ScheduledBackupSchedule.FileName(started);
            string? destinationLabel = null;
            long size = 0;

            status.LastRunAt = started;
            status.LastWarning = null;
            try
            {
                var secrets = await _store.SecretsForAsync(settings, ct);
                using var destination = BackupDestinationFactory.Create(settings, secrets);
                destinationLabel = destination.Describe;

                var content = await _transfer.ExportAsync(ExportType.Full, settings.IncludeCredentialKey);
                size = content.LongLength;
                await destination.WriteAsync(name, content, ct);
                await PinHostKeyAsync(settings, destination, ct);
                status.LastWarning = await PruneAsync(destination, settings.Keep, ct);

                status.LastSucceeded = true;
                status.LastError = null;
                status.LastFileName = name;
                status.LastSizeBytes = size;
                _logger.LogInformation("Scheduled backup wrote {File} ({Size} bytes) to {Destination}", name, size, destinationLabel);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                status.LastSucceeded = false;
                status.LastError = ex.Message;
                _logger.LogWarning(ex, "Scheduled backup to {Destination} failed", destinationLabel ?? settings.Destination.ToString());
            }

            status.LastDestination = destinationLabel;
            // Read again: a schedule saved during the run must set the next slot, not the one this run started with.
            var current = await _store.LoadSettingsAsync(CancellationToken.None);
            status.NextRunAt = ScheduledBackupSchedule.NextRun(current, DateTime.UtcNow);
            await _store.SaveStatusAsync(status, CancellationToken.None);

            if (scheduled)
                await ReportScheduledRunAsync(settings, status, name, size);

            return status;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Pins the SFTP host key after the first good run when no test pinned one.</summary>
    private async Task PinHostKeyAsync(ScheduledBackupSettings settings, IBackupDestination destination, CancellationToken ct)
    {
        if (destination is not SftpBackupDestination { SeenHostKey: { } seen } || !string.IsNullOrEmpty(settings.SftpHostKey))
            return;

        var current = await _store.LoadSettingsAsync(ct);
        if (current.Destination != BackupDestinationType.Sftp || !string.IsNullOrEmpty(current.SftpHostKey)
            || !string.Equals(current.SftpHost, settings.SftpHost, StringComparison.OrdinalIgnoreCase))
            return;
        current.SftpHostKey = seen;
        await _store.SaveSettingsAsync(current, ct);
    }

    /// <summary>Deletes our oldest backups past the keep count. A failure here is a warning: the new backup is safe.</summary>
    private async Task<string?> PruneAsync(IBackupDestination destination, int keep, CancellationToken ct)
    {
        try
        {
            var stale = ScheduledBackupSchedule.ToDelete(await destination.ListAsync(ct), keep);
            foreach (var old in stale)
                await destination.DeleteAsync(old, ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Scheduled backup could not delete old backups");
            return $"Old backups could not be deleted: {ex.Message}";
        }
    }

    private async Task ReportScheduledRunAsync(ScheduledBackupSettings settings, ScheduledBackupStatus status, string name, long size)
    {
        var success = status.LastSucceeded == true;
        _audit.Log(AuditEventBuilder.FromSystem(
            AuditCategories.Settings, AuditActions.DbExported,
            outcome: success ? AuditOutcomes.Success : AuditOutcomes.Failure,
            targetType: "config_archive", targetName: success ? name : null,
            details: new { Scheduled = true, Destination = settings.Destination.ToString(), settings.IncludeCredentialKey, SizeBytes = success ? size : 0, Error = status.LastError }));

        try
        {
            await _alerts.PublishAsync(new AlertEvent
            {
                EventType = success ? "schedule.task_completed" : "schedule.task_failed",
                Severity = success ? AlertSeverity.Info : AlertSeverity.Error,
                Source = "schedule",
                Title = success ? "Scheduled backup completed" : "Scheduled backup failed",
                Message = success
                    ? $"{name} ({FormatSize(size)}) saved to {status.LastDestination}" + (status.LastWarning is { } w ? $". {w}" : "")
                    : status.LastError ?? "The backup failed with no error message",
                SourceUrl = "/settings#data-management"
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not publish the scheduled backup alert");
        }
    }

    internal static string FormatSize(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / (1024d * 1024):0.#} MB"
        : $"{Math.Max(1, bytes / 1024)} KB";
}

/// <summary>Starts the scheduled backup when its slot comes. A slot missed while the app was down runs at the next tick.</summary>
public sealed class ScheduledBackupScheduler : BackgroundService
{
    private readonly ScheduledBackupStore _store;
    private readonly ScheduledBackupRunner _runner;
    private readonly ILogger<ScheduledBackupScheduler> _logger;

    public ScheduledBackupScheduler(ScheduledBackupStore store, ScheduledBackupRunner runner, ILogger<ScheduledBackupScheduler> logger)
    {
        _store = store;
        _runner = runner;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await TickAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "Scheduled backup check failed");
                }
                await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var settings = await _store.LoadSettingsAsync(ct);
        if (!settings.Enabled || _runner.IsRunning) return;

        var status = await _store.LoadStatusAsync(ct);
        if (status.NextRunAt is not { } due)
        {
            status.NextRunAt = ScheduledBackupSchedule.NextRun(settings, DateTime.UtcNow);
            await _store.SaveStatusAsync(status, ct);
            return;
        }

        if (DateTime.UtcNow < due) return;
        try
        {
            await _runner.RunAsync(scheduled: true, ct);
        }
        catch (InvalidOperationException)
        {
            // Back Up Now started between the check and the run; it records its own result.
        }
    }
}
