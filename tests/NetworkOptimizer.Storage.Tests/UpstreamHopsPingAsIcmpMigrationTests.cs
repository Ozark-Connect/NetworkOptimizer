using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>
/// The UpstreamHopsPingAsIcmp migration against a file-backed SQLite database: access and transit rows
/// saved as UDP become ICMP and keep UDP as the mode that found them; TCP and other types are untouched.
/// </summary>
public class UpstreamHopsPingAsIcmpMigrationTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"no-udp-icmp-test-{Guid.NewGuid():N}.db");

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

    [Fact]
    public async Task Udp_hops_become_icmp_and_nothing_else_changes()
    {
        using (var context = CreateContext())
        {
            context.GetService<IMigrator>().Migrate("20261129063602_AddTargetPauseOrigin");
            context.MonitoringTargets.AddRange(
                Target("transit-udp", MonitoringTargetType.Transit, ProbeMode.Udp, discovered: null),
                Target("access-udp", MonitoringTargetType.AccessIsp, ProbeMode.Udp, discovered: ProbeMode.Udp),
                Target("transit-tcp", MonitoringTargetType.Transit, ProbeMode.Tcp, discovered: ProbeMode.Tcp),
                Target("transit-icmp", MonitoringTargetType.Transit, ProbeMode.Icmp, discovered: ProbeMode.Icmp),
                Target("custom-udp", MonitoringTargetType.Custom, ProbeMode.Udp, discovered: null));
            await context.SaveChangesAsync();
        }

        using (var context = CreateContext())
        {
            MigrationSafety.MigrateWithFriendlyErrors(context);
            context.Database.GetPendingMigrations().Should().BeEmpty();
            var rows = await context.MonitoringTargets.AsNoTracking().ToDictionaryAsync(t => t.TargetId);

            rows["transit-udp"].ProbeMode.Should().Be(ProbeMode.Icmp);
            rows["transit-udp"].DiscoveredProbeMode.Should().Be(ProbeMode.Udp);
            rows["access-udp"].ProbeMode.Should().Be(ProbeMode.Icmp);
            rows["transit-tcp"].ProbeMode.Should().Be(ProbeMode.Tcp);
            rows["transit-icmp"].ProbeMode.Should().Be(ProbeMode.Icmp);
            rows["custom-udp"].ProbeMode.Should().Be(ProbeMode.Udp, "only access and transit hops are converted");
        }
    }

    private static MonitoringTarget Target(string id, MonitoringTargetType type, ProbeMode mode, ProbeMode? discovered) => new()
    {
        TargetId = id, Name = id, Address = "198.51.100.1", TargetType = type, ProbeMode = mode,
        DiscoveredProbeMode = discovered, Enabled = true, CreatedAt = DateTime.UtcNow,
    };
}
