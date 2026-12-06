using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>
/// Every database starts in WAL mode, the site databases included: a config import leaves each one a
/// DELETE-mode copy, where any reader blocks the writers ("database is locked").
/// </summary>
public class JournalModeStartupTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("no-journal-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>A database the way an import leaves it: VACUUMed in DELETE mode.</summary>
    private string ImportedDb(string name)
    {
        var path = Path.Combine(_dir, name);
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=DELETE; CREATE TABLE t (x INTEGER); VACUUM;";
        cmd.ExecuteNonQuery();
        return path;
    }

    private static NetworkOptimizerDbContext Open(string path) =>
        new(new DbContextOptionsBuilder<NetworkOptimizerDbContext>().UseSqlite($"Data Source={path}").Options);

    /// <summary>SQLite's file header, bytes 18-19: 2 is WAL, 1 is a rollback journal.</summary>
    private static byte HeaderMode(string path)
    {
        SqliteConnection.ClearAllPools();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        fs.Seek(18, SeekOrigin.Begin);
        return (byte)fs.ReadByte();
    }

    [Fact]
    public void AnImportedSiteDatabase_ComesBackInWal()
    {
        var path = ImportedDb("site.db");
        HeaderMode(path).Should().Be(1);

        using (var db = Open(path))
        {
            var (before, after, isFuse, _) = StartupHelpers.ApplyJournalMode(db, path);
            isFuse.Should().BeFalse("a temp directory is a direct filesystem");
            before.Should().Be("delete");
            after.Should().Be("wal");
        }

        HeaderMode(path).Should().Be(2, "SQLite keeps WAL in the file, so it survives the next start too");
    }

    [Fact]
    public void ADatabaseAlreadyInWal_StaysInWal()
    {
        var path = ImportedDb("main.db");
        using var db = Open(path);
        StartupHelpers.ApplyJournalMode(db, path);

        var (before, after, _, _) = StartupHelpers.ApplyJournalMode(db, path);

        before.Should().Be("wal");
        after.Should().Be("wal");
    }

    [Fact]
    public void ApplyJournalMode_LeavesAnOpenConnectionOpen()
    {
        var path = ImportedDb("open.db");
        using var db = Open(path);
        db.Database.OpenConnection();

        StartupHelpers.ApplyJournalMode(db, path);

        db.Database.GetDbConnection().State.Should().Be(System.Data.ConnectionState.Open);
    }
}
