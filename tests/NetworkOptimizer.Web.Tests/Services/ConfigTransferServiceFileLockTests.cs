using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>
/// The export and restore read or copy a temp DB with File IO right after SQLite touches it. On Windows
/// a handle left open by SQLite makes that File IO fail with a sharing violation, so every step that opens
/// a temp copy must release the file when it is done.
/// </summary>
public class ConfigTransferServiceFileLockTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"cfg-transfer-{Guid.NewGuid():N}");

    public ConfigTransferServiceFileLockTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static ConfigTransferService CreateService() =>
        new(null!, null!, NullLogger<ConfigTransferService>.Instance);

    private string CreateDb(string name, params string[] tables)
    {
        var path = Path.Combine(_dir, name);
        using (var conn = new SqliteConnection(ConfigTransferService.UnpooledConnectionString(path)))
        {
            conn.Open();
            foreach (var table in tables)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"CREATE TABLE [{table}] (Id INTEGER PRIMARY KEY, Value TEXT); INSERT INTO [{table}] (Value) VALUES ('x');";
                cmd.ExecuteNonQuery();
            }
        }
        return path;
    }

    [Fact]
    public async Task PruneTables_ReleasesFile_SoExportCanOpenItForRead()
    {
        var path = CreateDb("export.db", "CrowdSecReputations", "Iperf3Results");

        await CreateService().PruneTablesAsync(path, ["CrowdSecReputations", "Iperf3Results"]);

        // Same open as the export's File.OpenRead: FileShare.Read refuses any handle that can still write.
        var open = () => { using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); };
        open.Should().NotThrow();
    }

    [Fact]
    public async Task PreserveHistory_ReleasesImportedFile_SoRestoreCanCopyAndDeleteIt()
    {
        var imported = CreateDb("imported.db", "Iperf3Results");
        var current = CreateDb("current.db", "Iperf3Results");
        var target = Path.Combine(_dir, "target.db");

        // A settings-only export empties its history tables.
        await CreateService().PruneTablesAsync(imported, ["Iperf3Results"]);
        await CreateService().PreserveHistoryAsync(imported, current);

        // The restore copies the staged DB into place, then deletes the staging directory.
        var copyThenDelete = () =>
        {
            File.Copy(imported, target, overwrite: true);
            File.Delete(imported);
        };
        copyThenDelete.Should().NotThrow();
    }

    [Fact]
    public void ReplaceDatabaseFile_ReplacesALiveDatabase_AndLeavesNoStagedFile()
    {
        var imported = CreateDb("imported.db", "Imported");
        var target = CreateDb("live.db", "Live");

        // The app holds its live DB open (pooled connections) while the restore replaces it.
        using (var live = new SqliteConnection($"Data Source={target}"))
        {
            live.Open();
            using (var read = live.CreateCommand())
            {
                read.CommandText = "SELECT COUNT(*) FROM Live";
                read.ExecuteScalar();
            }

            ConfigTransferService.ReplaceDatabaseFile(imported, target);
        }
        SqliteConnection.ClearAllPools();

        using var check = new SqliteConnection(ConfigTransferService.UnpooledConnectionString(target, readOnly: true));
        check.Open();
        using var cmd = check.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
        cmd.ExecuteScalar().Should().Be("Imported");
        File.Exists(target + ".importing").Should().BeFalse();
    }

    [Fact]
    public void ReplaceDatabaseFile_DeletesTheOldWalAndShm()
    {
        var imported = CreateDb("imported.db", "Imported");
        var target = CreateDb("live.db", "Live");
        File.WriteAllText(target + "-wal", "old wal");
        File.WriteAllText(target + "-shm", "old shm");

        ConfigTransferService.ReplaceDatabaseFile(imported, target);

        File.Exists(target + "-wal").Should().BeFalse();
        File.Exists(target + "-shm").Should().BeFalse();
    }

    [Fact]
    public void ReplaceDatabaseFile_WhenStagingFails_LeavesTheLiveDatabaseAndItsWal()
    {
        var target = CreateDb("live.db", "Live");
        File.WriteAllText(target + "-wal", "live wal");
        var before = File.ReadAllBytes(target);

        var replace = () => ConfigTransferService.ReplaceDatabaseFile(Path.Combine(_dir, "missing.db"), target);

        replace.Should().Throw<FileNotFoundException>();
        File.ReadAllText(target + "-wal").Should().Be("live wal");
        File.ReadAllBytes(target).Should().Equal(before);
        File.Exists(target + ".importing").Should().BeFalse();
    }

    [Fact]
    public void UnpooledConnectionString_DisablesPooling_AndHonorsReadOnly()
    {
        var rw = new SqliteConnectionStringBuilder(ConfigTransferService.UnpooledConnectionString("a.db"));
        var ro = new SqliteConnectionStringBuilder(ConfigTransferService.UnpooledConnectionString("a.db", readOnly: true));

        rw.Pooling.Should().BeFalse();
        rw.Mode.Should().Be(SqliteOpenMode.ReadWriteCreate);
        ro.Pooling.Should().BeFalse();
        ro.Mode.Should().Be(SqliteOpenMode.ReadOnly);
    }
}
