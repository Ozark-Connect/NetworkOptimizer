using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Threats.Models;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>
/// Network 11.2 rates blocked internet scans as medium risk, which stored them as High.
/// LowerBlockedIncomingMediumFlows moves those to Low and leaves every other event as it was.
/// Runs against a real SQLite database through the real migration pipeline.
/// </summary>
public class LowerBlockedIncomingMediumFlowsTests : IDisposable
{
    // The migration applied immediately before the one under test.
    private const string PreviousMigration = "20261215053013_AddApSiblingSignals";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"no-medium-flow-test-{Guid.NewGuid():N}.db");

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
    // The scan Network 11.2 rates medium: lowered.
    [InlineData(EventSource.TrafficFlow, ThreatAction.Blocked, "incoming", "medium", 0L, 4, 2)]
    // A blocked medium-risk flow from inside can be a call home: kept.
    [InlineData(EventSource.TrafficFlow, ThreatAction.Blocked, "outgoing", "medium", 0L, 4, 4)]
    [InlineData(EventSource.TrafficFlow, ThreatAction.Blocked, "local", "medium", 0L, 4, 4)]
    // An IPS signature sets its own severity: kept.
    [InlineData(EventSource.TrafficFlow, ThreatAction.Blocked, "incoming", "medium", 2000001L, 4, 4)]
    // Allowed, high risk, and non-flow events: kept.
    [InlineData(EventSource.TrafficFlow, ThreatAction.Detected, "incoming", "medium", 0L, 3, 3)]
    [InlineData(EventSource.TrafficFlow, ThreatAction.Blocked, "incoming", "high", 0L, 5, 5)]
    [InlineData(EventSource.Ips, ThreatAction.Blocked, "incoming", "medium", 0L, 4, 4)]
    [InlineData(EventSource.Waf, ThreatAction.Blocked, "incoming", "medium", 0L, 4, 4)]
    public void OnlyUnsignedBlockedIncomingMediumFlows_MoveToLow(
        EventSource source, ThreatAction action, string direction, string risk, long signatureId, int stored, int expected)
    {
        using (var context = CreateContext())
        {
            context.GetService<IMigrator>().Migrate(PreviousMigration);
            // The migration changes no columns, so the current model can seed the earlier schema.
            context.ThreatEvents.Add(new ThreatEvent
            {
                InnerAlertId = "flow-test",
                Timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                SourceIp = "198.51.100.23",
                DestIp = "203.0.113.10",
                DestPort = 44074,
                Protocol = "TCP",
                SignatureId = signatureId,
                SignatureName = "Flow: OTHER incoming blocked",
                Category = $"{risk} risk {direction} OTHER",
                Severity = stored,
                Action = action,
                EventSource = source,
                Direction = direction,
                RiskLevel = risk,
            });
            context.SaveChanges();
        }

        using (var context = CreateContext())
        {
            context.Database.Migrate();
            context.ThreatEvents.AsNoTracking().Single().Severity.Should().Be(expected);
        }
    }
}
