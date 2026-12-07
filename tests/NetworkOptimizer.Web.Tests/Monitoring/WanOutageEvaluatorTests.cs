using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Monitoring.Probes;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.Firmware;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>
/// The state-machine half of the WAN outage alert family, driven the way production drives it:
/// probe results into <see cref="MonitoringAlertEvaluator"/>, which runs the per-target machines
/// and hands the WAN-facing ones to <see cref="WanOutageEvaluator"/>. What these pin down is the
/// promise the feature makes - one notification per event instead of one per target: an outage
/// publishes once, a partial that becomes total is superseded rather than stacked, a whole site
/// going dark collapses into a single rollup that releases back to per-WAN alerts as soon as the
/// WANs differ again, and both a flap and a monitoring gap publish nothing at all. Fabric and
/// custom targets keep their per-target events throughout.
///
/// Time is faked because both machines are cadence-driven: a target needs three consecutive
/// failed probes, and the WAN verdict then has to hold three evaluation passes 30 seconds apart.
/// Probes arrive faster than passes run, exactly as they do in production (10 s polling against
/// the 30 s pass throttle), which is what lets the flap test move a verdict in and out inside a
/// single evaluation window.
/// </summary>
public class WanOutageEvaluatorTests
{
    /// <summary>
    /// Probe rounds comfortably past what it takes to open or close an alert. Opening needs two
    /// failed probes per target and two confirming passes; closing needs three successes to clear
    /// each per-target machine and three passes, so this is sized for the slower of the two. Extra
    /// rounds are harmless - the state machine only publishes on transitions.
    /// </summary>
    private const int RoundsToConfirm = 8;

    /// <summary>A hair over the evaluator's pass interval, so each round runs exactly one pass.</summary>
    private const int SecondsPerPass = 11;

    private static readonly DateTime Start = new(2026, 7, 25, 12, 0, 0, DateTimeKind.Utc);

    private static readonly MonitoringTarget WanAccess =
        Target("wan-access", "Acme Fiber first hop", "192.0.2.1", MonitoringTargetType.AccessIsp,
            "wan", 64500, "Acme Fiber");
    private static readonly MonitoringTarget WanTransit =
        Target("wan-transit", "TransitNet", "198.51.100.1", MonitoringTargetType.Transit,
            "wan", 64501, "TransitNet");
    private static readonly MonitoringTarget WanResolverA =
        Target("wan-resolver-a", "resolver-a", "203.0.113.10", MonitoringTargetType.InternetService,
            "wan", 64510, "Alpha Cloud");
    private static readonly MonitoringTarget WanResolverB =
        Target("wan-resolver-b", "resolver-b", "203.0.113.20", MonitoringTargetType.InternetService,
            "wan", 64520, "Beta Cloud");

    private static readonly MonitoringTarget Wan2Access =
        Target("wan2-access", "Beta Cable first hop", "192.0.2.65", MonitoringTargetType.AccessIsp,
            "wan2", 64600, "Beta Cable");
    private static readonly MonitoringTarget Wan2Transit =
        Target("wan2-transit", "TransitNet via Beta Cable", "198.51.100.65", MonitoringTargetType.Transit,
            "wan2", 64501, "TransitNet");
    private static readonly MonitoringTarget Wan2ResolverA =
        Target("wan2-resolver-a", "resolver-c", "203.0.113.65", MonitoringTargetType.InternetService,
            "wan2", 64510, "Alpha Cloud");
    private static readonly MonitoringTarget Wan2ResolverB =
        Target("wan2-resolver-b", "resolver-d", "203.0.113.75", MonitoringTargetType.InternetService,
            "wan2", 64520, "Beta Cloud");

    private static readonly MonitoringTarget[] WanTargets =
        [WanAccess, WanTransit, WanResolverA, WanResolverB];
    private static readonly MonitoringTarget[] Wan2Targets =
        [Wan2Access, Wan2Transit, Wan2ResolverA, Wan2ResolverB];
    private static readonly MonitoringTarget[] WanDestinations = [WanResolverA, WanResolverB];
    private static readonly MonitoringTarget[] WanPath = [WanAccess, WanTransit];
    private static readonly MonitoringTarget[] NoTargets = [];

    private readonly CapturingBus _bus = new();
    private readonly FakeTimeProvider _time = new(Start);
    // Reassigned by the restart tests, which start from stored alerts.
    private MonitoringAlertEvaluator _evaluator;

    public WanOutageEvaluatorTests()
    {
        _evaluator = BuildEvaluator(BuildContext());
    }

    private MonitoringAlertEvaluator BuildEvaluator(WanOutageContext context,
        RolloutSuppressionRegistry? rolloutWindows = null, IServiceScopeFactory? stored = null,
        FakeContextSource? source = null)
    {
        var wanOutages = new WanOutageEvaluator(_bus, NullLogger<WanOutageEvaluator>.Instance,
            source ?? new FakeContextSource(context), rolloutWindows: rolloutWindows, timeProvider: _time, scopeFactory: stored);
        return new MonitoringAlertEvaluator(_bus, NullLogger<MonitoringAlertEvaluator>.Instance,
            new DeviceTransitionTracker(), wanOutages, new DeviceOfflineDeduplicator(), rolloutWindows: rolloutWindows,
            scopeFactory: stored);
    }

