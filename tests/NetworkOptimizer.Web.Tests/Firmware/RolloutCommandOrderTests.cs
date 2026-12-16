using System.Text.Json;
using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Firmware;
using Xunit;
using static NetworkOptimizer.Web.Tests.Firmware.RolloutFixtures;

namespace NetworkOptimizer.Web.Tests.Firmware;

/// <summary>
/// What the executor may command on a pass, and when a released device is judged: the AP and
/// switch caps after a canary promotion grows a wave, a device that is now below one still
/// rebooting, two devices of one wave where one now hangs off the other, a released device whose
/// uplink reboots after it, and a promotion that a restart cut short.
/// </summary>
public class RolloutCommandOrderTests
{
    private const int Online = (int)UniFiDeviceState.Connected;
    private const int Upgrading = (int)UniFiDeviceState.Upgrading;
    private const int Offline = (int)UniFiDeviceState.Disconnected;
    private const string SecondPeer = "aa:bb:cc:dd:ee:05";
    private const string OtherSwitch = "aa:bb:cc:dd:ee:06";

    private static bool IsMoving(FirmwareRolloutStep s) =>
        s.State is FirmwareRolloutStepState.Commanded or FirmwareRolloutStepState.Down;

    /// <summary>
    /// One-minute passes. Every device in <paramref name="driven"/> answers a command the way a
    /// healthy one does, after <paramref name="downMinutes"/> minutes down; every other device
    /// stays as the test set it.
    /// </summary>
    private static async Task DriveAsync(
        RolloutHarness harness, int planId, int minutes, ISet<string> driven,
        Action<List<FirmwareRolloutStep>>? eachPass = null, int downMinutes = 1)
    {
        var downSince = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < minutes; i++)
        {
            await harness.TickAsync(TimeSpan.FromMinutes(1));
            var steps = await harness.Repository.GetStepsAsync(planId);
            eachPass?.Invoke(steps);
            var now = harness.Time.GetUtcNow().UtcDateTime;
            foreach (var step in steps.Where(s => driven.Contains(s.DeviceMac)))
            {
                var seen = harness.Observer.Devices[step.DeviceMac];
                if (step.State == FirmwareRolloutStepState.Commanded)
                {
                    harness.Observer.Devices[step.DeviceMac] = seen with { State = Upgrading };
                    downSince.TryAdd(step.DeviceMac, now);
                }
                else if (step.State == FirmwareRolloutStepState.Down
                    && now - downSince.GetValueOrDefault(step.DeviceMac, now) >= TimeSpan.FromMinutes(downMinutes))
                {
                    harness.Observer.Devices[step.DeviceMac] = seen with { State = Online, Firmware = ToVersion, UpgradeToFirmware = null };
                }
            }
        }
    }

    private static PlanWaveStep Switch(string mac)
    {
        var step = PlanStep(mac, model: "USL24");
        step.DeviceType = "usw";
        step.Name = "Switch 1";
        return step;
    }

    private static PlanWaveStep ApUnder(string mac, string uplink, string model = "U6PRO", bool canary = false)
    {
        var step = PlanStep(mac, model: model, canary: canary);
        step.UplinkMac = uplink;
        return step;
    }

    // ---- F1: the caps after a promotion grows a wave ----

    private static async Task<FirmwareRolloutPlan> SeedPromotionUnderACapAsync(RolloutHarness harness)
    {
        var document = Document(
            Wave(1, PlanStep(ApMac, canary: true)),
            Wave(2, PlanStep(PeerMac, held: true)),
            Wave(3, PlanStep(SecondPeer, held: true)),
            Wave(4, Switch(SwitchMac)));
        document.MaxApsInFlight = 1;
        document.MaxSwitchesInFlight = 1;
        var plan = await harness.SeedRunningPlanAsync(document,
            Step(ApMac),
            Step(PeerMac, name: "AP 2", wave: 2, state: FirmwareRolloutStepState.Held),
            Step(SecondPeer, name: "AP 3", wave: 3, state: FirmwareRolloutStepState.Held),
            Step(SwitchMac, name: "Switch 1", model: "USL24", deviceType: "usw", wave: 4));
        harness.Observer.Set(ApMac, Offline, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Offline, FromVersion, upgradeTo: ToVersion, name: "AP 2");
        harness.Observer.Set(SecondPeer, Online, FromVersion, upgradeTo: ToVersion, name: "AP 3");
        harness.Observer.Set(SwitchMac, Online, FromVersion, upgradeTo: ToVersion, model: "USL24", name: "Switch 1");
        return plan;
    }

    [Fact]
    public async Task Promotion_IntoAWaveAtTheApCap_NeverStallsTheRollout()
    {
        using var harness = new RolloutHarness();
        var plan = await SeedPromotionUnderACapAsync(harness);

        await DriveAsync(harness, plan.Id, 45, new HashSet<string> { SecondPeer, SwitchMac });

        (await harness.StepAsync(plan.Id, SecondPeer)).State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
        (await harness.StepAsync(plan.Id, PeerMac)).Error.Should().Be("Offline when its turn came");
        (await harness.StepAsync(plan.Id, SwitchMac)).State.Should().Be(FirmwareRolloutStepState.LitmusPassed,
            "the waves after the grown one still run");
    }

    [Fact]
    public async Task Promotion_PeerBackOnline_RunsAfterTheNewCanary_AndNeverTwoApsAtOnce()
    {
        using var harness = new RolloutHarness();
        var plan = await SeedPromotionUnderACapAsync(harness);
        var mostApsMoving = 0;

        // The moved peer comes back while the new canary is still running.
        await DriveAsync(harness, plan.Id, 8, new HashSet<string> { SecondPeer, SwitchMac },
            steps => mostApsMoving = Math.Max(mostApsMoving, steps.Count(s => s.DeviceType == "uap" && IsMoving(s))));
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, name: "AP 2");
        await DriveAsync(harness, plan.Id, 40, new HashSet<string> { PeerMac, SecondPeer, SwitchMac },
            steps => mostApsMoving = Math.Max(mostApsMoving, steps.Count(s => s.DeviceType == "uap" && IsMoving(s))));

        mostApsMoving.Should().Be(1, "the site's AP cap is one");
        harness.Commands.UpgradeCommands.Should().ContainInOrder(SecondPeer, PeerMac);
        foreach (var mac in new[] { SecondPeer, PeerMac, SwitchMac })
            (await harness.StepAsync(plan.Id, mac)).State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
    }

    [Fact]
    public async Task OverlappingWaveThatDoesNotFitTheCap_StillWaitsForTheWaveInFlight()
    {
        using var harness = new RolloutHarness();
        var second = Wave(2, PlanStep(PeerMac, model: "U7PRO"));
        second.MayOverlapWaves = [1];
        var document = Document(Wave(1, PlanStep(ApMac)), second);
        document.MaxApsInFlight = 1;
        document.MaxSwitchesInFlight = 1;
        var plan = await harness.SeedRunningPlanAsync(document,
            Step(ApMac),
            Step(PeerMac, name: "AP 2", model: "U7PRO", wave: 2));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, model: "U7PRO", name: "AP 2");
        var mostApsMoving = 0;

        await DriveAsync(harness, plan.Id, 25, new HashSet<string> { ApMac, PeerMac },
            steps => mostApsMoving = Math.Max(mostApsMoving, steps.Count(IsMoving)));

        mostApsMoving.Should().Be(1);
        harness.Commands.UpgradeCommands.Should().Equal(ApMac, PeerMac);
    }

    // ---- F3: a device now below one still rebooting ----

    /// <summary>
    /// A switch in wave 1 and an AP planned with no uplink in wave 2, which may overlap it. The AP
    /// is seen under <paramref name="liveUplink"/> at its turn.
    /// </summary>
    private static async Task<FirmwareRolloutPlan> SeedApPlannedWithoutUplinkAsync(RolloutHarness harness, string liveUplink)
    {
        var second = Wave(2, PlanStep(PeerMac, model: "U7PRO"));
        second.MayOverlapWaves = [1];
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, Switch(SwitchMac)), second),
            Step(SwitchMac, name: "Switch 1", model: "USL24", deviceType: "usw"),
            Step(PeerMac, name: "AP 2", model: "U7PRO", wave: 2));
        harness.Observer.Set(SwitchMac, Online, FromVersion, upgradeTo: ToVersion, model: "USL24", name: "Switch 1");
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, model: "U7PRO", name: "AP 2", uplinkMac: liveUplink);
        return plan;
    }

    [Fact]
    public async Task DeviceNowBelowASwitchStillUpgrading_WaitsForIt()
    {
        using var harness = new RolloutHarness();
        var plan = await SeedApPlannedWithoutUplinkAsync(harness, liveUplink: SwitchMac);
        var commandedUnderMovingSwitch = false;

        await DriveAsync(harness, plan.Id, 25, new HashSet<string> { SwitchMac, PeerMac }, steps =>
        {
            var sw = steps.Single(s => s.DeviceMac == SwitchMac);
            var ap = steps.Single(s => s.DeviceMac == PeerMac);
            if (ap.State != FirmwareRolloutStepState.Pending && !(sw.State is FirmwareRolloutStepState.LitmusPassed))
                commandedUnderMovingSwitch = true;
        }, downMinutes: 3);

        commandedUnderMovingSwitch.Should().BeFalse("its live uplink was still upgrading or checking");
        (await harness.StepAsync(plan.Id, PeerMac)).State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
    }

    [Fact]
    public async Task DeviceUnderASwitchThatIsNotMoving_StillOverlapsTheWaveBefore()
    {
        using var harness = new RolloutHarness();
        var plan = await SeedApPlannedWithoutUplinkAsync(harness, liveUplink: OtherSwitch);
        harness.Observer.Set(OtherSwitch, Online, ToVersion, model: "USL24", name: "Switch 2");

        await DriveAsync(harness, plan.Id, 4, new HashSet<string> { SwitchMac }, downMinutes: 3);

        harness.Commands.UpgradeCommands.Should().Equal(SwitchMac, PeerMac);
        (await harness.StepAsync(plan.Id, SwitchMac)).State.Should().NotBe(FirmwareRolloutStepState.LitmusPassed,
            "the AP went while the switch was still upgrading");
    }

    // ---- F4: two devices of one wave, one now below the other ----

    [Fact]
    public async Task MeshApNowUnderAnotherInItsWave_GoesFirst_AndItsParentWaits()
    {
        using var harness = new RolloutHarness();
        var plan = await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac), PlanStep(PeerMac, model: "U7PRO"))),
            Step(ApMac),
            Step(PeerMac, name: "AP 2", model: "U7PRO"));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion);
        // Re-meshed onto AP 1 after the plan was made.
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, model: "U7PRO", name: "AP 2",
            uplinkMac: ApMac, wirelessUplink: true);
        var bothMoving = false;

        await DriveAsync(harness, plan.Id, 25, new HashSet<string> { ApMac, PeerMac },
            steps => bothMoving |= steps.All(IsMoving));

        harness.Commands.UpgradeCommands.Should().Equal(PeerMac, ApMac);
        bothMoving.Should().BeFalse();
        (await harness.StepAsync(plan.Id, ApMac)).State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
    }

    [Fact]
    public async Task UnrelatedApsInOneWave_AreCommandedTogether()
    {
        using var harness = new RolloutHarness();
        await harness.SeedRunningPlanAsync(
            Document(Wave(1, PlanStep(ApMac), PlanStep(PeerMac, model: "U7PRO"))),
            Step(ApMac),
            Step(PeerMac, name: "AP 2", model: "U7PRO"));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion, uplinkMac: SwitchMac);
        harness.Observer.Set(PeerMac, Online, FromVersion, upgradeTo: ToVersion, model: "U7PRO", name: "AP 2", uplinkMac: SwitchMac);
        harness.Observer.Set(SwitchMac, Online, ToVersion, model: "USL24", name: "Switch 1");

        await harness.TickAsync();

        harness.Commands.UpgradeCommands.Should().BeEquivalentTo([ApMac, PeerMac]);
    }

    // ---- F2: a released device whose uplink reboots after it ----

    /// <summary>An AP in wave 1 under the switch in wave 2, on a plan that releases 2 minutes after back.</summary>
    private static async Task<FirmwareRolloutPlan> SeedReleasedApAsync(RolloutHarness harness, string apUplink)
    {
        var document = Document(Wave(1, ApUnder(ApMac, apUplink)), Wave(2, Switch(SwitchMac)));
        document.ReleaseAfterBackSeconds = ResolvedSpacing.FastReleaseAfterBackSeconds;
        var plan = await harness.SeedRunningPlanAsync(document,
            Step(ApMac),
            Step(SwitchMac, name: "Switch 1", model: "USL24", deviceType: "usw", wave: 2));
        harness.Observer.Set(ApMac, Online, FromVersion, upgradeTo: ToVersion, uplinkMac: apUplink);
        harness.Observer.Set(SwitchMac, Online, FromVersion, upgradeTo: ToVersion, model: "USL24", name: "Switch 1");
        if (apUplink != SwitchMac)
            harness.Observer.Set(apUplink, Online, ToVersion, model: "USL24", name: "Switch 2");
        return plan;
    }

    [Fact]
    public async Task ReleasedDevice_IsJudgedOnlyAfterItsUplinkIsBack()
    {
        using var harness = new RolloutHarness();
        var plan = await SeedReleasedApAsync(harness, apUplink: SwitchMac);

        await DriveAsync(harness, plan.Id, 30, new HashSet<string> { ApMac, SwitchMac }, downMinutes: 6);

        var ap = await harness.StepAsync(plan.Id, ApMac);
        var sw = await harness.StepAsync(plan.Id, SwitchMac);
        sw.BackAt.Should().NotBeNull();
        ap.BackAt.Should().BeBefore(sw.CommandedAt!.Value, "the switch went after the AP was released");
        var windows = harness.Litmus.ShortLitmusWindows.Where(w => w.Mac == ApMac).ToList();
        windows.Should().NotBeEmpty();
        windows.Should().OnlyContain(w => w.From >= sw.BackAt!.Value + FirmwareRolloutOrchestrator.ShortLitmusSettle,
            "the switch's outage says nothing about the AP's build");
        ap.State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
    }

    [Fact]
    public async Task ReleasedDevice_UnrelatedDeviceMovingAfterIt_KeepsItsOwnWindow()
    {
        using var harness = new RolloutHarness();
        var plan = await SeedReleasedApAsync(harness, apUplink: OtherSwitch);

        await DriveAsync(harness, plan.Id, 20, new HashSet<string> { ApMac, SwitchMac }, downMinutes: 6);

        var ap = await harness.StepAsync(plan.Id, ApMac);
        harness.Litmus.ShortLitmusWindows.Where(w => w.Mac == ApMac).Should().OnlyContain(
            w => w.From == ap.BackAt!.Value + FirmwareRolloutOrchestrator.ShortLitmusSettle);
        ap.State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
    }

    // ---- F5: a promotion that a restart cut short ----

    [Fact]
    public async Task PromotionCutShortByARestart_IsFinishedOnTheNextPass()
    {
        // The plan was written with the promotion; the step rows were not.
        using var harness = new RolloutHarness();
        var promoted = PlanStep(SecondPeer, canary: true);
        var moved = PlanStep(PeerMac, held: true);
        var document = Document(
            Wave(1, PlanStep(ApMac, canary: true)),
            Wave(2),
            Wave(3, promoted, moved));
        var plan = await harness.SeedRunningPlanAsync(document,
            Step(ApMac, state: FirmwareRolloutStepState.AbortedSku),
            Step(PeerMac, name: "AP 2", wave: 2, state: FirmwareRolloutStepState.Held),
            Step(SecondPeer, name: "AP 3", wave: 3, state: FirmwareRolloutStepState.Held));
        harness.Observer.Set(ApMac, Offline, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Offline, FromVersion, upgradeTo: ToVersion, name: "AP 2");
        harness.Observer.Set(SecondPeer, Online, FromVersion, upgradeTo: ToVersion, name: "AP 3");

        await harness.TickAsync();

        (await harness.StepAsync(plan.Id, PeerMac)).Wave.Should().Be(3);
        (await harness.StepAsync(plan.Id, SecondPeer)).State.Should().Be(FirmwareRolloutStepState.Commanded);
    }

    [Fact]
    public async Task Promotion_WritesThePlanFirst_AndMovesTheMovedMeshChildsRepair()
    {
        using var harness = new RolloutHarness();
        var document = Document(
            Wave(1, PlanStep(ApMac, canary: true)),
            Wave(2, PlanStep(PeerMac, held: true)),
            Wave(3, PlanStep(SecondPeer, held: true)));
        document.MeshRepairs.Add(new PlanMeshRepair { ChildMac = PeerMac, ChildName = "AP 2", ParentMac = SwitchMac, AfterWave = 2 });
        var plan = await harness.SeedRunningPlanAsync(document,
            Step(ApMac),
            Step(PeerMac, name: "AP 2", wave: 2, state: FirmwareRolloutStepState.Held),
            Step(SecondPeer, name: "AP 3", wave: 3, state: FirmwareRolloutStepState.Held));
        harness.Observer.Set(ApMac, Offline, FromVersion, upgradeTo: ToVersion);
        harness.Observer.Set(PeerMac, Offline, FromVersion, upgradeTo: ToVersion, name: "AP 2");
        harness.Observer.Set(SecondPeer, Online, FromVersion, upgradeTo: ToVersion, name: "AP 3");

        await harness.TickAsync();
        await harness.TickAsync(FirmwareRolloutOrchestrator.OfflineAtTurnGrace + TimeSpan.FromMinutes(1));

        var saved = JsonSerializer.Deserialize<RolloutPlanDocument>((await harness.PlanAsync(plan.Id))!.PlanJson)!;
        saved.Waves.SelectMany(w => w.Steps).Single(s => s.Mac == SecondPeer).IsCanary.Should().BeTrue();
        saved.MeshRepairs.Single().AfterWave.Should().Be(3, "the child now runs in wave 3");
        (await harness.StepAsync(plan.Id, PeerMac)).Wave.Should().Be(3);
    }
}
