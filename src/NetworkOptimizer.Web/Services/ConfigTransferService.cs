using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Export and import NetworkOptimizer configuration as encrypted .nopt files.
/// </summary>
public class ConfigTransferService : IConfigTransferService
{
    private readonly IDbContextFactory<NetworkOptimizerDbContext> _dbFactory;
    private readonly IHostApplicationLifetime _appLifetime;
    private readonly ILogger<ConfigTransferService> _logger;
    private readonly string _dataDirectory;
    private readonly string _sshKeysDirectory;
    private readonly string _tempDirectory;

    // The key the app reads (CredentialProtectionService), which is not always in the data folder:
    // Windows keeps it in LocalApplicationData, and NO_CREDENTIAL_KEY_FILE moves it anywhere.
    private readonly string _credentialKeyPath;

    // NO_CREDENTIAL_KEY_FILE is set: the operator supplies the key, so no archive carries it and no restore writes it.
    private readonly bool _keyManagedExternally;

    // The Data Protection key ring Program.cs persists, which signs sign-in cookies. Not in the data folder on Windows.
    private readonly string _keyRingDirectory;
    private readonly NetworkOptimizer.Web.Services.Auditing.IAuditLogger? _audit;

    // AES-256-CBC semi-obfuscation key (not real security - credential encryption is the real layer)
    private static readonly byte[] EncryptionKey =
    [
        0x4E, 0x65, 0x74, 0x4F, 0x70, 0x74, 0x69, 0x6D,
        0x69, 0x7A, 0x65, 0x72, 0x43, 0x6F, 0x6E, 0x66,
        0x69, 0x67, 0x54, 0x72, 0x61, 0x6E, 0x73, 0x66,
        0x65, 0x72, 0x4B, 0x65, 0x79, 0x21, 0x40, 0x23
    ];

    // Tables that contain history data (excluded from settings-only exports)
    private static readonly string[] HistoryTables =
    [
        "AuditResults",
        "DismissedIssues",
        "Iperf3Results",
        "SqmBaselines",
        "ClientSignalLogs"
    ];

    // Caches left out of every export: a restore refills them. The CrowdSec CTI cache records which
    // addresses this instance has seen, which an export has no reason to carry.
    private static readonly string[] CacheTables =
    [
        "CrowdSecReputations"
    ];

    // Pending import state
    private string? _pendingImportPath;
    private ImportPreview? _pendingPreview;

    public ConfigTransferService(
        IDbContextFactory<NetworkOptimizerDbContext> dbFactory,
        IHostApplicationLifetime appLifetime,
        ILogger<ConfigTransferService> logger,
        NetworkOptimizer.Web.Services.Auditing.IAuditLogger? audit = null)
        : this(dbFactory, appLifetime, logger, GetDataDirectory(), CredentialKeyFile.ActivePath, CredentialKeyFile.OverridePath != null,
            DataProtectionKeyRing.Path, audit)
    {
    }

    /// <summary>
    /// Test seam: the same service rooted at another data folder. The key path and key ring default to the data
    /// folder's <c>.credential_key</c> and <c>keys</c>; <paramref name="keyManagedExternally"/> stands for
    /// NO_CREDENTIAL_KEY_FILE being set.
    /// </summary>
    internal ConfigTransferService(
        IDbContextFactory<NetworkOptimizerDbContext> dbFactory,
        IHostApplicationLifetime appLifetime,
        ILogger<ConfigTransferService> logger,
        string dataDirectory,
        string? credentialKeyPath = null,
        bool keyManagedExternally = false,
        string? keyRingDirectory = null,
        NetworkOptimizer.Web.Services.Auditing.IAuditLogger? audit = null)
    {
        _audit = audit;
        _dbFactory = dbFactory;
        _appLifetime = appLifetime;
        _logger = logger;
        _dataDirectory = dataDirectory;
        _credentialKeyPath = credentialKeyPath ?? Path.Combine(dataDirectory, ".credential_key");
        _keyManagedExternally = keyManagedExternally;
        _keyRingDirectory = keyRingDirectory ?? Path.Combine(dataDirectory, "keys");
        _sshKeysDirectory = Path.Combine(Path.GetDirectoryName(_dataDirectory)!, "ssh-keys");
        _tempDirectory = Path.Combine(_dataDirectory, "temp");
    }

    /// <summary>The key file export reads and restore writes. Must be the one <c>CredentialProtectionService</c> reads.</summary>
    internal string CredentialKeyPath => _credentialKeyPath;

    /// <summary>NO_CREDENTIAL_KEY_FILE is set, so export and restore leave the key file alone.</summary>
    internal bool KeyManagedExternally => _keyManagedExternally;

    /// <summary>The key ring export reads and restore writes. Must be the one Program.cs persists Data Protection to.</summary>
    internal string KeyRingDirectory => _keyRingDirectory;

    private static string GetDataDirectory()
    {
        var isDocker = string.Equals(
            Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"),
            "true", StringComparison.OrdinalIgnoreCase);

        if (isDocker)
            return "/app/data";
        if (OperatingSystem.IsWindows())
            return Path.Combine(AppContext.BaseDirectory, "data");

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NetworkOptimizer");
    }

