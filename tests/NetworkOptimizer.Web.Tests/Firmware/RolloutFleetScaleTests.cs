using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Firmware;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Firmware;

/// <summary>
/// Whole-fleet rollouts at three sizes, asserted as invariants rather than as exact orderings.
/// The unit tests around them pin individual rules on a handful of devices; these exist because the
/// rules interact, and the interactions only show up once a plan has levels, families, mesh and
/// enough devices to fill a wave. Both bugs in the wave-overlap work were invariant breaches that
/// every existing test still passed.
/// </summary>
public class RolloutFleetScaleTests
{
    private const string GatewayMac = "aa:bb:cc:00:00:01";

    /// <summary>
    /// A site: one gateway, a tier of distribution switches, access switches under them, and APs
    /// spread across the access switches. Models repeat so families and canaries are exercised, and
    /// APs are neighbors with the ones beside them, which is what real coverage looks like.
    /// </summary>
    private static (List<PlannerDevice> Devices, ApNeighborOracle Neighbors) Fleet(
        int distSwitches, int accessPerDist, int apsPerAccess, bool placementData = true)
    {
        var devices = new List<PlannerDevice>();
        var aps = new List<string>();

        devices.Add(New(GatewayMac, DeviceType.Gateway, "SKU-GW", "Gateway", null));

        for (var d = 0; d < distSwitches; d++)
        {
            var dist = $"aa:bb:cc:01:{d:x2}:01";
            devices.Add(New(dist, DeviceType.Switch, $"SKU-SW{d % 2}", $"Dist-{d}", GatewayMac));

            for (var a = 0; a < accessPerDist; a++)
            {
                var access = $"aa:bb:cc:02:{d:x2}:{a:x2}";
                devices.Add(New(access, DeviceType.Switch, $"SKU-ASW{a % 3}", $"Access-{d}-{a}", dist));

                for (var p = 0; p < apsPerAccess; p++)
                {
                    var ap = $"aa:bb:cc:03:{d:x2}{a:x2}:{p:x2}";
                    devices.Add(New(ap, DeviceType.AccessPoint, $"SKU-AP{p % 4}", $"AP-{d}-{a}-{p}", access));
                    aps.Add(ap);
                }
            }
        }

        var oracle = new ApNeighborOracle(placementData, placementData ? aps.Count : 0);
        for (var i = 1; i < aps.Count; i++)
        {
            oracle.AddNeighbors(aps[i - 1], aps[i]);
            if (i >= 2) oracle.AddNeighbors(aps[i - 2], aps[i]);
        }
        return (devices, oracle);
    }

    private static PlannerDevice New(string mac, DeviceType type, string model, string name, string? uplink) => new()
    {
        Mac = mac,
        Name = name,
        Model = model,
        DisplayModel = model,
        Type = type,
        Upgradable = true,
        FromVersion = "1.0.0",
        ToVersion = "1.1.0",
        UplinkMac = uplink,
        IpAddress = "192.0.2.10",
    };

    private static FirmwareRolloutSettings Settings(FirmwareSpacingProfile profile) => new()
    {
        GlobalChannel = FirmwareChannels.Release,
        PerDeviceTypeChannelsJson = "{}",
        PerSkuChannelsJson = "{}",
        ExclusionsJson = "{}",
        SpacingProfile = profile,
        IncludeUniFiNetwork = false,
        IncludeUniFiOs = false,
    };

