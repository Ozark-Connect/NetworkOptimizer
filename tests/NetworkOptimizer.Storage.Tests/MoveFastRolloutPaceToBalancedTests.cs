using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NetworkOptimizer.Storage;
using NetworkOptimizer.Storage.Models;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>
/// Fast became a much faster pace, and the old Fast's speed is now Balanced. A site that chose
/// Fast chose that speed, so MoveFastRolloutPaceToBalanced keeps it there rather than handing it
/// the new pace unasked. Runs against a real SQLite database through the real migration pipeline.
/// </summary>
public class MoveFastRolloutPaceToBalancedTests : IDisposable
{
    // The migration applied immediately before the one under test.
    private const string PreviousMigration = "20261213200000_AddThreatEventOccurrences";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"no-fast-pace-test-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var path = _dbPath + suffix;
            if (File.Exists(path))
            {
                try { File.Delete(path); } catch { /* best-effort cleanup */ }
            }
        }
    }

    private NetworkOptimizerDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<NetworkOptimizerDbContext>().UseSqlite($"DataSource={_dbPath}").Options);

    [Theory]
    [InlineData(FirmwareSpacingProfile.Conservative, FirmwareSpacingProfile.Conservative)]
    [InlineData(FirmwareSpacingProfile.Balanced, FirmwareSpacingProfile.Balanced)]
    [InlineData(FirmwareSpacingProfile.Fast, FirmwareSpacingProfile.Balanced)]
    public void SavedPace_KeepsItsSpeed(FirmwareSpacingProfile saved, FirmwareSpacingProfile expected)
    {
        using (var context = CreateContext())
        {
            context.GetService<IMigrator>().Migrate(PreviousMigration);
            // The migration changes no columns, so the current model can seed the earlier schema.
            context.FirmwareRolloutSettings.Add(new FirmwareRolloutSettings { SpacingProfile = saved });
            context.SaveChanges();
        }

        using (var context = CreateContext())
        {
            context.Database.Migrate();
            context.FirmwareRolloutSettings.AsNoTracking().Single().SpacingProfile.Should().Be(expected);
        }
    }

    /// <summary>
    /// Autopilot plans from its own captured copy of the settings, so the pace inside that copy
    /// moves with the column. The rest of the copy is left as it was.
    /// </summary>
    [Theory]
    [InlineData(FirmwareSpacingProfile.Conservative, FirmwareSpacingProfile.Conservative)]
    [InlineData(FirmwareSpacingProfile.Balanced, FirmwareSpacingProfile.Balanced)]
    [InlineData(FirmwareSpacingProfile.Fast, FirmwareSpacingProfile.Balanced)]
    public void AutopilotCopyOfThePace_KeepsItsSpeed(FirmwareSpacingProfile saved, FirmwareSpacingProfile expected)
    {
        var standing = new FirmwareRolloutSettings
        {
            SpacingProfile = saved,
            GlobalChannel = "release-candidate",
            NotifyHoursAhead = 36,
        };
        using (var context = CreateContext())
        {
            context.GetService<IMigrator>().Migrate(PreviousMigration);
            context.FirmwareRolloutSettings.Add(new FirmwareRolloutSettings
            {
                SpacingProfile = saved,
                Mode = FirmwareRolloutMode.Autopilot,
                AutopilotSettingsJson = JsonSerializer.Serialize(standing),
            });
            context.SaveChanges();
        }

        using (var context = CreateContext())
        {
            context.Database.Migrate();
            var row = context.FirmwareRolloutSettings.AsNoTracking().Single();
            var copy = JsonSerializer.Deserialize<FirmwareRolloutSettings>(row.AutopilotSettingsJson!)!;
            copy.SpacingProfile.Should().Be(expected);
            copy.GlobalChannel.Should().Be("release-candidate");
            copy.NotifyHoursAhead.Should().Be(36);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    public void NoReadableAutopilotCopy_IsLeftAlone(string? stored)
    {
        using (var context = CreateContext())
        {
            context.GetService<IMigrator>().Migrate(PreviousMigration);
            context.FirmwareRolloutSettings.Add(new FirmwareRolloutSettings
            {
                SpacingProfile = FirmwareSpacingProfile.Fast,
                AutopilotSettingsJson = stored,
            });
            context.SaveChanges();
        }

        using (var context = CreateContext())
        {
            context.Database.Migrate();
            var row = context.FirmwareRolloutSettings.AsNoTracking().Single();
            row.AutopilotSettingsJson.Should().Be(stored);
            row.SpacingProfile.Should().Be(FirmwareSpacingProfile.Balanced);
        }
    }
}