    #region Per-WAN outages

    [Fact]
    public async Task EveryTargetOnOneWanFailing_PublishesOneOutageAndNoPerTargetEvents()
    {
        await RoundsAsync(RoundsToConfirm, failing: WanTargets, passing: Wan2Targets);

        _bus.Published.Should().ContainSingle();
        var evt = _bus.Published.Single();
        evt.EventType.Should().Be("monitoring.wan_outage");
        evt.Severity.Should().Be(AlertSeverity.Critical);
        evt.DeviceId.Should().Be("wan");
        evt.Title.Should().StartWith("Internet down on Acme Fiber WAN1");
        _bus.Published.Should().NotContain(e => e.EventType == "monitoring.target_offline");
    }

    [Fact]
    public async Task DestinationsFailingWhileThePathAnswers_PublishesOnePartialOutage()
    {
        await RoundsAsync(RoundsToConfirm, failing: WanDestinations,
            passing: [.. WanPath, .. Wan2Targets]);

        _bus.Published.Should().ContainSingle();
        var evt = _bus.Published.Single();
        evt.EventType.Should().Be("monitoring.wan_outage_partial");
        evt.Severity.Should().Be(AlertSeverity.Warning);
        evt.DeviceId.Should().Be("wan");
    }

    /// <summary>
    /// Two scattered destinations among many healthy ones is a narrow partial: it holds about
    /// three minutes before opening, where a broad one opens on the total's clock.
    /// </summary>
    [Fact]
    public async Task NarrowPartial_OpensOnlyOnceItHoldsThreeMinutes()
    {
        MonitoringTarget[] healthyDestinations =
        [
            Target("wan-resolver-c", "resolver-c", "203.0.113.30", MonitoringTargetType.InternetService, "wan", 64530, "Gamma Cloud"),
            Target("wan-resolver-d", "resolver-d", "203.0.113.40", MonitoringTargetType.InternetService, "wan", 64531, "Delta Cloud"),
            Target("wan-resolver-e", "resolver-e", "203.0.113.50", MonitoringTargetType.InternetService, "wan", 64532, "Echo Cloud"),
            Target("wan-resolver-f", "resolver-f", "203.0.113.60", MonitoringTargetType.InternetService, "wan", 64533, "Foxtrot Cloud"),
            Target("wan-resolver-g", "resolver-g", "203.0.113.70", MonitoringTargetType.InternetService, "wan", 64534, "Golf Cloud"),
        ];

        await RoundsAsync(RoundsToConfirm, failing: WanDestinations,
            passing: [.. WanPath, .. healthyDestinations, .. Wan2Targets]);
        _bus.Published.Should().BeEmpty();

        await RoundsAsync(12, failing: WanDestinations,
            passing: [.. WanPath, .. healthyDestinations, .. Wan2Targets]);
        _bus.Published.Should().ContainSingle()
            .Which.EventType.Should().Be("monitoring.wan_outage_partial");
    }

    /// <summary>
    /// A partial that grows into the whole connection is superseded, never stacked: the total
    /// follows once, and the partial is not repeated as the picture worsens.
    /// </summary>
    [Fact]
    public async Task PartialThatBecomesTotal_IsFollowedByExactlyOneOutage()
    {
        await RoundsAsync(RoundsToConfirm, failing: WanDestinations,
            passing: [.. WanPath, .. Wan2Targets]);
        await RoundsAsync(RoundsToConfirm, failing: WanTargets, passing: Wan2Targets);

        _bus.Published.Select(e => e.EventType).Should()
            .Equal("monitoring.wan_outage_partial", "monitoring.wan_outage");
        _bus.Published[1].DeviceId.Should().Be("wan");
    }

    [Fact]
    public async Task WanThatComesBack_PublishesOneRecoveryAndThenStaysQuiet()
    {
        await RoundsAsync(RoundsToConfirm, failing: WanTargets, passing: Wan2Targets);
        await RoundsAsync(RoundsToConfirm, failing: NoTargets, passing: [.. WanTargets, .. Wan2Targets]);

        _bus.Published.Select(e => e.EventType).Should()
            .Equal("monitoring.wan_outage", "monitoring.wan_recovered");
        var recovered = _bus.Published[1];
        recovered.Severity.Should().Be(AlertSeverity.Info);
        recovered.DeviceId.Should().Be("wan");

        await RoundsAsync(RoundsToConfirm, failing: NoTargets, passing: [.. WanTargets, .. Wan2Targets]);

        _bus.Published.Should().HaveCount(2);
    }

    /// <summary>
    /// A backup WAN going dark matters, but not at the severity of the connection the site is
    /// actually using - and it says nothing about the WAN that is still passing traffic.
    /// </summary>
    [Fact]
    public async Task NonPrimaryWanDown_AlertsOnThatWanOnlyAndAtWarning()
    {
        await RoundsAsync(RoundsToConfirm, failing: Wan2Targets, passing: WanTargets);

        _bus.Published.Should().ContainSingle();
        var evt = _bus.Published.Single();
        evt.EventType.Should().Be("monitoring.wan_outage");
        evt.Severity.Should().Be(AlertSeverity.Warning);
        evt.DeviceId.Should().Be("wan2");
        evt.Title.Should().StartWith("Internet down on Beta Cable WAN2");
    }

