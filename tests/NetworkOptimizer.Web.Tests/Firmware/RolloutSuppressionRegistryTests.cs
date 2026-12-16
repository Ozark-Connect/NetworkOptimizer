using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Firmware;
using NetworkOptimizer.Web.Services.Monitoring;
using NetworkOptimizer.Web.Services.Monitoring.RebootReason;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Firmware;

/// <summary>
/// The mute that keeps a firmware rollout from reading as an outage, and the two evaluators that
/// consult it.
///
/// Two properties matter more than anything else here. The keys have to agree with the readers -
/// a writer colonizing MACs and a reader stripping them would silently disable the whole thing -
/// and the window has to LAPSE when nothing refreshes it, because an orchestrator that died must
/// not leave a site permanently unable to report devices offline.
/// </summary>
public class RolloutSuppressionRegistryTests
{
    private const string Site = "branch-office";
    private const string Mac = "aa:bb:cc:dd:ee:01";
    private static readonly DateTime Now = new(2026, 8, 14, 3, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ServerWanPath_DownWhileTheDefaultSitesGatewayCycles_AndLapses()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshOsCycle(SiteManagementService.DefaultSiteSlug, Now);

        registry.IsServerWanPathDown(Now).Should().BeTrue();
        registry.IsServerWanPathDown(Now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromSeconds(1)).Should().BeFalse();
    }

    [Fact]
    public void ServerWanPath_DownWhenAStepCutsTheServerOff()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshWanDark(SiteManagementService.DefaultSiteSlug, RolloutObserverLocator.ServerVantage, Now);