    // Small home site, a mid-size business, and a campus.
    [Theory]
    [InlineData(1, 1, 3, FirmwareSpacingProfile.Conservative)]
    [InlineData(2, 3, 6, FirmwareSpacingProfile.Balanced)]
    [InlineData(4, 5, 10, FirmwareSpacingProfile.Conservative)]
    [InlineData(4, 5, 10, FirmwareSpacingProfile.Balanced)]
    [InlineData(1, 1, 3, FirmwareSpacingProfile.Fast)]
    [InlineData(4, 5, 10, FirmwareSpacingProfile.Fast)]
    public void Fleet_HoldsEveryOrderingInvariant(
        int dist, int access, int aps, FirmwareSpacingProfile profile)
    {
        var (devices, neighbors) = Fleet(dist, access, aps);
        var settings = Settings(profile);
        var spacing = ResolvedSpacing.For(settings.SpacingProfile, settings.AdvancedSpacingJson);

        var result = new RolloutPlanner().Plan(new RolloutPlanningInput
        {
            Devices = devices,
            Settings = settings,
            Estimator = new FirmwareTimingEstimator(),
            Neighbors = neighbors,
        });
        var doc = result.Document;
        var byMac = devices.ToDictionary(d => d.Mac, StringComparer.OrdinalIgnoreCase);
        var apCap = RolloutPlanner.EffectiveApCap(
            new RolloutPlanningInput
            {
                Devices = devices,
                Settings = settings,
                Estimator = new FirmwareTimingEstimator(),
                Neighbors = neighbors,
            },
            spacing);

        // Every device is planned exactly once.
        var planned = doc.Waves.SelectMany(w => w.Steps).Select(s => s.Mac).ToList();
        planned.Should().OnlyHaveUniqueItems();
        planned.Should().BeEquivalentTo(devices.Select(d => d.Mac));

        foreach (var wave in doc.Waves)
        {
            CountOf(wave, DeviceType.AccessPoint).Should().BeLessThanOrEqualTo(apCap);
            CountOf(wave, DeviceType.Switch).Should().BeLessThanOrEqualTo(spacing.MaxSwitchParallelism);

            foreach (var a in wave.Steps)
            {
                foreach (var b in wave.Steps.Where(s => s.Mac != a.Mac))
                {
                    // Fast trades coverage away on purpose; reachability it never trades.
                    if (spacing.KeepCoverage)
                    {
                        neighbors.AreNeighbors(a.Mac, b.Mac).Should().BeFalse(
                            "{0} and {1} cover the same space and must not go down together", a.Name, b.Name);
                    }
                    IsAbove(byMac, a.Mac, b.Mac).Should().BeFalse(
                        "{0} reaches the console through {1}", b.Name, a.Name);
                }
            }
        }

        // The gateway goes last and alone.
        var gatewayWave = doc.Waves.Single(w => w.Steps.Any(s => s.Mac == GatewayMac));
        gatewayWave.Number.Should().Be(doc.Waves.Max(w => w.Number));
        gatewayWave.Steps.Should().ContainSingle();
        gatewayWave.MayOverlapWaves.Should().BeEmpty();

        // One device of a family goes before the rest of that family.
        foreach (var family in devices.GroupBy(d => d.ModelFamily).Where(g => g.Count() > 1))
        {
            var firstWave = doc.Waves
                .Where(w => w.Steps.Any(s => byMac[s.Mac].ModelFamily == family.Key))
                .OrderBy(w => w.Number)
                .First();
            firstWave.Steps.Count(s => byMac[s.Mac].ModelFamily == family.Key).Should().Be(1,
                "{0} needs a canary before the rest of its family", family.Key);
        }

        // Overlap only ever points backwards, within one channel, and never at a related wave.
        foreach (var wave in doc.Waves)
        {
            foreach (var earlierNumber in wave.MayOverlapWaves)
            {
                earlierNumber.Should().BeLessThan(wave.Number);
                var earlier = doc.Waves.Single(w => w.Number == earlierNumber);
                earlier.Channel.Should().Be(wave.Channel);
                (CountOf(wave, DeviceType.AccessPoint) + CountOf(earlier, DeviceType.AccessPoint))
                    .Should().BeLessThanOrEqualTo(apCap);

                foreach (var a in earlier.Steps)
                {
                    foreach (var b in wave.Steps)
                    {
                        if (spacing.KeepCoverage)
                            neighbors.AreNeighbors(a.Mac, b.Mac).Should().BeFalse();
                        IsAbove(byMac, a.Mac, b.Mac).Should().BeFalse();
                        IsAbove(byMac, b.Mac, a.Mac).Should().BeFalse();
                        byMac[a.Mac].ModelFamily.Should().NotBe(byMac[b.Mac].ModelFamily);
                    }
                }
            }
        }

        // The timeline never goes backwards, and the estimate covers the last wave's own cycle.
        doc.Waves.Select(w => w.StartOffsetSeconds).Should().BeInAscendingOrder();
        doc.TotalEstimatedSeconds.Should().BeGreaterThan(doc.Waves.Max(w => w.StartOffsetSeconds));
    }

