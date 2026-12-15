using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Repositories;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

/// <summary>
/// A snapshot's Security Audit count is saved seconds after the snapshot, in the background. Accept as Baseline marks the
/// snapshot in between, so the count's save must not put back the copy it read before the mark.
/// </summary>
public sealed class SnapshotAuditWriteTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public SnapshotAuditWriteTests()
    {
        _connection.Open();
        using var ctx = Context();
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    private NetworkOptimizerDbContext Context() =>
        new(new DbContextOptionsBuilder<NetworkOptimizerDbContext>().UseSqlite(_connection).Options);

    private ChangeControlRepository Repo(NetworkOptimizerDbContext ctx) => new(ctx, NullLogger<ChangeControlRepository>.Instance);

    /// <summary>A snapshot as the background count holds it: read before Accept as Baseline marked it.</summary>
    private async Task<ConfigSnapshot> StaleCopyThenMarkBaselineAsync()
    {
        int id;
        await using (var ctx = Context())
            id = (await Repo(ctx).AddSnapshotAsync(new ConfigSnapshot { Trigger = ConfigSnapshotTrigger.Manual, Pinned = true, PinReason = "Baseline, accepted by admin" }, [])).Id;

        ConfigSnapshot stale;
        await using (var ctx = Context())
            stale = (await Repo(ctx).GetSnapshotAsync(id))!;
        await using (var ctx = Context())
            await Repo(ctx).SetBaselineSnapshotAsync(id);

        stale.AuditIssueCount = 3;
        stale.AuditRegressionCount = 1;
        stale.AuditIssuesJson = "[]";
        return stale;
    }

    [Fact]
    public async Task AuditWrite_KeepsTheBaselineMarkSetMeanwhile()
    {
        var stale = await StaleCopyThenMarkBaselineAsync();

        await using (var ctx = Context())
            await Repo(ctx).UpdateSnapshotAuditAsync(stale);

        await using var read = Context();
        var saved = (await Repo(read).GetSnapshotAsync(stale.Id))!;
        saved.IsBaseline.Should().BeTrue();
        saved.AuditIssueCount.Should().Be(3);
        saved.AuditRegressionCount.Should().Be(1);
        (await Repo(read).GetBaselineSnapshotAsync())!.Id.Should().Be(stale.Id);
    }

    [Fact]
    public async Task WholeRowWrite_OfTheStaleCopy_ClearsTheMark()
    {
        // Why the count has its own write: the whole-row update puts back the mark the copy was read with.
        var stale = await StaleCopyThenMarkBaselineAsync();

        await using (var ctx = Context())
            await Repo(ctx).UpdateSnapshotAsync(stale);

        await using var read = Context();
        (await Repo(read).GetSnapshotAsync(stale.Id))!.IsBaseline.Should().BeFalse();
    }
}
