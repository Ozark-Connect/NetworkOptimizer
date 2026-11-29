using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>
/// The scheduler's drift counter: an auto-discovered transit target that measures off the path while
/// its ASN stays on it is paused after three accepted runs at least 6 h apart, a same-router hop on
/// the path is proposed as its replacement, and a legitimately distant hop is left alone.
/// </summary>
public class UpstreamTransitDriftTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const int Asn = 64500;
    private const string Router = "rtr1-link.example.net";
    private const string Old = "198.51.100.11";      // the target that left the path
    private const string Sibling = "198.51.100.12";  // same router, on the path
    private const string Near = "198.51.100.20";     // another router in the ASN, on the path
    private const string Far = "198.51.100.30";      // a distant router, legitimately far

    private readonly NetworkOptimizerDbContext _db;
    private readonly List<string> _pinged = new();

    public UpstreamTransitDriftTests()
    {
        var options = new DbContextOptionsBuilder<NetworkOptimizerDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        _db = new NetworkOptimizerDbContext(options);
        _db.Database.EnsureCreated();
    }

    public void Dispose() => _db.Dispose();

    private async Task<MonitoringTarget> SeedAsync(string address, string? ptr = Router, int asn = Asn,
        DiscoveryMethod method = DiscoveryMethod.DirectRouter, MonitoringTargetType type = MonitoringTargetType.Transit,
        bool enabled = true)
    {
        var row = new MonitoringTarget
        {
            TargetId = "t-" + address,
            Name = "Target " + address,
            Address = address,
            TargetType = type,
            DiscoveryMethod = method,
            AsnNumber = asn,
            PtrHostname = ptr,
            WanInterface = "wan",
            Enabled = enabled,
        };
        _db.MonitoringTargets.Add(row);
        await _db.SaveChangesAsync();
        return row;
    }

    private static TransitAsnCandidate OnPath(string address, double rtt, string? ptr = Router, int asn = Asn) => new()
    {
        AsnNumber = asn,
        AsnName = "Example Transit",
        Method = DiscoveryMethod.DirectRouter,
        TargetId = "transit-" + address,
        HopAddress = address,
        HopHostname = ptr,
        VerifiedRttMs = rtt,
    };

    private static UpstreamTracerState State(params TransitAsnCandidate[] transits) => new()
    {
        WanInterface = "wan",
        TransitAsns = transits.ToList(),
    };

    private async Task<UpstreamRediscoveryService.TransitDriftOutcome> RunAsync(UpstreamTracerState state, double hours,
        Dictionary<string, double?>? pings = null)
    {
        var outcome = await UpstreamRediscoveryService.RecordTransitDriftAsync(_db, state, "wan", isUnboundRun: true,
            T0.AddHours(hours), targets =>
            {
                _pinged.AddRange(targets.Select(t => t.Address));
                return Task.FromResult(targets.ToDictionary(t => t.Address,
                    t => pings != null && pings.TryGetValue(t.Address, out var ms) ? ms : null));
            }, CancellationToken.None);
        await _db.SaveChangesAsync();
        return outcome;
    }

    private async Task<bool> EnabledAsync(MonitoringTarget row) =>
        (await _db.MonitoringTargets.AsNoTracking().FirstAsync(t => t.Id == row.Id)).Enabled;

    private static Dictionary<string, double?> Ping(string address, double ms) => new() { [address] = ms };

    [Fact]
    public async Task A_target_far_above_its_same_router_sibling_is_paused_on_the_third_run()
    {
        var old = await SeedAsync(Old);
        await SeedAsync(Sibling);

        // Hourly retries inside the gate count once.
        foreach (var hours in new[] { 0, 1, 6, 7 })
            (await RunAsync(State(OnPath(Sibling, 4)), hours, Ping(Old, 80))).Paused.Should().BeEmpty();
        (await EnabledAsync(old)).Should().BeTrue();

        var outcome = await RunAsync(State(OnPath(Sibling, 4)), 12, Ping(Old, 80));

        outcome.Paused.Should().ContainSingle(t => t.Id == old.Id);
        outcome.Replacements.Should().BeEmpty("the sibling is already a target");
        (await EnabledAsync(old)).Should().BeFalse();
        (await UpstreamRediscoveryService.LoadDriftPendingWansAsync(_db, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_unmonitored_same_router_sibling_is_proposed_as_the_replacement()
    {
        await SeedAsync(Old);
        UpstreamRediscoveryService.TransitDriftOutcome outcome = null!;
        foreach (var hours in new[] { 0, 6, 12 })
            outcome = await RunAsync(State(OnPath(Sibling, 4)), hours, Ping(Old, 80));

        outcome.Replacements.Should().ContainSingle(c => c.HopAddress == Sibling);
    }

    [Fact]
    public async Task A_replacement_is_never_proposed_for_an_address_a_row_already_holds()
    {
        await SeedAsync(Old);
        // Paused, and filed as another type: still someone's decision.
        await SeedAsync(Sibling, type: MonitoringTargetType.AccessIsp, enabled: false);

        UpstreamRediscoveryService.TransitDriftOutcome outcome = null!;
        foreach (var hours in new[] { 0, 6, 12 })
            outcome = await RunAsync(State(OnPath(Sibling, 4)), hours, Ping(Old, 80));

        outcome.Paused.Should().ContainSingle();
        outcome.Replacements.Should().BeEmpty();
    }

    [Fact]
    public async Task A_distant_hop_at_its_usual_rtt_is_left_alone()
    {
        var far = await SeedAsync(Far, ptr: "rtr9-link.example.net");
        // On the path once at 15 ms, recording its reference.
        await RunAsync(State(OnPath(Near, 3), OnPath(Far, 15, "rtr9-link.example.net")), 0);

        foreach (var hours in new[] { 6, 12, 18, 24 })
            (await RunAsync(State(OnPath(Near, 3)), hours, Ping(Far, 15.4))).Paused.Should().BeEmpty();

        (await EnabledAsync(far)).Should().BeTrue();
    }

    [Fact]
    public async Task A_hop_with_no_reference_is_not_judged()
    {
        var far = await SeedAsync(Far, ptr: "rtr9-link.example.net");

        foreach (var hours in new[] { 0, 6, 12, 18 })
            await RunAsync(State(OnPath(Near, 3)), hours, Ping(Far, 80));

        _pinged.Should().BeEmpty();
        (await EnabledAsync(far)).Should().BeTrue();
    }

    [Fact]
    public async Task Its_own_on_path_rtt_is_the_reference_when_no_sibling_is_on_the_path()
    {
        var old = await SeedAsync(Old, ptr: null);
        await RunAsync(State(OnPath(Old, 5, ptr: null), OnPath(Near, 3)), 0);

        foreach (var hours in new[] { 6, 12 })
            await RunAsync(State(OnPath(Near, 3)), hours, Ping(Old, 80));
        (await EnabledAsync(old)).Should().BeTrue();

        (await RunAsync(State(OnPath(Near, 3)), 18, Ping(Old, 80))).Paused.Should().ContainSingle();
    }

    [Fact]
    public async Task A_target_whose_network_left_the_path_is_left_to_the_off_path_counter()
    {
        var old = await SeedAsync(Old);
        foreach (var hours in new[] { 0, 6, 12, 18 })
            await RunAsync(State(OnPath("203.0.113.5", 4, Router, asn: 64501)), hours, Ping(Old, 80));

        _pinged.Should().BeEmpty();
        (await EnabledAsync(old)).Should().BeTrue();
    }

    [Fact]
    public async Task A_target_the_run_marked_off_path_on_the_trace_counts()
    {
        var old = await SeedAsync(Old);
        var offPath = OnPath(Old, 80);
        offPath.Unreachable = true;
        offPath.OffPath = true;

        foreach (var hours in new[] { 0, 6 })
            await RunAsync(State(offPath, OnPath(Near, 3)), hours);
        (await RunAsync(State(offPath, OnPath(Near, 3)), 12)).Paused.Should().ContainSingle(t => t.Id == old.Id);
    }

    [Fact]
    public async Task A_run_that_judges_it_fine_resets_the_count()
    {
        var old = await SeedAsync(Old);
        await SeedAsync(Sibling);
        await RunAsync(State(OnPath(Sibling, 4)), 0, Ping(Old, 80));
        await RunAsync(State(OnPath(Sibling, 4)), 6, Ping(Old, 80));
        await RunAsync(State(OnPath(Sibling, 4)), 12, Ping(Old, 5));

        (await UpstreamRediscoveryService.LoadDriftPendingWansAsync(_db, CancellationToken.None)).Should().BeEmpty();
        await RunAsync(State(OnPath(Sibling, 4)), 18, Ping(Old, 80));
        await RunAsync(State(OnPath(Sibling, 4)), 24, Ping(Old, 80));
        (await EnabledAsync(old)).Should().BeTrue();
    }

    [Fact]
    public async Task A_pending_count_marks_its_wan_for_the_recheck()
    {
        await SeedAsync(Old);
        await RunAsync(State(OnPath(Sibling, 4)), 0, Ping(Old, 80));

        (await UpstreamRediscoveryService.LoadDriftPendingWansAsync(_db, CancellationToken.None))
            .Should().BeEquivalentTo(new[] { "wan" });
    }

    [Fact]
    public async Task A_paused_target_resumes_when_it_is_on_the_path_again()
    {
        var old = await SeedAsync(Old);
        await SeedAsync(Sibling);
        foreach (var hours in new[] { 0, 6, 12 }) await RunAsync(State(OnPath(Sibling, 4)), hours, Ping(Old, 80));
        (await EnabledAsync(old)).Should().BeFalse();

        // The candidate arrives unchecked, copied from the paused row.
        var back = OnPath(Old, 5);
        back.Enabled = false;
        var outcome = await RunAsync(State(back, OnPath(Sibling, 4)), 18);

        outcome.Resumed.Should().ContainSingle(t => t.Id == old.Id);
        back.Enabled.Should().BeTrue();
        (await EnabledAsync(old)).Should().BeTrue();
    }

    [Fact]
    public async Task An_admin_resumed_target_is_kept_until_it_is_on_the_path_again()
    {
        var old = await SeedAsync(Old);
        await SeedAsync(Sibling);
        foreach (var hours in new[] { 0, 6, 12 }) await RunAsync(State(OnPath(Sibling, 4)), hours, Ping(Old, 80));

        var row = await _db.MonitoringTargets.FirstAsync(t => t.Id == old.Id);
        row.MarkResumed(byUser: true);   // what Resume in Latency Targets does
        await _db.SaveChangesAsync();

        foreach (var hours in new[] { 18, 24, 30, 36 })
            (await RunAsync(State(OnPath(Sibling, 4)), hours, Ping(Old, 80))).Paused.Should().BeEmpty();
        (await EnabledAsync(old)).Should().BeTrue();
    }

    [Fact]
    public async Task A_hand_added_target_is_never_paused()
    {
        var manual = await SeedAsync(Old, method: DiscoveryMethod.UserProvided);
        foreach (var hours in new[] { 0, 6, 12, 18 })
            await RunAsync(State(OnPath(Sibling, 4)), hours, Ping(Old, 80));

        _pinged.Should().BeEmpty();
        (await EnabledAsync(manual)).Should().BeTrue();
    }

    [Fact]
    public async Task A_run_that_staged_a_provider_change_changes_nothing()
    {
        var old = await SeedAsync(Old);
        foreach (var hours in new[] { 0, 6, 12 })
        {
            var state = State(OnPath(Sibling, 4));
            state.IspChange = new IspChangeCandidate { OldAsnName = "Old ISP", NewAsnName = "New ISP" };
            await RunAsync(state, hours, Ping(Old, 80));
        }

        _pinged.Should().BeEmpty();
        (await EnabledAsync(old)).Should().BeTrue();
    }

    [Theory]
    [InlineData("rtr1-link.example.net.", Asn, true)]            // trailing dot, same name
    [InlineData("RTR1-LINK.example.net", Asn, true)]             // case
    [InlineData("rtr2-link.example.net", Asn, false)]            // another router in the same city
    [InlineData("rtr1-link.example.net", 64501, false)]          // another network
    public void Same_router_needs_the_exact_ptr_in_the_same_asn(string siblingPtr, int siblingAsn, bool matches)
    {
        var target = new MonitoringTarget { TargetId = "t", Name = "t", Address = Old, AsnNumber = Asn, PtrHostname = Router };

        var found = UpstreamRediscoveryService.SameRouterOnPath(target, new[] { OnPath(Sibling, 4, siblingPtr, siblingAsn) });

        (found != null).Should().Be(matches);
    }

    [Fact]
    public void A_placeholder_ptr_matches_nothing()
    {
        const string placeholder = "undefined.hostname.localhost";
        var target = new MonitoringTarget { TargetId = "t", Name = "t", Address = Old, AsnNumber = Asn, PtrHostname = placeholder };

        UpstreamRediscoveryService.SameRouterOnPath(target, new[] { OnPath(Sibling, 4, placeholder) }).Should().BeNull();
    }
}