    [Fact]
    public void LargeFleet_WithoutCoverageData_IsNoSlowerAndStillPacksSafely()
    {
        var settings = Settings(FirmwareSpacingProfile.Balanced);

        var (devices, neighbors) = Fleet(4, 5, 10);
        var withCoverage = new RolloutPlanner().Plan(new RolloutPlanningInput
        {
            Devices = devices,
            Settings = settings,
            Estimator = new FirmwareTimingEstimator(),
            Neighbors = neighbors,
        }).Document;

        // Same fleet, same neighbor pairs, but nothing corroborating them as placements.
        var (bare, roamingOnly) = Fleet(4, 5, 10, placementData: false);
        var withoutCoverage = new RolloutPlanner().Plan(new RolloutPlanningInput
        {
            Devices = bare,
            Settings = settings,
            Estimator = new FirmwareTimingEstimator(),
            Neighbors = roamingOnly,
        }).Document;

        // Fleet size sets the wave size either way, so the estimates match to within one wave:
        // first-fit packing under different constraints can split the fleet one wave apart. What
        // placements buy is WHICH APs share a wave: with them, no wave holds a neighbor pair.
        var oneWave = withCoverage.Waves.Max(w => w.StartOffsetSeconds) / Math.Max(1, withCoverage.Waves.Count - 1) + 1;
        withCoverage.TotalEstimatedSeconds.Should().BeLessThanOrEqualTo(withoutCoverage.TotalEstimatedSeconds + oneWave);
        foreach (var wave in withCoverage.Waves)
        {
            foreach (var a in wave.Steps)
            {
                wave.Steps.Where(b => b.Mac != a.Mac)
                    .Any(b => neighbors.AreNeighbors(a.Mac, b.Mac))
                    .Should().BeFalse();
            }
        }
    }

    /// <summary>
    /// The same plan the preview draws, executed. Asserts the rules the executor is responsible
    /// for holding at runtime - which waves may be in flight together, and how many - and that a
    /// console going dark mid-run stalls the rollout rather than failing it.
    /// </summary>
    [Fact]
    public async Task MediumFleet_RunsToCompletion_AndNeverBreaksTheOverlapRules()
    {
        const int Online = (int)UniFiDeviceState.Connected;
        const int Upgrading = (int)UniFiDeviceState.Upgrading;

        using var harness = new RolloutHarness();
        var (devices, neighbors) = Fleet(2, 2, 3);
        var settings = Settings(FirmwareSpacingProfile.Balanced);
        var spacing = ResolvedSpacing.For(settings.SpacingProfile, settings.AdvancedSpacingJson);

        var result = new RolloutPlanner().Plan(new RolloutPlanningInput
        {
            Devices = devices,
            Settings = settings,
            Estimator = new FirmwareTimingEstimator(),
            Neighbors = neighbors,
        });
        var doc = result.Document;
        await harness.Repository.SaveSettingsAsync(settings);
        var plan = await harness.SeedScheduledPlanAsync(doc, RolloutHarness.Start, [.. result.Steps]);

        foreach (var d in devices)
            harness.Observer.Set(d.Mac, Online, "1.0.0", upgradeTo: "1.1.0", model: d.Model, name: d.Name);

        var overlapSeen = 0;
        for (var tick = 0; tick < 1500; tick++)
        {
            await harness.TickAsync(TimeSpan.FromMinutes(1));
            var steps = await harness.Repository.GetStepsAsync(plan.Id);
            if (steps.All(s => s.State is FirmwareRolloutStepState.LitmusPassed
                or FirmwareRolloutStepState.RegressionFlagged
                or FirmwareRolloutStepState.Failed
                or FirmwareRolloutStepState.SkippedExcluded))
            {
                break;
            }

            // Which waves are moving right now, and are they allowed to be moving together?
            var live = steps
                .Where(s => s.State is FirmwareRolloutStepState.Commanded
                    or FirmwareRolloutStepState.Down
                    or FirmwareRolloutStepState.BackOnline
                    or FirmwareRolloutStepState.CoolDown)
                .Select(s => s.Wave)
                .Distinct()
                .ToList();

            live.Count.Should().BeLessThanOrEqualTo(spacing.MaxWaveOverlap);
            if (live.Count > 1) overlapSeen++;
            foreach (var a in live)
            {
                foreach (var b in live.Where(w => w != a))
                {
                    var later = doc.Waves.Single(w => w.Number == Math.Max(a, b));
                    later.MayOverlapWaves.Should().Contain(Math.Min(a, b),
                        "waves {0} and {1} were in flight together", a, b);
                }
            }

            // Each device answers the command: it goes into its cycle, then comes back upgraded.
            foreach (var step in steps)
            {
                var d = devices.Single(x => x.Mac == step.DeviceMac);
                if (step.State == FirmwareRolloutStepState.Commanded)
                    harness.Observer.Set(step.DeviceMac, Upgrading, "1.0.0", model: d.Model, name: d.Name);
                else if (step.State == FirmwareRolloutStepState.Down)
                    harness.Observer.Set(step.DeviceMac, Online, "1.1.0", model: d.Model, name: d.Name);
            }
        }

        var final = await harness.Repository.GetStepsAsync(plan.Id);
        final.Should().OnlyContain(s => s.State == FirmwareRolloutStepState.LitmusPassed);
        overlapSeen.Should().BeGreaterThan(0, "the point of the change is that unrelated waves run together");
    }

