using System.Text.Json;
using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Firmware;
using Xunit;
using static NetworkOptimizer.Web.Tests.Firmware.RolloutFixtures;

namespace NetworkOptimizer.Web.Tests.Firmware;

/// <summary>
/// The two console-level updates that bracket a rollout: the UniFi Network application ahead of
/// wave 1, and the console's own UniFi OS after the last device.
///
/// Both take the API down with them, so both are persisted into PlanJson before the wait begins -
/// a server restart mid-update must never fire a second install. And both are deliberately
/// non-fatal in different ways: an application update that never comes back lets the device
/// upgrades go ahead regardless, while a console that never comes back is a Critical because
/// nothing else is going to notice.
/// </summary>
public class RolloutConsoleUpdateTests
{
    private const int Online = (int)UniFiDeviceState.Connected;

    private static RolloutPlanDocument NetworkAppPlan()
    {
        var document = Document(Wave(1, PlanStep(ApMac)));
        document.IncludesUniFiNetworkUpdate = true;
        return document;
    }

    private static RolloutPlanDocument UniFiOsPlan()
    {
        var document = Document(Wave(1, PlanStep(ApMac)));
        document.IncludesUniFiOsUpdate = true;
        return document;
    }

    private static RolloutPlanDocument Stored(FirmwareRolloutPlan plan) =>
        JsonSerializer.Deserialize<RolloutPlanDocument>(plan.PlanJson)!;

    // --- Wave 0: the UniFi Network application --------------------------------------------------

    [Fact]
    public async Task NetworkAppUpdate_IsInstalledBeforeAnyDeviceIsCommanded()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(NetworkAppPlan(), RolloutHarness.Start, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.ConsoleDark = true;

        await harness.TickAsync();

        harness.Commands.NetworkAppUpdateCalls.Should().Be(1);
        harness.Commands.UpgradeCommands.Should().BeEmpty();
        Stored((await harness.PlanAsync(plan.Id))!).NetworkAppUpdate.Triggered.Should().BeTrue();
    }

    [Fact]
    public async Task Start_MarksThePlanStartingWhileTheConsoleIsCommanded_ButNotRunning()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(NetworkAppPlan(), RolloutHarness.Start.AddDays(1), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.ConsoleDark = true;
        FirmwareRolloutPlan? midStart = null;
        harness.Commands.DuringNetworkAppUpdate = async () => midStart = await harness.PlanAsync(plan.Id);

        (await harness.Orchestrator.StartNowAsync(plan.Id, overrideHealthGate: true)).Should().BeTrue();

        // Running only once the update is commanded: a tick before that would read it as nothing to do.
        midStart!.Status.Should().Be(FirmwareRolloutStatus.Scheduled);
        Stored(midStart).StartingAt.Should().NotBeNull();
        Stored(midStart).NetworkAppUpdate.Triggered.Should().BeFalse();
        var started = (await harness.PlanAsync(plan.Id))!;
        started.Status.Should().Be(FirmwareRolloutStatus.Running);
        Stored(started).NetworkAppUpdate.Triggered.Should().BeTrue();
    }

    [Fact]
    public async Task Start_ThatThrows_ClearsTheStartingMark()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(NetworkAppPlan(), RolloutHarness.Start.AddDays(1), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Commands.DuringNetworkAppUpdate = () => throw new InvalidOperationException("console gone");

        var start = () => harness.Orchestrator.StartNowAsync(plan.Id, overrideHealthGate: true);

        await start.Should().ThrowAsync<InvalidOperationException>();
        var stored = (await harness.PlanAsync(plan.Id))!;
        stored.Status.Should().Be(FirmwareRolloutStatus.Scheduled);
        Stored(stored).StartingAt.Should().BeNull();
    }

    [Fact]
    public async Task Start_HeldByTheHealthGate_IsNeverMarkedStarting()
    {
        using var harness = new RolloutHarness();
        harness.Health.Verdict = RolloutHealthVerdict.Blocked("a critical alert is open (WAN Outage)", RolloutHealthSource.CriticalAlert);
        var plan = await harness.SeedScheduledPlanAsync(NetworkAppPlan(), RolloutHarness.Start, Step(ApMac));

        await harness.TickAsync();

        var stored = (await harness.PlanAsync(plan.Id))!;
        stored.Status.Should().Be(FirmwareRolloutStatus.Scheduled);
        Stored(stored).StartingAt.Should().BeNull();
        harness.Commands.NetworkAppUpdateCalls.Should().Be(0);
    }