    #endregion

    #region Site rollup

    [Fact]
    public async Task EveryWanDownTogether_PublishesOneSiteRollupInsteadOfPerWanOutages()
    {
        await RoundsAsync(RoundsToConfirm, failing: [.. WanTargets, .. Wan2Targets], passing: NoTargets);

        _bus.Published.Should().ContainSingle();
        var evt = _bus.Published.Single();
        evt.EventType.Should().Be("monitoring.wan_outage");
        evt.Severity.Should().Be(AlertSeverity.Critical);
        evt.DeviceId.Should().Be("all-wans");
        _bus.Published.Should().NotContain(e => e.DeviceId == "wan" || e.DeviceId == "wan2");
    }

    /// <summary>
    /// The rollup's premise is that every WAN is out. The moment one comes back the picture goes
    /// back to per-WAN: the rollup closes and the WAN still dark opens its own alert.
    /// </summary>
    [Fact]
    public async Task OneWanRecoveringUnderTheRollup_ClosesItAndOpensTheWanStillDown()
    {
        await RoundsAsync(RoundsToConfirm, failing: [.. WanTargets, .. Wan2Targets], passing: NoTargets);
        await RoundsAsync(RoundsToConfirm, failing: Wan2Targets, passing: WanTargets);

        _bus.Published.Should().HaveCount(3);
        _bus.Published[0].DeviceId.Should().Be("all-wans");
        _bus.Published.Single(e => e.EventType == "monitoring.wan_recovered")
            .DeviceId.Should().Be("wan");
        _bus.Published.Skip(1).Single(e => e.EventType == "monitoring.wan_outage")
            .DeviceId.Should().Be("wan2");
    }

    #endregion

    #region Alert links open on the targets that went down

    [Fact]
    public async Task OutageWithTheFirstHopDown_LinksToIsp()
    {
        await RoundsAsync(RoundsToConfirm, failing: WanTargets, passing: Wan2Targets);

        _bus.Published.Single().SourceUrl.Should().Contain("category=AccessIsp").And.Contain("wan=wan");
    }

    [Fact]
    public async Task OutageBeyondAnAnsweringFirstHop_LinksToTransit()
    {
        await RoundsAsync(RoundsToConfirm, failing: [WanTransit, .. WanDestinations],
            passing: [WanAccess, .. Wan2Targets]);

        var evt = _bus.Published.Should().ContainSingle().Subject;
        evt.EventType.Should().Be("monitoring.wan_outage");
        evt.SourceUrl.Should().Contain("category=Transit");
    }

    [Fact]
    public async Task PartialWithNoSharedBranch_LinksToInternet()
    {
        await RoundsAsync(RoundsToConfirm, failing: WanDestinations,
            passing: [.. WanPath, .. Wan2Targets]);

        _bus.Published.Single().SourceUrl.Should().Contain("category=InternetService");
    }

    [Fact]
    public async Task PartialBehindATransitHop_LinksToTransit()
    {
        await RoundsAsync(RoundsToConfirm, failing: [WanTransit, WanResolverA],
            passing: [WanAccess, WanResolverB, .. Wan2Targets]);

        var evt = _bus.Published.Should().ContainSingle().Subject;
        evt.EventType.Should().Be("monitoring.wan_outage_partial");
        evt.SourceUrl.Should().Contain("category=Transit");
    }

    [Fact]
    public async Task Recovery_LinksToTheSameViewAsItsOutage()
    {
        await RoundsAsync(RoundsToConfirm, failing: [WanTransit, .. WanDestinations],
            passing: [WanAccess, .. Wan2Targets]);
        await RoundsAsync(RoundsToConfirm, failing: NoTargets, passing: [.. WanTargets, .. Wan2Targets]);

        _bus.Published.Single(e => e.EventType == "monitoring.wan_recovered")
            .SourceUrl.Should().Contain("category=Transit");
    }

    [Fact]
    public async Task RecoveryAfterRestart_LinksToTheStoredOutagesView()
    {
        var stored = OpenAlertTestScope.Alert("monitoring.wan_outage", "wan", TimeSpan.FromMinutes(10));
        stored.SourceUrl = "/monitoring?tab=performance&category=Transit&at=1&wan=wan";
        _evaluator = BuildEvaluator(BuildContext(), stored: OpenAlertTestScope.With(stored));

        await RoundsAsync(RoundsToConfirm, failing: NoTargets, passing: [.. WanTargets, .. Wan2Targets]);

        _bus.Published.Should().ContainSingle().Which.SourceUrl.Should().Contain("category=Transit");
    }

    [Fact]
    public async Task Rollup_LinksToTheShallowestCategoryDownAcrossTheWans()
    {
        await RoundsAsync(RoundsToConfirm, failing: [.. WanTargets, .. Wan2Targets], passing: NoTargets);

        _bus.Published.Single().SourceUrl.Should().Contain("category=AccessIsp").And.Contain("wan=all");
    }

    [Theory]
    [InlineData("/monitoring?tab=performance&category=Transit&at=1&wan=wan", "Transit")]
    [InlineData("/monitoring?tab=performance&at=1", null)]
    [InlineData(null, null)]
    public void LinkCategory_ReadsTheCategoryBackOffAStoredLink(string? url, string? expected) =>
        WanOutageEvaluator.LinkCategory(url).Should().Be(expected);