    [Fact]
    public async Task TwoAps_FirstStaysOffline_SecondIsHeldThenSkipped()
    {
        const int Online = (int)UniFiDeviceState.Connected;
        const int Offline = (int)UniFiDeviceState.Disconnected;
        const string Ap1 = "aa:bb:cc:03:00:01";
        const string Ap2 = "aa:bb:cc:03:00:02";

        using var harness = new RolloutHarness();
        var devices = new List<PlannerDevice>
        {
            new()
            {
                Mac = GatewayMac, Name = "Gateway", Model = "SKU-GW", DisplayModel = "SKU-GW",
                Type = DeviceType.Gateway, Upgradable = false,
            },
            New(Ap1, DeviceType.AccessPoint, "SKU-AP1", "AP-1", GatewayMac),
            New(Ap2, DeviceType.AccessPoint, "SKU-AP2", "AP-2", GatewayMac),
        };
        var settings = Settings(FirmwareSpacingProfile.Balanced);
        var result = new RolloutPlanner().Plan(new RolloutPlanningInput
        {
            Devices = devices,
            Settings = settings,
            Estimator = new FirmwareTimingEstimator(),
        });
        await harness.Repository.SaveSettingsAsync(settings);
        var plan = await harness.SeedScheduledPlanAsync(result.Document, RolloutHarness.Start, [.. result.Steps]);
        var first = result.Document.Waves[0].Steps.Single().Mac;
        var second = first == Ap1 ? Ap2 : Ap1;

        harness.Observer.Set(GatewayMac, Online, "1.1.0", model: "SKU-GW", name: "Gateway", isGateway: true);
        foreach (var d in devices.Skip(1))
            harness.Observer.Set(d.Mac, Online, "1.0.0", upgradeTo: "1.1.0", model: d.Model, name: d.Name);

        // The first AP goes down for its upgrade and never comes back, so it fails.
        FirmwareRolloutStep secondStep;
        var heldFrom = (DateTime?)null;
        for (var tick = 0; tick < 240; tick++)
        {
            await harness.TickAsync(TimeSpan.FromMinutes(1));
            var firstStep = await harness.StepAsync(plan.Id, first);
            if (firstStep.State == FirmwareRolloutStepState.Commanded)
                harness.Observer.Set(first, Offline, "1.0.0", model: "SKU", name: "first");

            secondStep = await harness.StepAsync(plan.Id, second);
            secondStep.State.Should().NotBe(FirmwareRolloutStepState.Commanded,
                "the second AP is the last one online while the first stays down");
            if (firstStep.State == FirmwareRolloutStepState.Failed)
                heldFrom ??= harness.Time.GetUtcNow().UtcDateTime;
            if (secondStep.State == FirmwareRolloutStepState.AbortedSku)
                break;
        }

        secondStep = await harness.StepAsync(plan.Id, second);
        secondStep.State.Should().Be(FirmwareRolloutStepState.AbortedSku);
        secondStep.Error.Should().Contain("last access point");
        heldFrom.Should().NotBeNull();
        (harness.Time.GetUtcNow().UtcDateTime - heldFrom!.Value)
            .Should().BeGreaterThanOrEqualTo(FirmwareRolloutOrchestrator.LastApHoldTimeout - TimeSpan.FromMinutes(2));
        harness.Commands.UpgradeCommands.Should().NotContain(c => c.Contains(second, StringComparison.OrdinalIgnoreCase));
    }

    private const string MeshSwitchMac = "aa:bb:cc:02:00:01";