    [Fact]
    public async Task NetworkAppUpdate_ReleasesWave1WhenTheApplicationAnswersAgain()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(NetworkAppPlan(), RolloutHarness.Start, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.ConsoleDark = true;

        await harness.TickAsync();
        await harness.TickAsync(TimeSpan.FromMinutes(2));
        harness.Commands.UpgradeCommands.Should().BeEmpty();

        // Back, and back on the new build: answering on the old version keeps the wait going.
        harness.Observer.ConsoleDark = false;
        harness.Commands.ConsoleInfo!.NetworkApplication!.Version = "9.1.0";
        await harness.TickAsync(TimeSpan.FromMinutes(1));

        var stored = Stored((await harness.PlanAsync(plan.Id))!);
        stored.NetworkAppUpdate.Settled.Should().BeTrue();
        stored.NetworkAppUpdate.Outcome.Should().Be("updated");
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    private static async Task<FirmwareRolloutPlan> SeedNetworkAppPlanWithDebAsync(RolloutHarness harness)
    {
        var document = NetworkAppPlan();
        document.NetworkAppUpdate.Url = "https://example.test/unifi-native.deb";
        var plan = await harness.SeedScheduledPlanAsync(document, RolloutHarness.Start, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        return plan;
    }

    [Fact]
    public async Task NetworkAppUpdateTakenButNeverInstalled_IsRetriedOverSshOnAFreshBudget()
    {
        using var harness = new RolloutHarness();
        var plan = await SeedNetworkAppPlanWithDebAsync(harness);

        // The console accepted the command and keeps answering on the old build, saying nothing:
        // the install died inside it. The budget runs out before anything is judged.
        await harness.TickAsync();
        await harness.TickAsync(TimeSpan.FromMinutes(2));
        harness.Commands.Calls.Should().NotContain("ssh-network-app-update");

        await harness.TickAsync(FirmwareRolloutOrchestrator.NetworkAppUpdateBudget);

        harness.Commands.Calls.Where(c => c == "ssh-network-app-update").Should().HaveCount(1);
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.NetworkAppUpdateStuck);
        harness.Commands.UpgradeCommands.Should().BeEmpty();
        var stored = Stored((await harness.PlanAsync(plan.Id))!);
        stored.NetworkAppUpdate.SshRetriedAt.Should().NotBeNull();
        stored.NetworkAppUpdate.Settled.Should().BeFalse();

        harness.Commands.ConsoleInfo!.NetworkApplication!.Version = "9.1.0";
        await harness.TickAsync(TimeSpan.FromMinutes(2));

        Stored((await harness.PlanAsync(plan.Id))!).NetworkAppUpdate.Outcome.Should().Be("updated");
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task AConsoleThatReportsTheInstallFailed_IsRetriedOverSshWithoutWaitingOutTheBudget()
    {
        using var harness = new RolloutHarness();
        var plan = await SeedNetworkAppPlanWithDebAsync(harness);

        await harness.TickAsync();
        harness.Commands.ConsoleInfo!.NetworkApplication!.InstallState = "updateFailed";
        await harness.TickAsync(TimeSpan.FromMinutes(2));

        harness.Commands.Calls.Where(c => c == "ssh-network-app-update").Should().HaveCount(1);
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.NetworkAppUpdateStuck);
        Stored((await harness.PlanAsync(plan.Id))!).NetworkAppUpdate.Settled.Should().BeFalse();
    }

    [Fact]
    public async Task APinnedSshInstallThatFailsOnTheConsole_IsRefusedWithItsReason()
    {
        // The install runs detached, so Start Now returns before it ends; its log says how it ended.
        using var harness = new RolloutHarness();
        var document = NetworkAppPlan();
        document.NetworkAppUpdate.Pinned = true;
        document.NetworkAppUpdate.TargetVersion = "99.0.1";
        document.NetworkAppUpdate.Url = "https://fw-download.ubnt.com/data/unifi-native/8530-uos-deb13-arm64-99.0.1-1-1-0b745a73.deb";
        var plan = await harness.SeedScheduledPlanAsync(document, RolloutHarness.Start, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        Stored((await harness.PlanAsync(plan.Id))!).NetworkAppUpdate.Triggered.Should().BeTrue();

        harness.Commands.SshNetworkInstallLog = new NetworkInstallLog(100,
            " unifi-native : Depends: unifi-matter-controller (= 0.0.9) but it is not installable\n");
        await harness.TickAsync(TimeSpan.FromMinutes(2));

        var stored = Stored((await harness.PlanAsync(plan.Id))!).NetworkAppUpdate;
        stored.Outcome.Should().Be("refused");
        stored.Error.Should().Contain("unifi-matter-controller");
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.NetworkAppUpdateStuck);
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task AnSshRetryThatAlsoFails_IsStuckAndTriedOnce()
    {
        using var harness = new RolloutHarness();
        harness.Commands.SshNetworkAppResult = FirmwareCommandResult.Failed("no route to host");
        var plan = await SeedNetworkAppPlanWithDebAsync(harness);

        await harness.TickAsync();
        harness.Commands.ConsoleInfo!.NetworkApplication!.InstallState = "updateFailed";
        await harness.TickAsync(TimeSpan.FromMinutes(2));

        harness.Commands.Calls.Where(c => c == "ssh-network-app-update").Should().HaveCount(1);
        var alert = harness.Bus.Published.Single(e => e.EventType == RolloutAlerts.NetworkAppUpdateStuck);
        alert.Message.Should().Contain("SSH retry");
        Stored((await harness.PlanAsync(plan.Id))!).NetworkAppUpdate.Outcome.Should().Be("stuck");

        await harness.TickAsync(TimeSpan.FromMinutes(1));
        harness.Commands.Calls.Where(c => c == "ssh-network-app-update").Should().HaveCount(1);
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task NetworkAppUpdateNotComingBack_WarnsAndUpgradesTheDevicesAnyway()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(NetworkAppPlan(), RolloutHarness.Start, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.ConsoleDark = true;

        await harness.TickAsync();
        await harness.TickAsync(FirmwareRolloutOrchestrator.NetworkAppUpdateBudget + TimeSpan.FromMinutes(1));

        var alert = harness.Bus.Published.Single(e => e.EventType == RolloutAlerts.NetworkAppUpdateStuck);
        alert.Severity.Should().Be(AlertSeverity.Warning);
        Stored((await harness.PlanAsync(plan.Id))!).NetworkAppUpdate.Outcome.Should().Be("stuck");

        // The console answering again is a separate thing from the update having worked: the
        // devices roll either way.
        harness.Observer.ConsoleDark = false;
        await harness.TickAsync(TimeSpan.FromMinutes(1));
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task NothingToUpdate_GoesStraightToTheDevices()
    {
        using var harness = new RolloutHarness();
        harness.Commands.NetworkAppUpdateAccepted = false;
        var plan = await harness.SeedScheduledPlanAsync(NetworkAppPlan(), RolloutHarness.Start, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        // The start pass commits the plan; the first device wave opens on the pass after it.
        await harness.TickAsync();
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        var stored = Stored((await harness.PlanAsync(plan.Id))!);
        stored.NetworkAppUpdate.Settled.Should().BeTrue();
        stored.NetworkAppUpdate.Outcome.Should().Be("nothing-to-update");
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.NetworkAppUpdateStuck);
    }

    private static RolloutPlanDocument NetworkAppPlanFor(string target, string? url)
    {
        var document = NetworkAppPlan();
        document.NetworkAppUpdate.TargetVersion = target;
        document.NetworkAppUpdate.Url = url;
        return document;
    }

    [Fact]
    public async Task APlannedBuildTheConsoleNoLongerOffers_WithNoDownload_IsRefusedWithoutAnInstallAttempt()
    {
        using var harness = new RolloutHarness();
        harness.Commands.ConsoleInfo!.NetworkApplication!.UpdateAvailable = null;
        var plan = await harness.SeedScheduledPlanAsync(NetworkAppPlanFor("9.1.0", url: null), RolloutHarness.Start, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        var stored = Stored((await harness.PlanAsync(plan.Id))!).NetworkAppUpdate;
        stored.Outcome.Should().Be("refused");
        stored.Error.Should().Be(
            "The Console is not offering UniFi Network 9.1.0, and no download for this Console's platform is known, so it was not installed.");
        harness.Commands.Calls.Should().NotContain("ssh-network-app-update");
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task APlannedBuildAlreadyInstalled_WithNoDownload_IsStillNothingToUpdate()
    {
        using var harness = new RolloutHarness();
        harness.Commands.ConsoleInfo!.NetworkApplication!.UpdateAvailable = null;
        harness.Commands.ConsoleInfo.NetworkApplication.Version = "9.1.0";
        var plan = await harness.SeedRunningPlanAsync(NetworkAppPlanFor("9.1.0", url: null), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();

        Stored((await harness.PlanAsync(plan.Id))!).NetworkAppUpdate.Outcome.Should().NotBe("refused");
    }

    [Fact]
    public async Task ARefusedNetworkUpdate_IsInTheCompletionAlert_AsItsOwnSentence()
    {
        using var harness = new RolloutHarness();
        harness.Commands.ConsoleInfo!.NetworkApplication!.UpdateAvailable = null;
        await harness.SeedScheduledPlanAsync(NetworkAppPlanFor("9.1.0", url: null), RolloutHarness.Start, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        await RunDeviceToLitmusAsync(harness, ApMac);

        harness.Bus.Published.Single(e => e.EventType == RolloutAlerts.Completed).Message.Should().StartWith(
            "1 device upgraded, 0 failed, 0 dropped. UniFi Network 9.1.0 was not installed: the Console is not offering it, and no download for this Console's platform is known.");
    }

    [Theory]
    [InlineData("updated", null, " The UniFi Network application was updated.")]
    [InlineData("stuck", null, " The UniFi Network application did not come back after its update.")]
    [InlineData("refused", "curl: (22) The requested URL returned error: 404", " UniFi Network 9.1.0 was not installed: curl: (22) The requested URL returned error: 404.")]
    [InlineData("refused", "The Console did not accept the update command.", " UniFi Network 9.1.0 was not installed: The Console did not accept the update command.")]
    [InlineData("refused", null, " UniFi Network 9.1.0 was not installed.")]
    [InlineData("nothing-to-update", null, "")]
    [InlineData("skipped", null, "")]
    public void TheCompletionAlert_StatesEachNetworkOutcome(string outcome, string? error, string expected)
    {
        var document = NetworkAppPlanFor("9.1.0", url: null);
        document.NetworkAppUpdate.Outcome = outcome;
        document.NetworkAppUpdate.Error = error;

        FirmwareRolloutOrchestrator.ConsoleUpdateSummary(document).Should().Be(expected);
    }

    [Fact]
    public void TheCompletionAlert_GivesTheNoDownloadReasonInShort_AndTheReportInFull()
    {
        var document = NetworkAppPlanFor("9.1.0", url: null);
        document.NetworkAppUpdate.Outcome = "refused";
        document.NetworkAppUpdate.Error = FirmwareRolloutOrchestrator.NetworkAppNoDownloadError("9.1.0");

        FirmwareRolloutOrchestrator.ConsoleUpdateSummary(document).Should().Be(
            " UniFi Network 9.1.0 was not installed: the Console is not offering it, and no download for this Console's platform is known.");
        FirmwareRolloutOrchestrator.NetworkAppRefusedIssue(document).Should().Be(
            "The Console is not offering UniFi Network 9.1.0, and no download for this Console's platform is known, so it was not installed.");
    }

    [Fact]
    public async Task APlanThatDoesNotIncludeTheApplicationUpdate_NeverCommandsOne()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedScheduledPlanAsync(
            Document(Wave(1, PlanStep(ApMac))), RolloutHarness.Start, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        harness.Commands.NetworkAppUpdateCalls.Should().Be(0);
        Stored((await harness.PlanAsync(plan.Id))!).NetworkAppUpdate.Outcome.Should().Be("skipped");
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task ARestartMidApplicationUpdate_DoesNotInstallItASecondTime()
    {
        using var harness = new RolloutHarness();
        var document = NetworkAppPlan();
        document.NetworkAppUpdate.Triggered = true;
        document.NetworkAppUpdate.TriggeredAt = RolloutHarness.Start;
        var plan = await harness.SeedRunningPlanAsync(document, Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.ConsoleDark = true;

        await harness.TickAsync(TimeSpan.FromMinutes(1));

        harness.Commands.NetworkAppUpdateCalls.Should().Be(0);
        harness.Commands.UpgradeCommands.Should().BeEmpty();
    }

    // --- The final step: UniFi OS ---------------------------------------------------------------

    [Fact]
    public async Task UniFiOsUpdate_RunsOnlyAfterEveryDeviceStepHasSettled()
    {
        using var harness = new RolloutHarness();
        harness.Commands.PendingUniFiOs = new UniFiConsoleFirmwareRelease { Version = "4.3.6" };
        var plan = await harness.SeedRunningPlanAsync(UniFiOsPlan(), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        harness.Commands.UniFiOsUpdateCalls.Should().Be(0);

        await RunDeviceToLitmusAsync(harness, ApMac);

        harness.Commands.UniFiOsUpdateCalls.Should().Be(1);
        var stored = Stored((await harness.PlanAsync(plan.Id))!);
        stored.UniFiOsUpdate.Triggered.Should().BeTrue();
        stored.UniFiOsUpdate.TargetVersion.Should().Be("4.3.6");
        // The rollout is not finished until the console is back.
        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.Running);
    }

    [Fact]
    public async Task UniFiOsUpdate_CompletesWhenTheConsoleReturnsAndStopsOfferingTheBuild()
    {
        using var harness = new RolloutHarness();
        harness.Commands.PendingUniFiOs = new UniFiConsoleFirmwareRelease { Version = "4.3.6" };
        var plan = await harness.SeedRunningPlanAsync(UniFiOsPlan(), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunDeviceToLitmusAsync(harness, ApMac);

        // Console dark through the cycle.
        harness.Commands.ConsoleInfo = null;
        await harness.TickAsync(TimeSpan.FromMinutes(5));
        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.Running);

        harness.Commands.ConsoleInfo = new UniFiConsoleSystemInfo
        {
            Hardware = new UniFiConsoleHardware { FirmwareVersion = "4.3.6" },
        };
        harness.Commands.PendingUniFiOs = null;
        await harness.TickAsync(TimeSpan.FromMinutes(5));

        var stored = await harness.PlanAsync(plan.Id);
        stored!.Status.Should().Be(FirmwareRolloutStatus.SoakWait);
        Stored(stored).UniFiOsUpdate.Outcome.Should().Be("updated");
        harness.Bus.Published.Single(e => e.EventType == RolloutAlerts.Completed)
            .Message.Should().Contain("UniFi OS 4.3.6");
    }

    [Fact]
    public async Task AConsoleStillOfferingTheSameBuild_DidNotActuallyUpdate()
    {
        using var harness = new RolloutHarness();
        harness.Commands.PendingUniFiOs = new UniFiConsoleFirmwareRelease { Version = "4.3.6" };
        var plan = await harness.SeedRunningPlanAsync(UniFiOsPlan(), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunDeviceToLitmusAsync(harness, ApMac);

        // It came back, and the same build is still on offer: acceptance was not success.
        await harness.TickAsync(TimeSpan.FromMinutes(5));

        var stored = await harness.PlanAsync(plan.Id);
        Stored(stored!).UniFiOsUpdate.Outcome.Should().Be("unchanged");
        harness.Bus.Published.Single(e => e.EventType == RolloutAlerts.Completed)
            .Message.Should().Contain("still offering it");
    }

    [Fact]
    public async Task AnInstalledOsVersionMatchingTheTarget_IsSuccess_EvenIfABuildIsStillOffered()
    {
        using var harness = new RolloutHarness();
        harness.Commands.PendingUniFiOs = new UniFiConsoleFirmwareRelease { Version = "v4.3.6+abc123" };
        var plan = await harness.SeedRunningPlanAsync(UniFiOsPlan(), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunDeviceToLitmusAsync(harness, ApMac);

        // A newer build published mid-cycle keeps the offer list non-empty; the installed
        // version is the authority.
        harness.Commands.ConsoleInfo = new UniFiConsoleSystemInfo
        {
            Hardware = new UniFiConsoleHardware { FirmwareVersion = "4.3.6" },
        };
        harness.Commands.PendingUniFiOs = new UniFiConsoleFirmwareRelease { Version = "v4.3.7+def456" };
        await harness.TickAsync(TimeSpan.FromMinutes(5));

        Stored((await harness.PlanAsync(plan.Id))!).UniFiOsUpdate.Outcome.Should().Be("updated");
    }

    [Fact]
    public async Task AnInstalledOsVersionStillOnTheOldBuild_IsUnchanged_EvenIfTheOfferCleared()
    {
        using var harness = new RolloutHarness();
        harness.Commands.PendingUniFiOs = new UniFiConsoleFirmwareRelease { Version = "v4.3.6+abc123" };
        var plan = await harness.SeedRunningPlanAsync(UniFiOsPlan(), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunDeviceToLitmusAsync(harness, ApMac);

        harness.Commands.ConsoleInfo = new UniFiConsoleSystemInfo
        {
            Hardware = new UniFiConsoleHardware { FirmwareVersion = "4.2.12" },
        };
        harness.Commands.PendingUniFiOs = null;
        await harness.TickAsync(TimeSpan.FromMinutes(5));

        Stored((await harness.PlanAsync(plan.Id))!).UniFiOsUpdate.Outcome.Should().Be("unchanged");
    }

    [Fact]
    public async Task ADownloadingConsole_IsNotJudged_UntilTheUpdateStateGoesIdle()
    {
        using var harness = new RolloutHarness();
        harness.Commands.PendingUniFiOs = new UniFiConsoleFirmwareRelease { Version = "4.3.6" };
        var plan = await harness.SeedRunningPlanAsync(UniFiOsPlan(), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunDeviceToLitmusAsync(harness, ApMac);

        // Download and install run before the reboot: the console answers, the build is still
        // offered, and the old version is still installed. That must not read as "unchanged".
        harness.Commands.ConsoleInfo = new UniFiConsoleSystemInfo
        {
            Hardware = new UniFiConsoleHardware { FirmwareVersion = "4.2.12" },
            Firmware = new UniFiConsoleFirmware
            {
                Update = new UniFiConsoleFirmwareUpdate { State = "DOWNLOADING" },
            },
        };
        await harness.TickAsync(TimeSpan.FromMinutes(10));
        Stored((await harness.PlanAsync(plan.Id))!).UniFiOsUpdate.Settled.Should().BeFalse();

        harness.Commands.ConsoleInfo = new UniFiConsoleSystemInfo
        {
            Hardware = new UniFiConsoleHardware { FirmwareVersion = "4.3.6" },
        };
        await harness.TickAsync(TimeSpan.FromMinutes(5));
        Stored((await harness.PlanAsync(plan.Id))!).UniFiOsUpdate.Outcome.Should().Be("updated");
    }

    [Fact]
    public async Task AConsoleThatNeverComesBack_IsACriticalAgainstTheGateway()
    {
        using var harness = new RolloutHarness();
        harness.Commands.PendingUniFiOs = new UniFiConsoleFirmwareRelease { Version = "4.3.6" };
        var document = UniFiOsPlan();
        var plan = await harness.SeedRunningPlanAsync(
            document,
            Step(GatewayMac, name: "Gateway", model: "UDMA6A8", deviceType: "ugw"));
        harness.Observer.Set(GatewayMac, Online, FromVersion, upgradeTo: ToVersion, model: "UDMA6A8", name: "Gateway");

        await harness.TickAsync();
        await RunDeviceToLitmusAsync(harness, GatewayMac);

        harness.Commands.ConsoleInfo = null;
        await harness.TickAsync(FirmwareRolloutOrchestrator.UniFiOsUpdateBudget + TimeSpan.FromMinutes(1));

        var alert = harness.Bus.Published.Single(e => e.EventType == RolloutAlerts.DeviceStuckOffline);
        alert.Severity.Should().Be(AlertSeverity.Critical);
        alert.DeviceId.Should().Be(GatewayMac);
        Stored((await harness.PlanAsync(plan.Id))!).UniFiOsUpdate.Outcome.Should().Be("stuck");
        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.SoakWait);
    }

    [Fact]
    public async Task AStandaloneConsoleIsNeverCommandedEvenIfThePlanAsksForIt()
    {
        using var harness = new RolloutHarness();
        harness.Commands.PendingUniFiOs = new UniFiConsoleFirmwareRelease { Version = "4.3.6" };
        harness.Commands.ConsoleInfo = new UniFiConsoleSystemInfo
        {
            Firmware = new UniFiConsoleFirmware
            {
                Latest = new UniFiConsoleFirmwareRelease { Product = UniFiConsoleSystemInfo.StandaloneConsoleProduct },
            },
        };
        var plan = await harness.SeedRunningPlanAsync(UniFiOsPlan(), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunDeviceToLitmusAsync(harness, ApMac);

        harness.Commands.UniFiOsUpdateCalls.Should().Be(0);
        Stored((await harness.PlanAsync(plan.Id))!).UniFiOsUpdate.Outcome.Should().Be("refused");
        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.SoakWait);
    }

    [Fact]
    public async Task AConsoleWithNothingPending_FinishesWithoutCommandingAnything()
    {
        using var harness = new RolloutHarness();
        harness.Commands.PendingUniFiOs = null;
        var plan = await harness.SeedRunningPlanAsync(UniFiOsPlan(), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunDeviceToLitmusAsync(harness, ApMac);

        harness.Commands.UniFiOsUpdateCalls.Should().Be(0);
        Stored((await harness.PlanAsync(plan.Id))!).UniFiOsUpdate.Outcome.Should().Be("nothing-to-update");
        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.SoakWait);
    }

    [Fact]
    public async Task ARestartMidConsoleUpdate_DoesNotInstallItASecondTime()
    {
        using var harness = new RolloutHarness();
        harness.Commands.PendingUniFiOs = new UniFiConsoleFirmwareRelease { Version = "4.3.6" };
        var document = UniFiOsPlan();
        document.UniFiOsUpdate.Triggered = true;
        document.UniFiOsUpdate.TriggeredAt = RolloutHarness.Start;
        document.UniFiOsUpdate.TargetVersion = "4.3.6";
        var plan = await harness.SeedRunningPlanAsync(
            document, Step(ApMac, state: FirmwareRolloutStepState.LitmusPassed));
        harness.Commands.ConsoleInfo = null;

        await harness.TickAsync(TimeSpan.FromMinutes(1));

        harness.Commands.UniFiOsUpdateCalls.Should().Be(0);
        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.Running);
    }

    // --- UniFi OS back, UniFi Network not routed ---------------------------------------------------

    /// <summary>
    /// Runs the plan to the point UniFi OS is back on its new build while the Network API is still
    /// dark: devices are through, the console went down and answers again on 4.3.6.
    /// </summary>
    private static async Task<FirmwareRolloutPlan> ConsoleBackWithNetworkDarkAsync(RolloutHarness harness)
    {
        harness.Commands.PendingUniFiOs = new UniFiConsoleFirmwareRelease { Version = "4.3.6" };
        var plan = await harness.SeedRunningPlanAsync(UniFiOsPlan(), Step(ApMac));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);

        await harness.TickAsync();
        await RunDeviceToLitmusAsync(harness, ApMac);

        harness.Commands.ConsoleInfo = null;
        harness.Observer.ConsoleDark = true;
        await harness.TickAsync(TimeSpan.FromMinutes(3));

        harness.Commands.ConsoleInfo = new UniFiConsoleSystemInfo
        {
            Hardware = new UniFiConsoleHardware { FirmwareVersion = "4.3.6" },
        };
        harness.Commands.PendingUniFiOs = null;
        return plan;
    }

    private static async Task TickMinutesAsync(RolloutHarness harness, int minutes)
    {
        for (var i = 0; i < minutes; i++)
            await harness.TickAsync(TimeSpan.FromMinutes(1));
    }

    private static int CallCount(RolloutHarness harness, string call) => harness.Commands.Calls.Count(c => c == call);

    [Fact]
    public async Task UnroutedNetwork_IsRestartedOnceAfterTheHold_AndTheStepSettlesOnceItIsRouted()
    {
        using var harness = new RolloutHarness();
        var plan = await ConsoleBackWithNetworkDarkAsync(harness);
        harness.Commands.NetworkRoute = NetworkRouteState.Unrouted;

        // The first probe starts the hold; nothing is restarted inside it.
        await TickMinutesAsync(harness, 5);
        CallCount(harness, "ssh-restart-network").Should().Be(0);
        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.Running);

        await TickMinutesAsync(harness, 1);
        CallCount(harness, "ssh-restart-network").Should().Be(1);
        harness.AuditLog.Events.Should().Contain(e =>
            e.Action == NetworkOptimizer.Storage.Models.Identity.AuditActions.FirmwareRolloutNetworkRecovery
            && e.DetailsJson!.Contains("restart_network"));

        harness.Commands.NetworkRoute = NetworkRouteState.Routed;
        await TickMinutesAsync(harness, 1);

        var stored = (await harness.PlanAsync(plan.Id))!;
        stored.Status.Should().Be(FirmwareRolloutStatus.SoakWait);
        Stored(stored).UniFiOsUpdate.Outcome.Should().Be("updated");
        CallCount(harness, "ssh-reboot-console").Should().Be(0);
    }

    [Fact]
    public async Task NetworkStillUnroutedAfterTheRestart_RebootsOnce_ThenRaisesACritical()
    {
        using var harness = new RolloutHarness();
        var plan = await ConsoleBackWithNetworkDarkAsync(harness);
        harness.Commands.NetworkRoute = NetworkRouteState.Unrouted;

        await TickMinutesAsync(harness, 6);
        CallCount(harness, "ssh-restart-network").Should().Be(1);

        // The hold starts over after the restart.
        await TickMinutesAsync(harness, 5);
        CallCount(harness, "ssh-reboot-console").Should().Be(0);
        await TickMinutesAsync(harness, 1);
        CallCount(harness, "ssh-reboot-console").Should().Be(1);

        // Dark past the UniFi OS budget as measured from the original trigger: the reboot is the
        // rollout's own, so the clock runs from it and the console is not called stuck.
        harness.Commands.ConsoleInfo = null;
        await TickMinutesAsync(harness, 20);
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.DeviceStuckOffline);

        harness.Commands.ConsoleInfo = new UniFiConsoleSystemInfo
        {
            Hardware = new UniFiConsoleHardware { FirmwareVersion = "4.3.6" },
        };
        await TickMinutesAsync(harness, 6);

        var stored = (await harness.PlanAsync(plan.Id))!;
        stored.Status.Should().Be(FirmwareRolloutStatus.SoakWait);
        Stored(stored).UniFiOsUpdate.Outcome.Should().Be("updated");
        Stored(stored).UniFiOsUpdate.Error.Should().Contain("tried restarting UniFi Network, then rebooting the Console");
        var alert = harness.Bus.Published.Single(e => e.EventType == RolloutAlerts.DeviceStuckOffline);
        alert.Title.Should().StartWith("UniFi Network Unreachable After UniFi OS Update");
        alert.Message.Should().Be(
            "The Console is on UniFi OS 4.3.6, but UniFi Network is unreachable. Network Optimizer tried restarting UniFi Network, then rebooting the Console. UniFi Network is still unreachable.");
        CallCount(harness, "ssh-restart-network").Should().Be(1);
        CallCount(harness, "ssh-reboot-console").Should().Be(1);
    }

    [Fact]
    public async Task NetworkStillStarting_IsNeverRestarted_AndTheWaitIsBounded()
    {
        using var harness = new RolloutHarness();
        var plan = await ConsoleBackWithNetworkDarkAsync(harness);
        harness.Commands.NetworkRoute = NetworkRouteState.NotReady;

        await TickMinutesAsync(harness, 15);
        (await harness.PlanAsync(plan.Id))!.Status.Should().Be(FirmwareRolloutStatus.Running);

        await TickMinutesAsync(harness, 10);
        var stored = (await harness.PlanAsync(plan.Id))!;
        stored.Status.Should().Be(FirmwareRolloutStatus.SoakWait);
        Stored(stored).UniFiOsUpdate.Outcome.Should().Be("updated");
        CallCount(harness, "ssh-restart-network").Should().Be(0);
        CallCount(harness, "ssh-reboot-console").Should().Be(0);
        // No recovery ran, so this is the step's old behavior: no alert.
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.DeviceStuckOffline);
    }

    [Fact]
    public async Task NetworkThatNeverStartsAfterTheRestart_RaisesACriticalNamingOnlyTheRestart()
    {
        using var harness = new RolloutHarness();
        var plan = await ConsoleBackWithNetworkDarkAsync(harness);
        harness.Commands.NetworkRoute = NetworkRouteState.Unrouted;
        await TickMinutesAsync(harness, 6);
        CallCount(harness, "ssh-restart-network").Should().Be(1);

        harness.Commands.NetworkRoute = NetworkRouteState.NotReady;
        await TickMinutesAsync(harness, 19);
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.DeviceStuckOffline);

        await TickMinutesAsync(harness, 2);

        var stored = (await harness.PlanAsync(plan.Id))!;
        stored.Status.Should().Be(FirmwareRolloutStatus.SoakWait);
        harness.Bus.Published.Single(e => e.EventType == RolloutAlerts.DeviceStuckOffline).Message.Should().Be(
            "The Console is on UniFi OS 4.3.6, but UniFi Network is unreachable. Network Optimizer tried restarting UniFi Network. UniFi Network is still unreachable.");
        CallCount(harness, "ssh-reboot-console").Should().Be(0);
    }

    [Fact]
    public async Task AnUnroutedStretchBrokenByNetworkRestarting_StartsTheHoldOver()
    {
        using var harness = new RolloutHarness();
        await ConsoleBackWithNetworkDarkAsync(harness);

        harness.Commands.NetworkRoute = NetworkRouteState.Unrouted;
        await TickMinutesAsync(harness, 4);
        harness.Commands.NetworkRoute = NetworkRouteState.NotReady;
        await TickMinutesAsync(harness, 1);
        harness.Commands.NetworkRoute = NetworkRouteState.Unrouted;
        await TickMinutesAsync(harness, 5);

        CallCount(harness, "ssh-restart-network").Should().Be(0);
    }

    [Fact]
    public async Task AnUnreadableRoute_ActsOnNothing()
    {
        using var harness = new RolloutHarness();
        await ConsoleBackWithNetworkDarkAsync(harness);
        harness.Commands.NetworkRoute = null;

        await TickMinutesAsync(harness, 10);

        CallCount(harness, "ssh-network-route").Should().BeGreaterThan(0);
        CallCount(harness, "ssh-restart-network").Should().Be(0);
    }

    [Fact]
    public async Task DevicesAnswering_SettlesWithoutReadingTheRoute()
    {
        using var harness = new RolloutHarness();
        var plan = await ConsoleBackWithNetworkDarkAsync(harness);
        harness.Commands.NetworkRoute = NetworkRouteState.Unrouted;
        harness.Observer.ConsoleDark = false;

        await TickMinutesAsync(harness, 1);

        Stored((await harness.PlanAsync(plan.Id))!).UniFiOsUpdate.Outcome.Should().Be("updated");
        CallCount(harness, "ssh-network-route").Should().Be(0);
    }

    [Fact]
    public async Task WithoutGatewaySsh_TheStepSettlesAsBefore()
    {
        using var harness = new RolloutHarness();
        var plan = await ConsoleBackWithNetworkDarkAsync(harness);
        harness.Commands.GatewaySshConfigured = false;
        harness.Commands.NetworkRoute = NetworkRouteState.Unrouted;

        await TickMinutesAsync(harness, 1);

        Stored((await harness.PlanAsync(plan.Id))!).UniFiOsUpdate.Outcome.Should().Be("updated");
        CallCount(harness, "ssh-network-route").Should().Be(0);
    }

    /// <summary>Walks one commanded device all the way through to its litmus verdict.</summary>
    private static async Task RunDeviceToLitmusAsync(RolloutHarness harness, string mac)
    {
        var existing = harness.Observer.Devices[mac];
        var isGateway = existing.Model is "UDMA6A8" or "UCGF" or "UDR" or "UDMPRO";
        harness.Observer.Devices[mac] = existing with { State = (int)UniFiDeviceState.Disconnected };
        await harness.TickAsync(TimeSpan.FromSeconds(20));

        harness.Observer.Devices[mac] = existing with { State = Online, Firmware = ToVersion, UpgradeToFirmware = null };
        await harness.TickAsync(TimeSpan.FromMinutes(4));
        await harness.TickAsync(TimeSpan.FromSeconds(20));
        var cooldown = isGateway ? FirmwareRolloutOrchestrator.GatewayCoolDown : FirmwareRolloutOrchestrator.CoolDown;
        await harness.TickAsync(cooldown);
    }
}

/// <summary>
/// The console backup response's mapping onto a rollout result. The message is what the postpone
/// alert shows the operator, so a partial failure has to name the components that failed rather
/// than saying the backup failed and leaving them to guess.
/// </summary>
public class BackupResultMappingTests
{
    private static UniFiConsoleBackupComponent Component(bool success) => new() { Success = success };

    [Fact]
    public void ANullResponse_IsAFailure()
    {
        var result = FirmwareCommandClient.MapBackupResult(null);

        result.Outcome.Should().Be(FirmwareCommandOutcome.Failed);
        result.Message.Should().Contain("did not answer");
    }

    [Fact]
    public void ASuccessfulBackup_IsOk()
    {
        var result = FirmwareCommandClient.MapBackupResult(new UniFiConsoleBackupResult { Success = true });

        result.IsOk.Should().BeTrue();
    }

    [Fact]
    public void APartialFailure_NamesEveryComponentThatFailed()
    {
        var result = FirmwareCommandClient.MapBackupResult(new UniFiConsoleBackupResult
        {
            Success = false,
            Controllers = { ["network"] = Component(true), ["protect"] = Component(false) },
            Services = { ["users"] = Component(false) },
        });

        result.Outcome.Should().Be(FirmwareCommandOutcome.Failed);
        result.Message.Should().Contain("protect").And.Contain("users");
        result.Message.Should().NotContain("network");
    }

    [Fact]
    public void AFailureWithNoNamedComponents_StillSaysItFailed()
    {
        var result = FirmwareCommandClient.MapBackupResult(new UniFiConsoleBackupResult { Success = false });

        result.Outcome.Should().Be(FirmwareCommandOutcome.Failed);
        result.Message.Should().Contain("unsuccessful");
    }

}
