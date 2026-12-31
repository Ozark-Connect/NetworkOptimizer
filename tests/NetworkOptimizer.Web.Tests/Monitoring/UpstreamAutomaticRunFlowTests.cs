using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Monitoring.Probes;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.Auditing;
using NetworkOptimizer.Web.Services.Monitoring;
using NetworkOptimizer.Web.Services.Monitoring.IspHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>
/// Automatic upstream re-discovery end to end, after the traces: the reconcile against saved targets,
/// the run's verdict marks, the shared counters, the scheduler's completion (review flag on the primary
/// WAN, automatic commit on a vantage WAN), and the real commit, across runs on a controlled clock.
/// Every scenario runs on both flavors: the primary (unbound) WAN and a vantage-bound WAN.
/// </summary>
public class UpstreamAutomaticRunFlowTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const int AccessAsn = 64496;
    private const int TransitAsn = 64500;
    private const int LeavingAsn = 64501;
    private const string Router = "rtr1-link.example.net";
    private const string Access = "198.51.100.1";
    private const string Old = "198.51.100.11";      // transit target under test
    private const string Sibling = "198.51.100.12";  // same router, on the path
    private const string Gone = "198.51.100.40";     // auto target in a network that leaves the path
    private const string Manual = "198.51.100.41";   // hand-added target in that network
    private const string Witness = "4.2.2.2";

    private readonly DbContextOptions<NetworkOptimizerDbContext> _options;
    private readonly TestDbFactory _factory;
    private readonly FakeProbe _probe = new();
    private readonly FakeAudit _audit = new();

    public UpstreamAutomaticRunFlowTests()
    {
        _options = new DbContextOptionsBuilder<NetworkOptimizerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        _factory = new TestDbFactory(_options);
        using var db = _factory.CreateDbContext();
        db.Database.EnsureCreated();
        db.MonitoringSettings.Add(new MonitoringSettings { Enabled = true, LastUpstreamDiscoveryAt = T0.AddDays(-8) });
        db.SaveChanges();
    }

    public void Dispose() { }

    // ---- scenarios ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_off_path_mark_pauses_nothing(bool vantage)
    {
        var h = new Harness(this, vantage);
        var old = await h.SeedTransitAsync(Old);
        await h.SeedTransitAsync(Sibling);

        await h.RunAsync(0, OffPathOnTrace(Old, 80), OnPath(Sibling, 4));
        (await h.RowAsync(old)).Enabled.Should().BeTrue("one off-path mark is one run's verdict");

        await h.RunAsync(6, OnPath(Old, 5), OnPath(Sibling, 4));
        (await h.RowAsync(old)).Enabled.Should().BeTrue();
        _audit.Paused().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Off_path_in_three_runs_pauses_with_its_origin_and_resumes_when_back(bool vantage)
    {
        var h = new Harness(this, vantage);
        var old = await h.SeedTransitAsync(Old);
        await h.SeedTransitAsync(Sibling);

        foreach (var hours in new[] { 0, 6 }) await h.RunAsync(hours, OffPathOnTrace(Old, 80), OnPath(Sibling, 4));
        (await h.RowAsync(old)).Enabled.Should().BeTrue();

        await h.RunAsync(12, OffPathOnTrace(Old, 80), OnPath(Sibling, 4));
        var paused = await h.RowAsync(old);
        paused.Enabled.Should().BeFalse();
        paused.PauseOrigin.Should().Be(TargetPauseOrigin.OffPath);
        paused.PausedBy.Should().Be(TargetPauseRecord.SystemActor);
        paused.PauseReason.Should().Be(TargetPauseRecord.OffPathReason(3));
        _audit.Paused().Should().ContainSingle(e => e.TargetName == paused.Name);

        await h.RunAsync(18, OnPath(Old, 5), OnPath(Sibling, 4));
        var back = await h.RowAsync(old);
        back.Enabled.Should().BeTrue();
        back.PauseOrigin.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_admin_resume_holds_until_the_target_is_back_on_the_path(bool vantage)
    {
        var h = new Harness(this, vantage);
        var old = await h.SeedTransitAsync(Old);
        await h.SeedTransitAsync(Sibling);
        foreach (var hours in new[] { 0, 6, 12 }) await h.RunAsync(hours, OffPathOnTrace(Old, 80), OnPath(Sibling, 4));
        await h.UserResumeAsync(old);

        foreach (var hours in new[] { 18, 24, 30 }) await h.RunAsync(hours, OffPathOnTrace(Old, 80), OnPath(Sibling, 4));
        (await h.RowAsync(old)).Enabled.Should().BeTrue("the admin's resume holds");

        await h.RunAsync(36, OnPath(Old, 5), OnPath(Sibling, 4));
        foreach (var hours in new[] { 42, 48, 54 }) await h.RunAsync(hours, OffPathOnTrace(Old, 80), OnPath(Sibling, 4));
        (await h.RowAsync(old)).Enabled.Should().BeFalse("once seen on the path, the hold ends");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_direct_write_resume_still_holds(bool vantage)
    {
        var h = new Harness(this, vantage);
        var old = await h.SeedTransitAsync(Old);
        await h.SeedTransitAsync(Sibling);
        foreach (var hours in new[] { 0, 6, 12 }) await h.RunAsync(hours, OffPathOnTrace(Old, 80), OnPath(Sibling, 4));
        await using (var db = _factory.CreateDbContext())
        {
            (await db.MonitoringTargets.FirstAsync(t => t.Id == old.Id)).Enabled = true;   // a path that skips the record
            await db.SaveChangesAsync();
        }

        foreach (var hours in new[] { 18, 24, 30 }) await h.RunAsync(hours, OffPathOnTrace(Old, 80), OnPath(Sibling, 4));
        (await h.RowAsync(old)).Enabled.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Customer_premises_in_three_runs_pauses_and_resumes_when_judged_the_isps(bool vantage)
    {
        var h = new Harness(this, vantage);
        var access = await h.SeedAccessAsync(Access);

        await h.RunAsync(0, access: CustomerPremises(Access));
        (await h.RowAsync(access)).Enabled.Should().BeTrue("one run's customer-premises call is not enough");
        await h.RunAsync(6, access: CustomerPremises(Access));
        await h.RunAsync(12, access: CustomerPremises(Access));
        var paused = await h.RowAsync(access);
        paused.Enabled.Should().BeFalse();
        paused.PauseOrigin.Should().Be(TargetPauseOrigin.CustomerPremises);

        await h.RunAsync(18, access: AccessHop(Access));
        (await h.RowAsync(access)).Enabled.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unanswered_in_three_runs_pauses_and_resumes_when_it_answers(bool vantage)
    {
        var h = new Harness(this, vantage);
        var access = await h.SeedAccessAsync(Access);

        foreach (var hours in new[] { 0, 6 }) await h.RunAsync(hours, access: Unanswered(Access));
        (await h.RowAsync(access)).Enabled.Should().BeTrue();
        await h.RunAsync(12, access: Unanswered(Access));
        (await h.RowAsync(access)).PauseOrigin.Should().Be(TargetPauseOrigin.Unanswered);

        await h.RunAsync(18, access: AccessHop(Access));
        (await h.RowAsync(access)).Enabled.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_user_pause_and_an_unknown_pause_are_never_resumed(bool vantage)
    {
        var h = new Harness(this, vantage);
        var user = await h.SeedTransitAsync(Old);
        var unknown = await h.SeedTransitAsync(Sibling, enabled: false);
        await h.UserPauseAsync(user);

        foreach (var hours in new[] { 0, 6, 12 })
            await h.RunAsync(hours, OnPath(Old, 5), OnPath(Sibling, 4));

        (await h.RowAsync(user)).Enabled.Should().BeFalse();
        (await h.RowAsync(user)).PauseOrigin.Should().Be(TargetPauseOrigin.User);
        (await h.RowAsync(unknown)).Enabled.Should().BeFalse();
        _audit.Resumed().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_transit_witness_is_never_judged_by_the_drift_counter(bool vantage)
    {
        var h = new Harness(this, vantage);
        var witness = await h.SeedTransitAsync(Witness, targetId: UpstreamTracerService.TransitWitnessIdPrefix + "as64500-4-2-2-2");
        await h.SeedTransitAsync(Sibling);
        _probe.Rtt[Witness] = 80;

        await h.RunAsync(0, OnPath(Witness, 5), OnPath(Sibling, 4));
        foreach (var hours in new[] { 6, 12, 18 }) await h.RunAsync(hours, OnPath(Sibling, 4));

        (await h.RowAsync(witness)).Enabled.Should().BeTrue();
        _probe.Pinged.Should().NotContain(Witness);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_network_that_left_the_path_pauses_auto_targets_only_on_a_vantage_commit(bool vantage)
    {
        var h = new Harness(this, vantage);
        await h.SeedTransitAsync(Sibling);
        var gone = await h.SeedTransitAsync(Gone, asn: LeavingAsn, ptr: "other.example.net");
        var manual = await h.SeedTransitAsync(Manual, asn: LeavingAsn, ptr: "other.example.net", method: DiscoveryMethod.UserProvided);

        foreach (var hours in new[] { 0, 6, 12 }) await h.RunAsync(hours, OnPath(Sibling, 4));

        if (vantage)
        {
            var row = await h.RowAsync(gone);
            row.Enabled.Should().BeFalse();
            row.PauseOrigin.Should().Be(TargetPauseOrigin.NetworkLeftPath);
            (await h.RowAsync(manual)).Enabled.Should().BeTrue("an automatic commit never pauses a hand-added target");
            _audit.Paused().Should().ContainSingle(e => e.TargetName == row.Name);

            await h.RunAsync(18, OnPath(Sibling, 4), OnPath(Gone, 6, LeavingAsn));
            var back = await h.RowAsync(gone);
            back.Enabled.Should().BeTrue("the network is back and the run proposes the target again");
            back.PauseOrigin.Should().BeNull();
            _audit.Resumed().Should().ContainSingle(e => e.TargetName == row.Name);
        }
        else
        {
            // The primary WAN asks: nothing is paused until the operator saves the review.
            (await h.RowAsync(gone)).Enabled.Should().BeTrue();
            (await h.RowAsync(manual)).Enabled.Should().BeTrue();
            (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().BeTrue();
        }
    }

    [Fact]
    public async Task An_operators_save_records_their_pause_and_pauses_the_network_that_left()
    {
        var h = new Harness(this, vantage: false);
        await h.SeedTransitAsync(Sibling);
        var gone = await h.SeedTransitAsync(Gone, asn: LeavingAsn, ptr: "other.example.net");
        var manual = await h.SeedTransitAsync(Manual, asn: LeavingAsn, ptr: "other.example.net", method: DiscoveryMethod.UserProvided);
        var unchecked_ = await h.SeedTransitAsync(Old);
        foreach (var hours in new[] { 0, 6, 12 }) await h.RunAsync(hours, OnPath(Sibling, 4), OnPath(Old, 5));

        h.Tracer.State.TransitAsns.Single(t => t.HopAddress == Old).Enabled = false;   // the operator unchecks it
        var changes = await h.Tracer.CommitResultsAsync(automatic: false, CancellationToken.None, "alice");

        var user = await h.RowAsync(unchecked_);
        user.PauseOrigin.Should().Be(TargetPauseOrigin.User);
        user.PausedBy.Should().Be("alice");
        user.PauseReason.Should().Be(TargetPauseRecord.UncheckedInReviewReason);
        (await h.RowAsync(gone)).PausedBy.Should().Be("alice");
        (await h.RowAsync(manual)).Enabled.Should().BeFalse("the operator confirmed the whole network left");
        changes.Paused.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_confirmed_isp_change_records_its_pauses_and_the_fresh_targets_come_back_clean()
    {
        var h = new Harness(this, vantage: false);
        var oldAccess = await h.SeedAccessAsync(Access);
        await h.SeedTransitAsync(Sibling);

        var newIsp = AccessHop("192.0.2.1");
        newIsp[0].AsnNumber = 64497;
        newIsp[0].AsnName = "Other ISP";
        await h.RunAsync(0, newIsp);
        h.Tracer.State.IspChange.Should().NotBeNull("the access ASN changed");

        h.Tracer.State.IspChange!.Confirmed = true;
        await h.Tracer.CommitResultsAsync(automatic: false, CancellationToken.None, "alice");

        var reset = await h.RowAsync(oldAccess);
        reset.Enabled.Should().BeFalse();
        reset.PauseOrigin.Should().Be(TargetPauseOrigin.IspChange);
        reset.PausedBy.Should().Be("alice");
        await using var db = _factory.CreateDbContext();
        var fresh = await db.MonitoringTargets.AsNoTracking().SingleAsync(t => t.Address == "192.0.2.1");
        fresh.Enabled.Should().BeTrue();
        fresh.PauseOrigin.Should().BeNull();
        (await db.MonitoringTargets.AsNoTracking().SingleAsync(t => t.Address == Sibling)).PauseOrigin
            .Should().BeNull("a target the reset paused and the commit put back carries no pause record");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_paused_witness_injected_again_stays_paused(bool vantage)
    {
        var h = new Harness(this, vantage);
        var witness = await h.SeedTransitAsync(Witness, targetId: UpstreamTracerService.TransitWitnessIdPrefix + "as64500-4-2-2-2");
        await h.UserPauseAsync(witness);

        // As InjectTransitWitnessesAsync adds it: after the reconcile, checked.
        var injected = OnPath(Witness, 5);
        injected.Enabled = true;
        await h.Tracer.ReconcileInjectedAsync([injected], [], CancellationToken.None);

        injected.Enabled.Should().BeFalse();
        injected.PreservedFromExisting.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_marks_are_folded_into_the_rows(bool vantage)
    {
        var h = new Harness(this, vantage);
        var paused = await h.SeedAccessAsync(Access, enabled: false);
        var kept = await h.SeedAccessAsync("198.51.100.2");
        await using (var db = _factory.CreateDbContext())
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SystemSettingKeys.UpstreamUnansweredPausedPrefix + h.Wan,
                Value = $"{{\"{Access}\":\"paused\",\"198.51.100.2\":\"kept\"}}",
            });
            await db.SaveChangesAsync();
        }

        await h.RunAsync(0, access: [AccessHop(Access)[0], Unanswered("198.51.100.2")[0]]);

        (await h.RowAsync(paused)).Enabled.Should().BeTrue("a legacy counter pause resumes when the target answers");
        var held = await h.RowAsync(kept);
        held.Enabled.Should().BeTrue();
        held.ResumedOverOrigin.Should().Be(TargetPauseOrigin.Unanswered, "a legacy admin resume still holds");
        await using var check = _factory.CreateDbContext();
        (await check.SystemSettings.AnyAsync(s => s.Key == SystemSettingKeys.UpstreamUnansweredPausedPrefix + h.Wan && s.Value != null))
            .Should().BeFalse();
    }

    [Fact]
    public void The_metered_budget_leaves_saved_targets_as_they_are()
    {
        var state = new UpstreamTracerState
        {
            TransitAsns =
            {
                Saved(OnPath("198.51.100.51", 5), enabled: false),
                Saved(OnPath("198.51.100.52", 6), enabled: true),
                OnPath("198.51.100.53", 7),
                OnPath("198.51.100.54", 8),
            },
        };

        UpstreamTracerService.ApplyAutoEnableBudget(state, 2);

        state.TransitAsns[0].Enabled.Should().BeFalse("a paused saved row stays paused");
        state.TransitAsns[1].Enabled.Should().BeTrue("an enabled saved row stays on, and spends one slot");
        state.TransitAsns.Skip(2).Count(t => t.Enabled).Should().Be(1, "one slot is left for new candidates");
    }

    [Fact]
    public void The_metered_budget_decides_for_candidates_copied_from_another_wans_row()
    {
        TransitAsnCandidate FromPrimary(string address)
        {
            var c = Saved(OnPath(address, 5), enabled: true);
            c.PreservedRowWan = "wan";
            return c;
        }
        var state = new UpstreamTracerState
        {
            TransitAsns = { FromPrimary("198.51.100.61"), FromPrimary("198.51.100.62"), FromPrimary("198.51.100.63"), FromPrimary("198.51.100.64") },
        };

        UpstreamTracerService.ApplyAutoEnableBudget(state, 2, "wan3", isUnboundRun: false);

        state.TransitAsns.Count(t => t.Enabled).Should().Be(2, "another WAN's enabled rows are not this metered WAN's to keep");
    }

    // ---- one host saved on the default path and, as its WAN-qualified twin, on a vantage WAN ----

    private const string WitnessId = UpstreamTracerService.TransitWitnessIdPrefix + "as3356-4-2-2-2";

    private async Task<(MonitoringTarget Default, MonitoringTarget Vantage)> SeedTwinsAsync(
        string baseId, string address, int asn, TargetPauseOrigin? defaultPausedBy)
    {
        var def = new MonitoringTarget
        {
            TargetId = baseId, Name = "Target " + address, Address = address, TargetType = MonitoringTargetType.Transit,
            DiscoveryMethod = DiscoveryMethod.DirectRouter, AsnNumber = asn, PtrHostname = Router, Enabled = true,
            AutoDiscovered = true, WanInterface = "wan",
        };
        if (defaultPausedBy is { } origin)
            def.MarkPaused(origin, origin == TargetPauseOrigin.User ? "alice" : TargetPauseRecord.SystemActor, null, T0);
        var vantage = new MonitoringTarget
        {
            TargetId = UpstreamTracerService.WanQualifiedTargetId(baseId, "wan3"), Name = "Target " + address,
            Address = address, TargetType = MonitoringTargetType.Transit, DiscoveryMethod = DiscoveryMethod.DirectRouter,
            AsnNumber = asn, PtrHostname = Router, Enabled = true, AutoDiscovered = true, WanInterface = "wan3",
            WanContextId = 5,
        };
        await using var db = _factory.CreateDbContext();
        db.MonitoringTargets.AddRange(def, vantage);
        await db.SaveChangesAsync();
        return (def, vantage);
    }

    private static TransitAsnCandidate WitnessCandidate() => new()
    {
        AsnNumber = 3356, AsnName = "Level 3", Method = DiscoveryMethod.DirectRouter, TargetId = WitnessId,
        HopAddress = Witness, VerifiedRttMs = 3, RespondedTo = ProbeMode.Icmp,
    };

    [Theory]
    [InlineData(TargetPauseOrigin.OffPath)]
    [InlineData(TargetPauseOrigin.CustomerPremises)]
    [InlineData(TargetPauseOrigin.Unanswered)]
    public async Task A_default_path_counter_pause_does_not_spread_to_the_vantage_twin(TargetPauseOrigin origin)
    {
        var (_, twin) = await SeedTwinsAsync("t-" + Old, Old, TransitAsn, origin);
        var vantage = new Harness(this, vantage: true);

        await vantage.RunAsync(0, OnPath(Old, 5), OnPath(Sibling, 4));

        var row = await vantage.RowAsync(twin);
        row.Enabled.Should().BeTrue("the vantage WAN's hop answered on its path; only the default path's counter judged its own row");
        row.PauseOrigin.Should().BeNull();
        _audit.Paused().Should().BeEmpty();
    }

    [Fact]
    public async Task A_paused_default_path_witness_does_not_pause_the_vantage_witness()
    {
        var (_, twin) = await SeedTwinsAsync(WitnessId, Witness, 3356, TargetPauseOrigin.NetworkLeftPath);
        var vantage = new Harness(this, vantage: true);

        await vantage.RunAsync(0, WitnessCandidate(), OnPath(Sibling, 4));

        (await vantage.RowAsync(twin)).Enabled.Should().BeTrue();
        _audit.Paused().Should().BeEmpty();
    }

    [Fact]
    public async Task A_wans_own_row_decides_its_review_over_a_pause_on_another_wan()
    {
        var (_, twin) = await SeedTwinsAsync("t-" + Old, Old, TransitAsn, TargetPauseOrigin.User);
        var vantage = new Harness(this, vantage: true);

        await vantage.ReviewAndSaveAsync(OnPath(Old, 5), OnPath(Sibling, 4));

        (await vantage.RowAsync(twin)).Enabled.Should().BeTrue("this WAN's own row is on, so the review proposed it checked");
    }

    private async Task<MonitoringTarget> SeedPathEndAsync(string address, string wan, TargetPauseOrigin? pausedBy)
    {
        var row = new MonitoringTarget
        {
            TargetId = "p-" + address, Name = "Host " + address, Address = address, TargetType = MonitoringTargetType.InternetService,
            DiscoveryMethod = DiscoveryMethod.PathProxy, AsnNumber = 64510, Enabled = true, AutoDiscovered = true, WanInterface = wan,
        };
        if (pausedBy is { } origin)
            row.MarkPaused(origin, origin == TargetPauseOrigin.User ? "alice" : TargetPauseRecord.SystemActor, null, T0);
        await using var db = _factory.CreateDbContext();
        db.MonitoringTargets.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private static TransitAsnCandidate PathEnd(string address) => new()
    {
        AsnNumber = 64510, AsnName = "Example CDN", Method = DiscoveryMethod.PathProxy, TargetId = "p-" + address,
        PathProxyTarget = address, VerifiedRttMs = 9, RespondedTo = ProbeMode.Icmp, Enabled = true,
    };

    [Theory]
    [InlineData(TargetPauseOrigin.User, false)]          // you paused it: a WAN with no row yet proposes it unchecked
    [InlineData(TargetPauseOrigin.Unanswered, true)]     // a counter paused it on that WAN's path: no carry
    public async Task A_path_end_pause_carries_to_a_new_wan_only_when_a_person_made_it(TargetPauseOrigin origin, bool proposedChecked)
    {
        await SeedPathEndAsync("192.0.2.50", "wan", origin);
        var vantage = new Harness(this, vantage: true);
        var state = new UpstreamTracerState { WanInterface = vantage.Wan, TransitAsns = { PathEnd("192.0.2.50") } };
        await using (var db = _factory.CreateDbContext())
            UpstreamTracerService.ReconcileTransitCandidates(state.TransitAsns,
                UpstreamTracerService.GroupSavedByAddress(await db.MonitoringTargets.AsNoTracking().ToListAsync()), "wan3", isUnboundRun: false);

        state.TransitAsns[0].Enabled.Should().Be(proposedChecked);
        state.TransitAsns[0].Label.Should().Be("Host 192.0.2.50", "the name still carries, so twins chart in one color");
    }

    [Fact]
    public async Task A_transit_pause_never_carries_to_a_new_wan()
    {
        var (def, _) = await SeedTwinsAsync("t-" + Old, Old, TransitAsn, TargetPauseOrigin.User);
        await using (var db = _factory.CreateDbContext())
        {
            db.MonitoringTargets.RemoveRange(db.MonitoringTargets.Where(t => t.WanInterface == "wan3"));
            await db.SaveChangesAsync();
        }
        var candidate = OnPath(Old, 5);
        await using (var db = _factory.CreateDbContext())
            UpstreamTracerService.ReconcileTransitCandidates([candidate],
                UpstreamTracerService.GroupSavedByAddress(await db.MonitoringTargets.AsNoTracking().ToListAsync()), "wan3", isUnboundRun: false);

        candidate.Enabled.Should().BeTrue("a router on the other WAN's path says nothing about this one");
        candidate.PreservedFromExisting.Should().BeFalse();
    }

    [Fact]
    public async Task Across_runs_the_default_path_pauses_and_resumes_and_the_vantage_twin_stays_on()
    {
        var (def, twin) = await SeedTwinsAsync("t-" + Old, Old, TransitAsn, defaultPausedBy: null);
        await using (var db = _factory.CreateDbContext())
        {
            db.MonitoringTargets.Add(new MonitoringTarget
            {
                TargetId = "t-" + Sibling, Name = "Target " + Sibling, Address = Sibling, TargetType = MonitoringTargetType.Transit,
                DiscoveryMethod = DiscoveryMethod.DirectRouter, AsnNumber = TransitAsn, PtrHostname = Router, Enabled = true,
                AutoDiscovered = true, WanInterface = "wan",
            });
            await db.SaveChangesAsync();
        }
        var primary = new Harness(this, vantage: false);
        var vantage = new Harness(this, vantage: true);

        foreach (var hours in new[] { 0, 6, 12 }) await primary.RunAsync(hours, OffPathOnTrace(Old, 80), OnPath(Sibling, 4));
        (await primary.RowAsync(def)).PauseOrigin.Should().Be(TargetPauseOrigin.OffPath, "the default path's drift counter paused its row");

        await vantage.RunAsync(13, OnPath(Old, 5), OnPath(Sibling, 4));
        (await vantage.RowAsync(twin)).Enabled.Should().BeTrue("the vantage WAN reaches it on its own path");

        await primary.RunAsync(18, OnPath(Old, 5), OnPath(Sibling, 4));
        (await primary.RowAsync(def)).Enabled.Should().BeTrue("back on the default path's route, its counter resumes it");
        (await vantage.RowAsync(twin)).Enabled.Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false)]   // every hop of the new network off the path: no change to review
    [InlineData(true, true)]     // one hop on the path: a new network
    public async Task A_network_seen_only_off_the_path_is_not_new(bool oneOnPath, bool flagged)
    {
        var h = new Harness(this, vantage: false);
        await h.SeedTransitAsync(Sibling);
        await h.SeedAccessAsync(Access);

        await h.RunAsync(0, OnPath(Sibling, 4),
            OffPathOnTrace("198.51.100.31", 25, LeavingAsn),
            oneOnPath ? OnPath("198.51.100.32", 6, LeavingAsn) : OffPathOnTrace("198.51.100.32", 25, LeavingAsn));

        (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().Be(flagged);
    }

    [Theory]
    [InlineData(true, false)]    // no hop of the new transit network answers: Save would add nothing
    [InlineData(false, true)]    // one answers: a new network
    public async Task A_transit_network_that_never_answers_is_not_new(bool allUnanswered, bool flagged)
    {
        var h = new Harness(this, vantage: false);
        await h.SeedTransitAsync(Sibling);
        await h.SeedAccessAsync(Access);
        var silent = OnPath("198.51.100.31", 6, LeavingAsn);
        silent.Unreachable = true;
        var second = OnPath("198.51.100.32", 6, LeavingAsn);
        second.Unreachable = allUnanswered;

        await h.RunAsync(0, OnPath(Sibling, 4), silent, second);

        (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().Be(flagged);
    }

    [Fact]
    public async Task An_access_isp_that_never_answers_does_not_flag_a_review_after_every_save()
    {
        var h = new Harness(this, vantage: false);
        await h.SeedTransitAsync(Sibling);

        await h.RunAsync(0, Unanswered(Access));
        (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().BeFalse("Save adds nothing for a hop that did not answer");

        await h.RunAsync(200, AccessHop(Access));
        (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().BeTrue("it answers now, so Save can add it");
        await h.Tracer.CommitResultsAsync(automatic: false, CancellationToken.None, "alice");

        await h.RunAsync(400, AccessHop(Access));
        (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().BeFalse("the save recorded it");
    }

    [Fact]
    public async Task A_saved_curated_access_fallback_is_not_new()
    {
        var h = new Harness(this, vantage: false);
        await h.SeedTransitAsync(Sibling);
        var fallback = AccessHop(Access);
        fallback[0].Method = DiscoveryMethod.ConfiguredFallback;

        await h.RunAsync(0, fallback);
        (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().BeTrue();
        await h.Tracer.CommitResultsAsync(automatic: false, CancellationToken.None, "alice");

        await h.RunAsync(200, fallback);
        (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().BeFalse("the save recorded it");
    }

    private const string RetiredHost = "203.0.113.10";
    private const string NewHost = "203.0.113.20";
    private const string RetiredId = "access-fallback-as3320-ber-wsqm-telekom-dienste-de";
    private const string ListedId = "access-fallback-as3320-ber-tc-wsqm-telekom-dienste-de";

    private static AccessHopCandidate Fallback(string address, string targetId, bool silent = false) => new()
    {
        TargetId = targetId, Label = "Fallback " + address, Address = address, AsnNumber = 3320, AsnName = "Deutsche Telekom",
        RespondedTo = silent ? ProbeMode.Icmp : ProbeMode.Tcp, Port = silent ? null : 8080,
        Method = DiscoveryMethod.ConfiguredFallback, Unreachable = silent, Enabled = !silent,
    };

    [Fact]
    public async Task A_replacement_for_a_retired_fallback_flags_a_review_and_the_save_swaps_them()
    {
        var h = new Harness(this, vantage: false);
        await h.SeedTransitAsync(Sibling);
        var old = await h.SeedFallbackAsync(RetiredHost, RetiredId);

        await h.RunAsync(0, [Fallback(NewHost, ListedId), Fallback(RetiredHost, RetiredId, silent: true)]);
        (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().BeTrue();
        await h.Tracer.CommitResultsAsync(automatic: false, CancellationToken.None, "alice");

        (await h.RowAsync(old)).Enabled.Should().BeFalse();
        await using (var db = _factory.CreateDbContext())
        {
            var added = await db.MonitoringTargets.SingleAsync(t => t.Address == NewHost);
            (added.Enabled, added.ProbeMode, added.Port).Should().Be((true, ProbeMode.Tcp, 8080));
        }

        await h.RunAsync(200, [Fallback(NewHost, ListedId)]);
        (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().BeFalse("the save recorded it");
    }

    [Fact]
    public async Task On_a_vantage_wan_a_retired_fallback_is_replaced_then_paused_after_three_runs()
    {
        var h = new Harness(this, vantage: true);
        await h.SeedTransitAsync(Sibling);
        var old = await h.SeedFallbackAsync(RetiredHost, RetiredId);

        foreach (var hours in new[] { 0, 6 })
        {
            await h.RunAsync(hours, [Fallback(NewHost, ListedId), Fallback(RetiredHost, RetiredId, silent: true)]);
            (await h.RowAsync(old)).Enabled.Should().BeTrue("fewer than three runs");
        }
        await h.RunAsync(12, [Fallback(NewHost, ListedId), Fallback(RetiredHost, RetiredId, silent: true)]);

        var row = await h.RowAsync(old);
        (row.Enabled, row.PauseOrigin).Should().Be((false, TargetPauseOrigin.Unanswered));
        await using var db = _factory.CreateDbContext();
        (await db.MonitoringTargets.SingleAsync(t => t.Address == NewHost)).Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task A_listed_fallback_flags_its_replacement_only_once_the_counter_paused_it()
    {
        var h = new Harness(this, vantage: false);
        await h.SeedTransitAsync(Sibling);
        await h.SeedFallbackAsync(RetiredHost, ListedId);
        AccessHopCandidate[] silentRun = [Fallback(NewHost, "access-fallback-as3320-hmb-tc-wsqm-telekom-dienste-de"),
            Fallback(RetiredHost, ListedId, silent: true)];

        foreach (var hours in new[] { 0, 6, 12 })
        {
            await h.RunAsync(hours, silentRun);
            (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().BeFalse("one silent run is not a retired host");
        }

        await h.RunAsync(200, [silentRun[0]]);
        (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().BeTrue("the counter paused it, so nothing monitors the access ISP");
    }

    [Fact]
    public async Task A_replacement_is_not_flagged_while_another_access_target_works()
    {
        var h = new Harness(this, vantage: false);
        await h.SeedTransitAsync(Sibling);
        await h.SeedFallbackAsync(RetiredHost, RetiredId);
        await h.SeedFallbackAsync("203.0.113.30", ListedId + "-other");

        await h.RunAsync(0, [Fallback(NewHost, ListedId), Fallback(RetiredHost, RetiredId, silent: true)]);

        (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_this_providers_silent_enabled_fallbacks_become_candidates(bool vantage)
    {
        var h = new Harness(this, vantage);
        await h.SeedFallbackAsync(RetiredHost, RetiredId);
        await h.SeedFallbackAsync(NewHost, ListedId);
        await h.SeedFallbackAsync("203.0.113.40", "paused", enabled: false);
        await h.SeedFallbackAsync("203.0.113.50", "other-provider", asn: 701);
        _probe.Rtt[NewHost] = 12;
        h.Tracer.AdoptCompletedRun(new UpstreamTracerState { WanInterface = h.Wan });

        await h.Tracer.AddSilentAccessFallbacksAsync(3320, 3, CancellationToken.None);

        var hop = h.Tracer.State.AccessHops.Should().ContainSingle().Subject;
        (hop.Address, hop.TargetId, hop.Unreachable, hop.Enabled).Should().Be((RetiredHost, RetiredId, true, false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_fallback_whose_host_moved_is_moved_by_the_save_not_paused(bool vantage)
    {
        var h = new Harness(this, vantage);
        var row = await h.SeedFallbackAsync(RetiredHost, ListedId);
        var state = new UpstreamTracerState { WanInterface = h.Wan, AccessHops = [Fallback(NewHost, ListedId)] };
        h.Tracer.AdoptCompletedRun(state);

        await h.Tracer.AddSilentAccessFallbacksAsync(3320, 3, CancellationToken.None);

        state.AccessHops.Should().ContainSingle();
        await using (var db = _factory.CreateDbContext())
            (await UpstreamRediscoveryService.FindFallbackReplacementAsync(db, h.Wan, state, CancellationToken.None))
                .Should().Be("access:as3320");
        await h.Tracer.CommitResultsAsync(automatic: false, CancellationToken.None, "alice");
        var saved = await h.RowAsync(row);
        (saved.Address, saved.Enabled, saved.ProbeMode, saved.Port).Should().Be((NewHost, true, ProbeMode.Tcp, 8080));
    }

    [Fact]
    public async Task The_nearest_curated_host_is_adopted_on_its_tcp_port()
    {
        var h = new Harness(this, vantage: false);
        h.Tracer.AdoptCompletedRun(new UpstreamTracerState { WanInterface = h.Wan });
        _probe.Rtt["203.0.113.60"] = 20;
        _probe.Rtt["203.0.113.61"] = 9;
        Task<string?> Resolve(string host, CancellationToken _) => Task.FromResult<string?>(
            host.StartsWith("ber-tc") ? "203.0.113.60" : host.StartsWith("hmb-tc") ? "203.0.113.61" : null);

        await h.Tracer.InjectAccessIspFallbackAsync(3320, "Deutsche Telekom", 3, Resolve, CancellationToken.None);

        var hop = h.Tracer.State.AccessHops.Should().ContainSingle().Subject;
        (hop.Address, hop.RespondedTo, hop.Port).Should().Be(("203.0.113.61", ProbeMode.Tcp, 8080));
        _probe.Targets.Should().OnlyContain(t => t.Mode == ProbeMode.Tcp && t.Port == 8080);
    }

    [Fact]
    public async Task A_hand_made_tcp_target_on_another_port_is_not_taken_over()
    {
        await using var db = _factory.CreateDbContext();
        var mine = new MonitoringTarget
        {
            TargetId = "mine", Name = "Mine", Address = NewHost, ProbeMode = ProbeMode.Tcp, Port = 443, Enabled = false,
            TargetType = MonitoringTargetType.Custom, DiscoveryMethod = DiscoveryMethod.UserProvided, WanInterface = "wan",
        };
        db.MonitoringTargets.Add(mine);
        await db.SaveChangesAsync();

        await UpstreamTracerService.UpsertTargetAsync(db, Fallback(NewHost, ListedId), "wan", null, CancellationToken.None);
        await db.SaveChangesAsync();

        (mine.Enabled, mine.Name, mine.Port).Should().Be((false, "Mine", 443));
        (await db.MonitoringTargets.CountAsync(t => t.Address == NewHost && t.Port == 8080)).Should().Be(1);
    }

    [Fact]
    public async Task The_review_diff_leaves_out_what_the_counters_already_did()
    {
        var h = new Harness(this, vantage: false);
        await h.SeedTransitAsync(Old);
        await h.SeedTransitAsync(Sibling);
        foreach (var hours in new[] { 0, 6 }) await h.RunAsync(hours, OffPathOnTrace(Old, 80), OnPath(Sibling, 4));
        // A new network on the third run flags a review, so the run's candidates stay for it.
        await h.RunAsync(12, OffPathOnTrace(Old, 80), OnPath(Sibling, 4), OnPath("198.51.100.30", 6, asn: 64502));

        var state = h.Tracer.State;
        state.Step.Should().Be(TracerStep.ReviewingResults);
        (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().BeTrue();
        var old = state.TransitAsns.Single(t => t.HopAddress == Old);
        state.ReviewHasBaseline.Should().BeTrue();
        UpstreamReviewDiff.For(state, old).Should().Be(ReviewRowChange.None, "the drift counter already paused it; Save changes nothing");
    }

    [Theory]
    [InlineData(TracerStep.Done, true)]       // rehydrated after a restart
    [InlineData(TracerStep.Idle, true)]
    [InlineData(TracerStep.Failed, true)]
    [InlineData(TracerStep.ReviewingResults, false)]
    [InlineData(TracerStep.TracingTransitAsns, false)]
    public void A_flagged_review_is_rebuilt_only_when_nothing_holds_it(TracerStep step, bool lost) =>
        UpstreamRediscoveryService.ReviewIsLost(step).Should().Be(lost);

    [Fact]
    public async Task A_rebuilt_review_that_finds_no_change_clears_the_flag()
    {
        var h = new Harness(this, vantage: false) { KeepReviewFlag = true };
        await h.SeedTransitAsync(Sibling);
        await h.SeedAccessAsync(Access);
        await using (var db = _factory.CreateDbContext())
        {
            (await db.MonitoringSettings.FirstAsync()).UpstreamDiscoveryNeedsReview = true;
            await db.SaveChangesAsync();
        }

        await h.RunAsync(0, OnPath(Sibling, 4));

        (await h.SettingsAsync()).UpstreamDiscoveryNeedsReview.Should().BeFalse("the change the review was about is gone");
    }

    [Fact]
    public async Task One_wans_count_moves_only_that_wans_cadence()
    {
        await using var db = _factory.CreateDbContext();
        db.WanContexts.Add(new WanContext { Id = 7, Name = "Backup", WanInterface = "wan3" });
        db.SystemSettings.Add(new SystemSetting
        {
            Key = SystemSettingKeys.UpstreamAbsentAsnCountsPrefix + "wan3",
            Value = "{\"access:as64496\":{\"c\":1,\"t\":\"2026-01-01T00:00:00Z\"}}",
        });
        await db.SaveChangesAsync();

        (await UpstreamRediscoveryService.PrimaryHasPendingRecheckAsync(db, CancellationToken.None))
            .Should().BeFalse("a vantage WAN's count is not the primary's");
        (await UpstreamRediscoveryService.LoadRecheckPendingWansAsync(db, CancellationToken.None))
            .Should().Contain("wan3", "the vantage WAN rechecks its own absent ASN on the short cadence");
    }

    /// <summary>
    /// A real week of runs on one WAN (times and verdicts from a test site's log, addresses replaced):
    /// two exchange-port hops whose ping check flipped between runs. 'X' is a run that marked the hop
    /// off path. The first is off in three runs 6 h apart once, so it pauses then resumes when back;
    /// the second never strings three together.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_real_week_of_flipping_verdicts_pauses_only_the_sustained_one(bool vantage)
    {
        (string At, char A, char B)[] runs =
        [
            ("11-23 01:49", '.', '.'), ("11-23 08:10", '.', '.'), ("11-23 14:30", '.', '.'), ("11-23 20:33", '.', '.'),
            ("11-24 03:29", '.', '.'), ("11-24 09:33", '.', '.'), ("11-24 15:36", '.', '.'), ("11-24 21:41", 'X', '.'),
            ("11-25 03:54", '.', '.'), ("11-25 10:42", 'X', '.'), ("11-25 10:51", 'X', 'X'), ("11-25 11:21", 'X', 'X'),
            ("11-25 11:42", 'X', 'X'), ("11-25 11:54", 'X', '.'), ("11-25 17:59", '.', '.'), ("11-26 00:14", '.', 'X'),
            ("11-26 06:19", 'X', '.'), ("11-26 12:26", 'X', '.'), ("11-26 18:53", 'X', '.'), ("11-27 00:54", 'X', '.'),
            ("11-27 06:54", 'X', 'X'), ("11-27 12:55", '.', '.'), ("11-27 18:59", '.', '.'), ("11-28 01:00", '.', '.'),
            ("11-28 07:01", '.', '.'), ("11-28 13:50", '.', '.'), ("11-28 20:01", '.', '.'),
        ];
        const string a = "203.0.113.24", b = "203.0.113.34";
        var h = new Harness(this, vantage);
        var rowA = await h.SeedTransitAsync(a, ptr: "eqix.example.net");
        var rowB = await h.SeedTransitAsync(b, ptr: "peer1.example.net");
        var start = DateTime.ParseExact(runs[0].At, "MM-dd HH:mm", null);

        var pausedAt = new List<string>();
        foreach (var (at, va, vb) in runs)
        {
            var hours = (DateTime.ParseExact(at, "MM-dd HH:mm", null) - start).TotalHours;
            await h.RunAsync(hours,
                va == 'X' ? OffPathOnTrace(a, 26) : OnPath(a, 22),
                vb == 'X' ? OffPathOnTrace(b, 25) : OnPath(b, 22));
            if (!(await h.RowAsync(rowA)).Enabled) pausedAt.Add(at);
            (await h.RowAsync(rowB)).Enabled.Should().BeTrue($"the second hop is never off in three runs 6 h apart ({at})");
        }

        pausedAt.Should().Equal(["11-26 18:53", "11-27 00:54", "11-27 06:54"],
            "paused on the third run 6 h apart, and resumed at the next run that found it on the path");
        _audit.Paused().Should().ContainSingle(e => e.TargetName == rowA.Name);
        _audit.Resumed().Should().ContainSingle(e => e.TargetName == rowA.Name);
        (await h.RowAsync(rowA)).PauseOrigin.Should().BeNull();
    }

    // ---- candidates, as the trace and verdict steps leave them ----

    private static TransitAsnCandidate OnPath(string address, double rtt, int asn = TransitAsn) => new()
    {
        AsnNumber = asn, AsnName = "Example Transit", Method = DiscoveryMethod.DirectRouter,
        TargetId = "t-" + address, HopAddress = address, HopHostname = Router, VerifiedRttMs = rtt,
        RespondedTo = ProbeMode.Icmp,
    };

    private static TransitAsnCandidate OffPathOnTrace(string address, double pingRtt, int asn = TransitAsn)
    {
        var c = OnPath(address, pingRtt, asn);
        c.Unreachable = true;
        c.OffPath = true;
        return c;
    }

    private static TransitAsnCandidate Saved(TransitAsnCandidate c, bool enabled)
    {
        c.PreservedFromExisting = true;
        c.Enabled = enabled;
        return c;
    }

    private static AccessHopCandidate[] AccessHop(string address) =>
    [
        new AccessHopCandidate
        {
            TargetId = "a-" + address, Label = "Access " + address, Address = address, AsnNumber = AccessAsn,
            AsnName = "Example ISP", RespondedTo = ProbeMode.Icmp, VerifiedRttMs = 2,
        },
    ];

    private static AccessHopCandidate[] Unanswered(string address)
    {
        var hops = AccessHop(address);
        hops[0].Unreachable = true;
        hops[0].VerifiedRttMs = null;
        return hops;
    }

    private static AccessHopCandidate[] CustomerPremises(string address)
    {
        var hops = AccessHop(address);
        hops[0].CustomerPremises = true;
        return hops;
    }

    // ---- harness ----

    private sealed class Harness
    {
        private readonly UpstreamAutomaticRunFlowTests _t;
        private readonly bool _vantage;
        private readonly UpstreamRediscoveryService _scheduler;
        private readonly WanContext _context = new() { Id = 5, Name = "Backup", WanInterface = "wan3" };

        public UpstreamTracerService Tracer { get; }

        /// <summary>Leaves a flagged review in place between runs, as when nobody has saved it yet.</summary>
        public bool KeepReviewFlag { get; set; }
        public string Wan => _vantage ? "wan3" : "wan";

        public Harness(UpstreamAutomaticRunFlowTests t, bool vantage)
        {
            _t = t;
            _vantage = vantage;
            var services = new ServiceCollection().BuildServiceProvider();
            Tracer = new UpstreamTracerService("default", isDefault: true, null!, null!, null!, new IspHealthRegistry(services),
                () => t._probe, null!, t._factory, null!, null!, null!, NullLogger<UpstreamTracerService>.Instance,
                vantage ? new UpstreamTracerService.WanProbeBinding(5, "wan3", null) : null);
            _scheduler = new UpstreamRediscoveryService(t._factory, null!, null!, null!, null!,
                NullLogger<UpstreamRediscoveryService>.Instance, audit: t._audit);
            if (vantage)
            {
                using var db = t._factory.CreateDbContext();
                db.WanContexts.Add(new WanContext { Id = 5, Name = "Backup", WanInterface = "wan3" });
                db.SaveChanges();
            }
        }

        public Task<MonitoringTarget> SeedTransitAsync(string address, bool enabled = true, int asn = TransitAsn,
            string? ptr = Router, DiscoveryMethod method = DiscoveryMethod.DirectRouter, string? targetId = null) =>
            SeedAsync(new MonitoringTarget
            {
                TargetId = targetId ?? "t-" + address, Name = "Target " + address, Address = address,
                TargetType = MonitoringTargetType.Transit, DiscoveryMethod = method, AsnNumber = asn,
                PtrHostname = ptr, Enabled = enabled, AutoDiscovered = method != DiscoveryMethod.UserProvided,
            });

        public Task<MonitoringTarget> SeedAccessAsync(string address, bool enabled = true) =>
            SeedAsync(new MonitoringTarget
            {
                TargetId = "a-" + address, Name = "Access " + address, Address = address,
                TargetType = MonitoringTargetType.AccessIsp, DiscoveryMethod = DiscoveryMethod.DirectRouter,
                AsnNumber = AccessAsn, Enabled = enabled, AutoDiscovered = true,
            });

        public Task<MonitoringTarget> SeedFallbackAsync(string address, string targetId, bool enabled = true, int asn = 3320) =>
            SeedAsync(new MonitoringTarget
            {
                TargetId = targetId, Name = "Fallback " + address, Address = address, ProbeMode = ProbeMode.Icmp,
                TargetType = MonitoringTargetType.AccessIsp, DiscoveryMethod = DiscoveryMethod.ConfiguredFallback,
                AsnNumber = asn, Enabled = enabled, AutoDiscovered = true,
            });

        private async Task<MonitoringTarget> SeedAsync(MonitoringTarget row)
        {
            row.WanInterface = Wan;
            row.WanContextId = _vantage ? 5 : null;
            await using var db = _t._factory.CreateDbContext();
            db.MonitoringTargets.Add(row);
            await db.SaveChangesAsync();
            return row;
        }

        public async Task<MonitoringTarget> RowAsync(MonitoringTarget row)
        {
            await using var db = _t._factory.CreateDbContext();
            return await db.MonitoringTargets.AsNoTracking().FirstAsync(r => r.Id == row.Id);
        }

        public async Task<MonitoringSettings> SettingsAsync()
        {
            await using var db = _t._factory.CreateDbContext();
            return await db.MonitoringSettings.AsNoTracking().FirstAsync();
        }

        /// <summary>What Pause in Latency Targets (and Flaky Monitoring Targets' Disable) records.</summary>
        public async Task UserPauseAsync(MonitoringTarget row)
        {
            await using var db = _t._factory.CreateDbContext();
            (await db.MonitoringTargets.FirstAsync(r => r.Id == row.Id))
                .MarkPaused(TargetPauseOrigin.User, "alice", null, T0);
            await db.SaveChangesAsync();
        }

        /// <summary>
        /// An operator's run and Save on this WAN: the same reconcile as a run, then the review's commit
        /// with the checkboxes as the run proposed them.
        /// </summary>
        public async Task ReviewAndSaveAsync(params TransitAsnCandidate[] transits)
        {
            var state = new UpstreamTracerState
            {
                WanInterface = Wan,
                TransitAsns = transits.Select(Copy).ToList(),
                AccessHops = AccessHop(Access).Select(Copy).ToList(),
            };
            await using (var db = _t._factory.CreateDbContext())
            {
                var saved = UpstreamTracerService.GroupSavedByAddress(await db.MonitoringTargets.AsNoTracking().ToListAsync());
                UpstreamTracerService.ReconcileTransitCandidates(state.TransitAsns, saved, Wan, !_vantage);
                foreach (var hop in state.AccessHops) UpstreamTracerService.ReconcileAccessHop(hop, saved, Wan, !_vantage);
            }
            Tracer.AdoptCompletedRun(state);
            await Tracer.CommitResultsAsync(automatic: false, CancellationToken.None, "alice");
        }

        /// <summary>What Resume in Latency Targets records.</summary>
        public async Task UserResumeAsync(MonitoringTarget row)
        {
            await using var db = _t._factory.CreateDbContext();
            (await db.MonitoringTargets.FirstAsync(r => r.Id == row.Id)).MarkResumed(byUser: true);
            await db.SaveChangesAsync();
        }

        /// <summary>
        /// One accepted automatic run: the reconcile and verdict marks as the tracer applies them, the
        /// shared post-run evaluation, then the scheduler's completion for this flavor, in a fresh
        /// database context like each scheduler tick.
        /// </summary>
        public async Task RunAsync(double hours, params TransitAsnCandidate[] transits) =>
            await RunAsync(hours, transits, []);

        public async Task RunAsync(double hours, AccessHopCandidate[] access) =>
            await RunAsync(hours, [OnPath(Sibling, 4)], access);

        private async Task RunAsync(double hours, TransitAsnCandidate[] transits, AccessHopCandidate[] access)
        {
            var state = new UpstreamTracerState
            {
                WanInterface = Wan,
                TransitAsns = transits.Select(Copy).ToList(),
                AccessHops = (access.Length > 0 ? access : AccessHop(Access)).Select(Copy).ToList(),
            };
            await using (var db = _t._factory.CreateDbContext())
            {
                var saved = UpstreamTracerService.GroupSavedByAddress(await db.MonitoringTargets.AsNoTracking().ToListAsync());
                UpstreamTracerService.ReconcileTransitCandidates(state.TransitAsns, saved, Wan, !_vantage);
                foreach (var hop in state.AccessHops) UpstreamTracerService.ReconcileAccessHop(hop, saved, Wan, !_vantage);
            }
            // The verdicts uncheck their candidate after the reconcile, as VerifyReachabilityAsync does.
            foreach (var t in state.TransitAsns.Where(t => t.Unreachable)) t.Enabled = false;
            foreach (var hop in state.AccessHops.Where(h => h.Unreachable || h.CustomerPremises)) hop.Enabled = false;
            UpstreamTracerService.ApplyTransitClumpSelection(state.TransitAsns);
            await using (var evalDb = _t._factory.CreateDbContext())
                await UpstreamRediscoveryService.EvaluateCompletedRunAsync(evalDb, state, T0.AddHours(hours), CancellationToken.None);

            Tracer.AdoptCompletedRun(state);
            _scheduler.UtcNow = () => T0.AddHours(hours);
            await using var tick = _t._factory.CreateDbContext();
            if (_vantage)
                await _scheduler.CompleteContextRunAsync(tick, Tracer, _context, "default", "WAN context 'Backup' (wan3)", CancellationToken.None);
            else
            {
                var settings = await tick.MonitoringSettings.FirstAsync();
                if (!KeepReviewFlag) settings.UpstreamDiscoveryNeedsReview = false;   // the operator dealt with any earlier review
                await _scheduler.CompletePrimaryRunAsync(tick, Tracer, settings, "default", CancellationToken.None);
            }
        }

        private static TransitAsnCandidate Copy(TransitAsnCandidate c) => new()
        {
            AsnNumber = c.AsnNumber, AsnName = c.AsnName, Method = c.Method, TargetId = c.TargetId,
            HopAddress = c.HopAddress, HopHostname = c.HopHostname, VerifiedRttMs = c.VerifiedRttMs,
            RespondedTo = c.RespondedTo, Unreachable = c.Unreachable, OffPath = c.OffPath, Enabled = c.Enabled,
        };

        private static AccessHopCandidate Copy(AccessHopCandidate h) => new()
        {
            TargetId = h.TargetId, Label = h.Label, Address = h.Address, AsnNumber = h.AsnNumber, AsnName = h.AsnName,
            RespondedTo = h.RespondedTo, VerifiedRttMs = h.VerifiedRttMs, Unreachable = h.Unreachable,
            CustomerPremises = h.CustomerPremises, Enabled = h.Enabled, Method = h.Method,
            Port = h.Port,
        };
    }

    private sealed class TestDbFactory(DbContextOptions<NetworkOptimizerDbContext> options) : IDbContextFactory<NetworkOptimizerDbContext>
    {
        public NetworkOptimizerDbContext CreateDbContext() => new(options);
    }

    /// <summary>Direct pings: an address with an RTT answers 3/3 at it; anything else does not answer.</summary>
    private sealed class FakeProbe : IProbeExecutor
    {
        public Dictionary<string, double> Rtt { get; } = new(StringComparer.OrdinalIgnoreCase) { [Old] = 80 };
        public List<string> Pinged { get; } = new();
        public List<ProbeTarget> Targets { get; } = new();
        public ProbeVantage Vantage => ProbeVantage.Server;

        public Task<ProbeCapability> GetCapabilityAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<PingProbeResult> PingAsync(ProbeTarget target, int count = 10, TimeSpan? perPingTimeout = null, CancellationToken ct = default)
        {
            Pinged.Add(target.Address);
            Targets.Add(target);
            var answers = Rtt.TryGetValue(target.Address, out var rtt);
            return Task.FromResult(new PingProbeResult
            {
                Target = target, Vantage = Vantage, Timestamp = DateTime.UtcNow, Sent = count,
                Received = answers ? count : 0, RttMinMs = answers ? rtt : null, RttAvgMs = answers ? rtt : null,
            });
        }

        public Task<TcpProbeResult> TcpProbeAsync(ProbeTarget target, TimeSpan? timeout = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<TracerouteResult> TracerouteAsync(ProbeTarget target, int maxHops = 30, TimeSpan? perHopTimeout = null,
            TimeSpan? totalDeadline = null, int? probesPerHop = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeAudit : IAuditLogger
    {
        public List<NetworkOptimizer.Storage.Models.Identity.AuditEvent> Events { get; } = new();
        public void Log(NetworkOptimizer.Storage.Models.Identity.AuditEvent auditEvent) => Events.Add(auditEvent);

        private IEnumerable<NetworkOptimizer.Storage.Models.Identity.AuditEvent> TargetChanges(bool enabled) =>
            Events.Where(e => e.TargetType == "monitoring_target" && e.DetailsJson != null
                && e.DetailsJson.Contains($"\"enabled\":{(enabled ? "true" : "false")}"));

        public List<NetworkOptimizer.Storage.Models.Identity.AuditEvent> Paused() => TargetChanges(false).ToList();
        // An automatic commit's adds are audited enabled too; they are not resumes.
        public List<NetworkOptimizer.Storage.Models.Identity.AuditEvent> Resumed() =>
            TargetChanges(true).Where(e => !e.DetailsJson!.Contains("found by")).ToList();
    }
}
