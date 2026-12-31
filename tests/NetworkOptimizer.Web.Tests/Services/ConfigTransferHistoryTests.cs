using System.IO.Compression;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>
/// A settings-only restore keeps this install's speed test and audit history, on the main site and on
/// managed sites, whichever version made the backup.
/// </summary>
public class ConfigTransferHistoryTests : IDisposable
{
    // The newest migration in v2.9.3: Iperf3Results gained its loss and background load columns after it.
    private const string OlderVersion = "20261008201529_AddDashboardErrorCounterWindow";
    private const string DbName = "network_optimizer.db";
    private const string SiteDb = "sites/branch/" + DbName;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"cfg-history-{Guid.NewGuid():N}");
    private string DataDir => Path.Combine(_root, "data");
    private string StagingDir => Path.Combine(_root, "staging");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private ConfigTransferService Service() =>
        new(null!, Mock.Of<IHostApplicationLifetime>(), NullLogger<ConfigTransferService>.Instance, DataDir);

    private static NetworkOptimizerDbContext Open(string path) =>
        new(new DbContextOptionsBuilder<NetworkOptimizerDbContext>()
            .UseSqlite(ConfigTransferService.UnpooledConnectionString(path)).Options);

    private static string CreateDb(string dir, string name, string? migration = null)
    {
        var path = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var db = Open(path);
        db.GetService<IMigrator>().Migrate(migration);
        return path;
    }

    private static void AddHistory(string path, string host)
    {
        using var db = Open(path);
        db.Iperf3Results.Add(new Iperf3Result
        {
            DeviceHost = host, Success = true, Notes = "kept", IdleLossPercent = 1.5, ExpectedDownloadMbps = 940, BackgroundLoadInvalid = true
        });
        db.AuditResults.Add(new NetworkOptimizer.Storage.Models.AuditResult());
        db.SaveChanges();
    }

    private static void Execute(string path, string sql)
    {
        using var conn = new SqliteConnection(ConfigTransferService.UnpooledConnectionString(path));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Theory]
    [InlineData(OlderVersion)]
    [InlineData(null)]
    public async Task KeepHistory_KeepsEveryColumn_OnTheMainAndManagedSites(string? backupVersion)
    {
        AddHistory(CreateDb(DataDir, DbName), "192.0.2.1");
        AddHistory(CreateDb(DataDir, SiteDb), "192.0.2.2");
        var staged = CreateDb(StagingDir, DbName, backupVersion);
        var stagedSite = CreateDb(StagingDir, SiteDb, backupVersion);

        await Service().KeepHistoryAsync(StagingDir);

        foreach (var (path, host) in new[] { (staged, "192.0.2.1"), (stagedSite, "192.0.2.2") })
        {
            using var db = Open(path);
            var kept = db.Iperf3Results.Should().ContainSingle().Subject;
            kept.DeviceHost.Should().Be(host);
            kept.Notes.Should().Be("kept");
            kept.IdleLossPercent.Should().Be(1.5);
            kept.ExpectedDownloadMbps.Should().Be(940);
            kept.BackgroundLoadInvalid.Should().BeTrue();
            db.AuditResults.Should().ContainSingle();
        }
    }

    /// <summary>Uploads what is in the staging folder as a settings-only backup, and restores it.</summary>
    private async Task RestoreAsync()
    {
        File.WriteAllText(Path.Combine(StagingDir, "manifest.json"), """{"AppVersion":"2.9.3","ExportType":"SettingsOnly"}""");
        var zip = Path.Combine(_root, "backup.zip");
        ZipFile.CreateFromDirectory(StagingDir, zip);
        var service = Service();
        using (var upload = new MemoryStream(ConfigTransferService.Encrypt(File.ReadAllBytes(zip))))
            await service.ValidateImportAsync(upload);
        await service.ApplyImportAsync();
    }

    [Fact]
    public async Task Restore_OfAnOlderBackup_ReplacesTheDatabase_AndKeepsHistory()
    {
        var live = CreateDb(DataDir, DbName);
        AddHistory(live, "192.0.2.1");
        var staged = CreateDb(StagingDir, DbName, OlderVersion);
        Execute(staged, "CREATE TABLE FromTheBackup (Id INTEGER PRIMARY KEY)");

        await RestoreAsync();

        Execute(live, "SELECT Id FROM FromTheBackup");
        using var db = Open(live);
        db.Iperf3Results.Should().ContainSingle().Which.IdleLossPercent.Should().Be(1.5);
    }

    [Fact]
    public async Task Restore_WhenAManagedSitesHistoryCannotBeKept_ReplacesNothing()
    {
        var live = CreateDb(DataDir, DbName);
        CreateDb(DataDir, SiteDb);
        CreateDb(StagingDir, DbName);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(StagingDir, SiteDb))!);
        File.WriteAllText(Path.Combine(StagingDir, SiteDb), "not a database, so its history cannot be kept");
        var before = File.ReadAllBytes(live);

        var restore = RestoreAsync;

        await restore.Should().ThrowAsync<SqliteException>();
        File.ReadAllBytes(live).Should().Equal(before);
    }

    [Fact]
    public async Task KeepHistory_BackupFromANewerVersion_KeepsTheRows()
    {
        AddHistory(CreateDb(DataDir, DbName), "192.0.2.1");
        var staged = CreateDb(StagingDir, DbName);
        Execute(staged, "ALTER TABLE Iperf3Results ADD COLUMN FromTheFuture INTEGER NOT NULL DEFAULT 0");

        await Service().KeepHistoryAsync(StagingDir);

        using var db = Open(staged);
        db.Iperf3Results.Should().ContainSingle().Which.IdleLossPercent.Should().Be(1.5);
    }

    [Fact]
    public async Task KeepHistory_SiteNewToThisInstall_IsLeftAlone()
    {
        AddHistory(CreateDb(DataDir, DbName), "192.0.2.1");
        CreateDb(StagingDir, DbName);
        CreateDb(StagingDir, SiteDb);

        await Service().KeepHistoryAsync(StagingDir);

        File.Exists(Path.Combine(DataDir, SiteDb)).Should().BeFalse("attaching a missing database would create it");
    }

    [Fact]
    public async Task PreserveHistory_CopiesByName_WhenColumnOrderDiffers()
    {
        Directory.CreateDirectory(_root);
        var imported = Path.Combine(_root, "imported.db");
        var current = Path.Combine(_root, "current.db");
        Execute(imported, "CREATE TABLE Iperf3Results (Id INTEGER PRIMARY KEY, Notes TEXT, DeviceHost TEXT)");
        Execute(current, "CREATE TABLE Iperf3Results (Id INTEGER PRIMARY KEY, DeviceHost TEXT, Notes TEXT); INSERT INTO Iperf3Results VALUES (1, 'host', 'note')");

        await Service().PreserveHistoryAsync(imported, current);

        using var conn = new SqliteConnection(ConfigTransferService.UnpooledConnectionString(imported));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DeviceHost || '/' || Notes FROM Iperf3Results";
        cmd.ExecuteScalar().Should().Be("host/note");
    }

    [Fact]
    public async Task PreserveHistory_WhenATableCannotBeCopied_Throws()
    {
        Directory.CreateDirectory(_root);
        var imported = Path.Combine(_root, "imported.db");
        var current = Path.Combine(_root, "current.db");
        Execute(imported, "CREATE TABLE Unrelated (Id INTEGER PRIMARY KEY)");
        Execute(current, "CREATE TABLE Iperf3Results (Id INTEGER PRIMARY KEY)");

        var preserve = () => Service().PreserveHistoryAsync(imported, current);

        await preserve.Should().ThrowAsync<SqliteException>();
    }
}