    #endregion

    #region What the WAN alerts must not change

    [Theory]
    [InlineData(MonitoringTargetType.Fabric)]
    [InlineData(MonitoringTargetType.Custom)]
    public async Task TargetOutsideTheWanCategories_StillPublishesPerTarget(MonitoringTargetType type)
    {
        var target = Target("lan-switch", "Switch 1", "192.0.2.10", type, deviceMac: "aabbccddeeff");

        await RoundsAsync(3, failing: [target], passing: NoTargets);

        _bus.Published.Should().ContainSingle();
        var evt = _bus.Published.Single();
        evt.EventType.Should().Be("monitoring.target_offline");
        evt.Severity.Should().Be(AlertSeverity.Warning);
        evt.Title.Should().Be("Switch 1 is offline");
        evt.DeviceId.Should().Be("aabbccddeeff");
    }

    /// <summary>
    /// A Device Restart marks the device and everything below it: its fabric target stays silent while
    /// the window is open, and alerts on the next failure once it closes.
    /// </summary>
    [Fact]
    public async Task FabricTargetInsideAPlannedRestartWindow_IsNotDeclaredOffline_UntilTheWindowCloses()
    {
        var windows = new RolloutSuppressionRegistry();
        _evaluator = BuildEvaluator(BuildContext(), windows);
        var target = Target("lan-ap", "AP 1", "192.0.2.20", MonitoringTargetType.Fabric, deviceMac: "aa:bb:cc:dd:ee:01");
        windows.Refresh(null!, "aa:bb:cc:dd:ee:01", DateTime.UtcNow);

        await RoundsAsync(3, failing: [target], passing: NoTargets);
        _bus.Published.Should().BeEmpty();

        windows.Clear(null!, "aa:bb:cc:dd:ee:01");
        await RoundsAsync(1, failing: [target], passing: NoTargets);
        _bus.Published.Should().ContainSingle().Which.EventType.Should().Be("monitoring.target_offline");
    }

    /// <summary>
    /// The firmware rollout clears its site's windows on every pass, rollout or not. A Device Restart's window is its own,
    /// so the switch it restarted stays silent through that clear.
    /// </summary>
    [Fact]
    public async Task FabricTargetInsideADeviceRestartWindow_StaysSilentThroughARolloutClear()
    {
        var windows = new RolloutSuppressionRegistry();
        _evaluator = BuildEvaluator(BuildContext(), windows);
        var target = Target("lan-switch", "Switch 1", "192.0.2.21", MonitoringTargetType.Fabric, deviceMac: "aa:bb:cc:dd:ee:02");
        windows.RefreshRestart(null!, "aa:bb:cc:dd:ee:02", DateTime.UtcNow);
        windows.ClearSite(null!);
        windows.Clear(null!, "aa:bb:cc:dd:ee:02");

        await RoundsAsync(3, failing: [target], passing: NoTargets);
        _bus.Published.Should().BeEmpty();
    }

    /// <summary>A local Custom target names no device, so any Device Restart on the site covers it. A public one never.</summary>
    [Fact]
    public async Task LocalCustomTargetDuringADeviceRestart_IsNotDeclaredOffline_APublicOneIs()
    {
        var windows = new RolloutSuppressionRegistry();
        _evaluator = BuildEvaluator(BuildContext(), windows);
        var local = Target("custom-nas", "NAS", "10.0.0.50", MonitoringTargetType.Custom);
        var remote = Target("custom-web", "Web", "203.0.113.90", MonitoringTargetType.Custom);
        windows.RefreshRestart(null!, "aa:bb:cc:dd:ee:03", DateTime.UtcNow);

        await RoundsAsync(3, failing: [local, remote], passing: NoTargets);
        _bus.Published.Should().ContainSingle().Which.DeviceIp.Should().Be("203.0.113.90");
    }

    /// <summary>Without a restart under way a local Custom target alerts as before.</summary>
    [Fact]
    public async Task LocalCustomTargetWithNoRestart_IsDeclaredOffline()
    {
        var windows = new RolloutSuppressionRegistry();
        _evaluator = BuildEvaluator(BuildContext(), windows);
        var local = Target("custom-nas", "NAS", "10.0.0.50", MonitoringTargetType.Custom);

        await RoundsAsync(3, failing: [local], passing: NoTargets);
        _bus.Published.Should().ContainSingle().Which.EventType.Should().Be("monitoring.target_offline");
    }

    /// <summary>
    /// Under load balancing every WAN carries live sessions, so a backup going dark is a real
    /// service loss rather than lost redundancy - it grades the same as the primary would.
    /// </summary>
    [Fact]
    public async Task NonPrimaryWanDownOnALoadBalancingSite_IsCritical()
    {
        var evaluator = BuildEvaluator(BuildContext(loadBalances: true));

        for (var round = 0; round < RoundsToConfirm; round++)
        {
            foreach (var target in Wan2Targets)
                await evaluator.EvaluateAsync(target, Probe(target, success: false));
            foreach (var target in WanTargets)
                await evaluator.EvaluateAsync(target, Probe(target, success: true));
            _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        }

        var evt = _bus.Published.Should().ContainSingle().Subject;
        evt.EventType.Should().Be("monitoring.wan_outage");
        evt.DeviceId.Should().Be("wan2");
        evt.Severity.Should().Be(AlertSeverity.Critical);
    }