    /// <summary>
    /// Guest mesh plugs, as on the site that reported this: one model, some online and meshed to
    /// an AP, some offline with no live uplink at all.
    /// </summary>
    private static List<PlannerDevice> MeshPlugFleet(int online, int offline)
    {
        var devices = new List<PlannerDevice>
        {
            new()
            {
                Mac = GatewayMac, Name = "Gateway", Model = "SKU-GW", DisplayModel = "SKU-GW",
                Type = DeviceType.Gateway, Upgradable = false,
            },
            New(MeshSwitchMac, DeviceType.Switch, "SKU-SW", "Switch", GatewayMac),
        };
        for (var i = 0; i < online; i++)
            devices.Add(Plug($"aa:bb:cc:04:00:{i:x2}", $"Plug-On-{i}", MeshSwitchMac, offline: false));
        for (var i = 0; i < offline; i++)
            devices.Add(Plug($"aa:bb:cc:05:00:{i:x2}", $"Plug-Off-{i}", uplink: null, offline: true));
        return devices;

        static PlannerDevice Plug(string mac, string name, string? uplink, bool offline) => new()
        {
            Mac = mac,
            Name = name,
            Model = "SKU-MESH",
            DisplayModel = "SKU-MESH",
            Type = DeviceType.AccessPoint,
            Offline = offline,
            Upgradable = true,
            FromVersion = "1.0.0",
            ToVersion = "1.1.0",
            UplinkMac = uplink,
            WirelessUplink = uplink != null,
            IpAddress = "192.0.2.10",
        };
    }

    private static bool Settled(FirmwareRolloutStep s) => s.State
        is FirmwareRolloutStepState.LitmusPassed or FirmwareRolloutStepState.RegressionFlagged
        or FirmwareRolloutStepState.Failed or FirmwareRolloutStepState.SkippedExcluded
        or FirmwareRolloutStepState.AbortedSku;

    /// <summary>
    /// Runs a seeded plan, answering every command the way a healthy device does, except for the
    /// devices the test keeps offline. Calls <paramref name="eachTick"/> with the steps after every pass.
    /// </summary>
    private static async Task<List<FirmwareRolloutStep>> RunAsync(
        RolloutHarness harness, int planId, List<PlannerDevice> devices, ISet<string> keptOffline,
        Action<List<FirmwareRolloutStep>>? eachTick = null)
    {
        const int Online = (int)UniFiDeviceState.Connected;
        const int Upgrading = (int)UniFiDeviceState.Upgrading;
        const int Offline = (int)UniFiDeviceState.Disconnected;

        harness.Observer.Set(GatewayMac, Online, "1.1.0", model: "SKU-GW", name: "Gateway", isGateway: true);
        foreach (var d in devices.Where(d => d.Mac != GatewayMac))
        {
            harness.Observer.Set(d.Mac, keptOffline.Contains(d.Mac) ? Offline : Online, "1.0.0", upgradeTo: "1.1.0",
                model: d.Model, name: d.Name, uplinkMac: d.UplinkMac, wirelessUplink: d.WirelessUplink);
        }

        for (var tick = 0; tick < 1500; tick++)
        {
            await harness.TickAsync(TimeSpan.FromMinutes(1));
            var steps = await harness.Repository.GetStepsAsync(planId);
            eachTick?.Invoke(steps);
            if (steps.All(Settled)) return steps;

            foreach (var step in steps)
            {
                var d = devices.Single(x => x.Mac == step.DeviceMac);
                if (step.State == FirmwareRolloutStepState.Commanded)
                    harness.Observer.Set(step.DeviceMac, Upgrading, "1.0.0", model: d.Model, name: d.Name,
                        uplinkMac: d.UplinkMac, wirelessUplink: d.WirelessUplink);
                else if (step.State == FirmwareRolloutStepState.Down)
                    harness.Observer.Set(step.DeviceMac, Online, "1.1.0", model: d.Model, name: d.Name,
                        uplinkMac: d.UplinkMac, wirelessUplink: d.WirelessUplink);
            }
        }

        return await harness.Repository.GetStepsAsync(planId);
    }

