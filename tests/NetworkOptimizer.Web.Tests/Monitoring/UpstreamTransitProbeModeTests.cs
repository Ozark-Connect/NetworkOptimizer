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
/// A transit hop found by a UDP traceroute pings as ICMP (ping has no UDP mode), as access hops do:
/// saved as ICMP, matched across ICMP and UDP, and never flipped by the mode a later trace found it by.
/// </summary>
public class UpstreamTransitProbeModeTests
{
    private const string Address = "198.51.100.13";
    private readonly DbContextOptions<NetworkOptimizerDbContext> _options = new DbContextOptionsBuilder<NetworkOptimizerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    [Theory]
    [InlineData(ProbeMode.Udp, ProbeMode.Icmp)]   // saved after a UDP trace, found by ICMP now
    [InlineData(ProbeMode.Icmp, ProbeMode.Udp)]
    public void The_review_matches_a_saved_hop_found_the_other_way(ProbeMode saved, ProbeMode found)
    {
        var row = Row(saved, enabled: true, targetId: "t-other-id");
        var candidate = Candidate(found, enabled: false);

        UpstreamTracerService.ReconcileTransitCandidates([candidate], UpstreamTracerService.GroupSavedByAddress([row]));

        candidate.PreservedFromExisting.Should().BeTrue();
        candidate.Enabled.Should().BeTrue("it takes the saved row's checkbox");
    }

    [Fact]
    public void A_tcp_row_is_a_different_target()
    {
        var row = Row(ProbeMode.Tcp, enabled: true, targetId: "t-other-id");
        var candidate = Candidate(ProbeMode.Icmp, enabled: false);

        UpstreamTracerService.ReconcileTransitCandidates([candidate], UpstreamTracerService.GroupSavedByAddress([row]));

        candidate.PreservedFromExisting.Should().BeFalse();
    }

    [Fact]
    public async Task A_hop_found_by_udp_is_saved_as_icmp()
    {
        await CommitAsync(Candidate(ProbeMode.Udp, enabled: true));

        await using var db = new NetworkOptimizerDbContext(_options);
        var saved = await db.MonitoringTargets.SingleAsync();
        saved.ProbeMode.Should().Be(ProbeMode.Icmp);
        saved.DiscoveredProbeMode.Should().Be(ProbeMode.Udp);
    }

    [Theory]
    [InlineData(ProbeMode.Icmp, ProbeMode.Udp, ProbeMode.Icmp)]
    [InlineData(ProbeMode.Udp, ProbeMode.Icmp, ProbeMode.Icmp)]   // a row saved before the fix converts
    [InlineData(ProbeMode.Tcp, ProbeMode.Udp, ProbeMode.Tcp)]     // set by hand, kept
    public async Task A_commit_never_writes_the_trace_mode_over_the_row(ProbeMode saved, ProbeMode found, ProbeMode expected)
    {
        await using (var db = new NetworkOptimizerDbContext(_options))
        {
            db.MonitoringTargets.Add(Row(saved, enabled: true, targetId: "t-" + Address));
            await db.SaveChangesAsync();
        }

        await CommitAsync(Candidate(found, enabled: true));

        await using var check = new NetworkOptimizerDbContext(_options);
        (await check.MonitoringTargets.SingleAsync()).ProbeMode.Should().Be(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unchecking_a_hop_leaves_a_hand_made_tcp_target_at_its_address_alone(bool automatic)
    {
        await using (var db = new NetworkOptimizerDbContext(_options))
        {
            var tcp = Row(ProbeMode.Tcp, enabled: true, targetId: "custom-tcp");
            tcp.Name = "My TCP 443 target";
            tcp.DiscoveryMethod = DiscoveryMethod.UserProvided;
            tcp.AutoDiscovered = false;
            db.MonitoringTargets.Add(tcp);
            db.MonitoringTargets.Add(new MonitoringTarget
            {
                TargetId = "a-custom-tcp", Name = "My TCP access target", Address = "198.51.100.20",
                TargetType = MonitoringTargetType.AccessIsp, ProbeMode = ProbeMode.Tcp, Port = 443, Enabled = true,
                DiscoveryMethod = DiscoveryMethod.UserProvided, WanInterface = "wan",
            });
            await db.SaveChangesAsync();

            await UpstreamTracerService.PauseUnselectedTransitAsync(db, Candidate(ProbeMode.Icmp, enabled: false),
                "wan", isUnboundRun: true, automatic, CancellationToken.None);
            await UpstreamTracerService.PauseUnselectedAccessHopAsync(db, new AccessHopCandidate
                {
                    TargetId = "a-198-51-100-20", Label = "Access hop", Address = "198.51.100.20", AsnNumber = 64496,
                    RespondedTo = ProbeMode.Icmp, VerifiedRttMs = 2, Enabled = false,
                }, "wan", isUnboundRun: true, automatic, CancellationToken.None);
            await db.SaveChangesAsync();
        }

        await using var check = new NetworkOptimizerDbContext(_options);
        var transit = await check.MonitoringTargets.SingleAsync(t => t.TargetId == "custom-tcp");
        transit.Enabled.Should().BeTrue();
        transit.Name.Should().Be("My TCP 443 target");
        (await check.MonitoringTargets.SingleAsync(t => t.TargetId == "a-custom-tcp")).Enabled.Should().BeTrue();
    }

    private async Task CommitAsync(TransitAsnCandidate candidate)
    {
        await using (var db = new NetworkOptimizerDbContext(_options))
        {
            if (!await db.MonitoringSettings.AnyAsync()) db.MonitoringSettings.Add(new MonitoringSettings { Enabled = true });
            await db.SaveChangesAsync();
        }
        var services = new ServiceCollection().BuildServiceProvider();
        var tracer = new UpstreamTracerService("default", isDefault: true, null!, null!, null!, new IspHealthRegistry(services),
            null!, null!, new Factory(_options), null!, null!, null!, NullLogger<UpstreamTracerService>.Instance);
        tracer.AdoptCompletedRun(new UpstreamTracerState { WanInterface = "wan", TransitAsns = { candidate } });
        await tracer.CommitResultsAsync(automatic: false, CancellationToken.None, "alice");
    }

    private static MonitoringTarget Row(ProbeMode mode, bool enabled, string targetId) => new()
    {
        TargetId = targetId, Name = "Saved hop", Address = Address, TargetType = MonitoringTargetType.Transit,
        DiscoveryMethod = DiscoveryMethod.DirectRouter, AsnNumber = 64500, ProbeMode = mode, Enabled = enabled,
        AutoDiscovered = true, WanInterface = "wan",
    };

    private static TransitAsnCandidate Candidate(ProbeMode found, bool enabled) => new()
    {
        TargetId = "t-" + Address, Label = "Hop", HopAddress = Address, AsnNumber = 64500, AsnName = "Example Transit",
        Method = DiscoveryMethod.DirectRouter, RespondedTo = found, VerifiedRttMs = 5, Enabled = enabled,
    };

    private sealed class Factory(DbContextOptions<NetworkOptimizerDbContext> options) : IDbContextFactory<NetworkOptimizerDbContext>
    {
        public NetworkOptimizerDbContext CreateDbContext() => new(options);
    }
}