    #endregion

    #region Fabric results for device offline confirmation

    [Fact]
    public async Task FabricResult_IsReadableByMacWhileFresh()
    {
        var target = Target("lan-switch", "Switch 1", "192.0.2.10", MonitoringTargetType.Fabric, deviceMac: "aa:bb:cc:dd:ee:ff");

        await _evaluator.EvaluateAsync(target, Probe(target, success: true));

        _evaluator.FabricReachable("AA-BB-CC-DD-EE-FF", TimeSpan.FromSeconds(30), DateTime.UtcNow).Should().BeTrue();
        _evaluator.FabricReachable("aa:bb:cc:dd:ee:ff", TimeSpan.FromSeconds(30), DateTime.UtcNow.AddMinutes(1)).Should().BeNull();
        _evaluator.FabricReachable("aa:bb:cc:dd:ee:00", TimeSpan.FromSeconds(30), DateTime.UtcNow).Should().BeNull();
    }

    /// <summary>A device whose fabric target answers is management-only: no ping needed, no outage announced.</summary>
    [Fact]
    public async Task DeviceDisconnected_WhileItsFabricTargetAnswers_IsNotAnOutage()
    {
        var target = Target("lan-switch", "Switch 1", "192.0.2.10", MonitoringTargetType.Fabric, deviceMac: "aa:bb:cc:dd:ee:ff");
        var devices = new DeviceStateAlertEvaluator(_bus, new DeviceTransitionTracker(), new DeviceOfflineDeduplicator(),
            NullLogger<DeviceStateAlertEvaluator>.Instance, fabric: _evaluator);

        for (var i = 0; i < 3; i++)
        {
            await _evaluator.EvaluateAsync(target, Probe(target, success: true));
            await devices.EvaluateAsync("aa:bb:cc:dd:ee:ff", "Switch 1", "192.0.2.10", DeviceType.Switch, 0, DateTime.UtcNow);
        }

        _bus.Published.Should().BeEmpty();
    }

    #endregion

    #region Restart

    [Fact]
    public async Task WanOutageOpenBeforeRestart_StillDown_IsNotRepublished()
    {
        _evaluator = BuildEvaluator(BuildContext(), stored: OpenAlertTestScope.With(
            OpenAlertTestScope.Alert("monitoring.wan_outage", "wan", TimeSpan.FromMinutes(10))));

        await RoundsAsync(RoundsToConfirm, failing: WanTargets, passing: Wan2Targets);

        _bus.Published.Should().BeEmpty();
    }

    /// <summary>An outage that ended while the server was down is closed, not left open forever.</summary>
    [Fact]
    public async Task WanOutageOpenBeforeRestart_BackNow_PublishesRecovery()
    {
        _evaluator = BuildEvaluator(BuildContext(), stored: OpenAlertTestScope.With(
            OpenAlertTestScope.Alert("monitoring.wan_outage_partial", "wan", TimeSpan.FromMinutes(10))));

        await RoundsAsync(RoundsToConfirm, failing: NoTargets, passing: [.. WanTargets, .. Wan2Targets]);

        var evt = _bus.Published.Should().ContainSingle().Subject;
        evt.EventType.Should().Be("monitoring.wan_recovered");
        evt.DeviceId.Should().Be("wan");
    }

    [Fact]
    public async Task RollupOpenBeforeRestart_OneWanBack_ClosesItAndOpensTheOtherWan()
    {
        _evaluator = BuildEvaluator(BuildContext(), stored: OpenAlertTestScope.With(
            OpenAlertTestScope.Alert("monitoring.wan_outage", "all-wans", TimeSpan.FromMinutes(10))));

        await RoundsAsync(RoundsToConfirm, failing: Wan2Targets, passing: WanTargets);

        _bus.Published.Select(e => (e.EventType, e.DeviceId)).Should().Equal(
            ("monitoring.wan_recovered", "wan"), ("monitoring.wan_outage", "wan2"));
    }

    [Fact]
    public async Task TargetOfflineBeforeRestart_PublishesItsRecovery()
    {
        var target = Target("lan-switch", "Switch 1", "192.0.2.10", MonitoringTargetType.Custom);
        _evaluator = BuildEvaluator(BuildContext(), stored: OpenAlertTestScope.With(
            OpenAlertTestScope.Alert("monitoring.target_offline", null, TimeSpan.FromMinutes(10), context: ("target_id", "lan-switch"))));

        await RoundsAsync(3, failing: NoTargets, passing: [target]);

        _bus.Published.Should().ContainSingle().Which.EventType.Should().Be("monitoring.target_recovered");
    }

    #endregion

    #region Silences

    /// <summary>
    /// A verdict that does not hold long enough is not an outage. Probes run faster than passes,
    /// so a WAN can go dark and come back inside a couple of evaluation windows - which is what
    /// the confirmation count exists to swallow.
    /// </summary>
    [Fact]
    public async Task VerdictThatDoesNotHoldLongEnough_PublishesNothing()
    {
        // First failed probe: the pass it triggers has nothing recorded to judge yet.
        await ProbeAsync(WanTargets, success: false);

        // Second failed probe puts every target over the failing threshold, and the pass that
        // comes with it reaches a Total verdict - one confirming pass, one short of opening.
        _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        await ProbeAsync(WanTargets, success: false);

        // Back up before the next pass. A success resets the failure count immediately (the
        // targets never reached the per-target offline threshold), so that pass sees a healthy
        // WAN and the pending Total never gets its second confirmation.
        _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        await ProbeAsync(WanTargets, success: true);

        _bus.Published.Should().BeEmpty();
    }

