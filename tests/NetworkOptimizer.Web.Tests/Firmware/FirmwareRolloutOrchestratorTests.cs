using System.Text.Json;
using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Firmware;
using Xunit;
using static NetworkOptimizer.Web.Tests.Firmware.RolloutFixtures;

namespace NetworkOptimizer.Web.Tests.Firmware;

/// <summary>
/// The executor's state machine, driven the way production drives it: a scripted device timeline
/// through a real repository, so every assertion about a transition is an assertion about a
/// persisted row.
///
/// The two rules that came out of live testing are what most of this file exists to hold down.
/// An accepted command proves nothing, and neither does a reboot - only the version the console
/// reports afterwards does; and a device that never moves after being commanded gets the SSH path
/// before it gets a failure.
/// </summary>
public class FirmwareRolloutOrchestratorTests
{
    private const int Online = (int)UniFiDeviceState.Connected;
    private const int Upgrading = (int)UniFiDeviceState.Upgrading;
    private const int Offline = (int)UniFiDeviceState.Disconnected;

    /// <summary>Comfortably past the balanced profile's inter-wave gap.</summary>
    private static readonly TimeSpan PastWaveGap = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task SilentDevice_AcrossAGapWeCouldNotSee_IsNotFailedForSilenceNobodyHeard()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Litmus.Verdict = LitmusVerdict.Silent("The device stopped reporting health after the upgrade.");

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Upgrading, FromVersion, upgradeTo: ToVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, ToVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        // Part of the post-upgrade window goes unseen - the console answers either side of it, so
        // the cool-down still completes, but the telemetry gap in the middle proves nothing.
        await harness.TickAsync(TimeSpan.FromMinutes(4));
        harness.Observer.ConsoleDark = true;
        await harness.TickAsync(TimeSpan.FromMinutes(2));
        harness.Observer.ConsoleDark = false;
        await harness.TickAsync(TimeSpan.FromMinutes(2));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.CoolDown);

        // Bounded, and the bound is measured the way the cool-down is: one extra cool-down of time
        // we could actually see, however long the blackout lasted.
        await harness.TickAsync(TimeSpan.FromMinutes(8));
        await harness.TickAsync(TimeSpan.FromSeconds(10));
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.CheckFlagged);
    }

    [Fact]
    public async Task SilentDevice_WhileWeCanSeeTheSite_StillFails()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Litmus.Verdict = LitmusVerdict.Silent("The device stopped reporting health after the upgrade.");

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Upgrading, FromVersion, upgradeTo: ToVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, ToVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        await harness.TickAsync(FirmwareRolloutOrchestrator.CoolDown + TimeSpan.FromMinutes(1));
        await harness.TickAsync(TimeSpan.FromSeconds(10));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.CheckFlagged);
    }

    [Fact]
    public async Task HappyPath_RunsTheDeviceThroughToLitmusPassed()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
        harness.Commands.UpgradeCommands.Should().ContainSingle().Which.Should().Be(ApMac);

        harness.Observer.Set(ApMac, Upgrading, FromVersion, upgradeTo: ToVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Down);

        harness.Observer.Set(ApMac, Online, ToVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(4));
        var backOnline = await harness.StepAsync(plan.Id, ApMac);
        backOnline.State.Should().Be(FirmwareRolloutStepState.BackOnline);
        backOnline.DowntimeSeconds.Should().BeGreaterThan(0);

        await harness.TickAsync(TimeSpan.FromSeconds(20));
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.CoolDown);

        await harness.TickAsync(FirmwareRolloutOrchestrator.CoolDown);
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
    }

    [Fact]
    public async Task VerifiedUpgrade_FeedsTheLearnedTimingStore()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, ToVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(4));

        var timing = await harness.Repository.GetModelTimingAsync("U6PRO");
        timing.Should().NotBeNull();
        timing!.SampleCount.Should().Be(1);
        timing.MedianDowntimeSeconds.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task FullCycleOnTheWrongVersion_FailsTheStep()
    {
        // The live case this exists for: an accepted command cycled the AP and it came back on the
        // firmware it started on. rc:ok and a reboot are not evidence; the version is.
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, FromVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(4));

        var step = await harness.StepAsync(plan.Id, ApMac);
        step.State.Should().Be(FirmwareRolloutStepState.Failed);
        step.Error.Should().Contain("6.6.55").And.Contain("7.0.11");
    }

    [Fact]
    public async Task FullCycleOnTheWrongVersion_AlsoDropsTheRestOfTheModel()
    {
        // A device that came back on its old firmware is the clearest evidence the build is bad,
        // and this failure used to be written inline instead of through FailStepAsync - so the
        // peer it was meant to protect went ahead and upgraded anyway (live, 2026-08-14).
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac)), Wave(2, PlanStep(PeerMac))),
            Step(ApMac),
            Step(PeerMac, name: "AP 2", wave: 2));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, name: "AP 2");

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, FromVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(4));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Failed);
        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.AbortedSku);
        harness.Bus.Published.Should().Contain(e => e.EventType == RolloutAlerts.SkuAborted);
    }

    [Fact]
    public async Task AnAdminAbort_DropsQueuedStepsAsStopped_NotAsAModelAbort()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac)), Wave(2, PlanStep(PeerMac))),
            Step(ApMac),
            Step(PeerMac, name: "AP 2", wave: 2));

        await harness.Orchestrator.AbortAsync($"Admin{RolloutSkipReasons.AdminStopSuffix}");

        var peer = await harness.StepAsync(plan.Id, PeerMac);
        peer.State.Should().Be(FirmwareRolloutStepState.AbortedByAdmin);
        peer.Error.Should().Be("Rollout aborted: Admin stopped it");
        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.Aborted);
    }

    [Theory]
    [InlineData(FirmwareRolloutStepState.AbortedByAdmin, null, true)]
    // Stored before AbortedByAdmin existed: the stop is in the error.
    [InlineData(FirmwareRolloutStepState.AbortedSku, "Rollout aborted: admin stopped it", true)]
    [InlineData(FirmwareRolloutStepState.AbortedSku, "Dropped after the canary failed", false)]
    [InlineData(FirmwareRolloutStepState.AbortedSku, RolloutSkipReasons.OfflineAtTurn, false)]
    [InlineData(FirmwareRolloutStepState.Failed, "Rollout aborted: admin stopped it", false)]
    public void AnAdminStop_IsReadFromTheStateOrALegacyError(FirmwareRolloutStepState state, string? error, bool expected) =>
        RolloutSkipReasons.IsAdminStop(state, error).Should().Be(expected);

    [Theory]
    [InlineData("U6PRO", false)]
    // An Express (UX, UX7) adopted as an AP is still a UniFi OS gateway, so it takes the UniFi OS command.
    [InlineData("UDMA69B", true)]
    public async Task TheSshRetry_sends_the_UniFi_OS_command_to_a_UniFi_OS_gateway_in_any_role(string model, bool uniFiOs)
    {
        using var harness = new RolloutHarness();
        harness.Commands.Catalog.Add(new UniFiFirmwareCatalogEntry
        {
            BaseModel = model,
            Version = ToVersion,
            Url = "https://fw-download.example.net/image.bin",
        });
        await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac, model: model))),
            Step(ApMac, model: model));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion, model: model);

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Offline, FromVersion, model: model);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, FromVersion, model: model);
        await harness.TickAsync(TimeSpan.FromMinutes(4));

        harness.Commands.SshCommands.Should().ContainSingle().Which.IsGateway.Should().Be(uniFiOs);
    }

    [Fact]
    public async Task FullCycleOnTheWrongVersion_RetriesOverSshAndReEntersTheWatch()
    {
        using var harness = new RolloutHarness();
        harness.Commands.Catalog.Add(new UniFiFirmwareCatalogEntry
        {
            BaseModel = "U6PRO",
            Version = ToVersion,
            Url = "https://fw-download.example.net/u6pro.bin",
        });
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, FromVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(4));

        harness.Commands.SshCommands.Should().ContainSingle()
            .Which.Url.Should().Be("https://fw-download.example.net/u6pro.bin");
        var step = await harness.StepAsync(plan.Id, ApMac);
        step.State.Should().Be(FirmwareRolloutStepState.Commanded);
        step.BackAt.Should().BeNull();
        step.DowntimeSeconds.Should().BeNull();
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.SkuAborted);

        // The retry took: the second cycle runs the normal watch to a passed litmus.
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        await RunCanaryToLitmusAsync(harness, ApMac);

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
    }

    [Fact]
    public async Task FullCycleOnTheWrongVersion_NeverRetriesWithAnOlderCatalogBuild()
    {
        // The Console's catalog lists one build per model, and here it is older than the target:
        // flashing it would put the device on a build nobody planned.
        using var harness = new RolloutHarness();
        harness.Commands.Catalog.Add(new UniFiFirmwareCatalogEntry
        {
            BaseModel = "U6PRO",
            Version = "6.6.50.1000",
            Url = "https://fw-download.example.net/u6pro-older.bin",
        });
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, FromVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(4));

        harness.Commands.SshCommands.Should().BeEmpty();
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Failed);
    }

    [Fact]
    public async Task FullCycleOnTheWrongVersion_RetriesWithThePlansCapturedImage()
    {
        // A shared build newer than the Console offers: the plan's image is the target, the catalog's is not.
        using var harness = new RolloutHarness();
        harness.Commands.Catalog.Add(new UniFiFirmwareCatalogEntry
        {
            BaseModel = "U6PRO",
            Version = "6.6.50.1000",
            Url = "https://fw-download.example.net/u6pro-older.bin",
        });
        var document = Document(Wave(1, PlanStep(ApMac)));
        document.TargetImages.Add(new PlanTargetImage { Mac = ApMac, Version = ToVersion, Url = "https://example.test/shared.bin" });
        await harness.SeedRunningPlanAsync(document, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, FromVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(4));

        harness.Commands.SshCommands.Should().ContainSingle()
            .Which.Url.Should().Be("https://example.test/shared.bin");
    }

    [Fact]
    public async Task APlannedImage_IsCommandedAtOnce_WithoutWaitingForTheConsoleToStageIt()
    {
        // A shared-catalog build the Console never offers: the URL decides the build, so staging is moot.
        using var harness = new RolloutHarness();
        var document = Document(Wave(1, PlanStep(ApMac)));
        document.TargetImages.Add(new PlanTargetImage { Mac = ApMac, Version = ToVersion, Url = "https://example.test/shared.bin" });
        var plan = await harness.SeedRunningPlanAsync(document, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion);

        await harness.TickAsync();

        harness.Commands.ExternalCommands.Should().ContainSingle()
            .Which.Url.Should().Be("https://example.test/shared.bin");
        harness.Commands.UpgradeCommands.Should().BeEmpty();
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task NoPlannedImage_StillWaitsForTheConsoleToStageTheBuild()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(Document(Wave(1, PlanStep(ApMac))), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion);

        await harness.TickAsync();
        harness.Commands.UpgradeCommands.Should().BeEmpty();
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Pending);

        await harness.TickAsync(FirmwareRolloutOrchestrator.CatalogReflectWait);

        harness.Commands.UpgradeCommands.Should().ContainSingle();
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task APlannedImageTheConsoleRefuses_BeforeStaging_WaitsThenRunsEveryPath()
    {
        // The Console's own upgrade would install whatever it has staged, so it never runs before staging.
        using var harness = new RolloutHarness();
        harness.Commands.ExternalResult = FirmwareCommandResult.Failed("404");
        var document = Document(Wave(1, PlanStep(ApMac)));
        document.TargetImages.Add(new PlanTargetImage { Mac = ApMac, Version = ToVersion, Url = "https://example.test/shared.bin" });
        var plan = await harness.SeedRunningPlanAsync(document, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion);

        await harness.TickAsync();

        harness.Commands.ExternalCommands.Should().ContainSingle();
        harness.Commands.UpgradeCommands.Should().BeEmpty();
        harness.Commands.SshCommands.Should().BeEmpty();
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Pending);
        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, ApMac, harness.Time.GetUtcNow().UtcDateTime)
            .Should().BeFalse();

        // The Console stages the target: the next pass runs the full chain, Console build included.
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        await harness.TickAsync();

        harness.Commands.UpgradeCommands.Should().ContainSingle();
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task SecondCycleStillOnTheWrongVersion_FailsAndDropsTheModel()
    {
        using var harness = new RolloutHarness();
        harness.Commands.Catalog.Add(new UniFiFirmwareCatalogEntry
        {
            BaseModel = "U6PRO",
            Version = ToVersion,
            Url = "https://fw-download.example.net/u6pro.bin",
        });
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac)), Wave(2, PlanStep(PeerMac))),
            Step(ApMac),
            Step(PeerMac, name: "AP 2", wave: 2));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, name: "AP 2");

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, FromVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(4));

        harness.Observer.Set(ApMac, Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, FromVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(4));

        harness.Commands.SshCommands.Should().ContainSingle();
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Failed);
        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.AbortedSku);
        harness.Bus.Published.Should().Contain(e => e.EventType == RolloutAlerts.SkuAborted);
    }

    [Fact]
    public async Task NothingHappensAfterTheWrongVersionRetry_FailsTheStep()
    {
        using var harness = new RolloutHarness();
        harness.Commands.Catalog.Add(new UniFiFirmwareCatalogEntry
        {
            BaseModel = "U6PRO",
            Version = ToVersion,
            Url = "https://fw-download.example.net/u6pro.bin",
        });
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, FromVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(4));

        // Still sitting there on the old version, never cycling again.
        await harness.TickAsync(FirmwareRolloutOrchestrator.CommandGraceWindow + TimeSpan.FromSeconds(10));

        var step = await harness.StepAsync(plan.Id, ApMac);
        step.State.Should().Be(FirmwareRolloutStepState.Failed);
        step.Error.Should().Contain("never started the upgrade");
    }

    [Fact]
    public async Task RollbackComingBackOnTheNewBuild_FailsWithoutASecondSshPush()
    {
        // A rollback stamps the escalation as spent on purpose: the catalog URL carries the NEW
        // build, so a wrong-version retry here would undo the rollback it is meant to verify.
        using var harness = new RolloutHarness();
        harness.Commands.Catalog.Add(new UniFiFirmwareCatalogEntry
        {
            BaseModel = "U6PRO",
            Version = ToVersion,
            Url = "https://fw-download.example.net/u6pro-new.bin",
        });
        var document = Document(Wave(1, PlanStep(ApMac)));
        document.PriorVersions.Add(new PlanPriorVersion
        {
            Mac = ApMac,
            Version = FromVersion,
            Url = "https://fw-download.example.net/u6pro-old.bin",
        });
        var plan = await harness.SeedRunningPlanAsync(document, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunCanaryToLitmusAsync(harness, ApMac);
        var passed = await harness.StepAsync(plan.Id, ApMac);
        (await harness.Orchestrator.RollbackStepAsync(passed.Id)).Should().BeTrue();

        // The rollback burns a cycle and the device returns still on the new build.
        harness.Observer.Set(ApMac, Offline, ToVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, ToVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(4));

        var step = await harness.StepAsync(plan.Id, ApMac);
        step.State.Should().Be(FirmwareRolloutStepState.Failed);
        harness.Commands.SshCommands.Should().ContainSingle()
            .Which.Url.Should().Be("https://fw-download.example.net/u6pro-old.bin");
    }

    [Fact]
    public async Task BackOnTheTargetVersionReportedWithoutItsBuildNumber_Passes()
    {
        // The catalog names 7.5.10.17129; the switch that installed it reports 7.5.10. Comparing
        // them literally failed a good upgrade and aborted the model behind it (live, 2026-08-14).
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac, to: "7.5.10.17129"));
        harness.Observer.Set(ApMac, Online, "7.5.9", upgradeTo: "7.5.10.17129");

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Offline, "7.5.9");
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, "7.5.10");
        await harness.TickAsync(TimeSpan.FromMinutes(4));

        (await harness.StepAsync(plan.Id, ApMac)).State
            .Should().NotBe(FirmwareRolloutStepState.Failed);
    }

    [Fact]
    public async Task NoTransitionInsideTheGraceWindow_RetriesOverSsh()
    {
        using var harness = new RolloutHarness();
        harness.Commands.Catalog.Add(new UniFiFirmwareCatalogEntry
        {
            BaseModel = "U6PRO",
            Version = ToVersion,
            Url = "https://fw-download.example.net/u6pro.bin",
        });
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        harness.Commands.SshCommands.Should().BeEmpty();

        // Still sitting there online well past the grace window.
        await harness.TickAsync(FirmwareRolloutOrchestrator.CommandGraceWindow + TimeSpan.FromSeconds(10));
        harness.Commands.SshCommands.Should().ContainSingle()
            .Which.Url.Should().Be("https://fw-download.example.net/u6pro.bin");
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);

        // The SSH retry took: the device cycles and comes back on target.
        harness.Observer.Set(ApMac, Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, ToVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(4));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.BackOnline);
    }

    [Fact]
    public async Task NothingHappensAfterTheSshRetryEither_FailsTheStep()
    {
        using var harness = new RolloutHarness();
        harness.Commands.Catalog.Add(new UniFiFirmwareCatalogEntry
        {
            BaseModel = "U6PRO",
            Version = ToVersion,
            Url = "https://fw-download.example.net/u6pro.bin",
        });
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await harness.TickAsync(FirmwareRolloutOrchestrator.CommandGraceWindow + TimeSpan.FromSeconds(10));
        await harness.TickAsync(FirmwareRolloutOrchestrator.CommandGraceWindow + TimeSpan.FromSeconds(10));

        var step = await harness.StepAsync(plan.Id, ApMac);
        step.State.Should().Be(FirmwareRolloutStepState.Failed);
        step.Error.Should().Contain("never started the upgrade");
    }

    [Fact]
    public async Task NoImageUrlToRetryWith_FailsRatherThanWaitingForever()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await harness.TickAsync(FirmwareRolloutOrchestrator.CommandGraceWindow + TimeSpan.FromSeconds(10));

        var step = await harness.StepAsync(plan.Id, ApMac);
        step.State.Should().Be(FirmwareRolloutStepState.Failed);
        step.Error.Should().Contain("no image URL");
        harness.Commands.SshCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task ConsoleCommandUnavailable_FallsThroughToTheArbitraryImageCommand()
    {
        using var harness = new RolloutHarness();
        harness.Commands.UpgradeResult = FirmwareCommandResult.NotSupported("no sample yet");
        harness.Commands.Catalog.Add(new UniFiFirmwareCatalogEntry
        {
            BaseModel = "U6PRO",
            Version = ToVersion,
            Url = "https://fw-download.example.net/u6pro.bin",
        });
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();

        harness.Commands.ExternalCommands.Should().ContainSingle();
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task OfflinePastItsClassBudget_PublishesCriticalAndDropsTheRestOfTheModel()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac, budgetSeconds: 900)), Wave(2, PlanStep(PeerMac))),
            Step(ApMac),
            Step(PeerMac, name: "AP 2", wave: 2));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, name: "AP 2");

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        await harness.TickAsync(TimeSpan.FromMinutes(16));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Failed);
        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.AbortedSku);

        harness.Bus.Published.Should().Contain(e =>
            e.EventType == RolloutAlerts.DeviceStuckOffline && e.Severity == AlertSeverity.Critical);
        harness.Bus.Published.Should().Contain(e =>
            e.EventType == RolloutAlerts.SkuAborted && e.Severity == AlertSeverity.Warning);
        harness.Bus.Published.Where(e => e.Source == RolloutAlerts.Source)
            .Should().OnlyContain(e => e.SourceUrl == $"/firmware-rollout?report={plan.Id}");
    }

    [Fact]
    public async Task RecordedBootOnTheTargetSettlesTheStepInsteadOfFailingIt()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac, budgetSeconds: 900)), Wave(2, PlanStep(PeerMac))),
            Step(ApMac),
            Step(PeerMac, name: "AP 2", wave: 2));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, name: "AP 2");

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        // Came up on the target just before the budget ran out, which the console never reported.
        harness.Reboots.Set(ApMac, ToVersion, harness.Time.GetUtcNow().UtcDateTime.AddMinutes(14));
        await harness.TickAsync(TimeSpan.FromMinutes(16));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.BackOnline);
        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().NotBe(FirmwareRolloutStepState.AbortedSku);
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.DeviceStuckOffline);
    }

    [Fact]
    public async Task RecordedBootOnTheOldVersionStillFailsTheStep()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac, budgetSeconds: 900))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        // It booted, but onto the build it started on, so this is not evidence of an upgrade.
        harness.Reboots.Set(ApMac, FromVersion, harness.Time.GetUtcNow().UtcDateTime.AddMinutes(14));
        await harness.TickAsync(TimeSpan.FromMinutes(16));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Failed);
        harness.Bus.Published.Should().Contain(e => e.EventType == RolloutAlerts.DeviceStuckOffline);
    }

    [Fact]
    public async Task CloudGatewayGetsItsLongerBudget()
    {
        using var harness = new RolloutHarness();
        var gatewayPlanStep = PlanStep(GatewayMac, model: "UDMA6A8", budgetSeconds: 1800);
        gatewayPlanStep.DeviceType = "ugw";
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, gatewayPlanStep)),
            Step(GatewayMac, name: "Gateway", model: "UDMA6A8", deviceType: "ugw"));
        harness.Observer.Set(GatewayMac, Online, FromVersion, upgradeTo: ToVersion, model: "UDMA6A8", name: "Gateway");

        await harness.TickAsync();
        harness.Observer.Set(GatewayMac, Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        // Past the 15 minute budget everything else gets, inside the cloud gateway's 30.
        await harness.TickAsync(TimeSpan.FromMinutes(16));
        (await harness.StepAsync(plan.Id, GatewayMac)).State.Should().Be(FirmwareRolloutStepState.Down);

        await harness.TickAsync(TimeSpan.FromMinutes(15));
        (await harness.StepAsync(plan.Id, GatewayMac)).State.Should().Be(FirmwareRolloutStepState.Failed);
    }

    [Fact]
    public async Task ConsoleGoingDarkIsReadAsTheGatewayRebooting_NotAsEveryDeviceBeingDown()
    {
        using var harness = new RolloutHarness();
        var gatewayPlanStep = PlanStep(GatewayMac, model: "UDMA6A8", budgetSeconds: 1800);
        gatewayPlanStep.DeviceType = "ugw";
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, gatewayPlanStep)),
            Step(GatewayMac, name: "Gateway", model: "UDMA6A8", deviceType: "ugw"));
        harness.Observer.Set(GatewayMac, Online, FromVersion, upgradeTo: ToVersion, model: "UDMA6A8", name: "Gateway");

        await harness.TickAsync();
        harness.Observer.ConsoleDark = true;
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        (await harness.StepAsync(plan.Id, GatewayMac)).State.Should().Be(FirmwareRolloutStepState.Down);
    }

    [Fact]
    public async Task ConsoleGoingDark_LeavesANonGatewayStepAlone()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        harness.Observer.ConsoleDark = true;
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task HeldPeers_WaitForTheirCanaryAndThenRun()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(
                Wave(1, PlanStep(ApMac, canary: true)),
                Wave(2, PlanStep(PeerMac, held: true))),
            Step(ApMac),
            Step(PeerMac, name: "AP 2", wave: 2, state: FirmwareRolloutStepState.Held));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, name: "AP 2");

        await harness.TickAsync();
        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.Held);

        await RunCanaryToLitmusAsync(harness, ApMac);

        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.Pending);

        await harness.TickAsync(PastWaveGap);
        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    // A canary that already runs the target when its turn comes (updated by hand, or by the console
    // since the plan was built) is skipped, and still proves the build for its held peers.
    [Fact]
    public async Task CanaryAlreadyOnTheTarget_ReleasesItsHeldPeers()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(
                Wave(1, PlanStep(ApMac, canary: true)),
                Wave(2, PlanStep(PeerMac, held: true))),
            Step(ApMac),
            Step(PeerMac, name: "AP 2", wave: 2, state: FirmwareRolloutStepState.Held));
        harness.Observer.Set(ApMac, Online, ToVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, name: "AP 2");

        await harness.TickAsync();
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.SkippedExcluded);
        (await harness.StepAsync(plan.Id, ApMac)).Error.Should().Be(RolloutSkipReasons.AlreadyOnTarget);

        await harness.TickAsync(PastWaveGap);
        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task CanaryFailingItsLitmus_DropsTheModelAndKeepsOtherModelsRolling()
    {
        using var harness = new RolloutHarness();
        harness.Litmus.VerdictByMac[ApMac] = LitmusVerdict.Fail("CPU is pinned since the upgrade.");
        var switchPlanStep = PlanStep(SwitchMac, model: "USL24");
        switchPlanStep.DeviceType = "usw";
        var plan = await harness.SeedRunningPlanAsync(
            Document(
                Wave(1, PlanStep(ApMac, canary: true)),
                Wave(2, PlanStep(PeerMac, held: true), switchPlanStep)),
            Step(ApMac),
            Step(PeerMac, name: "AP 2", wave: 2, state: FirmwareRolloutStepState.Held),
            Step(SwitchMac, name: "Switch 1", model: "USL24", deviceType: "usw", wave: 2));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, name: "AP 2");
        harness.Observer.Set(SwitchMac, Online, FromVersion, upgradeTo: ToVersion, model: "USL24", name: "Switch 1");

        await harness.TickAsync();
        await RunCanaryToLitmusAsync(harness, ApMac);

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.CheckFlagged);
        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.AbortedSku);

        // A device that took its firmware and then failed a check is not a device that failed to
        // upgrade, and the two do not call for the same response.
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.SkuAborted);
        var alert = harness.Bus.Published.Should()
            .ContainSingle(e => e.EventType == RolloutAlerts.PostUpgradeCheckFailed).Subject;
        alert.Severity.Should().Be(AlertSeverity.Info);
        alert.Message.Should().Contain("failed its post-upgrade check")
            .And.Contain("CPU is pinned since the upgrade.")
            .And.Contain("1 remaining");

        await harness.TickAsync(PastWaveGap);
        (await harness.StepAsync(plan.Id, SwitchMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    // UAPA6A9 and UAPA6AE are one AP in two colors: the planner pairs them under one canary.
    private const string WhiteXg = "UAPA6A9";
    private const string BlackXg = "UAPA6AE";

    [Fact]
    public async Task HeldPeerInAnotherColor_IsReleasedWhenTheCanaryPasses()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(
                Wave(1, PlanStep(ApMac, model: WhiteXg, canary: true)),
                Wave(2, PlanStep(PeerMac, model: BlackXg, held: true))),
            Step(ApMac, model: WhiteXg),
            Step(PeerMac, name: "AP 2", model: BlackXg, wave: 2, state: FirmwareRolloutStepState.Held));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion, model: WhiteXg);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, model: BlackXg, name: "AP 2");

        await harness.TickAsync();
        await RunCanaryToLitmusAsync(harness, ApMac);

        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.Pending);
        await harness.TickAsync(PastWaveGap);
        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task HeldPeerInAnotherColor_NeverRunsAfterTheCanaryFails()
    {
        using var harness = new RolloutHarness();
        harness.Litmus.VerdictByMac[ApMac] = LitmusVerdict.Fail("CPU is pinned since the upgrade.");
        var plan = await harness.SeedRunningPlanAsync(
            Document(
                Wave(1, PlanStep(ApMac, model: WhiteXg, canary: true)),
                Wave(2, PlanStep(PeerMac, model: BlackXg, held: true))),
            Step(ApMac, model: WhiteXg),
            Step(PeerMac, name: "AP 2", model: BlackXg, wave: 2, state: FirmwareRolloutStepState.Held));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion, model: WhiteXg);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, model: BlackXg, name: "AP 2");

        await harness.TickAsync();
        await RunCanaryToLitmusAsync(harness, ApMac);
        for (var i = 0; i < 6; i++)
            await harness.TickAsync(PastWaveGap);

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.CheckFlagged);
        var peer = await harness.StepAsync(plan.Id, PeerMac);
        peer.State.Should().Be(FirmwareRolloutStepState.AbortedSku);
        peer.Error.Should().Be("No canary passed for this model");
        harness.Commands.UpgradeCommands.Should().NotContain(PeerMac);
    }

    // ---- Mesh devices that move ----

    private static PlanWaveStep MeshPlanStep(string mac, string? plannedUplink)
    {
        var step = PlanStep(mac);
        step.WirelessUplink = true;
        step.IsMeshParticipant = true;
        step.UplinkMac = plannedUplink;
        return step;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AWave_IsHeldWhileItsDeviceIsNowAboveACoolingDevice(bool reMeshedUnderIt, bool expectCommanded)
    {
        using var harness = new RolloutHarness();
        var later = Wave(2, PlanStep(PeerMac));
        later.MayOverlapWaves.Add(1);
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, MeshPlanStep(ApMac, SwitchMac)), later),
            Step(ApMac),
            Step(PeerMac, name: "AP 2", wave: 2));

        // Planned under the switch, so the plan lets the two waves overlap. Live, it may have
        // re-meshed under the second AP.
        var liveParent = reMeshedUnderIt ? PeerMac : SwitchMac;
        void SetMesh(int state, string firmware, string? upgradeTo = null) =>
            harness.Observer.Set(ApMac, state, firmware, upgradeTo: upgradeTo, uplinkMac: liveParent, wirelessUplink: true);
        SetMesh(Online, FromVersion, ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, name: "AP 2");
        harness.Observer.Set(SwitchMac, Online, FromVersion, model: "USL24", name: "Switch 1");

        await harness.TickAsync();
        SetMesh(Offline, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        SetMesh(Online, ToVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        await harness.TickAsync(TimeSpan.FromMinutes(4));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.CoolDown);
        harness.Commands.UpgradeCommands.Contains(PeerMac).Should().Be(expectCommanded);

        // The hold lasts only while the device below is moving.
        await harness.TickAsync(TimeSpan.FromMinutes(2));
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
        await harness.TickAsync(PastWaveGap);
        harness.Commands.UpgradeCommands.Should().Contain(PeerMac);
    }

    [Theory]
    [InlineData(true, FirmwareRolloutStepState.Down)]
    [InlineData(false, FirmwareRolloutStepState.Commanded)]
    public async Task IsolatedAfterTheCommand_IsDown_OnlyForAMeshDevice(bool mesh, FirmwareRolloutStepState expected)
    {
        using var harness = new RolloutHarness();
        var planStep = mesh ? MeshPlanStep(ApMac, SwitchMac) : PlanStep(ApMac);
        var plan = await harness.SeedRunningPlanAsync(Document(Wave(1, planStep)), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion, wirelessUplink: mesh);

        await harness.TickAsync();
        harness.Observer.Set(ApMac, (int)UniFiDeviceState.Isolated, FromVersion, wirelessUplink: mesh);
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(expected);
    }

    [Theory]
    [InlineData(PeerMac, true)]
    [InlineData(null, false)]
    [InlineData(SwitchMac, false)]
    public async Task SilentMeshDevice_WaitsOneMoreCoolDown_OnlyWhenItReMeshedUnderAnotherParent(
        string? liveParent, bool waits)
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, MeshPlanStep(ApMac, SwitchMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion, uplinkMac: SwitchMac, wirelessUplink: true);
        harness.Litmus.Verdict = LitmusVerdict.Silent("The device stopped reporting health after the upgrade.");

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Upgrading, FromVersion, uplinkMac: SwitchMac, wirelessUplink: true);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, ToVersion, uplinkMac: liveParent, wirelessUplink: true);
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        await harness.TickAsync(FirmwareRolloutOrchestrator.CoolDown + TimeSpan.FromMinutes(1));
        await harness.TickAsync(TimeSpan.FromSeconds(10));
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(
            waits ? FirmwareRolloutStepState.CoolDown : FirmwareRolloutStepState.CheckFlagged);

        // Bounded: one extra cool-down, then it is judged on what there is.
        await harness.TickAsync(FirmwareRolloutOrchestrator.CoolDown);
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.CheckFlagged);
    }

    // ---- Offline at its turn ----

    [Fact]
    public async Task OfflineAtItsTurn_IsSkippedAfterTheGrace_AndNotBefore()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Offline, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await harness.TickAsync(FirmwareRolloutOrchestrator.OfflineAtTurnGrace - TimeSpan.FromMinutes(1));
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Pending);

        await harness.TickAsync(TimeSpan.FromMinutes(2));
        var step = await harness.StepAsync(plan.Id, ApMac);
        step.State.Should().Be(FirmwareRolloutStepState.AbortedSku);
        step.Error.Should().Be("Offline when its turn came");

        harness.Commands.UpgradeCommands.Should().BeEmpty();
        harness.Commands.ExternalCommands.Should().BeEmpty();
        harness.Commands.SshCommands.Should().BeEmpty();
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.DeviceStuckOffline
            || e.EventType == RolloutAlerts.SkuAborted
            || e.EventType == RolloutAlerts.PostUpgradeCheckFailed);
    }

    [Fact]
    public async Task OfflineAtItsTurn_ThatComesBackInsideTheGrace_IsUpgraded()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Offline, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await harness.TickAsync(TimeSpan.FromMinutes(4));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(2));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task HeartbeatMissedAtItsTurn_IsNotSkipped()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, (int)UniFiDeviceState.HeartbeatMissed, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await harness.TickAsync(FirmwareRolloutOrchestrator.OfflineAtTurnGrace + TimeSpan.FromMinutes(1));

        var step = await harness.StepAsync(plan.Id, ApMac);
        step.State.Should().NotBe(FirmwareRolloutStepState.AbortedSku);
        harness.Commands.UpgradeCommands.Should().ContainSingle().Which.Should().Be(ApMac);
    }

    /// <summary>
    /// Answers every command the way a healthy device does: into its cycle, then back on the
    /// target. Devices in <paramref name="keptOffline"/> stay as they are.
    /// </summary>
    private static async Task DriveAsync(
        RolloutHarness harness, int planId, int minutes, ISet<string>? keptOffline = null,
        Action<List<FirmwareRolloutStep>>? eachTick = null)
    {
        for (var i = 0; i < minutes; i++)
        {
            await harness.TickAsync(TimeSpan.FromMinutes(1));
            var steps = await harness.Repository.GetStepsAsync(planId);
            eachTick?.Invoke(steps);
            foreach (var step in steps.Where(s => keptOffline?.Contains(s.DeviceMac) != true))
            {
                if (!harness.Observer.Devices.TryGetValue(step.DeviceMac, out var seen)) continue;
                if (step.State == FirmwareRolloutStepState.Commanded)
                    harness.Observer.Devices[step.DeviceMac] = seen with { State = Upgrading };
                else if (step.State == FirmwareRolloutStepState.Down)
                    harness.Observer.Devices[step.DeviceMac] = seen with { State = Online, Firmware = ToVersion, UpgradeToFirmware = null };
            }
        }
    }

    private const string SecondPeer = "aa:bb:cc:dd:ee:05";

    /// <summary>A canary in wave 1, two held peers of its model in wave 2, and another model in wave 3.</summary>
    private static async Task<FirmwareRolloutPlan> SeedCanaryAndPeersAsync(RolloutHarness harness)
    {
        var switchPlanStep = PlanStep(SwitchMac, model: "USL24");
        switchPlanStep.DeviceType = "usw";
        return await harness.SeedRunningPlanAsync(
            Document(
                Wave(1, PlanStep(ApMac, canary: true)),
                Wave(2, PlanStep(PeerMac, held: true), PlanStep(SecondPeer, held: true)),
                Wave(3, switchPlanStep)),
            Step(ApMac),
            Step(PeerMac, name: "AP 2", wave: 2, state: FirmwareRolloutStepState.Held),
            Step(SecondPeer, name: "AP 3", wave: 2, state: FirmwareRolloutStepState.Held),
            Step(SwitchMac, name: "Switch 1", model: "USL24", deviceType: "usw", wave: 3));
    }

    [Fact]
    public async Task OfflineCanary_WithAnOnlinePeer_HandsItTheCanary_AndTheRestWaitOnIt()
    {
        using var harness = new RolloutHarness();
        var plan = await SeedCanaryAndPeersAsync(harness);
        harness.Observer.Set(ApMac, Offline, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, name: "AP 2");
        harness.Observer.Set(SecondPeer, Online, FromVersion, upgradeTo: ToVersion, name: "AP 3");
        harness.Observer.Set(SwitchMac, Online, FromVersion, upgradeTo: ToVersion, model: "USL24", name: "Switch 1");

        var secondHeldWhilePromotedRan = false;
        await DriveAsync(harness, plan.Id, 40, new HashSet<string> { ApMac }, steps =>
        {
            var promoted = steps.Single(s => s.DeviceMac == PeerMac);
            if (promoted.State is FirmwareRolloutStepState.Commanded or FirmwareRolloutStepState.Down)
                secondHeldWhilePromotedRan = steps.Single(s => s.DeviceMac == SecondPeer).State == FirmwareRolloutStepState.Held;
        });

        (await harness.StepAsync(plan.Id, ApMac)).Error.Should().Be("Offline when its turn came");
        harness.Commands.UpgradeCommands.Should().NotContain(ApMac);
        harness.Commands.UpgradeCommands.IndexOf(PeerMac).Should().BeLessThan(
            harness.Commands.UpgradeCommands.IndexOf(SecondPeer), "the new canary runs before its peer");
        secondHeldWhilePromotedRan.Should().BeTrue("a peer waits until the new canary passes");
        foreach (var mac in new[] { PeerMac, SecondPeer, SwitchMac })
            (await harness.StepAsync(plan.Id, mac)).State.Should().Be(FirmwareRolloutStepState.LitmusPassed);

        // Persisted, so a restart mid-rollout still knows which device is the canary.
        var saved = JsonSerializer.Deserialize<RolloutPlanDocument>((await harness.PlanAsync(plan.Id))!.PlanJson)!;
        saved.Waves.SelectMany(w => w.Steps).Single(s => s.Mac == PeerMac).IsCanary.Should().BeTrue();
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.SkuAborted);
    }

    [Fact]
    public async Task OfflineCanary_WithNoPeerOnline_SkipsItsPeers_AndOtherModelsKeepRolling()
    {
        using var harness = new RolloutHarness();
        var plan = await SeedCanaryAndPeersAsync(harness);
        harness.Observer.Set(ApMac, Offline, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Offline, FromVersion, upgradeTo: ToVersion, name: "AP 2");
        harness.Observer.Set(SecondPeer, (int)UniFiDeviceState.HeartbeatMissed, FromVersion, upgradeTo: ToVersion, name: "AP 3");
        harness.Observer.Set(SwitchMac, Online, FromVersion, upgradeTo: ToVersion, model: "USL24", name: "Switch 1");

        await DriveAsync(harness, plan.Id, 4, new HashSet<string> { ApMac, PeerMac, SecondPeer });
        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.Held);
        await DriveAsync(harness, plan.Id, 20, new HashSet<string> { ApMac, PeerMac, SecondPeer });

        (await harness.StepAsync(plan.Id, ApMac)).Error.Should().Be("Offline when its turn came");
        foreach (var peer in new[] { PeerMac, SecondPeer })
        {
            var step = await harness.StepAsync(plan.Id, peer);
            step.State.Should().Be(FirmwareRolloutStepState.AbortedSku);
            step.Error.Should().Be("No online canary for this model");
        }

        harness.Commands.UpgradeCommands.Should().NotContain(new[] { ApMac, PeerMac, SecondPeer });
        harness.Commands.UpgradeCommands.Should().Contain(SwitchMac, "other models keep rolling");
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.DeviceStuckOffline
            || e.EventType == RolloutAlerts.SkuAborted);
    }

    [Fact]
    public async Task PromotedCanaryInALaterWave_RunsFirst_AndTheOfflinePeerAheadOfItMovesBehindIt()
    {
        // Promotion picks the first ONLINE peer. An offline peer in an earlier wave would otherwise
        // be the lowest wave left: all held, waiting on a canary that runs after it.
        using var harness = new RolloutHarness();
        var switchPlanStep = PlanStep(SwitchMac, model: "USL24");
        switchPlanStep.DeviceType = "usw";
        var plan = await harness.SeedRunningPlanAsync(
            Document(
                Wave(1, PlanStep(ApMac, canary: true)),
                Wave(2, PlanStep(SecondPeer, held: true)),
                Wave(3, PlanStep(PeerMac, held: true)),
                Wave(4, switchPlanStep)),
            Step(ApMac),
            Step(SecondPeer, name: "AP 3", wave: 2, state: FirmwareRolloutStepState.Held),
            Step(PeerMac, name: "AP 2", wave: 3, state: FirmwareRolloutStepState.Held),
            Step(SwitchMac, name: "Switch 1", model: "USL24", deviceType: "usw", wave: 4));
        harness.Observer.Set(ApMac, Offline, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(SecondPeer, Offline, FromVersion, upgradeTo: ToVersion, name: "AP 3");
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, name: "AP 2");
        harness.Observer.Set(SwitchMac, Online, FromVersion, upgradeTo: ToVersion, model: "USL24", name: "Switch 1");

        await DriveAsync(harness, plan.Id, 45, new HashSet<string> { ApMac, SecondPeer });

        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
        var moved = await harness.StepAsync(plan.Id, SecondPeer);
        moved.Wave.Should().Be(3);
        moved.Error.Should().Be("Offline when its turn came", "released behind the new canary, then offline at its turn");
        (await harness.StepAsync(plan.Id, SwitchMac)).State.Should().Be(FirmwareRolloutStepState.LitmusPassed);

        var saved = JsonSerializer.Deserialize<RolloutPlanDocument>((await harness.PlanAsync(plan.Id))!.PlanJson)!;
        saved.Waves.Single(w => w.Number == 2).Steps.Should().BeEmpty();
        saved.Waves.Single(w => w.Number == 3).Steps.Select(s => s.Mac).Should().Contain(SecondPeer);
    }

    [Theory]
    [InlineData("uap", false, true)]   // An AP with no uplink cannot take a command
    [InlineData("uap", true, true)]    // Nor can a mesh AP that lost its parent
    [InlineData("usw", false, false)]  // A wired switch reporting Isolated is still reachable
    public async Task IsolatedAtItsTurn_IsSkipped_OnlyForAnApOrAMeshDevice(string deviceType, bool mesh, bool skipped)
    {
        using var harness = new RolloutHarness();
        var planStep = mesh ? MeshPlanStep(ApMac, SwitchMac) : PlanStep(ApMac);
        planStep.DeviceType = deviceType;
        var plan = await harness.SeedRunningPlanAsync(Document(Wave(1, planStep)), Step(ApMac, deviceType: deviceType));
        harness.Observer.Set(ApMac, (int)UniFiDeviceState.Isolated, FromVersion, upgradeTo: ToVersion, wirelessUplink: mesh);

        await harness.TickAsync();
        await harness.TickAsync(FirmwareRolloutOrchestrator.OfflineAtTurnGrace + TimeSpan.FromMinutes(1));

        var step = await harness.StepAsync(plan.Id, ApMac);
        if (skipped)
        {
            step.Error.Should().Be("Offline when its turn came");
            harness.Commands.UpgradeCommands.Should().BeEmpty();
        }
        else
        {
            harness.Commands.UpgradeCommands.Should().ContainSingle().Which.Should().Be(ApMac);
        }
    }

    [Fact]
    public async Task IsolatedAtItsTurn_ThatFindsItsParentInsideTheGrace_IsUpgraded()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(Document(Wave(1, MeshPlanStep(ApMac, SwitchMac))), Step(ApMac));
        harness.Observer.Set(ApMac, (int)UniFiDeviceState.Isolated, FromVersion, upgradeTo: ToVersion, wirelessUplink: true);

        await harness.TickAsync();
        await harness.TickAsync(TimeSpan.FromMinutes(4));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion, uplinkMac: SwitchMac, wirelessUplink: true);
        await harness.TickAsync(TimeSpan.FromMinutes(2));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    // ---- Fast: early release from the cool-down ----

    /// <summary>
    /// An AP in wave 1 under the switch in wave 2: related, so wave 2 waits on wave 1's cool-down.
    /// </summary>
    private static async Task<FirmwareRolloutPlan> SeedApUnderSwitchAsync(
        RolloutHarness harness, int releaseAfterBackSeconds, bool apIsCanary)
    {
        var ap = PlanStep(ApMac, canary: apIsCanary);
        ap.UplinkMac = SwitchMac;
        var sw = PlanStep(SwitchMac, model: "USL24");
        sw.DeviceType = "usw";
        var document = Document(Wave(1, ap), Wave(2, sw));
        document.ReleaseAfterBackSeconds = releaseAfterBackSeconds;
        var plan = await harness.SeedRunningPlanAsync(document,
            Step(ApMac),
            Step(SwitchMac, name: "Switch 1", model: "USL24", deviceType: "usw", wave: 2));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion, uplinkMac: SwitchMac);
        harness.Observer.Set(SwitchMac, Online, FromVersion, upgradeTo: ToVersion, model: "USL24", name: "Switch 1");
        return plan;
    }

    /// <summary>Commands the AP and brings it back on the target. Returns when it is cooling down.</summary>
    private static async Task UpgradeTheApAsync(RolloutHarness harness, int planId)
    {
        await harness.TickAsync();
        harness.Observer.Set(ApMac, Upgrading, FromVersion, uplinkMac: SwitchMac);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, ToVersion, uplinkMac: SwitchMac);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        await harness.TickAsync(TimeSpan.FromSeconds(10));
        (await harness.StepAsync(planId, ApMac)).State.Should().Be(FirmwareRolloutStepState.CoolDown);
    }

    [Theory]
    [InlineData(ResolvedSpacing.FastReleaseAfterBackSeconds, false, true)]
    [InlineData(ResolvedSpacing.FastReleaseAfterBackSeconds, true, false)] // The canary proves its model
    [InlineData(0, false, false)]                                          // No release point: the whole cool-down
    public async Task ReleasePoint_LetsTheRelatedWaveStartBeforeTheCoolDownEnds(
        int release, bool apIsCanary, bool releasedEarly)
    {
        using var harness = new RolloutHarness();
        var plan = await SeedApUnderSwitchAsync(harness, release, apIsCanary);
        await UpgradeTheApAsync(harness, plan.Id);

        // Just short of the release point: still held.
        await harness.TickAsync(TimeSpan.FromSeconds(60));
        harness.Commands.UpgradeCommands.Should().NotContain(SwitchMac);

        // Past it, and past the switch gap, but well inside the 5 min cool-down.
        await harness.TickAsync(TimeSpan.FromSeconds(60));
        await harness.TickAsync(TimeSpan.FromSeconds(60));
        harness.Commands.UpgradeCommands.Contains(SwitchMac).Should().Be(releasedEarly);
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.CoolDown,
            "the check runs to the end of the cool-down either way");

        // After the cool-down, the AP passes and the switch is commanded in every case.
        await TickMinutesAsync(harness, 5);
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
        harness.Commands.UpgradeCommands.Should().Contain(SwitchMac);
    }

    [Theory]
    [InlineData(ResolvedSpacing.FastReleaseAfterBackSeconds, true)]
    [InlineData(0, false)]
    public async Task ReleasedDevice_FailingItsCheckWhileTheSiteMoves_GetsOneMoreCoolDown(int release, bool waits)
    {
        using var harness = new RolloutHarness();
        var plan = await SeedApUnderSwitchAsync(harness, release, apIsCanary: false);
        harness.Litmus.VerdictByMac[ApMac] = LitmusVerdict.Fail("Resource use jumped after the upgrade.");
        await UpgradeTheApAsync(harness, plan.Id);

        await TickMinutesAsync(harness, 6);
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(
            waits ? FirmwareRolloutStepState.CoolDown : FirmwareRolloutStepState.CheckFlagged);

        // Bounded: one extra cool-down, then it is judged on what there is.
        await TickMinutesAsync(harness, 5);
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.CheckFlagged);
    }

    [Fact]
    public async Task ReleasedDevice_FailingItsCheckWithNothingElseMoving_IsJudgedOnTime()
    {
        using var harness = new RolloutHarness();
        var document = Document(Wave(1, PlanStep(ApMac)));
        document.ReleaseAfterBackSeconds = ResolvedSpacing.FastReleaseAfterBackSeconds;
        var plan = await harness.SeedRunningPlanAsync(document, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Litmus.VerdictByMac[ApMac] = LitmusVerdict.Fail("Resource use jumped after the upgrade.");

        await harness.TickAsync();
        harness.Observer.Set(ApMac, Upgrading, FromVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, ToVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        await TickMinutesAsync(harness, 6);

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.CheckFlagged);
    }

    /// <summary>One-minute ticks: one long tick reads as a stretch the executor could not see.</summary>
    private static async Task TickMinutesAsync(RolloutHarness harness, int minutes)
    {
        for (var i = 0; i < minutes; i++)
            await harness.TickAsync(TimeSpan.FromMinutes(1));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    public async Task LastApHold_AppliesOnlyWhenThePlanKeepsCoverage(bool keepCoverage, int commanded)
    {
        using var harness = new RolloutHarness();
        var document = Document(Wave(1, PlanStep(ApMac), PlanStep(PeerMac, model: "U7PRO")));
        document.SiteApMacs = [ApMac, PeerMac];
        document.KeepCoverage = keepCoverage;
        await harness.SeedRunningPlanAsync(document,
            Step(ApMac),
            Step(PeerMac, name: "AP 2", model: "U7PRO"));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, model: "U7PRO", name: "AP 2");

        await harness.TickAsync();

        harness.Commands.UpgradeCommands.Should().HaveCount(commanded,
            "a wave taking every AP is held when coverage is kept, and runs whole on Fast");
    }

    [Fact]
    public async Task PerWaveApproval_PausesAtTheBoundaryAndRunsOnResume()
    {
        using var harness = new RolloutHarness();
        await harness.WithSettingsAsync(s => s.PerWaveApproval = true);
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();

        var paused = await harness.PlanAsync(plan.Id);
        paused!.Status.Should().Be(FirmwareRolloutStatus.Paused);
        JsonSerializer.Deserialize<RolloutPlanDocument>(paused.PlanJson)!.WaitingApprovalWave.Should().Be(1);
        harness.Commands.UpgradeCommands.Should().BeEmpty();
        harness.Bus.Published.Should().Contain(e =>
            e.EventType == RolloutAlerts.WaveAwaitingApproval && e.SourceUrl == $"/firmware-rollout?report={plan.Id}");

        await harness.Orchestrator.ResumeAsync();
        var resumed = await harness.PlanAsync(plan.Id);
        resumed!.Status.Should().Be(FirmwareRolloutStatus.Running);
        JsonSerializer.Deserialize<RolloutPlanDocument>(resumed.PlanJson)!.ApprovedThroughWave.Should().Be(1);

        await harness.TickAsync();
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task ChannelGroupNeedingAChange_CapturesTheOriginalBeforeApplyingIt()
    {
        using var harness = new RolloutHarness();
        harness.Commands.DeviceChannel = "release";
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac, channel: "release-candidate"));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();

        var stored = await harness.PlanAsync(plan.Id);
        var original = OriginalChannelSettings.Parse(stored!.OriginalChannelSettingsJson);
        original.Should().NotBeNull();
        original!.DeviceChannel.Should().Be("release");
        harness.Commands.ChannelWrites.Should().ContainSingle().Which.Should().Be("release-candidate");
        // Setting a channel is only half of it: the catalog has to be re-read for that channel's builds.
        harness.Commands.CheckForUpdatesCalls.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task FinishingARollout_PutsTheChannelBackAndAnnouncesCompletion()
    {
        using var harness = new RolloutHarness();
        harness.Commands.DeviceChannel = "release";
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac, channel: "release-candidate"));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunCanaryToLitmusAsync(harness, ApMac);
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        var stored = await harness.PlanAsync(plan.Id);
        stored!.Status.Should().Be(FirmwareRolloutStatus.SoakWait);
        stored.OriginalChannelSettingsJson.Should().BeNull();
        harness.Commands.DeviceChannel.Should().Be("release");
        harness.Bus.Published.Should().Contain(e => e.EventType == RolloutAlerts.Completed);
    }

    [Fact]
    public async Task Abort_PutsTheChannelBackAndDropsWhatHadNotStarted()
    {
        using var harness = new RolloutHarness();
        harness.Commands.DeviceChannel = "release";
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac)), Wave(2, PlanStep(PeerMac))),
            Step(ApMac, channel: "release-candidate"),
            Step(PeerMac, name: "AP 2", wave: 2, channel: "release-candidate"));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, name: "AP 2");

        await harness.TickAsync();
        await harness.Orchestrator.AbortAsync("the operator stopped it");

        var stored = await harness.PlanAsync(plan.Id);
        stored!.Status.Should().Be(FirmwareRolloutStatus.Aborted);
        stored.OriginalChannelSettingsJson.Should().BeNull();
        harness.Commands.DeviceChannel.Should().Be("release");
        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.AbortedByAdmin);
    }

    /// <summary>Runs one AP to Down, then aborts the rollout under it.</summary>
    private static async Task<FirmwareRolloutPlan> AbortWhileDownAsync(RolloutHarness harness)
    {
        var plan = await harness.SeedRunningPlanAsync(Document(Wave(1, PlanStep(ApMac))), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        await harness.TickAsync();
        harness.Observer.Set(ApMac, Upgrading, FromVersion, upgradeTo: ToVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Down);

        await harness.Orchestrator.AbortAsync("the operator stopped it");
        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.Aborted);
        return plan;
    }

    [Fact]
    public async Task AbortMidUpgrade_DeviceBackWithinItsBudget_SettlesWithItsDowntime()
    {
        using var harness = new RolloutHarness();
        var plan = await AbortWhileDownAsync(harness);

        harness.Observer.Set(ApMac, Online, ToVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(2));

        var step = await harness.StepAsync(plan.Id, ApMac);
        step.State.Should().Be(FirmwareRolloutStepState.AbortedInFlight);
        step.BackAt.Should().NotBeNull();
        step.DowntimeSeconds.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task AbortMidUpgrade_DeviceStillDownWithinItsBudget_KeepsWaiting()
    {
        using var harness = new RolloutHarness();
        var plan = await AbortWhileDownAsync(harness);

        await harness.TickAsync(TimeSpan.FromMinutes(1));

        var step = await harness.StepAsync(plan.Id, ApMac);
        step.State.Should().Be(FirmwareRolloutStepState.Down);
        step.BackAt.Should().BeNull();
    }

    [Fact]
    public async Task AbortMidUpgrade_DeviceFirstSeenAfterItsBudget_SettlesWithNoDowntime()
    {
        using var harness = new RolloutHarness();
        var plan = await AbortWhileDownAsync(harness);

        // A restart hours later, with the device long since back (a later plan may have cycled it):
        // that gap is not this upgrade's downtime.
        harness.Observer.Set(ApMac, Online, ToVersion);
        harness.Time.Advance(TimeSpan.FromHours(3));
        await harness.NewOrchestrator().TickAsync();

        var step = await harness.StepAsync(plan.Id, ApMac);
        step.State.Should().Be(FirmwareRolloutStepState.AbortedInFlight);
        step.BackAt.Should().BeNull();
        step.DowntimeSeconds.Should().BeNull();
    }

    [Fact]
    public async Task ACompletedRollout_LeavesItsStepsAsTheyFinished()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(Document(Wave(1, PlanStep(ApMac))), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        await harness.TickAsync();
        harness.Observer.Set(ApMac, Upgrading, FromVersion, upgradeTo: ToVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        harness.Observer.Set(ApMac, Online, ToVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(4));
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        await harness.TickAsync(FirmwareRolloutOrchestrator.CoolDown);
        var settled = await harness.StepAsync(plan.Id, ApMac);
        settled.State.Should().Be(FirmwareRolloutStepState.LitmusPassed);

        // Through the soak and beyond: nothing is stranded, so nothing is rewritten.
        for (var i = 0; i < 6; i++)
            await harness.TickAsync(TimeSpan.FromHours(1));

        var after = await harness.StepAsync(plan.Id, ApMac);
        after.State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
        after.BackAt.Should().Be(settled.BackAt);
        after.DowntimeSeconds.Should().Be(settled.DowntimeSeconds);
        (await harness.Repository.GetStrandedStepsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ARolloutThatDiedWithTheChannelChanged_IsPutBackOnTheNextPass()
    {
        using var harness = new RolloutHarness();
        harness.Commands.DeviceChannel = "beta";
        await harness.Repository.CreatePlanAsync(new FirmwareRolloutPlan
        {
            Status = FirmwareRolloutStatus.Failed,
            PlanJson = "{}",
            CreatedBy = "TestUser",
            OriginalChannelSettingsJson = JsonSerializer.Serialize(
                new OriginalChannelSettings { DeviceChannel = "release" }),
        });

        await harness.TickAsync();

        harness.Commands.DeviceChannel.Should().Be("release");
        var history = await harness.Repository.GetPlanHistoryAsync();
        history.Single().OriginalChannelSettingsJson.Should().BeNull();
    }

    [Fact]
    public async Task ResumingAPlanMidCycle_PicksTheStepUpFromItsPersistedState()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac, state: FirmwareRolloutStepState.Down));

        // The row says Down and the device is back on the target: the pass must finish the step
        // rather than re-command it.
        var down = await harness.StepAsync(plan.Id, ApMac);
        down.CommandedAt = RolloutHarness.Start;
        down.WentDownAt = RolloutHarness.Start;
        await harness.Repository.UpdateStepAsync(down);
        harness.Observer.Set(ApMac, Online, ToVersion);

        await harness.TickAsync(TimeSpan.FromMinutes(4));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.BackOnline);
        harness.Commands.UpgradeCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task ScheduledPlan_StartsWhenItsTimeComes()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            RolloutHarness.Start.AddHours(1),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.Scheduled);

        await harness.TickAsync(TimeSpan.FromHours(1));
        var started = await harness.PlanAsync(plan.Id);
        started!.Status.Should().Be(FirmwareRolloutStatus.Running);
        started.StartedAt.Should().NotBeNull();
        harness.Bus.Published.Should().Contain(e => e.EventType == RolloutAlerts.Started);
    }

    [Fact]
    public async Task PlanBookedAWeekOut_IsRemindedTwelveHoursBeforeItStarts()
    {
        using var harness = new RolloutHarness();
        var start = RolloutHarness.Start.AddDays(7);
        var plan = await harness.SeedScheduledPlanAsync(Document(Wave(1, PlanStep(ApMac))), start, Step(ApMac));
        await harness.BookedAtAsync(plan.Id, RolloutHarness.Start);

        await harness.TickAsync(TimeSpan.FromDays(6));
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.StartingSoon);

        await harness.TickAsync(TimeSpan.FromHours(12));
        var alert = harness.Bus.Published.Should().ContainSingle(e => e.EventType == RolloutAlerts.StartingSoon).Subject;
        alert.Severity.Should().Be(AlertSeverity.Warning);
        alert.Message.Should().Contain("in about 12 hours").And.Contain("postpone");

        // The window is crossed once; the tick that watches for it runs every ten seconds.
        await harness.TickAsync(TimeSpan.FromMinutes(1));
        harness.Bus.Published.Count(e => e.EventType == RolloutAlerts.StartingSoon).Should().Be(1);
    }

    [Fact]
    public async Task PlanBookedShortlyBeforeItsReminder_IsNotAnnouncedTwice()
    {
        using var harness = new RolloutHarness();
        var start = RolloutHarness.Start.AddHours(19);
        var plan = await harness.SeedScheduledPlanAsync(Document(Wave(1, PlanStep(ApMac))), start, Step(ApMac));
        await harness.BookedAtAsync(plan.Id, RolloutHarness.Start);

        await harness.TickAsync(TimeSpan.FromHours(7));

        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.StartingSoon);
    }

    [Fact]
    public async Task MovingTheStart_UsesTheNewTimeAndSkipsTheReminderForIt()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac))), RolloutHarness.Start.AddDays(7), Step(ApMac));
        await harness.BookedAtAsync(plan.Id, RolloutHarness.Start);
        var moved = RolloutHarness.Start.AddDays(3);

        (await harness.Orchestrator.MoveStartAsync(plan.Id, _ => moved)).Should().Be(moved);

        // The user picked this start, so nothing reminds them of it.
        await harness.TickAsync(TimeSpan.FromDays(3).Subtract(TimeSpan.FromMinutes(30)));
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.StartingSoon);
    }

    [Fact]
    public async Task MovingTheStart_IntoThePast_IsRefused()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac))), RolloutHarness.Start.AddHours(10), Step(ApMac));

        var moved = await harness.Orchestrator.MoveStartAsync(plan.Id, current => current.AddHours(-24));

        moved.Should().BeNull();
    }

    [Fact]
    public async Task PostponingARemindedPlan_RemindsAgainBeforeTheNewStart()
    {
        using var harness = new RolloutHarness();
        var start = RolloutHarness.Start.AddDays(7);
        var plan = await harness.SeedScheduledPlanAsync(Document(Wave(1, PlanStep(ApMac))), start, Step(ApMac));
        await harness.BookedAtAsync(plan.Id, RolloutHarness.Start);

        await harness.TickAsync(TimeSpan.FromDays(6).Add(TimeSpan.FromHours(12)));
        harness.Bus.Published.Count(e => e.EventType == RolloutAlerts.StartingSoon).Should().Be(1);

        (await harness.Orchestrator.PostponeAsync(plan.Id)).Should().BeTrue();

        await harness.TickAsync(FirmwareRolloutOrchestrator.HealthPostponeWindow);
        harness.Bus.Published.Count(e => e.EventType == RolloutAlerts.StartingSoon).Should().Be(2);
    }

    [Fact]
    public async Task ScheduledStartOnAnUnhealthySite_PostponesOneWindowAndSaysWhy()
    {
        using var harness = new RolloutHarness();
        harness.Health.Verdict = RolloutHealthVerdict.Blocked("a critical alert is open (WAN Outage)", RolloutHealthSource.CriticalAlert);
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            RolloutHarness.Start,
            Step(ApMac));

        await harness.TickAsync();

        var stored = await harness.PlanAsync(plan.Id);
        stored!.Status.Should().Be(FirmwareRolloutStatus.Scheduled);
        stored.ScheduledStartAt.Should().Be(RolloutHarness.Start + FirmwareRolloutOrchestrator.HealthPostponeWindow);
        harness.Bus.Published.Should().ContainSingle(e => e.EventType == RolloutAlerts.PostponedHealth)
            .Which.Message.Should().Contain("WAN Outage");
    }

    [Fact]
    public async Task AHealthPostpone_RecordsWhyAndTheStartItSet_ForTheBanner()
    {
        using var harness = new RolloutHarness();
        harness.Health.Verdict = RolloutHealthVerdict.Blocked("LAN Health shows Core Uplink at 41, well below its normal score", RolloutHealthSource.LanHealth);
        var plan = await harness.SeedScheduledPlanAsync(Document(Wave(1, PlanStep(ApMac))), RolloutHarness.Start, Step(ApMac));

        await harness.TickAsync();

        var stored = await harness.PlanAsync(plan.Id);
        var document = JsonSerializer.Deserialize<RolloutPlanDocument>(stored!.PlanJson)!;
        document.HealthPostponeReason.Should().Contain("Core Uplink");
        document.HealthPostponeSource.Should().Be(RolloutHealthSource.LanHealth);
        document.HealthPostponedStartAt.Should().Be(stored.ScheduledStartAt);
    }

    [Fact]
    public async Task ManualStart_OverridesTheHealthGate()
    {
        using var harness = new RolloutHarness();
        harness.Health.Verdict = RolloutHealthVerdict.Blocked("a critical alert is open (WAN Outage)", RolloutHealthSource.CriticalAlert);
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            RolloutHarness.Start.AddDays(1),
            Step(ApMac));

        var started = await harness.Orchestrator.StartNowAsync(plan.Id, overrideHealthGate: true);

        started.Should().BeTrue();
        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.Running);
        harness.Health.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task ScheduledStartOnAHealthySite_StartsAndLeavesTheAnnouncementAlone()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(Document(Wave(1, PlanStep(ApMac))), RolloutHarness.Start, Step(ApMac));

        await harness.TickAsync();

        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.Running);
        harness.AlertEditor.Rewrites.Should().BeEmpty();
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.PostponedHealth);
    }

    [Fact]
    public async Task ScheduledStart_AsksTheHealthGateOnlyAboutTroubleSinceThePlanWasBooked()
    {
        using var harness = new RolloutHarness();
        var booked = RolloutHarness.Start.AddDays(-6);
        var plan = await harness.SeedScheduledPlanAsync(Document(Wave(1, PlanStep(ApMac))), RolloutHarness.Start, Step(ApMac));
        await harness.BookedAtAsync(plan.Id, booked);

        await harness.TickAsync();

        harness.Health.Asked.Should().Equal(booked);
    }

    [Fact]
    public async Task ManualStartWithoutTheOverride_CountsEveryOpenCritical()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac))), RolloutHarness.Start.AddDays(1), Step(ApMac));

        (await harness.Orchestrator.StartNowAsync(plan.Id, overrideHealthGate: false)).Should().BeTrue();

        harness.Health.Asked.Should().Equal((DateTime?)null);
    }

    private static string Moved(DateTime start, DateTime previous, DateTime now) =>
        RolloutScopeCopy.Moved(Document(Wave(1, PlanStep(ApMac))), devices: 1, start, previous, now, TimeZoneInfo.Local, DisplayFormat.Fallback);

    [Fact]
    public async Task MovingTheStart_RestatesTheOpenAlertsWithTheNewTime()
    {
        using var harness = new RolloutHarness();
        var original = RolloutHarness.Start.AddDays(7);
        var plan = await harness.SeedScheduledPlanAsync(Document(Wave(1, PlanStep(ApMac))), original, Step(ApMac));
        var moved = RolloutHarness.Start.AddDays(3);

        await harness.Orchestrator.MoveStartAsync(plan.Id, _ => moved);

        var rewrite = harness.AlertEditor.Rewrites.Should().ContainSingle().Subject;
        rewrite.EventTypes.Should().BeEquivalentTo([RolloutAlerts.Upcoming, RolloutAlerts.StartingSoon]);
        rewrite.Message.Should().Be(Moved(moved, original, RolloutHarness.Start));
        // An edit, not an alert: the move notifies nobody.
        harness.Bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task MovingTheStart_IntoThePast_LeavesTheAlertsAlone()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac))), RolloutHarness.Start.AddHours(10), Step(ApMac));

        await harness.Orchestrator.MoveStartAsync(plan.Id, current => current.AddHours(-24));

        harness.AlertEditor.Rewrites.Should().BeEmpty();
    }

    [Fact]
    public async Task Postponing_RestatesTheOpenAlertsWithTheNewTime()
    {
        using var harness = new RolloutHarness();
        var original = RolloutHarness.Start.AddDays(2);
        var plan = await harness.SeedScheduledPlanAsync(Document(Wave(1, PlanStep(ApMac))), original, Step(ApMac));

        (await harness.Orchestrator.PostponeAsync(plan.Id)).Should().BeTrue();

        var start = original + FirmwareRolloutOrchestrator.HealthPostponeWindow;
        (await harness.PlanAsync(plan.Id))!.ScheduledStartAt.Should().Be(start);
        harness.AlertEditor.Rewrites.Should().ContainSingle()
            .Which.Message.Should().Be(Moved(start, original, RolloutHarness.Start));
        harness.Bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task PostponingARunningRollout_IsRefusedAndLeavesTheAlertsAlone()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(Document(Wave(1, PlanStep(ApMac))), Step(ApMac));

        (await harness.Orchestrator.PostponeAsync(plan.Id)).Should().BeFalse();

        harness.AlertEditor.Rewrites.Should().BeEmpty();
    }

    [Fact]
    public async Task HealthPostpone_RestatesTheOpenAlertsAndSaysWhenItTriesAgain()
    {
        using var harness = new RolloutHarness();
        harness.Health.Verdict = RolloutHealthVerdict.Blocked("a critical alert is open (WAN Outage)", RolloutHealthSource.CriticalAlert);
        var plan = await harness.SeedScheduledPlanAsync(Document(Wave(1, PlanStep(ApMac))), RolloutHarness.Start, Step(ApMac));

        await harness.TickAsync();

        var start = RolloutHarness.Start + FirmwareRolloutOrchestrator.HealthPostponeWindow;
        harness.AlertEditor.Rewrites.Should().ContainSingle()
            .Which.Message.Should().Be(Moved(start, RolloutHarness.Start, RolloutHarness.Start));
        harness.Bus.Published.Should().ContainSingle(e => e.EventType == RolloutAlerts.PostponedHealth)
            .Which.Message.Should().Be(
                "The rollout did not start because a critical alert is open (WAN Outage). "
                + $"It will try again at {RolloutScopeCopy.AlertStartLabel(start, null, TimeZoneInfo.Local, DisplayFormat.Fallback)}.");
    }

    [Fact]
    public async Task AFailedAlertEdit_StillMovesTheStart()
    {
        using var harness = new RolloutHarness();
        harness.AlertEditor.Throws = true;
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac))), RolloutHarness.Start.AddDays(7), Step(ApMac));
        var moved = RolloutHarness.Start.AddDays(3);

        (await harness.Orchestrator.MoveStartAsync(plan.Id, _ => moved)).Should().Be(moved);

        (await harness.PlanAsync(plan.Id))!.ScheduledStartAt.Should().Be(moved);
    }

    [Fact]
    public async Task PreFlightBackupRunsWhenConsoleStepsIncluded()
    {
        using var harness = new RolloutHarness();
        var doc = Document(Wave(1, PlanStep(ApMac)));
        doc.IncludesUniFiNetworkUpdate = true;
        var plan = await harness.SeedScheduledPlanAsync(doc, RolloutHarness.Start, Step(ApMac));

        await harness.TickAsync();

        harness.Commands.BackupCalls.Should().Be(1);
        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.Running);
    }

    [Fact]
    public async Task PreFlightBackupFailing_ProceedsAnyway()
    {
        using var harness = new RolloutHarness();
        harness.Commands.BackupResult = FirmwareCommandResult.Failed("the console could not back up network");
        var doc = Document(Wave(1, PlanStep(ApMac)));
        doc.IncludesUniFiNetworkUpdate = true;
        var plan = await harness.SeedScheduledPlanAsync(doc, RolloutHarness.Start, Step(ApMac));

        await harness.TickAsync();

        var stored = await harness.PlanAsync(plan.Id);
        stored!.Status.Should().Be(FirmwareRolloutStatus.Running);
    }

    [Fact]
    public async Task DeviceOnlyRollout_SkipsBackup()
    {
        using var harness = new RolloutHarness();
        await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            RolloutHarness.Start,
            Step(ApMac));

        await harness.TickAsync();

        harness.Commands.BackupCalls.Should().Be(0);
    }

    [Fact]
    public async Task StandaloneConsole_IsNeverGivenAUniFiOsUpdate()
    {
        using var harness = new RolloutHarness();
        harness.Commands.ConsoleInfo = new UniFiConsoleSystemInfo
        {
            Name = "Console",
            Firmware = new UniFiConsoleFirmware
            {
                ReleaseChannel = "release",
                Latest = new UniFiConsoleFirmwareRelease { Product = UniFiConsoleSystemInfo.StandaloneConsoleProduct },
            },
        };
        var document = Document(Wave(1, PlanStep(ApMac)));
        document.IncludesUniFiOsUpdate = true;
        var plan = await harness.SeedScheduledPlanAsync(document, RolloutHarness.Start, Step(ApMac));

        await harness.TickAsync();

        var stored = await harness.PlanAsync(plan.Id);
        var persisted = JsonSerializer.Deserialize<RolloutPlanDocument>(stored!.PlanJson)!;
        persisted.IncludesUniFiOsUpdate.Should().BeFalse();
        persisted.Notes.Should().Contain(n => n.Contains("UniFi OS is not updated on a self-hosted Console"));
    }

    // --- Pruning a plan that has not started -------------------------------------------------

    [Fact]
    public async Task DeviceUpgradedOutOfBand_IsDroppedFromTheWaitingPlan_AndTheListShrinks()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac)), Wave(2, PlanStep(PeerMac))),
            RolloutHarness.Start.AddDays(2),
            Step(ApMac), Step(PeerMac, wave: 2));
        harness.Observer.Set(ApMac, Online, ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();

        var dropped = await harness.StepAsync(plan.Id, ApMac);
        dropped.State.Should().Be(FirmwareRolloutStepState.SkippedExcluded);
        dropped.Error.Should().Contain("updated outside this rollout");
        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.Pending);

        var stored = await harness.PlanAsync(plan.Id);
        stored!.Status.Should().Be(FirmwareRolloutStatus.Scheduled);
        var document = JsonSerializer.Deserialize<RolloutPlanDocument>(stored.PlanJson)!;
        document.Waves.Should().ContainSingle().Which.Number.Should().Be(2);
        document.Notes.Should().Contain(n => n.Contains("already on") && n.Contains("dropped from the plan"));
        harness.Commands.UpgradeCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task DeviceStillBehind_IsLeftInTheWaitingPlan()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac))), RolloutHarness.Start.AddDays(2), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Pending);
        var document = JsonSerializer.Deserialize<RolloutPlanDocument>((await harness.PlanAsync(plan.Id))!.PlanJson)!;
        document.Waves.Should().ContainSingle();
    }

    [Fact]
    public async Task PruningIsHourly_NotEveryTick()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac))), RolloutHarness.Start.AddDays(2), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        await harness.TickAsync();

        harness.Observer.Set(ApMac, Online, ToVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(10));
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Pending);

        await harness.TickAsync(FirmwareRolloutOrchestrator.PruneInterval);
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.SkippedExcluded);
    }

    [Fact]
    public async Task PruneWhileTheConsoleIsDark_LooksAgainOnTheNextTick_NotAnHourOn()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac))), RolloutHarness.Start.AddDays(2), Step(ApMac));
        harness.Observer.Set(ApMac, Online, ToVersion);
        harness.Observer.ConsoleDark = true;
        await harness.TickAsync();
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Pending);

        harness.Observer.ConsoleDark = false;
        await harness.TickAsync(TimeSpan.FromSeconds(10));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.SkippedExcluded);
    }

    [Fact]
    public async Task NetworkAppUpdatedOutOfBand_IsDroppedFromTheWaitingPlan()
    {
        using var harness = new RolloutHarness();
        harness.Commands.ConsoleInfo = Console(appVersion: "10.7.10", appUpdateAvailable: null);
        var document = Document(Wave(1, PlanStep(ApMac)));
        document.IncludesUniFiNetworkUpdate = true;
        document.UniFiNetworkUpdateSeconds = 300;
        document.NetworkAppUpdate.FromVersion = "10.6.94";
        document.NetworkAppUpdate.TargetVersion = "10.7.10";
        var plan = await harness.SeedScheduledPlanAsync(document, RolloutHarness.Start.AddDays(2), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();

        var stored = JsonSerializer.Deserialize<RolloutPlanDocument>((await harness.PlanAsync(plan.Id))!.PlanJson)!;
        stored.IncludesUniFiNetworkUpdate.Should().BeFalse();
        stored.UniFiNetworkUpdateSeconds.Should().Be(0);
        stored.Notes.Should().Contain(n => n.Contains("UniFi Network application is already on 10.7.10"));
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Pending);
    }

    [Fact]
    public async Task NetworkAppWithNoKnownTarget_IsNotDropped()
    {
        using var harness = new RolloutHarness();
        var document = Document(Wave(1, PlanStep(ApMac)));
        document.IncludesUniFiNetworkUpdate = true;
        var plan = await harness.SeedScheduledPlanAsync(document, RolloutHarness.Start.AddDays(2), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();

        JsonSerializer.Deserialize<RolloutPlanDocument>((await harness.PlanAsync(plan.Id))!.PlanJson)!
            .IncludesUniFiNetworkUpdate.Should().BeTrue();
    }

    [Fact]
    public async Task EverythingUpdatedOutOfBand_CancelsTheWaitingPlan_AndSaysSo()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac))), RolloutHarness.Start.AddDays(2), Step(ApMac));
        harness.Observer.Set(ApMac, Online, ToVersion);

        await harness.TickAsync();

        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.Aborted);
        harness.Bus.Published.Should().ContainSingle(e => e.EventType == RolloutAlerts.NothingLeft);
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.StartingSoon);
    }

    [Fact]
    public async Task PrunedCanary_ReleasesItsHeldPeers()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac, canary: true)), Wave(2, PlanStep(PeerMac, held: true))),
            RolloutHarness.Start.AddDays(2),
            Step(ApMac), Step(PeerMac, wave: 2, state: FirmwareRolloutStepState.Held));
        harness.Observer.Set(ApMac, Online, ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.SkippedExcluded);
        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.Pending);
    }

    [Fact]
    public async Task StartingAPlan_DropsWhatWasUpdatedSinceTheLastHourlyCheck()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac)), Wave(2, PlanStep(PeerMac))),
            RolloutHarness.Start.AddMinutes(30),
            Step(ApMac), Step(PeerMac, wave: 2));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion);
        await harness.TickAsync();

        harness.Observer.Set(ApMac, Online, ToVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(30));

        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.Running);
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.SkippedExcluded);
        harness.Commands.UpgradeCommands.Should().NotContain(ApMac);
        var started = harness.Bus.Published.Should().ContainSingle(e => e.EventType == RolloutAlerts.Started).Subject;
        started.Message.Should().Contain("1 device");
    }

    [Fact]
    public async Task MeshRepair_IsQueuedOnceBothHalvesArePast()
    {
        using var harness = new RolloutHarness();
        var document = Document(Wave(1, PlanStep(ApMac)), Wave(2, PlanStep(PeerMac)));
        document.MeshRepairs.Add(new PlanMeshRepair
        {
            ChildMac = ApMac,
            ChildName = "AP 1",
            ChildIp = "192.0.2.10",
            ParentMac = PeerMac,
            Iface = "vwiresta0",
            AfterWave = 2,
        });
        var plan = await harness.SeedRunningPlanAsync(
            document,
            Step(ApMac),
            Step(PeerMac, name: "AP 2", wave: 2));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, name: "AP 2");

        await harness.TickAsync();
        await RunCanaryToLitmusAsync(harness, ApMac);

        // The child is through but the parent has not even started.
        harness.Mesh.Enqueued.Should().BeEmpty();

        await harness.TickAsync(PastWaveGap);
        await RunCanaryToLitmusAsync(harness, PeerMac);

        harness.Mesh.Enqueued.Should().ContainSingle()
            .Which.Should().Be(("192.0.2.10", "vwiresta0", "AP 1"));
    }

    [Fact]
    public async Task MeshRepair_IsNotQueuedForAPairThatFailed()
    {
        using var harness = new RolloutHarness();
        harness.Litmus.Verdict = LitmusVerdict.Fail("no health response at all");
        var document = Document(Wave(1, PlanStep(ApMac)));
        document.MeshRepairs.Add(new PlanMeshRepair
        {
            ChildMac = ApMac,
            ChildName = "AP 1",
            ChildIp = "192.0.2.10",
            Iface = "vwiresta0",
            AfterWave = 1,
        });
        await harness.SeedRunningPlanAsync(document, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunCanaryToLitmusAsync(harness, ApMac);
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        harness.Mesh.Enqueued.Should().BeEmpty();
    }

    [Fact]
    public async Task FlaggedDevice_GetsTheSoakComparisonAndStaysFlagged()
    {
        using var harness = new RolloutHarness();
        harness.Litmus.Stats = new RolloutResourceStats { CpuPercent = 12, MemoryUsedPercent = 40, SampleCount = 20 };
        harness.Litmus.VerdictByMac[ApMac] = LitmusVerdict.Fail("Probe loss.");
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunCanaryToLitmusAsync(harness, ApMac);
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.CheckFlagged);

        harness.Litmus.Stats = new RolloutResourceStats { CpuPercent = 40, MemoryUsedPercent = 42, SampleCount = 20 };
        await harness.TickAsync(FirmwareRolloutOrchestrator.ResourceWindow + TimeSpan.FromMinutes(1));

        var step = await harness.StepAsync(plan.Id, ApMac);
        step.State.Should().Be(FirmwareRolloutStepState.CheckFlagged);
        step.PostStatsJson.Should().NotBeNull();
        harness.Bus.Published.Should().Contain(e => e.EventType == RolloutAlerts.ResourceRegression);
    }

    [Fact]
    public async Task ResourceUseJumpingAfterTheUpgrade_FlagsARegressionAndWarns()
    {
        using var harness = new RolloutHarness();
        harness.Litmus.Stats = new RolloutResourceStats { CpuPercent = 12, MemoryUsedPercent = 40, SampleCount = 20 };
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunCanaryToLitmusAsync(harness, ApMac);
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.LitmusPassed);

        // The post window reads much heavier than the pre window did.
        harness.Litmus.Stats = new RolloutResourceStats { CpuPercent = 40, MemoryUsedPercent = 42, SampleCount = 20 };
        await harness.TickAsync(FirmwareRolloutOrchestrator.ResourceWindow + TimeSpan.FromMinutes(1));

        var step = await harness.StepAsync(plan.Id, ApMac);
        step.State.Should().Be(FirmwareRolloutStepState.RegressionFlagged);
        step.PostStatsJson.Should().NotBeNull();
        var alert = harness.Bus.Published.Single(e => e.EventType == RolloutAlerts.ResourceRegression);
        alert.Severity.Should().Be(AlertSeverity.Warning);
        // Alert copy carries the short versions (6.6.55, not 6.6.55.1234).
        alert.Message.Should().Contain("U6PRO")
            .And.Contain(FirmwareVersionFormat.Short(FromVersion))
            .And.Contain(FirmwareVersionFormat.Short(ToVersion));
        alert.SourceUrl.Should().Be(RolloutAlerts.PlanUrl(plan.Id));
    }

    [Fact]
    public async Task ResourceUseDroppingAfterTheUpgrade_IsAQuietNote()
    {
        using var harness = new RolloutHarness();
        harness.Litmus.Stats = new RolloutResourceStats { CpuPercent = 60, MemoryUsedPercent = 40, SampleCount = 20 };
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunCanaryToLitmusAsync(harness, ApMac);

        harness.Litmus.Stats = new RolloutResourceStats { CpuPercent = 20, MemoryUsedPercent = 40, SampleCount = 20 };
        await harness.TickAsync(FirmwareRolloutOrchestrator.ResourceWindow + TimeSpan.FromMinutes(1));

        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
        harness.Bus.Published.Single(e => e.EventType == RolloutAlerts.ResourceImprovement)
            .Severity.Should().Be(AlertSeverity.Info);
    }

    [Fact]
    public async Task Rollback_GoesOverSshFirstAndPutsTheStepBackThroughTheMachine()
    {
        using var harness = new RolloutHarness();
        var document = Document(Wave(1, PlanStep(ApMac)));
        document.PriorVersions.Add(new PlanPriorVersion
        {
            Mac = ApMac,
            Version = FromVersion,
            Url = "https://fw-download.example.net/u6pro-old.bin",
        });
        var plan = await harness.SeedRunningPlanAsync(document, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunCanaryToLitmusAsync(harness, ApMac);

        var passed = await harness.StepAsync(plan.Id, ApMac);
        var rolledBack = await harness.Orchestrator.RollbackStepAsync(passed.Id);

        rolledBack.Should().BeTrue();
        harness.Commands.SshCommands.Should().ContainSingle()
            .Which.Url.Should().Be("https://fw-download.example.net/u6pro-old.bin");
        harness.Commands.ExternalCommands.Should().BeEmpty();

        var step = await harness.StepAsync(plan.Id, ApMac);
        step.State.Should().Be(FirmwareRolloutStepState.Commanded);
        step.ToVersion.Should().Be(FromVersion);
        step.FromVersion.Should().Be(ToVersion);
        harness.Bus.Published.Should().Contain(e => e.EventType == RolloutAlerts.RollbackExecuted);
    }

    [Fact]
    public async Task Rollback_RefusesWhenNoPriorImageWasCached()
    {
        using var harness = new RolloutHarness();
        var document = Document(Wave(1, PlanStep(ApMac)));
        document.PriorVersions.Add(new PlanPriorVersion
        {
            Mac = ApMac,
            Version = FromVersion,
            UnavailableReason = "the public release feed carries no such build (it serves GA only)",
        });
        var plan = await harness.SeedRunningPlanAsync(document, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunCanaryToLitmusAsync(harness, ApMac);
        var passed = await harness.StepAsync(plan.Id, ApMac);

        (await harness.Orchestrator.RollbackStepAsync(passed.Id)).Should().BeFalse();
        harness.Commands.SshCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SuppressionWindowIsRefreshedWhileADeviceIsMidCycleAndClearedWhenItSettles()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, ApMac, harness.Time.GetUtcNow().UtcDateTime)
            .Should().BeTrue();

        await RunCanaryToLitmusAsync(harness, ApMac);

        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, ApMac, harness.Time.GetUtcNow().UtcDateTime)
            .Should().BeFalse();
    }

    [Fact]
    public async Task AGatewayStepOpensTheSiteWideAndWanWindows()
    {
        using var harness = new RolloutHarness();
        var gatewayPlanStep = PlanStep(GatewayMac, model: "UDMA6A8", budgetSeconds: 1800);
        gatewayPlanStep.DeviceType = "ugw";
        await harness.SeedRunningPlanAsync(
            Document(Wave(1, gatewayPlanStep)),
            Step(GatewayMac, name: "Gateway", model: "UDMA6A8", deviceType: "ugw"));
        harness.Observer.Set(GatewayMac, Online, FromVersion, upgradeTo: ToVersion, model: "UDMA6A8", name: "Gateway");

        await harness.TickAsync();

        var now = harness.Time.GetUtcNow().UtcDateTime;
        // Every device behind the gateway, not just the gateway itself.
        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, ApMac, now)
            .Should().BeTrue();
        harness.Suppression.IsOsCycling(SiteManagementService.DefaultSiteSlug, now).Should().BeTrue();
    }

    [Fact]
    public async Task AStepOpensWindowsForTheDevicesBehindItAndLeavesThemToLapseWhenItSettles()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion, uplinkMac: GatewayMac);
        // Switch behind the AP, and a second AP behind that switch; the gateway above it all.
        harness.Observer.Set(SwitchMac, Online, FromVersion, name: "Switch 1", model: "USW-PRO-24", uplinkMac: ApMac);
        harness.Observer.Set(PeerMac, Online, FromVersion, name: "AP 2", uplinkMac: SwitchMac);
        harness.Observer.Set(GatewayMac, Online, FromVersion, name: "Gateway", model: "UDMA6A8", isGateway: true);

        await harness.TickAsync();

        var now = harness.Time.GetUtcNow().UtcDateTime;
        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, SwitchMac, now).Should().BeTrue();
        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, PeerMac, now).Should().BeTrue();
        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, GatewayMac, now).Should().BeFalse();

        // A child the console stops listing mid-cycle stays covered.
        harness.Observer.Devices.Remove(SwitchMac);
        await harness.TickAsync();
        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, SwitchMac, harness.Time.GetUtcNow().UtcDateTime)
            .Should().BeTrue();

        await RunCanaryToLitmusAsync(harness, ApMac);

        // The step's own window ends with it. The devices behind it re-inform on their own
        // schedule, so their windows are left to lapse rather than cleared.
        now = harness.Time.GetUtcNow().UtcDateTime;
        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, ApMac, now).Should().BeFalse();
        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, SwitchMac, now).Should().BeTrue();
        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, PeerMac, now).Should().BeTrue();

        var lapsed = now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromSeconds(1);
        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, SwitchMac, lapsed).Should().BeFalse();
        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, PeerMac, lapsed).Should().BeFalse();
    }

    [Fact]
    public async Task ASwitchTheSelfHostedConsoleReachesTheGatewayThroughDarkensTheGatewaysOwnPorts()
    {
        // A UniFi OS Server plugged into the core switch: the gateway hangs off that switch too
        // (last_uplink, since a gateway carries no live LAN uplink), and an AP on the gateway's
        // own port can only reach the console through the switch being upgraded.
        using var harness = new RolloutHarness();
        await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(SwitchMac, model: "USW-PRO-24"))),
            Step(SwitchMac, name: "Core Switch", model: "USW-PRO-24", deviceType: "usw"));
        harness.Observer.Set(SwitchMac, Online, FromVersion, upgradeTo: ToVersion, name: "Core Switch", model: "USW-PRO-24", uplinkMac: GatewayMac);
        harness.Observer.Set(GatewayMac, Online, FromVersion, name: "Gateway", model: "UXGPRO", isGateway: true, lastUplinkMac: SwitchMac);
        harness.Observer.Set(ApMac, Online, FromVersion, name: "AP on gateway port", uplinkMac: GatewayMac);
        harness.Observer.Set(PeerMac, Online, FromVersion, name: "AP on core switch", uplinkMac: SwitchMac);
        harness.Locator.Positions = new RolloutObserverPositions(
            ConsoleAttachMac: SwitchMac,
            ConsoleUnlocated: false,
            VantageAttachMacs: new Dictionary<string, string?>
            {
                ["server"] = SwitchMac,      // the server shares the console's switch
                ["agent-7"] = GatewayMac,    // an agent on the gateway keeps its WAN view
            });

        await harness.TickAsync();

        var now = harness.Time.GetUtcNow().UtcDateTime;
        var site = SiteManagementService.DefaultSiteSlug;
        harness.Suppression.IsInRolloutWindow(site, ApMac, now).Should().BeTrue();
        harness.Suppression.IsInRolloutWindow(site, PeerMac, now).Should().BeTrue();
        harness.Suppression.IsInRolloutWindow(site, GatewayMac, now).Should().BeTrue();
        harness.Suppression.IsWanDark(site, "server", now).Should().BeTrue();
        harness.Suppression.IsWanDark(site, "agent-7", now).Should().BeFalse();
        // Vantage-scoped, never the site-wide OS-cycle hold.
        harness.Suppression.IsOsCycling(site, now).Should().BeFalse();
    }

    [Fact]
    public async Task ALeafSwitchStepOnASelfHostedConsoleDarkensOnlyItsSubtreeAndTheMeshChildren()
    {
        using var harness = new RolloutHarness();
        const string coreMac = "aa:bb:cc:dd:ee:05";
        const string meshChildMac = "aa:bb:cc:dd:ee:06";
        await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(SwitchMac, model: "USW-PRO-24"))),
            Step(SwitchMac, name: "Leaf Switch", model: "USW-PRO-24", deviceType: "usw"));
        harness.Observer.Set(GatewayMac, Online, FromVersion, name: "Gateway", model: "UXGPRO", isGateway: true, lastUplinkMac: coreMac);
        harness.Observer.Set(coreMac, Online, FromVersion, name: "Core Switch", model: "USW-PRO-24", uplinkMac: GatewayMac);
        harness.Observer.Set(SwitchMac, Online, FromVersion, upgradeTo: ToVersion, name: "Leaf Switch", model: "USW-PRO-24", uplinkMac: coreMac);
        harness.Observer.Set(ApMac, Online, FromVersion, name: "AP behind leaf", uplinkMac: SwitchMac);
        harness.Observer.Set(PeerMac, Online, FromVersion, name: "AP on core", uplinkMac: coreMac);
        harness.Observer.Set(meshChildMac, Online, FromVersion, name: "Mesh AP", uplinkMac: PeerMac, wirelessUplink: true);
        harness.Locator.Positions = new RolloutObserverPositions(coreMac, false,
            new Dictionary<string, string?> { ["server"] = coreMac });

        await harness.TickAsync();

        var now = harness.Time.GetUtcNow().UtcDateTime;
        var site = SiteManagementService.DefaultSiteSlug;
        harness.Suppression.IsInRolloutWindow(site, ApMac, now).Should().BeTrue();
        harness.Suppression.IsInRolloutWindow(site, PeerMac, now).Should().BeFalse();
        harness.Suppression.IsInRolloutWindow(site, coreMac, now).Should().BeFalse();
        harness.Suppression.IsInRolloutWindow(site, meshChildMac, now).Should().BeTrue();
        // The server sits on the core switch, which the leaf's reboot never touches.
        harness.Suppression.IsWanDark(site, "server", now).Should().BeFalse();
    }

    // --- Cellular modem WANs: a step between a modem and the gateway takes the WAN it carries ----

    private const string CoreMac = "aa:bb:cc:dd:ee:05";
    private const string ModemBehindCoreMac = "aa:bb:cc:dd:ee:07";
    private const string ModemOnGatewayMac = "aa:bb:cc:dd:ee:08";

    /// <summary>
    /// A self-hosted console on a desk switch under the core switch; the gateway's last_uplink
    /// points at the core. One cellular modem reaches the gateway through the core (its WAN rides a
    /// LAN tunnel), another plugs into the gateway's own port. An agent on the gateway probes WAN.
    /// </summary>
    private static async Task SeedModemSiteAsync(RolloutHarness harness, string stepMac, string stepName, string stepModel, string stepType)
    {
        await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(stepMac, model: stepModel))),
            Step(stepMac, name: stepName, model: stepModel, deviceType: stepType));
        harness.Observer.Set(GatewayMac, Online, FromVersion, name: "Gateway", model: "UXGPRO", isGateway: true, lastUplinkMac: CoreMac);
        harness.Observer.Set(CoreMac, Online, FromVersion, name: "Core Switch", model: "USW-PRO-24", uplinkMac: GatewayMac,
            upgradeTo: stepMac == CoreMac ? ToVersion : null);
        harness.Observer.Set(SwitchMac, Online, FromVersion, name: "Desk Switch", model: "USW-PRO-24", uplinkMac: CoreMac,
            upgradeTo: stepMac == SwitchMac ? ToVersion : null);
        harness.Observer.Set(ModemBehindCoreMac, Online, FromVersion, name: "Modem behind core", model: "U5GMAX", uplinkMac: CoreMac);
        harness.Observer.Set(ModemOnGatewayMac, Online, FromVersion, name: "Modem on gateway", model: "U5GMAX", uplinkMac: GatewayMac,
            upgradeTo: stepMac == ModemOnGatewayMac ? ToVersion : null);
        harness.Locator.Positions = new RolloutObserverPositions(SwitchMac, false,
            new Dictionary<string, string?> { ["server"] = SwitchMac, ["agent-7"] = GatewayMac });
    }

    [Fact]
    public async Task ASwitchBetweenACellularModemAndTheGatewayOpensTheModemsCarrierWindow()
    {
        using var harness = new RolloutHarness();
        await SeedModemSiteAsync(harness, CoreMac, "Core Switch", "USW-PRO-24", "usw");

        await harness.TickAsync();

        var now = harness.Time.GetUtcNow().UtcDateTime;
        var site = SiteManagementService.DefaultSiteSlug;
        harness.Suppression.IsCarrierCycling(site, ModemBehindCoreMac, now).Should().BeTrue();
        // A modem on the gateway's own port keeps its WAN whatever the core does.
        harness.Suppression.IsCarrierCycling(site, ModemOnGatewayMac, now).Should().BeFalse();
        // The agent on the gateway keeps probing, so the modem's window is what quiets that WAN.
        harness.Suppression.IsWanDark(site, "agent-7", now).Should().BeFalse();
    }

    [Fact]
    public async Task ACellularModemWindowFromASwitchStepOutlivesTheStepThenLapses()
    {
        using var harness = new RolloutHarness();
        await SeedModemSiteAsync(harness, CoreMac, "Core Switch", "USW-PRO-24", "usw");
        await harness.TickAsync();

        // The modem drops off the console's list while the core is down: it stays covered.
        harness.Observer.Devices.Remove(ModemBehindCoreMac);
        await harness.TickAsync();
        var site = SiteManagementService.DefaultSiteSlug;
        harness.Suppression.IsCarrierCycling(site, ModemBehindCoreMac, harness.Time.GetUtcNow().UtcDateTime).Should().BeTrue();

        harness.Observer.Set(ModemBehindCoreMac, Online, FromVersion, name: "Modem behind core", model: "U5GMAX", uplinkMac: CoreMac);
        await RunCanaryToLitmusAsync(harness, CoreMac);

        // The carrier attach outlasts the switch's return, so the window lapses rather than closing.
        var now = harness.Time.GetUtcNow().UtcDateTime;
        harness.Suppression.IsCarrierCycling(site, ModemBehindCoreMac, now).Should().BeTrue();
        harness.Suppression.IsCarrierCycling(site, ModemBehindCoreMac, now + RolloutSuppressionRegistry.WindowFreshness + TimeSpan.FromSeconds(1))
            .Should().BeFalse();
    }

    [Fact]
    public async Task ASwitchOnlyOnTheConsolesPathNeverOpensACellularModemsCarrierWindow()
    {
        // The desk switch hides every other device from the console on it, the modem included,
        // but the modem's tunnel to the gateway never crosses it.
        using var harness = new RolloutHarness();
        await SeedModemSiteAsync(harness, SwitchMac, "Desk Switch", "USW-PRO-24", "usw");

        await harness.TickAsync();

        var now = harness.Time.GetUtcNow().UtcDateTime;
        var site = SiteManagementService.DefaultSiteSlug;
        harness.Suppression.IsInRolloutWindow(site, ModemBehindCoreMac, now).Should().BeTrue();
        harness.Suppression.IsCarrierCycling(site, ModemBehindCoreMac, now).Should().BeFalse();
        harness.Suppression.IsCarrierCycling(site, ModemOnGatewayMac, now).Should().BeFalse();
    }

    [Fact]
    public async Task ACellularModemOnTheGatewaysOwnPortOpensItsCarrierWindowForItsOwnUpgrade()
    {
        using var harness = new RolloutHarness();
        await SeedModemSiteAsync(harness, ModemOnGatewayMac, "Modem on gateway", "U5GMAX", "umbb");

        await harness.TickAsync();

        var now = harness.Time.GetUtcNow().UtcDateTime;
        var site = SiteManagementService.DefaultSiteSlug;
        harness.Suppression.IsCarrierCycling(site, ModemOnGatewayMac, now).Should().BeTrue();
        harness.Suppression.IsCarrierCycling(site, ModemBehindCoreMac, now).Should().BeFalse();
    }

    [Fact]
    public async Task ANonGatewayStepLeavesTheSiteWideAndWanWindowsShut()
    {
        using var harness = new RolloutHarness();
        await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(SwitchMac, model: "USW-PRO-24"))),
            Step(SwitchMac, name: "Switch 1", model: "USW-PRO-24", deviceType: "usw"));
        harness.Observer.Set(SwitchMac, Online, FromVersion, upgradeTo: ToVersion, name: "Switch 1");

        await harness.TickAsync();

        var now = harness.Time.GetUtcNow().UtcDateTime;
        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, ApMac, now)
            .Should().BeFalse();
        harness.Suppression.IsOsCycling(SiteManagementService.DefaultSiteSlug, now).Should().BeFalse();
    }

    [Fact]
    public async Task SuppressionIsNotArmedWhenTheSiteTurnedItOff()
    {
        using var harness = new RolloutHarness();
        await harness.WithSettingsAsync(s => s.SuppressStandardAlerts = false);
        await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();

        harness.Suppression.IsInRolloutWindow(SiteManagementService.DefaultSiteSlug, ApMac, harness.Time.GetUtcNow().UtcDateTime)
            .Should().BeFalse();
    }

    [Fact]
    public async Task ApAgentHoldOpensWhenAnApIsCommandedAndReleasesWhenItSettles()
    {
        using var harness = new RolloutHarness();
        await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        harness.Suppression.IsAgentHeld(SiteManagementService.DefaultSiteSlug, ApMac, harness.Time.GetUtcNow().UtcDateTime)
            .Should().BeTrue();

        await RunCanaryToLitmusAsync(harness, ApMac);

        harness.Suppression.IsAgentHeld(SiteManagementService.DefaultSiteSlug, ApMac, harness.Time.GetUtcNow().UtcDateTime)
            .Should().BeFalse();
    }

    [Fact]
    public async Task ApAgentHoldIsArmedEvenWithAlertSuppressionOff()
    {
        using var harness = new RolloutHarness();
        await harness.WithSettingsAsync(s => s.SuppressStandardAlerts = false);
        await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();

        harness.Suppression.IsAgentHeld(SiteManagementService.DefaultSiteSlug, ApMac, harness.Time.GetUtcNow().UtcDateTime)
            .Should().BeTrue();
    }

    [Fact]
    public async Task ApAgentHoldIsNotArmedForASwitchStep()
    {
        using var harness = new RolloutHarness();
        await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(SwitchMac, model: "USW-PRO-24"))),
            Step(SwitchMac, name: "Switch 1", model: "USW-PRO-24", deviceType: "usw"));
        harness.Observer.Set(SwitchMac, Online, FromVersion, upgradeTo: ToVersion, name: "Switch 1");

        await harness.TickAsync();

        harness.Suppression.IsAgentHeld(SiteManagementService.DefaultSiteSlug, SwitchMac, harness.Time.GetUtcNow().UtcDateTime)
            .Should().BeFalse();
    }

    [Fact]
    public async Task EveryTransitionIsPersistedAsItHappens()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac))),
            Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        var seen = new List<FirmwareRolloutStepState>();
        async Task RecordAsync()
        {
            using var verify = harness.NewContext();
            var row = verify.FirmwareRolloutSteps.Single(s => s.PlanId == plan.Id);
            if (seen.Count == 0 || seen[^1] != row.State) seen.Add(row.State);
        }

        await harness.TickAsync();
        await RecordAsync();

        harness.Observer.Set(ApMac, Upgrading, FromVersion, upgradeTo: ToVersion);
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        await RecordAsync();

        harness.Observer.Set(ApMac, Online, ToVersion);
        await harness.TickAsync(TimeSpan.FromMinutes(4));
        await RecordAsync();

        await harness.TickAsync(TimeSpan.FromSeconds(20));
        await RecordAsync();

        await harness.TickAsync(FirmwareRolloutOrchestrator.CoolDown);
        await RecordAsync();

        seen.Should().Equal(
            FirmwareRolloutStepState.Commanded,
            FirmwareRolloutStepState.Down,
            FirmwareRolloutStepState.BackOnline,
            FirmwareRolloutStepState.CoolDown,
            FirmwareRolloutStepState.LitmusPassed);
    }

    /// <summary>Walks a commanded device through its whole cycle to whatever the litmus says.</summary>
    private static async Task RunCanaryToLitmusAsync(RolloutHarness harness, string mac)
    {
        var existing = harness.Observer.Devices[mac];
        harness.Observer.Devices[mac] = existing with { State = Offline };
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        harness.Observer.Devices[mac] = existing with { State = Online, Firmware = ToVersion, UpgradeToFirmware = null };
        await harness.TickAsync(TimeSpan.FromMinutes(4));
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        await harness.TickAsync(FirmwareRolloutOrchestrator.CoolDown);
    }
}
