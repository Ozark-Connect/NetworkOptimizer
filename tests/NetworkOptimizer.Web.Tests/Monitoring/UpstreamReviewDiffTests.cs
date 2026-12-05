using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.Monitoring;
using NetworkOptimizer.Web.Services.Monitoring.IspHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>
/// The discovery review's diff against the operator's Save: every change the report names is one Save
/// makes, and the counts agree, on the primary WAN and a vantage WAN alike.
/// </summary>
public class UpstreamReviewDiffTests
{
    private readonly DbContextOptions<NetworkOptimizerDbContext> _options = new DbContextOptionsBuilder<NetworkOptimizerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_report_matches_what_save_does(bool vantage)
    {
        var wan = vantage ? "wan3" : "wan";
        await using (var db = new NetworkOptimizerDbContext(_options))
        {
            db.MonitoringSettings.Add(new MonitoringSettings { Enabled = true });
            if (vantage) db.WanContexts.Add(new WanContext { Id = 5, Name = "Backup", WanInterface = "wan3" });
            db.MonitoringTargets.AddRange(
                Saved("t-a", "198.51.100.1", MonitoringTargetType.Transit, DiscoveryMethod.DirectRouter, enabled: true, wan),
                Saved("t-b", "198.51.100.2", MonitoringTargetType.Transit, DiscoveryMethod.DirectRouter, enabled: false, wan),
                Saved("a-x", "198.51.100.10", MonitoringTargetType.AccessIsp, DiscoveryMethod.DirectRouter, enabled: true, wan),
                Saved("p-p", "192.0.2.50", MonitoringTargetType.InternetService, DiscoveryMethod.PathProxy, enabled: false, wan),
                Saved("t-d", "198.51.100.4", MonitoringTargetType.Transit, DiscoveryMethod.DirectRouter, enabled: true, wan, asn: 64999));
            await db.SaveChangesAsync();
        }

        var state = new UpstreamTracerState
        {
            WanInterface = wan,
            AccessHops =
            {
                Access("a-x", "198.51.100.10", enabled: false),   // Pausing
                Access("a-y", "198.51.100.11", enabled: true),    // New
            },
            TransitAsns =
            {
                Transit("t-a", "198.51.100.1", enabled: false),   // Pausing
                Transit("t-b", "198.51.100.2", enabled: true),    // Resuming
                Transit("t-c", "198.51.100.3", enabled: true),    // New
                PathEnd("p-p", "192.0.2.50", enabled: true),      // Resuming
                PathEnd("p-q", "192.0.2.51", enabled: false),     // New, paused
            },
            RemovedTransitAsns = { new RemovedTransitAsn { AsnNumber = 64999, AsnName = "Leaving", TargetCount = 1 } },
        };
        await using (var db = new NetworkOptimizerDbContext(_options))
            await UpstreamTracerService.SnapshotReviewBaselineAsync(db, state, wan, isUnboundRun: !vantage, [], CancellationToken.None);

        state.ReviewHasBaseline.Should().BeTrue();
        var report = UpstreamReviewDiff.ByChange(state);
        report[ReviewRowChange.New].Should().HaveCount(2);
        report[ReviewRowChange.NewPaused].Should().ContainSingle();
        report[ReviewRowChange.Pausing].Should().HaveCount(2);
        report[ReviewRowChange.Resuming].Should().HaveCount(2);
        UpstreamReviewDiff.NetworksPausing(state).Sum(n => n.TargetCount).Should().Be(1);

        var tracer = Tracer(vantage);
        tracer.AdoptCompletedRun(state);
        var changes = await tracer.CommitResultsAsync(automatic: false, CancellationToken.None, "alice");

        changes.Added.Should().HaveCount(report[ReviewRowChange.New].Count);
        changes.Paused.Should().HaveCount(report[ReviewRowChange.Pausing].Count + 1, "the rows plus the network's target");
        changes.Resumed.Should().HaveCount(report[ReviewRowChange.Resuming].Count);
        await using (var db = new NetworkOptimizerDbContext(_options))
            (await db.MonitoringTargets.SingleAsync(t => t.Address == "192.0.2.51")).Enabled.Should().BeFalse("New, paused is saved paused");
    }

    [Fact]
    public async Task A_first_run_has_no_diff()
    {
        var state = new UpstreamTracerState
        {
            WanInterface = "wan",
            AccessHops = { Access("a-y", "198.51.100.11", enabled: true) },
            TransitAsns = { Transit("t-c", "198.51.100.3", enabled: true) },
        };
        await using var db = new NetworkOptimizerDbContext(_options);
        await UpstreamTracerService.SnapshotReviewBaselineAsync(db, state, "wan", isUnboundRun: true, [], CancellationToken.None);

        state.ReviewHasBaseline.Should().BeFalse();
        UpstreamReviewDiff.ByChange(state).Should().BeEmpty();
        UpstreamReviewDiff.For(state, state.TransitAsns[0]).Should().Be(ReviewRowChange.None);
    }

