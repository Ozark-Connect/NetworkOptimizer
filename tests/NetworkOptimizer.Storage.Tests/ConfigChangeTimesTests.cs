using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Repositories;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

public class ConfigChangeTimesTests
{
    [Fact]
    public async Task GetConfigChangeTimesAsync_ListsConfigChangesOnly_OldestFirst()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using var context = new NetworkOptimizerDbContext(new DbContextOptionsBuilder<NetworkOptimizerDbContext>().UseSqlite(connection).Options);
        context.Database.EnsureCreated();
        var at = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var before = new ConfigSnapshot { TakenAt = at.AddHours(-1) };
        var after = new ConfigSnapshot { TakenAt = at };
        context.AddRange(before, after);
        await context.SaveChangesAsync();
        context.ConfigChanges.AddRange(
            new ConfigChange { OccurredAt = at, Kind = ConfigChangeKind.Config, SnapshotId = after.Id, PreviousSnapshotId = before.Id },
            new ConfigChange { OccurredAt = at.AddMinutes(-5), Kind = ConfigChangeKind.DeviceFirmware },
            new ConfigChange { OccurredAt = at.AddDays(-1), Kind = ConfigChangeKind.Config });
        await context.SaveChangesAsync();

        var times = await new ChangeControlRepository(context, NullLogger<ChangeControlRepository>.Instance).GetConfigChangeTimesAsync();

        times.Should().Equal(new ConfigChangeTime(at.AddDays(-1), null, null), new ConfigChangeTime(at, after.Id, before.Id));
    }
}