    /// <summary>
    /// Targets that stop reporting say nothing about the WAN: a monitoring gap (agent gone,
    /// collection stopped) must not confirm an outage out of stale states.
    /// </summary>
    [Fact]
    public async Task WanWhoseTargetsStopReporting_PublishesNothing()
    {
        // One confirming pass on a failing WAN, then wan stops reporting entirely.
        await ProbeAsync(WanTargets, success: false);
        _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        await ProbeAsync(WanTargets, success: false);

        // The other WAN keeps reporting, so passes keep running with wan's states long stale.
        _time.Advance(TimeSpan.FromMinutes(10));
        await RoundsAsync(RoundsToConfirm, failing: NoTargets, passing: Wan2Targets);

        _bus.Published.Should().BeEmpty();
    }

    /// <summary>
    /// A UniFi OS update reboots the gateway, which takes WAN with it. The outage is expected
    /// and the rollout's own alerts cover it. WAN alerts must stay quiet.
    /// </summary>
    [Fact]
    public async Task WanOutageDuringOsCycle_IsSuppressed()
    {
        var registry = new RolloutSuppressionRegistry();
        var evaluator = BuildEvaluator(BuildContext(), registry);
        registry.RefreshOsCycle("main", _time.GetUtcNow().UtcDateTime);

        for (var round = 0; round < RoundsToConfirm; round++)
        {
            foreach (var target in WanTargets)
                await evaluator.EvaluateAsync(target, Probe(target, success: false));
            foreach (var target in Wan2Targets)
                await evaluator.EvaluateAsync(target, Probe(target, success: true));
            registry.RefreshOsCycle("main", _time.GetUtcNow().UtcDateTime);
            _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        }

        _bus.Published.Should().BeEmpty();
    }

    private const string Wan2ModemMac = "aa:bb:cc:dd:ee:ff";