    [Fact]
    public async Task Another_wans_target_counts_as_new_on_this_one()
    {
        await using (var db = new NetworkOptimizerDbContext(_options))
        {
            db.MonitoringTargets.AddRange(
                Saved("t-a", "198.51.100.1", MonitoringTargetType.Transit, DiscoveryMethod.DirectRouter, enabled: true, "wan"),
                Saved("t-z", "198.51.100.9", MonitoringTargetType.Transit, DiscoveryMethod.DirectRouter, enabled: true, "wan3"));
            await db.SaveChangesAsync();
        }
        var state = new UpstreamTracerState { WanInterface = "wan3", TransitAsns = { Transit("t-a", "198.51.100.1", enabled: true) } };
        await using (var db = new NetworkOptimizerDbContext(_options))
            await UpstreamTracerService.SnapshotReviewBaselineAsync(db, state, "wan3", isUnboundRun: false, [], CancellationToken.None);

        UpstreamReviewDiff.For(state, state.TransitAsns[0]).Should().Be(ReviewRowChange.New, "Save adds this WAN's own twin");
    }

    [Fact]
    public async Task No_change_says_so()
    {
        await using (var db = new NetworkOptimizerDbContext(_options))
        {
            db.MonitoringTargets.Add(Saved("t-a", "198.51.100.1", MonitoringTargetType.Transit, DiscoveryMethod.DirectRouter, enabled: true, "wan"));
            await db.SaveChangesAsync();
        }
        var state = new UpstreamTracerState { WanInterface = "wan", TransitAsns = { Transit("t-a", "198.51.100.1", enabled: true) } };
        await using (var db = new NetworkOptimizerDbContext(_options))
            await UpstreamTracerService.SnapshotReviewBaselineAsync(db, state, "wan", isUnboundRun: true, [], CancellationToken.None);

        UpstreamReviewDiff.HasChanges(state).Should().BeFalse();
        state.TransitAsns[0].Enabled = false;   // the operator unchecks it
        UpstreamReviewDiff.For(state, state.TransitAsns[0]).Should().Be(ReviewRowChange.Pausing);
        UpstreamReviewDiff.HasChanges(state).Should().BeTrue();
    }

    private static MonitoringTarget Saved(string id, string address, MonitoringTargetType type, DiscoveryMethod method,
        bool enabled, string wan, int asn = 64500) => new()
    {
        TargetId = id, Name = "Saved " + id, Address = address, TargetType = type, DiscoveryMethod = method,
        AsnNumber = asn, Enabled = enabled, AutoDiscovered = true, WanInterface = wan,
        WanContextId = wan == "wan3" ? 5 : null,
    };

    private static AccessHopCandidate Access(string id, string address, bool enabled) => new()
    {
        TargetId = id, Label = "Access " + id, Address = address, AsnNumber = 64496, AsnName = "Example ISP",
        RespondedTo = ProbeMode.Icmp, VerifiedRttMs = 2, Enabled = enabled,
    };

    private static TransitAsnCandidate Transit(string id, string address, bool enabled) => new()
    {
        TargetId = id, Label = "Transit " + id, HopAddress = address, AsnNumber = 64500, AsnName = "Example Transit",
        Method = DiscoveryMethod.DirectRouter, RespondedTo = ProbeMode.Icmp, VerifiedRttMs = 5, Enabled = enabled,
    };

    private static TransitAsnCandidate PathEnd(string id, string address, bool enabled) => new()
    {
        TargetId = id, Label = "Host " + id, PathProxyTarget = address, AsnNumber = 64510, AsnName = "Example CDN",
        Method = DiscoveryMethod.PathProxy, RespondedTo = ProbeMode.Icmp, VerifiedRttMs = 9, Enabled = enabled,
    };

    private UpstreamTracerService Tracer(bool vantage)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        return new UpstreamTracerService("default", isDefault: true, null!, null!, null!, new IspHealthRegistry(services),
            null!, null!, new Factory(_options), null!, null!, null!, NullLogger<UpstreamTracerService>.Instance,
            vantage ? new UpstreamTracerService.WanProbeBinding(5, "wan3", null) : null);
    }

    private sealed class Factory(DbContextOptions<NetworkOptimizerDbContext> options) : IDbContextFactory<NetworkOptimizerDbContext>
    {
        public NetworkOptimizerDbContext CreateDbContext() => new(options);
    }
}