    /// <summary>
    /// Clean up any leftover temp files from previous sessions.
    /// </summary>
    public void CleanupTempFiles()
    {
        try
        {
            if (Directory.Exists(_tempDirectory))
            {
                Directory.Delete(_tempDirectory, recursive: true);
                _logger.LogInformation("Cleaned up config transfer temp directory");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clean up config transfer temp directory");
        }
    }

    /// <summary>
    /// Export configuration to an encrypted .nopt file.
    /// </summary>
    public async Task<byte[]> ExportAsync(ExportType type, bool includeCredentialKey = true)
    {
        _logger.LogInformation("Starting {Type} config export (credential key {Key})", type, includeCredentialKey ? "included" : "left out");
        _logger.LogDebug("Data directory: {DataDir}, Temp directory: {TempDir}", _dataDirectory, _tempDirectory);

        Directory.CreateDirectory(_tempDirectory);
        var tempDbPath = Path.Combine(_tempDirectory, $"export-{Guid.NewGuid()}.db");

        try
        {
            // VACUUM INTO creates a clean, standalone copy (no WAL/SHM files)
            // This is the only reliable way to copy a SQLite DB while it's in use
            var vacuumPath = tempDbPath.Replace('\\', '/');
            _logger.LogDebug("Creating DB copy via VACUUM INTO: {Path}", vacuumPath);
            await using (var db = await _dbFactory.CreateDbContextAsync())
            {
                var conn = db.Database.GetDbConnection();
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"VACUUM INTO @path";
                var param = cmd.CreateParameter();
                param.ParameterName = "@path";
                param.Value = vacuumPath;
                cmd.Parameters.Add(param);
                await cmd.ExecuteNonQueryAsync();
            }
            var dbFileSize = new FileInfo(tempDbPath).Length;
            _logger.LogDebug("DB copy created: {Size} bytes", dbFileSize);

            // Caches always go; history only for settings-only. Then vacuum.
            await PruneTablesAsync(tempDbPath, TablesToPrune(type));
            var prunedSize = new FileInfo(tempDbPath).Length;
            _logger.LogDebug("DB after pruning: {Size} bytes (was {OriginalSize})", prunedSize, dbFileSize);

            // Build the ZIP archive in memory
            using var zipStream = new MemoryStream();
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                // Add manifest
                var installKey = ReadInstallKey();
                var manifest = BuildManifest(type, tempDbPath);
                manifest.CredentialKeyId = installKey == null ? null : CredentialKeyFile.KeyId(installKey);
                _logger.LogDebug("Manifest built: {TableCount} tables, type={ExportType}", manifest.TableCounts?.Count, manifest.ExportType);
                var manifestEntry = archive.CreateEntry("manifest.json");
                await using (var writer = new StreamWriter(manifestEntry.Open()))
                {
                    await writer.WriteAsync(JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
                }

                // Add database
                var dbEntry = archive.CreateEntry("network_optimizer.db");
                await using (var dbStream = dbEntry.Open())
                await using (var sourceStream = File.OpenRead(tempDbPath))
                {
                    await sourceStream.CopyToAsync(dbStream);
                }

                // Add per-site databases (multi-site installs). Single-site installs
                // have no sites/ directory, so this is a no-op and the archive is
                // byte-identical to the pre-multi-site format.
                await AddSiteDatabasesToArchiveAsync(archive, type);

                await AddKeysToArchiveAsync(archive, includeCredentialKey, installKey);

                // Full export only: include floor plans and every site's Change Control store
                if (type == ExportType.Full)
                {
                    var fpDir = Path.Combine(_dataDirectory, "floor-plans");
                    _logger.LogDebug("Including floor-plans from {Path} (exists={Exists})", fpDir, Directory.Exists(fpDir));
                    await AddDirectoryToArchiveAsync(archive, fpDir, "floor-plans");
                    await AddChangeControlToArchiveAsync(archive);
                }
            }

            // Encrypt the ZIP
            zipStream.Position = 0;
            _logger.LogDebug("ZIP archive size before encryption: {Size} bytes", zipStream.Length);
            var encrypted = Encrypt(zipStream.ToArray());

            _logger.LogInformation("Export complete: {Size} bytes ({Type})", encrypted.Length, type);
            return encrypted;
        }
        finally
        {
            // Clean up temp DB
            try { File.Delete(tempDbPath); } catch { /* ignore */ }
            // Also delete WAL/SHM files that SQLite may have created
            try { File.Delete(tempDbPath + "-wal"); } catch { /* ignore */ }
            try { File.Delete(tempDbPath + "-shm"); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// Validate an uploaded .nopt file and return a preview without applying it.
    /// </summary>
    public async Task<ImportPreview> ValidateImportAsync(Stream uploadStream)
    {
        _logger.LogDebug("Starting import validation");
        Directory.CreateDirectory(_tempDirectory);
        var importPath = Path.Combine(_tempDirectory, $"import-{Guid.NewGuid()}.nopt");

        // Save uploaded file
        await using (var fileStream = File.Create(importPath))
        {
            await uploadStream.CopyToAsync(fileStream);
        }
        var uploadSize = new FileInfo(importPath).Length;
        _logger.LogDebug("Saved uploaded file: {Size} bytes at {Path}", uploadSize, importPath);

        try
        {
            // Decrypt and read manifest
            _logger.LogDebug("Decrypting .nopt file");
            var encrypted = await File.ReadAllBytesAsync(importPath);
            var decrypted = Decrypt(encrypted);
            _logger.LogDebug("Decrypted: {EncryptedSize} bytes -> {DecryptedSize} bytes", encrypted.Length, decrypted.Length);

            using var zipStream = new MemoryStream(decrypted);
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
            _logger.LogDebug("ZIP archive contains {Count} entries: {Entries}",
                archive.Entries.Count, string.Join(", ", archive.Entries.Select(e => e.FullName)));

            var manifestEntry = archive.GetEntry("manifest.json")
                ?? throw new InvalidOperationException("Invalid .nopt file: missing manifest");

            await using var manifestStream = manifestEntry.Open();
            var manifest = await JsonSerializer.DeserializeAsync<ExportManifest>(manifestStream,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidOperationException("Invalid .nopt file: corrupt manifest");

            _logger.LogDebug("Manifest: version={Version}, type={Type}, date={Date}, tables={TableCount}",
                manifest.AppVersion, manifest.ExportType, manifest.ExportDate, manifest.TableCounts?.Count);

            // Version compatibility check
            var currentVersion = GetAppVersion();
            var isCompatible = IsVersionCompatible(manifest.AppVersion, currentVersion);
            _logger.LogDebug("Version check: export={ExportVersion}, current={CurrentVersion}, compatible={Compatible}",
                manifest.AppVersion, currentVersion, isCompatible);

            var preview = new ImportPreview
            {
                ExportDate = manifest.ExportDate,
                ExportType = manifest.ExportType,
                AppVersion = manifest.AppVersion,
                CurrentAppVersion = currentVersion,
                IsCompatible = isCompatible,
                TableCounts = manifest.TableCounts ?? new Dictionary<string, int>(),
                HasCredentialKey = archive.GetEntry(".credential_key") != null,
                ManifestNamesCredentialKey = manifest.CredentialKeyId != null,
                CredentialKeyId = manifest.CredentialKeyId ?? await ArchiveKeyIdAsync(archive),
                InstallCredentialKeyId = ReadInstallKey() is { } installKey ? CredentialKeyFile.KeyId(installKey) : null,
                CredentialKeyManagedExternally = _keyManagedExternally,
                HasFloorPlans = archive.Entries.Any(e => e.FullName.StartsWith("floor-plans/")),
                HasDataProtectionKeys = archive.Entries.Any(e => e.FullName.StartsWith("keys/")),
                HasSshKeys = archive.Entries.Any(e => e.FullName.StartsWith("ssh-keys/")),
                HasChangeControl = archive.Entries.Any(e => IsChangeControlEntry(e.FullName)),
                SiteDatabaseCount = archive.Entries.Count(e =>
                    e.FullName.StartsWith("sites/") && e.FullName.EndsWith("/network_optimizer.db"))
            };
            _logger.LogDebug("Preview: credentialKey={HasKey}, floorPlans={HasFP}, dataProtectionKeys={HasKeys}, sshKeys={HasSsh}",
                preview.HasCredentialKey, preview.HasFloorPlans, preview.HasDataProtectionKeys, preview.HasSshKeys);

            // Store pending state
            _pendingImportPath = importPath;
            _pendingPreview = preview;

            _logger.LogInformation("Import validation complete: {Type} export from {Version} ({Date})",
                preview.ExportType, preview.AppVersion, preview.ExportDate);
            return preview;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Import validation failed");
            // Clean up on error
            try { File.Delete(importPath); } catch { /* ignore */ }
            throw;
        }
    }

    /// <summary>
    /// Apply the previously validated import.
    /// </summary>
    public async Task ApplyImportAsync(string? credentialKey = null, bool withoutCredentialKey = false)
    {
        if (_pendingImportPath == null || _pendingPreview == null)
            throw new InvalidOperationException("No pending import to apply");

        if (!File.Exists(_pendingImportPath))
            throw new InvalidOperationException("Pending import file not found");

        // Checked before anything is replaced: a wrong or missing key must not leave a half-restored install.
        var suppliedKey = SuppliedKeyFor(_pendingPreview, credentialKey, withoutCredentialKey);

        _logger.LogInformation("Applying {Type} config import from {Version}",
            _pendingPreview.ExportType, _pendingPreview.AppVersion);

        var stagingDir = Path.Combine(_tempDirectory, $"staging-{Guid.NewGuid()}");
        Directory.CreateDirectory(stagingDir);
        _logger.LogDebug("Staging directory: {StagingDir}", stagingDir);

        try
        {
            // Decrypt and extract
            _logger.LogDebug("Decrypting pending import: {Path}", _pendingImportPath);
            var encrypted = await File.ReadAllBytesAsync(_pendingImportPath);
            var decrypted = Decrypt(encrypted);
            _logger.LogDebug("Decrypted: {Size} bytes", decrypted.Length);

            using var zipStream = new MemoryStream(decrypted);
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);

            // Extract everything to staging
            _logger.LogDebug("Extracting {Count} entries to staging", archive.Entries.Count);
            archive.ExtractToDirectory(stagingDir);

            var importedDbPath = Path.Combine(stagingDir, "network_optimizer.db");
            if (!File.Exists(importedDbPath))
                throw new InvalidOperationException("Import archive missing database file");

            var importedDbSize = new FileInfo(importedDbPath).Length;
            _logger.LogDebug("Imported DB size: {Size} bytes", importedDbSize);

            // Read before any database is replaced: the staged copies are what the check opens.
            var keepInstallKey = InstallKeyReadsOlderBackup(stagingDir, _pendingPreview);

            // Without the key, the restored two-factor secrets cannot be read: clear them so each account can sign
            // in with its password and set two-factor up again, rather than be held at a code it cannot check.
            var twoFactorCleared = ClearsTwoFactor(_pendingPreview, suppliedKey, withoutCredentialKey)
                ? ClearTwoFactor(importedDbPath)
                : [];

            // Every site before any database is replaced: a failure here leaves the install as it was.
            if (_pendingPreview.ExportType == "SettingsOnly")
                await KeepHistoryAsync(stagingDir);

            var targetDbPath = Path.Combine(_dataDirectory, "network_optimizer.db");
            _logger.LogDebug("Replacing DB: {Target}", targetDbPath);
            ReplaceDatabaseFile(importedDbPath, targetDbPath);
            _logger.LogDebug("DB replaced successfully");
            AuditTwoFactorCleared(twoFactorCleared);

            // Restore per-site databases from the archive (multi-site installs). Sites
            // present on this machine but absent from the archive are left untouched;
            // the archive is additive, never destructive.
            RestoreSiteDatabases(stagingDir);
            RestoreChangeControl(stagingDir);

            await RestoreCredentialKeyAsync(stagingDir, suppliedKey, keepInstallKey);

            // Replace floor plans (full export only - they'd only exist in full exports)
            var importedFloorPlans = Path.Combine(stagingDir, "floor-plans");
            if (Directory.Exists(importedFloorPlans))
            {
                var fpFiles = Directory.GetFiles(importedFloorPlans, "*", SearchOption.AllDirectories);
                _logger.LogDebug("Replacing floor-plans: {Count} files", fpFiles.Length);
                var targetFloorPlans = Path.Combine(_dataDirectory, "floor-plans");
                if (Directory.Exists(targetFloorPlans))
                    Directory.Delete(targetFloorPlans, recursive: true);
                CopyDirectory(importedFloorPlans, targetFloorPlans);
            }
            else
            {
                _logger.LogDebug("No floor-plans in import archive");
            }

            RestoreKeyRing(stagingDir);

            // Copy SSH keys into existing directory (may be a Docker mount point)
            var importedSshKeys = Path.Combine(stagingDir, "ssh-keys");
            if (Directory.Exists(importedSshKeys))
            {
                var sshKeyFiles = Directory.GetFiles(importedSshKeys, "*", SearchOption.AllDirectories);
                _logger.LogDebug("Copying SSH keys: {Count} files", sshKeyFiles.Length);
                foreach (var file in sshKeyFiles)
                {
                    var targetPath = Path.Combine(_sshKeysDirectory, Path.GetFileName(file));
                    File.Copy(file, targetPath, overwrite: true);
                }
            }
            else
            {
                _logger.LogDebug("No SSH keys in import archive");
            }

            _logger.LogInformation("Config import applied successfully, scheduling restart");

            // Clean up
            _pendingImportPath = null;
            _pendingPreview = null;
            CleanupTempFiles();

            // Schedule app restart after a short delay to let the HTTP response go out
            _ = Task.Run(async () =>
            {
                await Task.Delay(500);
                _logger.LogInformation("Restarting application after config import");
                _appLifetime.StopApplication();
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to apply config import");
            throw;
        }
        finally
        {
            // Clean up staging (but not pending file, in case we need to retry)
            try { Directory.Delete(stagingDir, recursive: true); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// Cancel a pending import and clean up temp files.
    /// </summary>
    public Task CancelPendingImportAsync()
    {
        if (_pendingImportPath != null)
        {
            try { File.Delete(_pendingImportPath); } catch { /* ignore */ }
        }
        _pendingImportPath = null;
        _pendingPreview = null;
        return Task.CompletedTask;
    }

    private static IEnumerable<string> TablesToPrune(ExportType type) =>
        type == ExportType.SettingsOnly ? CacheTables.Concat(HistoryTables) : CacheTables;

    /// <summary>
    /// Connection string for a temp or staged copy that this service reads or deletes with File IO next.
    /// Never pooled: a pooled connection keeps its write handle after dispose, and on Windows that
    /// handle makes the next File.OpenRead or File.Delete of the file fail with a sharing violation.
    /// </summary>
    internal static string UnpooledConnectionString(string dbPath, bool readOnly = false) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = false,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate
        }.ToString();

    internal async Task PruneTablesAsync(string dbPath, IEnumerable<string> tables)
    {
        _logger.LogDebug("Pruning tables from temp DB copy: {Path}", dbPath);
        await using var conn = new SqliteConnection(UnpooledConnectionString(dbPath));
        await conn.OpenAsync();

        // Switch out of WAL mode so VACUUM produces a single clean file
        await using (var walCmd = conn.CreateCommand())
        {
            walCmd.CommandText = "PRAGMA journal_mode=DELETE";
            await walCmd.ExecuteNonQueryAsync();
        }

        foreach (var table in tables)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM [{table}]";
            try
            {
                var deleted = await cmd.ExecuteNonQueryAsync();
                _logger.LogDebug("Pruned {Table}: {Count} rows deleted", table, deleted);
            }
            catch (SqliteException ex)
            {
                _logger.LogDebug("Skipped pruning {Table} (may not exist): {Error}", table, ex.Message);
            }
        }

        _logger.LogDebug("Running VACUUM on pruned DB");
        await using var vacuumCmd = conn.CreateCommand();
        vacuumCmd.CommandText = "VACUUM";
        await vacuumCmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Directory holding the per-site databases (one subfolder per non-default site).
    /// Mirrors <see cref="SiteDatabasePaths"/>; the default site lives in the main DB.
    /// </summary>
    private string SitesRoot => Path.Combine(_dataDirectory, "sites");

    /// <summary>
    /// Adds every non-default site's database to the archive under
    /// sites/{slug}/network_optimizer.db, using the same VACUUM INTO snapshot + optional
    /// history pruning as the main database. No-op when there are no site databases.
    /// </summary>
    private async Task AddSiteDatabasesToArchiveAsync(ZipArchive archive, ExportType type)
    {
        if (!Directory.Exists(SitesRoot)) return;

        foreach (var siteDir in Directory.GetDirectories(SitesRoot))
        {
            var slug = Path.GetFileName(siteDir);
            var siteDbPath = Path.Combine(siteDir, "network_optimizer.db");
            if (!File.Exists(siteDbPath)) continue;

            var tempCopy = Path.Combine(_tempDirectory, $"export-site-{slug}-{Guid.NewGuid()}.db");
            try
            {
                await VacuumIntoAsync(siteDbPath, tempCopy);
                await PruneTablesAsync(tempCopy, TablesToPrune(type));

                var entry = archive.CreateEntry($"sites/{slug}/network_optimizer.db");
                await using var entryStream = entry.Open();
                await using var fileStream = File.OpenRead(tempCopy);
                await fileStream.CopyToAsync(entryStream);
                _logger.LogDebug("Added site DB to archive: {Slug} ({Size} bytes)", slug, new FileInfo(tempCopy).Length);
            }
            finally
            {
                try { File.Delete(tempCopy); } catch { /* ignore */ }
                try { File.Delete(tempCopy + "-wal"); } catch { /* ignore */ }
                try { File.Delete(tempCopy + "-shm"); } catch { /* ignore */ }
            }
        }
    }

    /// <summary>
    /// Restores per-site databases from the staging directory. For settings-only imports,
    /// <see cref="KeepHistoryAsync"/> has already put each site's existing history in its staged copy.
    /// Sites absent from the archive are left untouched.
    /// </summary>
    private void RestoreSiteDatabases(string stagingDir)
    {
        var stagedSitesRoot = Path.Combine(stagingDir, "sites");
        if (!Directory.Exists(stagedSitesRoot)) return;

        foreach (var siteDir in Directory.GetDirectories(stagedSitesRoot))
        {
            var slug = Path.GetFileName(siteDir);
            var importedDbPath = Path.Combine(siteDir, "network_optimizer.db");
            if (!File.Exists(importedDbPath)) continue;

            var targetDir = Path.Combine(SitesRoot, slug);
            var targetDbPath = Path.Combine(targetDir, "network_optimizer.db");

            Directory.CreateDirectory(targetDir);
            ReplaceDatabaseFile(importedDbPath, targetDbPath);
            _logger.LogDebug("Restored site DB: {Slug}", slug);
        }
    }

    /// <summary>
    /// Puts a staged database in place of a live one the app still has open. The copy lands beside the target first;
    /// only then go the target's WAL and SHM (SQLite would replay the old WAL onto the new file). Deleted before a copy
    /// that then failed, they left the running app without its WAL: disk I/O errors and uncheckpointed writes lost.
    /// Outside Windows the copy is renamed over the target, since on macOS File.Copy over it needs an exclusive lock
    /// that the app's own SQLite locks refuse. Windows refuses a rename over an open file, so it copies in place.
    /// </summary>
    internal static void ReplaceDatabaseFile(string sourcePath, string targetPath)
    {
        var staged = targetPath + ".importing";
        File.Copy(sourcePath, staged, overwrite: true);
        try
        {
            File.Delete(targetPath + "-wal");
            File.Delete(targetPath + "-shm");
            if (OperatingSystem.IsWindows())
                File.Copy(staged, targetPath, overwrite: true);
            else
                File.Move(staged, targetPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(staged); } catch { /* ignore */ }
        }
    }

    private static async Task VacuumIntoAsync(string sourceDbPath, string destPath)
    {
        var dest = destPath.Replace('\\', '/');
        await using var conn = new SqliteConnection($"Data Source={sourceDbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "VACUUM INTO @path";
        var param = cmd.CreateParameter();
        param.ParameterName = "@path";
        param.Value = dest;
        cmd.Parameters.Add(param);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Settings-only restore: copies this install's history into each staged database, the main one and every
    /// managed site's. A site that is new here has none. Throws when any history cannot be copied.
    /// </summary>
    internal async Task KeepHistoryAsync(string stagingDir)
    {
        foreach (var stagedDbPath in StagedDatabases(stagingDir))
        {
            var liveDbPath = Path.Combine(_dataDirectory, Path.GetRelativePath(stagingDir, stagedDbPath));
            if (!File.Exists(liveDbPath)) continue;

            // Migrated before the copy, never left to the restart: an older backup lacks the newer history
            // columns, and data migrations would run a second time over rows this version already converted.
            MigrateStagedDatabase(stagedDbPath);
            await PreserveHistoryAsync(stagedDbPath, liveDbPath);
        }
    }

    private void MigrateStagedDatabase(string stagedDbPath)
    {
        _logger.LogDebug("Migrating staged DB {Path} to this version's schema", stagedDbPath);
        var options = new DbContextOptionsBuilder<NetworkOptimizerDbContext>()
            .UseSqlite(UnpooledConnectionString(stagedDbPath))
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning))
            .Options;
        using var db = new NetworkOptimizerDbContext(options);
        NetworkOptimizer.Storage.MigrationSafety.MigrateWithFriendlyErrors(db);
    }

    /// <summary>
    /// Copies the history tables of <paramref name="currentDbPath"/> into the imported database, whose own are
    /// empty in a settings-only export. Throws when a table cannot be copied.
    /// </summary>
    internal async Task PreserveHistoryAsync(string importedDbPath, string currentDbPath)
    {
        _logger.LogDebug("Preserving history: attaching current DB {CurrentDb} to imported DB {ImportedDb}",
            currentDbPath, importedDbPath);

        await using var conn = new SqliteConnection(UnpooledConnectionString(importedDbPath));
        await conn.OpenAsync();

        // Attach the current database
        await using (var attachCmd = conn.CreateCommand())
        {
            attachCmd.CommandText = $"ATTACH DATABASE @path AS current_db";
            attachCmd.Parameters.AddWithValue("@path", currentDbPath);
            await attachCmd.ExecuteNonQueryAsync();
        }
        _logger.LogDebug("Current DB attached successfully");

        // Copy history tables from current DB into the imported DB
        foreach (var table in HistoryTables)
        {
            var currentColumns = await ColumnNamesAsync(conn, "current_db", table);
            if (currentColumns.Count == 0)
            {
                _logger.LogDebug("No {Table} table in the current DB: nothing to preserve", table);
                continue;
            }

            // By name, never SELECT *: that copies by position, and column order can differ between databases.
            // Only a backup from a newer version has columns this one lacks; those take their defaults.
            var importedColumns = await ColumnNamesAsync(conn, "main", table);
            var columns = string.Join(", ", currentColumns.Where(importedColumns.Contains).Select(c => $"[{c}]"));

            // Never catch a failure or use OR IGNORE here: either one drops history the restore promises to
            // keep. Throwing stops the restore before it replaces anything.
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"INSERT INTO main.[{table}] ({columns}) SELECT {columns} FROM current_db.[{table}]";
            var inserted = await cmd.ExecuteNonQueryAsync();
            _logger.LogDebug("Preserved {Table}: {Count} rows copied from current DB", table, inserted);
        }

        await using (var detachCmd = conn.CreateCommand())
        {
            detachCmd.CommandText = "DETACH DATABASE current_db";
            await detachCmd.ExecuteNonQueryAsync();
        }
        _logger.LogDebug("History preservation complete, current DB detached");
    }

    /// <summary>A table's columns in one attached database, empty when it has no such table.</summary>
    private static async Task<HashSet<string>> ColumnNamesAsync(SqliteConnection conn, string schema, string table)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM pragma_table_info(@table, @schema)";
        cmd.Parameters.AddWithValue("@table", table);
        cmd.Parameters.AddWithValue("@schema", schema);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            names.Add(reader.GetString(0));
        return names;
    }

    /// <summary>The key this install reads, or null when there is none yet.</summary>
    private byte[]? ReadInstallKey()
    {
        try
        {
            return File.Exists(_credentialKeyPath) ? File.ReadAllBytes(_credentialKeyPath) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read the credential key at {Path}", _credentialKeyPath);
            return null;
        }
    }

    /// <summary>
    /// The key the app reads, unless the user leaves it out or the operator supplies it. The Data Protection key
    /// ring and the mounted SSH key files go only with the credential key: the ring signs sign-in cookies and the
    /// SSH files are raw private keys. Without them a restore on a new install signs everyone out once.
    /// </summary>
    internal async Task AddKeysToArchiveAsync(ZipArchive archive, bool includeCredentialKey, byte[]? installKey)
    {
        if (includeCredentialKey && !_keyManagedExternally && installKey != null)
        {
            _logger.LogDebug("Including the credential key from {Path}", _credentialKeyPath);
            var keyEntry = archive.CreateEntry(".credential_key");
            await using var keyStream = keyEntry.Open();
            await keyStream.WriteAsync(installKey);
        }
        else
        {
            _logger.LogDebug("Credential key not included (requested={Requested}, external={External}, found={Found})",
                includeCredentialKey, _keyManagedExternally, installKey != null);
        }

        if (!includeCredentialKey)
        {
            _logger.LogDebug("Data protection keys and SSH keys not included (credential key left out)");
            return;
        }

        _logger.LogDebug("Including data protection keys from {Path} (exists={Exists})", _keyRingDirectory, Directory.Exists(_keyRingDirectory));
        await AddDirectoryToArchiveAsync(archive, _keyRingDirectory, "keys");
        _logger.LogDebug("Including SSH keys from {Path} (exists={Exists})", _sshKeysDirectory, Directory.Exists(_sshKeysDirectory));
        await AddDirectoryToArchiveAsync(archive, _sshKeysDirectory, "ssh-keys");
    }

    /// <summary>
    /// Writes the credential key the app reads, from the archive or else the key the user supplied. Never when
    /// the operator supplies the key file: the app does not read the default path then. Never when
    /// <paramref name="keepInstallKey"/>: an older backup's data reads with this install's key.
    /// </summary>
    internal async Task RestoreCredentialKeyAsync(string stagingDir, byte[]? suppliedKey, bool keepInstallKey = false)
    {
        var importedKeyPath = Path.Combine(stagingDir, ".credential_key");
        var restoredKey = File.Exists(importedKeyPath) ? await File.ReadAllBytesAsync(importedKeyPath) : suppliedKey;
        if (keepInstallKey)
        {
            _logger.LogDebug("Credential key not replaced: this install's key reads the backup's data");
        }
        else if (restoredKey != null && !_keyManagedExternally)
        {
            _logger.LogDebug("Replacing the credential key at {Path}", _credentialKeyPath);
            CredentialKeyFile.Write(_credentialKeyPath, restoredKey);
        }
        else
        {
            _logger.LogDebug("Credential key not replaced (in archive or supplied={Has}, external={External})",
                restoredKey != null, _keyManagedExternally);
        }
    }

    /// <summary>
    /// Replaces the Data Protection key ring with the archive's. A backup without one (the credential key left out)
    /// leaves this install's ring, so its sessions survive a restore on the same install.
    /// </summary>
    internal void RestoreKeyRing(string stagingDir)
    {
        var importedKeys = Path.Combine(stagingDir, "keys");
        if (!Directory.Exists(importedKeys))
        {
            _logger.LogDebug("No data protection keys in import archive; {Path} left as it is", _keyRingDirectory);
            return;
        }

        var keyFiles = Directory.GetFiles(importedKeys, "*", SearchOption.AllDirectories);
        _logger.LogDebug("Replacing data protection keys at {Path}: {Count} files", _keyRingDirectory, keyFiles.Length);
        if (Directory.Exists(_keyRingDirectory))
            Directory.Delete(_keyRingDirectory, recursive: true);
        CopyDirectory(importedKeys, _keyRingDirectory);
    }

    /// <summary>
    /// For an older backup (its manifest names no key) that carries a key: whether this install's key decrypts any
    /// <c>ENC:</c> value in the backup's databases. If it does, the backup's data was written under this install's
    /// key and the key it carries is stale: an older Windows restore left one in the data folder, and exports
    /// copied it. Any one value is enough, since such a database also holds values under the stale key.
    /// </summary>
    internal bool InstallKeyReadsOlderBackup(string stagingDir, ImportPreview preview)
    {
        if (preview.ManifestNamesCredentialKey || _keyManagedExternally)
        {
            _logger.LogDebug("Stale key check skipped (manifest names the key={Named}, external={External})",
                preview.ManifestNamesCredentialKey, _keyManagedExternally);
            return false;
        }

        var archiveKeyPath = Path.Combine(stagingDir, ".credential_key");
        if (!File.Exists(archiveKeyPath))
        {
            _logger.LogDebug("Stale key check skipped: the backup carries no credential key");
            return false;
        }

        var archiveKey = File.ReadAllBytes(archiveKeyPath);
        var installKey = ReadInstallKey();
        var archiveId = archiveKey.Length == 0 ? "(empty)" : CredentialKeyFile.KeyId(archiveKey);
        if (installKey == null || installKey.AsSpan().SequenceEqual(archiveKey))
        {
            _logger.LogDebug("Stale key check skipped: backup key {BackupKey}, install key {InstallKey}",
                archiveId, installKey == null ? "(none)" : "the same");
            return false;
        }

        var installId = CredentialKeyFile.KeyId(installKey);
        _logger.LogDebug("Stale key check: backup key {BackupKey}, install key {InstallKey}", archiveId, installId);

        var aesKey = CredentialProtectionService.DeriveAesKey(installKey);
        var databases = StagedDatabases(stagingDir).ToList();
        var tried = 0;
        foreach (var dbPath in databases)
        {
            var relative = Path.GetRelativePath(stagingDir, dbPath);
            foreach (var (table, column, value) in EncryptedValues(dbPath))
            {
                tried++;
                if (!CredentialProtectionService.TryDecrypt(aesKey, value)) continue;

                _logger.LogDebug("Stale key check: install key decrypted a value in {Database} {Table}.{Column} after {Tried} tried",
                    relative, table, column, tried);
                _logger.LogWarning(
                    "Backup's credential key {BackupKey} does not decrypt its saved credentials. This install's key {InstallKey} stays in place.",
                    archiveId, installId);
                return true;
            }
        }

        _logger.LogDebug("Stale key check: install key decrypted none of {Tried} ENC: values in {Count} databases; the backup's key is written",
            tried, databases.Count);
        return false;
    }

    /// <summary>The main database and each managed site's, as staged from the archive.</summary>
    private static IEnumerable<string> StagedDatabases(string stagingDir)
    {
        var main = Path.Combine(stagingDir, "network_optimizer.db");
        if (File.Exists(main)) yield return main;
        var sites = Path.Combine(stagingDir, "sites");
        if (!Directory.Exists(sites)) yield break;
        foreach (var dir in Directory.GetDirectories(sites).Order(StringComparer.Ordinal))
        {
            var db = Path.Combine(dir, "network_optimizer.db");
            if (File.Exists(db)) yield return db;
        }
    }

    /// <summary>
    /// Every <c>ENC:</c> value in a database's text columns, with where it sits. History and cache tables hold no
    /// credentials and are skipped. Read-only and unpooled, so the file can be replaced afterward.
    /// </summary>
    private static IEnumerable<(string Table, string Column, string Value)> EncryptedValues(string dbPath)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        connection.Open();

        var tables = new List<string>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var reader = list.ExecuteReader();
            while (reader.Read()) tables.Add(reader.GetString(0));
        }

        foreach (var table in tables.Where(t => !HistoryTables.Contains(t) && !CacheTables.Contains(t)))
        {
            var columns = new List<string>();
            using (var info = connection.CreateCommand())
            {
                info.CommandText = $"PRAGMA table_info(\"{table.Replace("\"", "\"\"")}\")";
                using var reader = info.ExecuteReader();
                while (reader.Read())
                {
                    var type = reader.GetString(2);
                    if (type.Length == 0 || type.Contains("TEXT", StringComparison.OrdinalIgnoreCase) || type.Contains("CHAR", StringComparison.OrdinalIgnoreCase))
                        columns.Add(reader.GetString(1));
                }
            }

            foreach (var column in columns)
            {
                using var select = connection.CreateCommand();
                select.CommandText = $"SELECT \"{column.Replace("\"", "\"\"")}\" FROM \"{table.Replace("\"", "\"\"")}\" WHERE \"{column.Replace("\"", "\"\"")}\" LIKE 'ENC:%'";
                using var reader = select.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(0)) yield return (table, column, reader.GetString(0));
                }
            }
        }
    }

    /// <summary>The Key ID of the key an older archive carries without naming it in its manifest.</summary>
    private static async Task<string?> ArchiveKeyIdAsync(ZipArchive archive)
    {
        if (archive.GetEntry(".credential_key") is not { } entry) return null;
        await using var stream = entry.Open();
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        return bytes.Length == 0 ? null : CredentialKeyFile.KeyId(bytes.ToArray());
    }

    /// <summary>A restore clears two-factor only when it goes ahead without the key the backup names.</summary>
    internal static bool ClearsTwoFactor(ImportPreview preview, byte[]? suppliedKey, bool withoutCredentialKey) =>
        preview.NeedsCredentialKey && suppliedKey == null && withoutCredentialKey;

    /// <summary>
    /// Turns two-factor off and removes the authenticator secret and recovery codes of every account in a staged
    /// database. Returns the accounts it changed. A database with no account tables has none.
    /// </summary>
    internal static IReadOnlyList<(string Id, string? Name)> ClearTwoFactor(string dbPath)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        connection.Open();
        using (var probe = connection.CreateCommand())
        {
            probe.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('AspNetUsers', 'AspNetUserTokens')";
            if (Convert.ToInt32(probe.ExecuteScalar()) < 2) return [];
        }

        using var transaction = connection.BeginTransaction();
        var accounts = new List<(string Id, string? Name)>();
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                SELECT Id, UserName FROM AspNetUsers
                WHERE TwoFactorEnabled = 1
                   OR Id IN (SELECT UserId FROM AspNetUserTokens WHERE LoginProvider = $provider AND Name IN ('AuthenticatorKey', 'RecoveryCodes'))
                ORDER BY UserName
                """;
            select.Parameters.AddWithValue("$provider", Identity.ProtectedUserStore.InternalLoginProvider);
            using var reader = select.ExecuteReader();
            while (reader.Read())
                accounts.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        }

        using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = """
                UPDATE AspNetUsers SET TwoFactorEnabled = 0;
                DELETE FROM AspNetUserTokens WHERE LoginProvider = $provider AND Name IN ('AuthenticatorKey', 'RecoveryCodes');
                """;
            clear.Parameters.AddWithValue("$provider", Identity.ProtectedUserStore.InternalLoginProvider);
            clear.ExecuteNonQuery();
        }
        transaction.Commit();
        return accounts;
    }

    // After the database swap, so the entries land in the restored audit log. One per account, as the restore's doing.
    private void AuditTwoFactorCleared(IReadOnlyList<(string Id, string? Name)> accounts)
    {
        if (accounts.Count == 0) return;
        _logger.LogWarning("Restored without the credential key: two-factor turned off for {Count} account(s)", accounts.Count);
        foreach (var (id, name) in accounts)
        {
            _audit?.Log(NetworkOptimizer.Web.Services.Auditing.AuditEventBuilder.FromSystem(
                NetworkOptimizer.Storage.Models.Identity.AuditCategories.Auth, NetworkOptimizer.Storage.Models.Identity.AuditActions.MfaRemoved,
                targetType: "user", targetId: id, targetName: name,
                details: new { Reason = "restored without the credential key" }));
        }
    }

    /// <summary>What a restore's audit event records about the key: whether one was supplied, never the key.</summary>
    internal static object RestoreAuditDetails(string? credentialKey, bool withoutCredentialKey) =>
        new { CredentialKeySupplied = !string.IsNullOrWhiteSpace(credentialKey), WithoutCredentialKey = withoutCredentialKey };

    /// <summary>
    /// The key a restore writes when the archive lacks one: required when the archive names a key this
    /// install does not have, unless the user restores without it. A supplied key must be the one named.
    /// </summary>
    internal static byte[]? SuppliedKeyFor(ImportPreview preview, string? credentialKey, bool withoutCredentialKey)
    {
        if (!preview.NeedsCredentialKey) return null;
        if (string.IsNullOrWhiteSpace(credentialKey))
        {
            if (withoutCredentialKey) return null;
            throw new InvalidOperationException(
                $"This backup needs credential key {preview.CredentialKeyId}. Paste the key you saved, or restore without it.");
        }

        var key = CredentialKeyFile.ParseText(credentialKey)
            ?? throw new InvalidOperationException("That is not a credential key. It starts with nok1:.");
        var id = CredentialKeyFile.KeyId(key);
        if (id != preview.CredentialKeyId)
            throw new InvalidOperationException($"That is key {id}. This backup needs key {preview.CredentialKeyId}.");
        return key;
    }

    private ExportManifest BuildManifest(ExportType type, string dbPath)
    {
        var tableCounts = new Dictionary<string, int>();

        using var conn = new SqliteConnection(UnpooledConnectionString(dbPath, readOnly: true));
        conn.Open();

        // Get all user tables
        using var tablesCmd = conn.CreateCommand();
        tablesCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name != '__EFMigrationsHistory'";
        using var reader = tablesCmd.ExecuteReader();
        var tables = new List<string>();
        while (reader.Read())
            tables.Add(reader.GetString(0));
        reader.Close();

        foreach (var table in tables)
        {
            using var countCmd = conn.CreateCommand();
            countCmd.CommandText = $"SELECT COUNT(*) FROM [{table}]";
            tableCounts[table] = Convert.ToInt32(countCmd.ExecuteScalar());
        }

        return new ExportManifest
        {
            AppVersion = GetAppVersion(),
            ExportDate = DateTime.UtcNow,
            ExportType = type == ExportType.Full ? "Full" : "SettingsOnly",
            TableCounts = tableCounts
        };
    }

    private static string GetAppVersion()
    {
        return Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? "0.0.0";
    }

    private static bool IsVersionCompatible(string exportVersion, string currentVersion)
    {
        // Strip metadata after '+' (e.g., "1.4.0+abc123" -> "1.4.0")
        var exportClean = exportVersion.Split('+')[0].Split('-')[0];
        var currentClean = currentVersion.Split('+')[0].Split('-')[0];

        if (!Version.TryParse(exportClean, out var export) || !Version.TryParse(currentClean, out var current))
            return true; // Can't determine - allow it

        // Reject if export is from a newer major version
        return export.Major <= current.Major;
    }

    private const string ChangeControlFolder = "change-control";

    /// <summary>
    /// Adds the main site's and each managed site's Change Control store (snapshot blobs, console
    /// backups) under the same relative paths they have in the data folder. The blobs stay sealed with
    /// the credential key the archive also carries.
    /// </summary>
    internal async Task AddChangeControlToArchiveAsync(ZipArchive archive)
    {
        await AddChangeControlDirectoryAsync(archive, Path.Combine(_dataDirectory, ChangeControlFolder), ChangeControlFolder);
        if (!Directory.Exists(SitesRoot)) return;
        foreach (var siteDir in Directory.GetDirectories(SitesRoot))
        {
            var slug = Path.GetFileName(siteDir);
            await AddChangeControlDirectoryAsync(archive, Path.Combine(siteDir, ChangeControlFolder), $"sites/{slug}/{ChangeControlFolder}");
        }
    }

    /// <summary>
    /// Copies a live Change Control folder. Never fails the export on a file that changes underneath it:
    /// a half-written <c>.tmp</c> is skipped, and retention may delete a blob between listing and reading.
    /// </summary>
    private async Task AddChangeControlDirectoryAsync(ZipArchive archive, string sourceDir, string archivePrefix)
    {
        if (!Directory.Exists(sourceDir)) return;

        var added = 0;
        foreach (var filePath in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            if (filePath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
            FileStream source;
            try
            {
                source = File.OpenRead(filePath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }

            await using (source)
            {
                var relativePath = Path.GetRelativePath(sourceDir, filePath).Replace('\\', '/');
                var entry = archive.CreateEntry($"{archivePrefix}/{relativePath}");
                await using var entryStream = entry.Open();
                await source.CopyToAsync(entryStream);
            }
            added++;
        }
        _logger.LogDebug("Added Change Control store {Prefix}: {Count} files", archivePrefix, added);
    }

    /// <summary>Whether an archive entry belongs to a site's Change Control store.</summary>
    internal static bool IsChangeControlEntry(string entryName) =>
        entryName.StartsWith(ChangeControlFolder + "/", StringComparison.Ordinal)
        || (entryName.StartsWith("sites/", StringComparison.Ordinal)
            && entryName.Split('/') is { Length: > 3 } parts && parts[2] == ChangeControlFolder);

    /// <summary>
    /// Replaces each site's Change Control store that the archive carries, so the restored snapshot rows
    /// find their content. A store the archive lacks (an older or Settings Only export) is left alone.
    /// </summary>
    internal void RestoreChangeControl(string stagingDir)
    {
        ReplaceDirectory(Path.Combine(stagingDir, ChangeControlFolder), Path.Combine(_dataDirectory, ChangeControlFolder));

        var stagedSitesRoot = Path.Combine(stagingDir, "sites");
        if (!Directory.Exists(stagedSitesRoot)) return;
        foreach (var siteDir in Directory.GetDirectories(stagedSitesRoot))
        {
            var slug = Path.GetFileName(siteDir);
            ReplaceDirectory(Path.Combine(siteDir, ChangeControlFolder), Path.Combine(SitesRoot, slug, ChangeControlFolder));
        }
    }

    private void ReplaceDirectory(string staged, string target)
    {
        if (!Directory.Exists(staged)) return;
        if (Directory.Exists(target))
            Directory.Delete(target, recursive: true);
        CopyDirectory(staged, target);
        _logger.LogDebug("Restored {Target}", target);
    }

    private static async Task AddDirectoryToArchiveAsync(ZipArchive archive, string sourceDir, string archivePrefix)
    {
        if (!Directory.Exists(sourceDir))
            return;

        foreach (var filePath in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourceDir, filePath).Replace('\\', '/');
            var entryName = $"{archivePrefix}/{relativePath}";
            var entry = archive.CreateEntry(entryName);
            await using var entryStream = entry.Open();
            await using var fileStream = File.OpenRead(filePath);
            await fileStream.CopyToAsync(entryStream);
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
        foreach (var dir in Directory.GetDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
    }

    internal static byte[] Encrypt(byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = EncryptionKey;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.GenerateIV();

        using var encryptor = aes.CreateEncryptor();
        var encrypted = encryptor.TransformFinalBlock(data, 0, data.Length);

        // [16-byte IV][encrypted payload]
        var result = new byte[aes.IV.Length + encrypted.Length];
        Buffer.BlockCopy(aes.IV, 0, result, 0, aes.IV.Length);
        Buffer.BlockCopy(encrypted, 0, result, aes.IV.Length, encrypted.Length);
        return result;
    }

    internal static byte[] Decrypt(byte[] data)
    {
        if (data.Length < 17) // 16 IV + at least 1 byte
            throw new InvalidOperationException("Invalid .nopt file: too small");

        using var aes = Aes.Create();
        aes.Key = EncryptionKey;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        var iv = new byte[16];
        Buffer.BlockCopy(data, 0, iv, 0, 16);
        aes.IV = iv;

        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(data, 16, data.Length - 16);
    }
}

public enum ExportType
{
    Full,
    SettingsOnly
}

public class ExportManifest
{
    public string AppVersion { get; set; } = "";
    public DateTime ExportDate { get; set; }
    public string ExportType { get; set; } = "";
    public Dictionary<string, int>? TableCounts { get; set; }

    /// <summary>Key ID of the credential key the backup's secrets are encrypted with, whether or not it carries the key.</summary>
    public string? CredentialKeyId { get; set; }
}

public class ImportPreview
{
    public DateTime ExportDate { get; set; }
    public string ExportType { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public string CurrentAppVersion { get; set; } = "";
    public bool IsCompatible { get; set; }
    public Dictionary<string, int> TableCounts { get; set; } = new();
    public bool HasCredentialKey { get; set; }

    /// <summary>Key ID of the key the backup's secrets need. Null for an older backup that carries no key.</summary>
    public string? CredentialKeyId { get; set; }

    /// <summary>
    /// The manifest names the key, so the key the backup carries is the one its data was encrypted with. False for
    /// an older backup, whose carried key a restore checks before writing.
    /// </summary>
    public bool ManifestNamesCredentialKey { get; set; }

    /// <summary>Key ID of the key this install reads now.</summary>
    public string? InstallCredentialKeyId { get; set; }

    /// <summary>NO_CREDENTIAL_KEY_FILE is set: a restore never writes the key, the operator supplies it.</summary>
    public bool CredentialKeyManagedExternally { get; set; }

    /// <summary>The backup leaves its key out and this install has a different one, so the restore asks for it.</summary>
    public bool NeedsCredentialKey => !HasCredentialKey && !CredentialKeyManagedExternally
        && CredentialKeyId != null && CredentialKeyId != InstallCredentialKeyId;

    public bool HasFloorPlans { get; set; }
    public bool HasDataProtectionKeys { get; set; }
    public bool HasSshKeys { get; set; }
    // Change Control snapshot content and console backups (Full exports from this version on).
    public bool HasChangeControl { get; set; }
    // Number of external (non-default) site databases bundled in the export.
    public int SiteDatabaseCount { get; set; }
}