        registry.IsServerWanPathDown(Now).Should().BeTrue();
    }

    [Fact]
    public void ServerWanPath_OtherSitesAndOtherVantages_DoNotCount()
    {
        // A secondary site's "server" vantage is its on-site agent, never this server.
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshOsCycle(Site, Now);
        registry.RefreshWanDark(Site, RolloutObserverLocator.ServerVantage, Now);
        registry.RefreshWanDark(SiteManagementService.DefaultSiteSlug, "agent-3", Now);

        registry.IsServerWanPathDown(Now).Should().BeFalse();
    }

    [Fact]
    public void ARefreshedWindowSuppresses()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.Refresh(Site, Mac, Now);

        registry.IsInRolloutWindow(Site, Mac, Now).Should().BeTrue();
    }

    [Theory]
    [InlineData("aa:bb:cc:dd:ee:01")]
    [InlineData("AA:BB:CC:DD:EE:01")]
    [InlineData("aabbccddee01")]
    [InlineData("aa-bb-cc-dd-ee-01")]
    public void EverySpellingOfTheSameMacIsTheSameKey(string spelling)
    {
        var registry = new RolloutSuppressionRegistry();
        registry.Refresh(Site, Mac, Now);

        registry.IsInRolloutWindow(Site, spelling, Now).Should().BeTrue();
    }

    [Fact]
    public void AQuietWindow_MutesEveryDevice_NotTheConsole_AndLapses()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshDevicesQuiet(Site, Now);

        registry.IsInRolloutWindow(Site, Mac, Now.AddMinutes(4)).Should().BeTrue();
        registry.IsInRolloutWindow(Site, "aa:bb:cc:dd:ee:02", Now).Should().BeTrue();
        registry.IsInRolloutWindow(Site, null, Now).Should().BeFalse("the console's own alerts still flow");
        registry.IsInRolloutWindow("other-site", Mac, Now).Should().BeFalse();
        registry.IsInRolloutWindow(Site, Mac, Now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromSeconds(1)).Should().BeFalse();

        registry.ClearSite(Site);
        registry.IsInRolloutWindow(Site, Mac, Now).Should().BeTrue("a firmware rollout finishing does not end a zone change's window");
    }

    [Fact]
    public void TheDefaultSiteIsTheSameWhetherItIsNamedOrEmpty()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.Refresh("", Mac, Now);

        registry.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, Mac, Now).Should().BeTrue();
    }

    [Fact]
    public void OneSiteWindowNeverMutesAnother()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.Refresh(Site, Mac, Now);

        registry.IsInRolloutWindow("other-site", Mac, Now).Should().BeFalse();
    }

    [Fact]
    public void AWindowNobodyRefreshesLapses()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.Refresh(Site, Mac, Now);

        registry.IsInRolloutWindow(Site, Mac, Now + RolloutSuppressionRegistry.WindowFreshness).Should().BeTrue();
        registry.IsInRolloutWindow(Site, Mac, Now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromSeconds(1))
            .Should().BeFalse();
    }

    [Fact]
    public void ClearEndsAWindowAtOnce()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.Refresh(Site, Mac, Now);
        registry.Clear(Site, Mac);

        registry.IsInRolloutWindow(Site, Mac, Now).Should().BeFalse();
    }

    [Fact]
    public void ADeviceRestartWindow_SurvivesTheRolloutsClears_AndLapses()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshRestart(Site, Mac, Now);
        registry.Clear(Site, Mac);
        registry.ClearSite(Site);

        registry.IsInRolloutWindow(Site, Mac, Now).Should().BeTrue("the rollout's clears are not the restart's to end");
        registry.IsInRestartWindow(Site, Now).Should().BeTrue();
        registry.IsInRolloutWindow(Site, "aa:bb:cc:dd:ee:02", Now).Should().BeFalse("only the device the restart marked");
        registry.IsInRestartWindow("other-site", Now).Should().BeFalse();

        var lapsed = Now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromSeconds(1);
        registry.IsInRolloutWindow(Site, Mac, lapsed).Should().BeFalse();
        registry.IsInRestartWindow(Site, lapsed).Should().BeFalse();
    }

    [Fact]
    public void NoRestartWindowByDefault()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.Refresh(Site, Mac, Now);

        registry.IsInRestartWindow(Site, Now).Should().BeFalse("a rollout window is not a Device Restart");
    }

    [Fact]
    public void ClearingASiteDropsEveryWindowItHeld()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.Refresh(Site, Mac, Now);
        registry.Refresh(Site, "aa:bb:cc:dd:ee:02", Now);
        registry.ClearSite(Site);

        registry.IsInRolloutWindow(Site, Mac, Now).Should().BeFalse();
        registry.IsInRolloutWindow(Site, "aa:bb:cc:dd:ee:02", Now).Should().BeFalse();
    }

    [Fact]
    public void NothingIsSuppressedByDefault()
    {
        var registry = new RolloutSuppressionRegistry();

        registry.IsInRolloutWindow(Site, Mac, Now).Should().BeFalse();
    }

    // --- Console cycling (Network app or UniFi OS restart) ------------------------------------

    [Fact]
    public void ConsoleCycleSuppressesEveryDeviceOnTheSite()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshConsoleCycle(Site, Now);

        registry.IsInRolloutWindow(Site, Mac, Now).Should().BeTrue();
        registry.IsInRolloutWindow(Site, "ff:ff:ff:ff:ff:ff", Now).Should().BeTrue();
        registry.IsInRolloutWindow(Site, null, Now).Should().BeTrue();
    }

    [Fact]
    public void ConsoleCycleImpliesSiteActiveRollout()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshConsoleCycle(Site, Now);

        registry.IsSiteActiveRollout(Site, Now).Should().BeTrue();
    }

    [Fact]
    public void ConsoleCycleLapses()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshConsoleCycle(Site, Now);

        var expired = Now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromSeconds(1);
        registry.IsInRolloutWindow(Site, Mac, expired).Should().BeFalse();
        registry.IsSiteActiveRollout(Site, expired).Should().BeFalse();
    }

    [Fact]
    public void ClearSiteLeavesTheConsoleCycleToLapse()
    {
        // A console restart takes devices dark for a minute or two after the plan completes, so
        // this window must outlive ClearSite and expire on its own.
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshConsoleCycle(Site, Now);
        registry.ClearSite(Site);

        registry.IsInRolloutWindow(Site, Mac, Now).Should().BeTrue();
        registry.IsSiteActiveRollout(Site, Now).Should().BeTrue();

        var lapsed = Now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromSeconds(1);
        registry.IsInRolloutWindow(Site, Mac, lapsed).Should().BeFalse();
        registry.IsSiteActiveRollout(Site, lapsed).Should().BeFalse();
    }

    // --- OS cycling (UniFi OS update specifically) --------------------------------------------

    [Fact]
    public void OsCycleIsTrackedSeparately()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshOsCycle(Site, Now);

        registry.IsOsCycling(Site, Now).Should().BeTrue();
    }

    [Fact]
    public void ConsoleCycleAloneDoesNotImplyOsCycling()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshConsoleCycle(Site, Now);

        registry.IsOsCycling(Site, Now).Should().BeFalse();
    }

    [Fact]
    public void OsCycleLapses()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshOsCycle(Site, Now);

        var expired = Now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromSeconds(1);
        registry.IsOsCycling(Site, expired).Should().BeFalse();
    }

    [Fact]
    public void ClearSiteLeavesTheOsCycleToLapse()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshOsCycle(Site, Now);
        registry.ClearSite(Site);

        registry.IsOsCycling(Site, Now).Should().BeTrue();
        registry.IsOsCycling(Site, Now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromSeconds(1))
            .Should().BeFalse();
    }

    // --- Site-active rollout (device steps in flight) -----------------------------------------

    [Fact]
    public void SiteActiveRolloutFromDeviceSteps()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshSiteActive(Site, Now);

        registry.IsSiteActiveRollout(Site, Now).Should().BeTrue();
    }

    [Fact]
    public void SiteActiveRolloutLapses()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshSiteActive(Site, Now);

        var expired = Now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromSeconds(1);
        registry.IsSiteActiveRollout(Site, expired).Should().BeFalse();
    }

    // --- Dark set (devices a step hides from the console, vantages it cuts off) ---------------

    [Fact]
    public void ADarkWindowSuppressesLikeTheStepsOwn()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshDark(Site, Mac, Now);

        registry.IsInRolloutWindow(Site, "AA-BB-CC-DD-EE-01", Now).Should().BeTrue();
    }

    [Fact]
    public void ADarkWindowOutlivesClearAndClearSiteAndLapsesOnItsOwn()
    {
        // The switch reporting back says nothing about when the devices behind it re-inform.
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshDark(Site, Mac, Now);
        registry.Clear(Site, Mac);
        registry.ClearSite(Site);

        registry.IsInRolloutWindow(Site, Mac, Now).Should().BeTrue();
        registry.IsInRolloutWindow(Site, Mac, Now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromSeconds(1))
            .Should().BeFalse();
    }

    [Fact]
    public void AWanDarkVantageIsScopedToItsSiteAndLapses()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshWanDark(Site, "server", Now);

        registry.IsWanDark(Site, "server", Now).Should().BeTrue();
        registry.IsWanDark(Site, "agent-3", Now).Should().BeFalse();
        registry.IsWanDark("other-site", "server", Now).Should().BeFalse();
        registry.ClearSite(Site);
        registry.IsWanDark(Site, "server", Now).Should().BeTrue();
        registry.IsWanDark(Site, "server", Now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromSeconds(1))
            .Should().BeFalse();
    }

    // --- AP Agent hold (keeps the agent's supervisor off a device mid-upgrade) -----------------

    [Fact]
    public void AgentHoldIsSeparateFromTheAlertWindows()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshAgentHold(Site, Mac, Now);

        registry.IsAgentHeld(Site, Mac, Now).Should().BeTrue();
        registry.IsInRolloutWindow(Site, Mac, Now).Should().BeFalse();
    }

    [Fact]
    public void AlertWindowAloneDoesNotHoldTheAgent()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.Refresh(Site, Mac, Now);

        registry.IsAgentHeld(Site, Mac, Now).Should().BeFalse();
    }

    [Fact]
    public void AgentHoldNobodyRefreshesLapses()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshAgentHold(Site, Mac, Now);

        registry.IsAgentHeld(Site, Mac, Now + RolloutSuppressionRegistry.WindowFreshness).Should().BeTrue();
        registry.IsAgentHeld(Site, Mac, Now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromSeconds(1))
            .Should().BeFalse();
    }

    [Fact]
    public void ClearReleasesTheAgentHold()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshAgentHold(Site, Mac, Now);
        registry.Clear(Site, Mac);

        registry.IsAgentHeld(Site, Mac, Now).Should().BeFalse();
    }

    [Fact]
    public void ClearingASiteDropsItsAgentHolds()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshAgentHold(Site, Mac, Now);
        registry.ClearSite(Site);

        registry.IsAgentHeld(Site, Mac, Now).Should().BeFalse();
    }

    [Fact]
    public void EverySpellingOfTheSameMacIsTheSameAgentHold()
    {
        var registry = new RolloutSuppressionRegistry();
        registry.RefreshAgentHold(Site, Mac, Now);

        registry.IsAgentHeld(Site, "AA-BB-CC-DD-EE-01", Now).Should().BeTrue();
    }

    // --- Evaluator integration ----------------------------------------------------------------

    [Fact]
    public async Task DeviceOfflineIsNotAnnouncedForADeviceTheRolloutIsUpgrading()
    {
        var bus = new CapturingBus();
        var registry = new RolloutSuppressionRegistry();
        var evaluator = new DeviceStateAlertEvaluator(
            bus, new DeviceTransitionTracker(), new DeviceOfflineDeduplicator(), NullLogger<DeviceStateAlertEvaluator>.Instance, Site, registry);
        registry.Refresh(Site, Mac, Now);

        await evaluator.EvaluateAsync(Mac, "AP 1", "192.0.2.10", DeviceType.AccessPoint, 0, Now);
        await evaluator.EvaluateAsync(Mac, "AP 1", "192.0.2.10", DeviceType.AccessPoint, 0, Now.AddSeconds(30));

        bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task DeviceOfflineIsAnnouncedAgainOnceTheWindowLapses()
    {
        var bus = new CapturingBus();
        var registry = new RolloutSuppressionRegistry();
        var evaluator = new DeviceStateAlertEvaluator(
            bus, new DeviceTransitionTracker(), new DeviceOfflineDeduplicator(), NullLogger<DeviceStateAlertEvaluator>.Instance, Site, registry);
        registry.Refresh(Site, Mac, Now);

        var late = Now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromMinutes(1);
        await evaluator.EvaluateAsync(Mac, "AP 1", "192.0.2.10", DeviceType.AccessPoint, 0, late);
        await evaluator.EvaluateAsync(Mac, "AP 1", "192.0.2.10", DeviceType.AccessPoint, 0, late.AddSeconds(30));

        bus.Published.Should().ContainSingle().Which.EventType.Should().Be(DeviceStateAlertEvaluator.OfflineEventType);
    }

    [Fact]
    public async Task DeviceOfflineIsNotAnnouncedForADeviceAStepTakesDark()
    {
        var bus = new CapturingBus();
        var registry = new RolloutSuppressionRegistry();
        var evaluator = new DeviceStateAlertEvaluator(
            bus, new DeviceTransitionTracker(), new DeviceOfflineDeduplicator(), NullLogger<DeviceStateAlertEvaluator>.Instance, Site, registry);
        registry.RefreshDark(Site, Mac, Now);

        await evaluator.EvaluateAsync(Mac, "Switch 2", "192.0.2.11", DeviceType.Switch, 0, Now);
        await evaluator.EvaluateAsync(Mac, "Switch 2", "192.0.2.11", DeviceType.Switch, 0, Now.AddSeconds(30));

        bus.Published.Should().BeEmpty();

        var late = Now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromMinutes(1);
        await evaluator.EvaluateAsync(Mac, "Switch 2", "192.0.2.11", DeviceType.Switch, 0, late);
        await evaluator.EvaluateAsync(Mac, "Switch 2", "192.0.2.11", DeviceType.Switch, 0, late.AddSeconds(30));

        bus.Published.Should().ContainSingle().Which.EventType.Should().Be(DeviceStateAlertEvaluator.OfflineEventType);
    }

    [Fact]
    public async Task DeviceRestartedIsNotAnnouncedForADeviceTheRolloutIsUpgrading()
    {
        var bus = new CapturingBus();
        var registry = new RolloutSuppressionRegistry();
        var evaluator = new DeviceRebootAlertEvaluator(
            bus, NullLogger<DeviceRebootAlertEvaluator>.Instance, Site, registry);
        registry.Refresh(Site, Mac, Now);

        var published = await evaluator.EvaluateAsync(
            Mac, "AP 1", "192.0.2.10",
            new DeviceRebootReason(RebootCategory.PowerLoss, "Power loss", "evidence", RebootReasonSource.PstoreConsole),
            bootedAt: Now.AddMinutes(-1), now: Now);

        published.Should().BeFalse();
        bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task DeviceRestartedIsAnnouncedForADeviceNoRolloutIsTouching()
    {
        var bus = new CapturingBus();
        var registry = new RolloutSuppressionRegistry();
        var evaluator = new DeviceRebootAlertEvaluator(
            bus, NullLogger<DeviceRebootAlertEvaluator>.Instance, Site, registry);

        var published = await evaluator.EvaluateAsync(
            Mac, "AP 1", "192.0.2.10",
            new DeviceRebootReason(RebootCategory.PowerLoss, "Power loss", "evidence", RebootReasonSource.PstoreConsole),
            bootedAt: Now.AddMinutes(-1), now: Now);

        published.Should().BeTrue();
        bus.Published.Should().ContainSingle();
    }
}