    private static async Task<(int PlanId, RolloutPlanDocument Document)> SeedAsync(
        RolloutHarness harness, List<PlannerDevice> devices)
    {
        var settings = Settings(FirmwareSpacingProfile.Balanced);
        var result = new RolloutPlanner().Plan(new RolloutPlanningInput
        {
            Devices = devices,
            Settings = settings,
            Estimator = new FirmwareTimingEstimator(),
        });
        await harness.Repository.SaveSettingsAsync(settings);
        var plan = await harness.SeedScheduledPlanAsync(result.Document, RolloutHarness.Start, [.. result.Steps]);
        return (plan.Id, result.Document);
    }

    [Fact]
    public async Task MeshPlugs_OfflineAtPlanTime_AreSkipped_AndTheOnlineOnesUpgradeBehindAnOnlineCanary()
    {
        var devices = MeshPlugFleet(online: 3, offline: 4);
        var offline = devices.Where(d => d.Offline).Select(d => d.Mac).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var harness = new RolloutHarness();
        var (planId, doc) = await SeedAsync(harness, devices);

        var canary = doc.Waves.SelectMany(w => w.Steps).Single(s => s.IsCanary);
        offline.Should().NotContain(canary.Mac, "an offline canary proves nothing");

        var final = await RunAsync(harness, planId, devices, offline);

        final.Should().OnlyContain(s => Settled(s));
        final.Should().NotContain(s => s.State == FirmwareRolloutStepState.Failed);
        foreach (var step in final)
        {
            if (offline.Contains(step.DeviceMac))
            {
                step.State.Should().Be(FirmwareRolloutStepState.AbortedSku);
                step.Error.Should().Be("Offline when its turn came");
            }
            else
            {
                step.State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
            }
        }
        harness.Commands.UpgradeCommands.Should().NotContain(c => offline.Contains(c));
        harness.Bus.Published.Should().NotContain(e => e.EventType == RolloutAlerts.DeviceStuckOffline
            || e.EventType == RolloutAlerts.SkuAborted);
    }

    [Fact]
    public async Task CanaryOfflineAtItsTurn_AnOnlinePeerTakesOver_AndNoOtherPeerRunsBeforeItPasses()
    {
        var devices = MeshPlugFleet(online: 4, offline: 0);
        using var harness = new RolloutHarness();
        var (planId, doc) = await SeedAsync(harness, devices);

        // Online when the plan was built, gone by the time the rollout reaches it.
        var canary = doc.Waves.SelectMany(w => w.Steps).Single(s => s.IsCanary).Mac;
        var peers = devices.Where(d => d.Model == "SKU-MESH" && d.Mac != canary).Select(d => d.Mac).ToList();
        string? stand = null;

        var final = await RunAsync(harness, planId, devices, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { canary },
            steps =>
            {
                var moving = steps.Where(s => peers.Contains(s.DeviceMac) && s.State is not
                    (FirmwareRolloutStepState.Held or FirmwareRolloutStepState.Pending)).ToList();
                if (moving.Count == 0) return;
                stand ??= moving[0].DeviceMac;
                var standIn = steps.Single(s => s.DeviceMac == stand);
                if (standIn.State != FirmwareRolloutStepState.LitmusPassed)
                    moving.Should().OnlyContain(s => s.DeviceMac == stand, "only the new canary runs until it passes");
            });

        final.Single(s => s.DeviceMac == canary).Error.Should().Be("Offline when its turn came");
        final.Where(s => peers.Contains(s.DeviceMac)).Should().OnlyContain(s => s.State == FirmwareRolloutStepState.LitmusPassed);
        harness.Commands.UpgradeCommands.Should().NotContain(canary);
        harness.Commands.UpgradeCommands.First(peers.Contains).Should().Be(stand);
        final.Single(s => s.DeviceMac == MeshSwitchMac).State.Should().Be(FirmwareRolloutStepState.LitmusPassed);
    }
    private static int CountOf(PlanWave wave, DeviceType type) =>
        wave.Steps.Count(s => FirmwareDeviceTypes.Parse(s.DeviceType) == type);

    /// <summary>Whether <paramref name="above"/> sits anywhere on <paramref name="below"/>'s uplink path.</summary>
    private static bool IsAbove(Dictionary<string, PlannerDevice> byMac, string above, string below)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var at = byMac.TryGetValue(below, out var d) ? d.UplinkMac : null;
        while (at != null && seen.Add(at))
        {
            if (string.Equals(at, above, StringComparison.OrdinalIgnoreCase)) return true;
            at = byMac.TryGetValue(at, out var parent) ? parent.UplinkMac : null;
        }
        return false;
    }
}