    private static WanOutageContext ContextWithWan2Modem() =>
        BuildContext() with
        {
            CarrierModemMacByWan = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["wan2"] = Wan2ModemMac }
        };

    /// <summary>
    /// The cellular modem carrying a WAN is upgrading in a rollout step: that WAN's outage is
    /// expected and stays quiet, while the other WAN still alerts.
    /// </summary>
    [Fact]
    public async Task WanOutageWhileItsModemCycles_IsSuppressedOnThatWanOnly()
    {
        var registry = new RolloutSuppressionRegistry();
        var evaluator = BuildEvaluator(ContextWithWan2Modem(), registry);

        for (var round = 0; round < RoundsToConfirm; round++)
        {
            registry.RefreshCarrier("main", "AA-BB-CC-DD-EE-FF", _time.GetUtcNow().UtcDateTime);
            foreach (var target in Wan2Targets)
                await evaluator.EvaluateAsync(target, Probe(target, success: false));
            foreach (var target in WanTargets)
                await evaluator.EvaluateAsync(target, Probe(target, success: true));
            _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        }
        _bus.Published.Should().BeEmpty();

        for (var round = 0; round < RoundsToConfirm; round++)
        {
            registry.RefreshCarrier("main", Wan2ModemMac, _time.GetUtcNow().UtcDateTime);
            foreach (var target in Wan2Targets)
                await evaluator.EvaluateAsync(target, Probe(target, success: false));
            foreach (var target in WanTargets)
                await evaluator.EvaluateAsync(target, Probe(target, success: false));
            _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        }
        _bus.Published.Should().NotContain(e => e.DeviceId == "wan2");
    }

    /// <summary>
    /// The carrier modems are read in the background, so the answer can land after the context
    /// load that asked for it. The evaluator takes it on the next pass, not at the next reload.
    /// </summary>
    [Fact]
    public async Task CarrierModemsThatLandAfterTheContextLoad_QuietTheWanOnTheNextPass()
    {
        var registry = new RolloutSuppressionRegistry();
        var source = new FakeContextSource(BuildContext());
        var evaluator = BuildEvaluator(BuildContext(), registry, source: source);

        foreach (var target in WanTargets.Concat(Wan2Targets))
            await evaluator.EvaluateAsync(target, Probe(target, success: true));
        _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));

        source.Carriers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["wan2"] = Wan2ModemMac };
        for (var round = 0; round < RoundsToConfirm; round++)
        {
            registry.RefreshCarrier("main", Wan2ModemMac, _time.GetUtcNow().UtcDateTime);
            foreach (var target in Wan2Targets)
                await evaluator.EvaluateAsync(target, Probe(target, success: false));
            foreach (var target in WanTargets)
                await evaluator.EvaluateAsync(target, Probe(target, success: true));
            _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        }
        _bus.Published.Should().BeEmpty();
    }

    /// <summary>
    /// The modem's window lapses once the step stops refreshing it. An outage still running after
    /// that is the carrier's, and opens.
    /// </summary>
    [Fact]
    public async Task WanOutageOutlastingTheModemWindow_Opens()
    {
        var registry = new RolloutSuppressionRegistry();
        var evaluator = BuildEvaluator(ContextWithWan2Modem(), registry);
        registry.RefreshCarrier("main", Wan2ModemMac, _time.GetUtcNow().UtcDateTime);

        var rounds = (int)(RolloutSuppressionRegistry.WindowFreshness.TotalSeconds / SecondsPerPass) + RoundsToConfirm;
        for (var round = 0; round < rounds; round++)
        {
            foreach (var target in Wan2Targets)
                await evaluator.EvaluateAsync(target, Probe(target, success: false));
            foreach (var target in WanTargets)
                await evaluator.EvaluateAsync(target, Probe(target, success: true));
            _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        }

        _bus.Published.Should().ContainSingle()
            .Which.DeviceId.Should().Be("wan2");
    }

    /// <summary>A modem with no window says nothing: its WAN's outage alerts as usual.</summary>
    [Fact]
    public async Task WanOutageWithItsModemIdle_Opens()
    {
        var registry = new RolloutSuppressionRegistry();
        var evaluator = BuildEvaluator(ContextWithWan2Modem(), registry);
        registry.RefreshCarrier("main", "00:11:22:33:44:55", _time.GetUtcNow().UtcDateTime);

        for (var round = 0; round < RoundsToConfirm; round++)
        {
            foreach (var target in Wan2Targets)
                await evaluator.EvaluateAsync(target, Probe(target, success: false));
            foreach (var target in WanTargets)
                await evaluator.EvaluateAsync(target, Probe(target, success: true));
            _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        }

        _bus.Published.Should().ContainSingle()
            .Which.DeviceId.Should().Be("wan2");
    }

    /// <summary>
    /// A rollout step between the server and the gateway cuts the server's probes off from the
    /// WAN, so their failures say nothing. They sit out the verdict rather than muting it.
    /// </summary>
    [Fact]
    public async Task TargetsProbedFromAVantageAStepCutsOff_SitOutTheVerdict()
    {
        var registry = new RolloutSuppressionRegistry();
        var evaluator = BuildEvaluator(BuildContext(), registry);
        registry.RefreshWanDark("main", "server", _time.GetUtcNow().UtcDateTime);

        for (var round = 0; round < RoundsToConfirm; round++)
        {
            foreach (var target in WanTargets)
                await evaluator.EvaluateAsync(target, Probe(target, success: false));
            foreach (var target in Wan2Targets)
                await evaluator.EvaluateAsync(target, Probe(target, success: true));
            registry.RefreshWanDark("main", "server", _time.GetUtcNow().UtcDateTime);
            _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        }

        _bus.Published.Should().BeEmpty();
    }

    /// <summary>
    /// The hold is per vantage: an agent on the gateway is never behind a LAN switch, so a real
    /// outage it reports during the same step still alerts.
    /// </summary>
    [Fact]
    public async Task AVantageTheStepLeavesConnected_StillReportsARealOutage()
    {
        var registry = new RolloutSuppressionRegistry();
        var evaluator = BuildEvaluator(BuildContext(), registry);
        registry.RefreshWanDark("main", "server", _time.GetUtcNow().UtcDateTime);

        for (var round = 0; round < RoundsToConfirm; round++)
        {
            foreach (var target in WanTargets)
                await evaluator.EvaluateAsync(target, Probe(target, success: false, vantage: "agent-7"));
            foreach (var target in Wan2Targets)
                await evaluator.EvaluateAsync(target, Probe(target, success: true, vantage: "agent-7"));
            registry.RefreshWanDark("main", "server", _time.GetUtcNow().UtcDateTime);
            _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        }

        _bus.Published.Should().ContainSingle()
            .Which.EventType.Should().Be("monitoring.wan_outage");
    }

    /// <summary>
    /// A Network app update restarts the console but the gateway stays up. WAN outages during
    /// one are real and must NOT be suppressed.
    /// </summary>
    [Fact]
    public async Task WanOutageDuringConsoleCycleOnly_IsNotSuppressed()
    {
        var registry = new RolloutSuppressionRegistry();
        var evaluator = BuildEvaluator(BuildContext(), registry);
        registry.RefreshConsoleCycle("main", _time.GetUtcNow().UtcDateTime);

        for (var round = 0; round < RoundsToConfirm; round++)
        {
            foreach (var target in WanTargets)
                await evaluator.EvaluateAsync(target, Probe(target, success: false));
            foreach (var target in Wan2Targets)
                await evaluator.EvaluateAsync(target, Probe(target, success: true));
            registry.RefreshConsoleCycle("main", _time.GetUtcNow().UtcDateTime);
            _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        }

        _bus.Published.Should().ContainSingle()
            .Which.EventType.Should().Be("monitoring.wan_outage");
    }

    /// <summary>
    /// If a WAN outage was already open before the OS update started, its recovery must still
    /// close it. Suppression gates opens, never closes.
    /// </summary>
    [Fact]
    public async Task WanRecoveryDuringOsCycle_StillFlows()
    {
        var registry = new RolloutSuppressionRegistry();
        var evaluator = BuildEvaluator(BuildContext(), registry);

        for (var round = 0; round < RoundsToConfirm; round++)
        {
            foreach (var target in WanTargets)
                await evaluator.EvaluateAsync(target, Probe(target, success: false));
            foreach (var target in Wan2Targets)
                await evaluator.EvaluateAsync(target, Probe(target, success: true));
            _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        }

        _bus.Published.Should().ContainSingle()
            .Which.EventType.Should().Be("monitoring.wan_outage");

        registry.RefreshOsCycle("main", _time.GetUtcNow().UtcDateTime);

        for (var round = 0; round < RoundsToConfirm; round++)
        {
            foreach (var target in WanTargets)
                await evaluator.EvaluateAsync(target, Probe(target, success: true));
            foreach (var target in Wan2Targets)
                await evaluator.EvaluateAsync(target, Probe(target, success: true));
            registry.RefreshOsCycle("main", _time.GetUtcNow().UtcDateTime);
            _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        }

        _bus.Published.Select(e => e.EventType).Should()
            .Equal("monitoring.wan_outage", "monitoring.wan_recovered");
    }

    #endregion

    #region Harness

    private async Task RoundsAsync(int rounds, IReadOnlyList<MonitoringTarget> failing,
        IReadOnlyList<MonitoringTarget> passing)
    {
        for (var round = 0; round < rounds; round++)
        {
            await ProbeAsync(failing, success: false);
            await ProbeAsync(passing, success: true);
            _time.Advance(TimeSpan.FromSeconds(SecondsPerPass));
        }
    }

    private async Task ProbeAsync(IReadOnlyList<MonitoringTarget> targets, bool success)
    {
        foreach (var target in targets)
            await _evaluator.EvaluateAsync(target, Probe(target, success));
    }

    private PingProbeResult Probe(MonitoringTarget target, bool success, string? vantage = null) => new()
    {
        Target = new ProbeTarget(target.Address, ProbeMode.Icmp),
        Vantage = vantage == null ? ProbeVantage.Server : new ProbeVantage(vantage, VantageKind.Server),
        Sent = 10,
        Received = success ? 10 : 0,
        Timestamp = _time.GetUtcNow().UtcDateTime,
        RttAvgMs = success ? 12.5 : (double?)null
    };

    private static MonitoringTarget Target(string targetId, string name, string address,
        MonitoringTargetType type, string? wanInterface = null, int? asnNumber = null,
        string? asnName = null, string? deviceMac = null) => new()
        {
            TargetId = targetId,
            Name = name,
            Address = address,
            TargetType = type,
            WanInterface = wanInterface,
            AsnNumber = asnNumber,
            AsnName = asnName,
            DeviceMac = deviceMac
        };

    /// <summary>
    /// Two WANs with a first hop, a transit hop and two destinations each. resolver-a sits behind
    /// the monitored transit; resolver-b reaches the internet another way, so a pair of dark
    /// destinations has no shared branch to be named after.
    /// </summary>
    private static WanOutageContext BuildContext(bool loadBalances = false) => new(
        PrimaryWanKey: "wan",
        Wans: new Dictionary<string, WanOutageWanInfo>(StringComparer.OrdinalIgnoreCase)
        {
            ["wan"] = new("wan", "Acme Fiber WAN1", TreatAsPrimary: true, CarriesTraffic: true, ConsoleUp: null),
            ["wan2"] = new("wan2", "Beta Cable WAN2", TreatAsPrimary: false,
                CarriesTraffic: loadBalances, ConsoleUp: null)
        },
        HopsByTargetId: new Dictionary<string, WanOutageHopInfo>
        {
            ["wan-access"] = Hop(1),
            ["wan-transit"] = Hop(3, "192.0.2.1"),
            ["wan-resolver-a"] = Hop(6, "192.0.2.1", "198.51.100.1"),
            ["wan-resolver-b"] = Hop(6, "192.0.2.1"),
            ["wan2-access"] = Hop(1),
            ["wan2-transit"] = Hop(3, "192.0.2.65"),
            ["wan2-resolver-a"] = Hop(6, "192.0.2.65", "198.51.100.65"),
            ["wan2-resolver-b"] = Hop(6, "192.0.2.65")
        },
        AccessNeighborIpByWan: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["wan"] = "192.0.2.1",
            ["wan2"] = "192.0.2.65"
        });

    private static WanOutageHopInfo Hop(int depth, params string[] ancestors) =>
        new(depth, new HashSet<string>(ancestors, StringComparer.OrdinalIgnoreCase));

    private sealed class FakeContextSource : WanOutageContextSource
    {
        private readonly WanOutageContext _context;

        public FakeContextSource(WanOutageContext context)
            : base(null!, null!, NullLogger<WanOutageContextSource>.Instance) => _context = context;

        internal override Task<WanOutageContext> LoadAsync(string siteSlug,
            IReadOnlyCollection<string> wanKeysInUse, CancellationToken ct = default) =>
            Task.FromResult(_context);

        /// <summary>What a background console read has produced so far; null until one lands.</summary>
        public IReadOnlyDictionary<string, string>? Carriers { get; set; }

        internal override IReadOnlyDictionary<string, string>? CarrierModems(string siteSlug) => Carriers;
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTime start) => _utcNow = new DateTimeOffset(start);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan by) => _utcNow = _utcNow.Add(by);
    }


    #endregion
}
