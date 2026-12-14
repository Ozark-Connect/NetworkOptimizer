using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.Firmware;
using Xunit;
using Xunit.Abstractions;

namespace NetworkOptimizer.Web.Tests.Firmware;

/// <summary>
/// A large campground-style site, planned and then run on the executor with simulated time: about
/// 120 devices, aggregation and access switches, wired APs, and outdoor mesh APs one and two hops
/// from a wired AP. Some mesh APs are offline when the plan is made, some are Isolated with no
/// uplink, and the mesh model's canary drops off after the plan is made. This is the shape where
/// a rollout crawled one device at a time behind offline canaries.
/// </summary>
public class RolloutOutdoorMeshSiteTests
{
    private const string GatewayMac = "aa:bb:cc:00:00:01";
    private const string MeshModel = "SKU-MESHPRO";
    private readonly ITestOutputHelper _output;

    public RolloutOutdoorMeshSiteTests(ITestOutputHelper output) => _output = output;

    private sealed record SiteDevice(PlannerDevice Device, int State);

    /// <summary>
    /// The site. Mesh APs hang off wired APs (first hop) and off each other (second hop). Offline
    /// and Isolated mesh APs report no uplink, as UniFi does for a device it cannot reach.
    /// </summary>
    private static List<SiteDevice> Site()
    {
        const int Online = (int)UniFiDeviceState.Connected;
        var site = new List<SiteDevice>
        {
            new(New(GatewayMac, DeviceType.Gateway, "SKU-GW", "Gateway", null, upgradable: false), Online),
        };

        var wiredAps = new List<string>();
        for (var a = 0; a < 3; a++)
        {
            var agg = $"aa:bb:cc:01:00:{a:x2}";
            site.Add(new(New(agg, DeviceType.Switch, "SKU-AGG", $"Aggregation-{a}", GatewayMac), Online));
            for (var f = 0; f < 10; f++)
            {
                var flex = $"aa:bb:cc:02:{a:x2}:{f:x2}";
                site.Add(new(New(flex, DeviceType.Switch, "SKU-FLEX", $"Flex-{a}-{f}", agg), Online));

                // Each access switch feeds one newer AP and, on every third one, an older one.
                var ap = $"aa:bb:cc:03:{a:x2}:{f:x2}";
                site.Add(new(New(ap, DeviceType.AccessPoint, "SKU-U7", $"AP-{a}-{f}", flex), Online));
                wiredAps.Add(ap);
                if (f % 3 == 0)
                    site.Add(new(New($"aa:bb:cc:04:{a:x2}:{f:x2}", DeviceType.AccessPoint, "SKU-ACHD", $"HD-{a}-{f}", flex), Online));
            }
        }

        // First-hop mesh APs, one under each wired AP, and a second hop under every third one.
        var firstHop = new List<string>();
        for (var i = 0; i < wiredAps.Count; i++)
        {
            var mesh = $"aa:bb:cc:05:00:{i:x2}";
            site.Add(new(Mesh(mesh, $"Mesh-{i}", wiredAps[i]), Online));
            firstHop.Add(mesh);
        }
        for (var i = 0; i < firstHop.Count; i += 3)
            site.Add(new(Mesh($"aa:bb:cc:06:00:{i:x2}", $"Mesh-2nd-{i}", firstHop[i]), Online));

        // Unreachable when the plan is made: no uplink reported, as for a dead lamp-post AP.
        for (var i = 0; i < 6; i++)
            site.Add(new(Mesh($"aa:bb:cc:07:00:{i:x2}", $"Mesh-Down-{i}", null), (int)UniFiDeviceState.Disconnected));
        for (var i = 0; i < 3; i++)
            site.Add(new(Mesh($"aa:bb:cc:08:00:{i:x2}", $"Mesh-Isolated-{i}", null), (int)UniFiDeviceState.Isolated));

        return site;

        static PlannerDevice Mesh(string mac, string name, string? parent) =>
            New(mac, DeviceType.AccessPoint, MeshModel, name, parent, wireless: parent != null);
    }

    private static PlannerDevice New(
        string mac, DeviceType type, string model, string name, string? uplink,
        bool upgradable = true, bool wireless = false) => new()
        {
            Mac = mac,
            Name = name,
            Model = model,
            DisplayModel = model,
            Type = type,
            Upgradable = upgradable,
            FromVersion = "1.0.0",
            ToVersion = "1.1.0",
            UplinkMac = uplink,
            WirelessUplink = wireless,
            MeshUplinkInterface = wireless ? "vwire0" : null,
            IpAddress = "192.0.2.10",
        };

    /// <summary>The planner sees each device's state the way the snapshot builder reads it.</summary>
    private static List<PlannerDevice> AsPlanned(List<SiteDevice> site) => site
        .Select(s => Copy(s.Device, RolloutSnapshotBuilder.IsOfflineForPlanning(s.State)))
        .ToList();

    private static PlannerDevice Copy(PlannerDevice d, bool offline) => new()
    {
        Mac = d.Mac,
        Name = d.Name,
        Model = d.Model,
        DisplayModel = d.DisplayModel,
        Type = d.Type,
        Upgradable = d.Upgradable,
        FromVersion = d.FromVersion,
        ToVersion = d.ToVersion,
        UplinkMac = d.UplinkMac,
        WirelessUplink = d.WirelessUplink,
        MeshUplinkInterface = d.MeshUplinkInterface,
        IpAddress = d.IpAddress,
        Offline = offline,
    };

    private static FirmwareRolloutSettings Settings(FirmwareSpacingProfile profile) => new()
    {
        GlobalChannel = FirmwareChannels.Release,
        PerDeviceTypeChannelsJson = "{}",
        PerSkuChannelsJson = "{}",
        ExclusionsJson = "{}",
        SpacingProfile = profile,
        // Device firmware only: the console updates have their own tests and budgets.
        IncludeUniFiNetwork = false,
        IncludeUniFiOs = false,
    };

    private static RolloutPlanResult Plan(List<PlannerDevice> devices, FirmwareSpacingProfile profile) =>
        new RolloutPlanner().Plan(new RolloutPlanningInput
        {
            Devices = devices,
            Settings = Settings(profile),
            Estimator = new FirmwareTimingEstimator(),
        });

    private static int WaveOf(RolloutPlanDocument doc, string mac) =>
        doc.Waves.Single(w => w.Steps.Any(s => s.Mac == mac)).Number;

    [Theory]
    [InlineData(FirmwareSpacingProfile.Conservative)]
    [InlineData(FirmwareSpacingProfile.Balanced)]
    [InlineData(FirmwareSpacingProfile.Fast)]
    public void Plan_EveryCanaryIsOnline_AndUnreachableDevicesRunLast(FirmwareSpacingProfile profile)
    {
        var site = Site();
        var devices = AsPlanned(site);
        var unreachable = site.Where(s => s.State != (int)UniFiDeviceState.Connected)
            .Select(s => s.Device.Mac).ToHashSet(StringComparer.OrdinalIgnoreCase);
        unreachable.Should().HaveCount(9, "the Isolated ones count as offline too");

        var doc = Plan(devices, profile).Document;
        var steps = doc.Waves.SelectMany(w => w.Steps).ToList();

        steps.Where(s => s.IsCanary).Should().NotContain(s => unreachable.Contains(s.Mac),
            "an unreachable canary proves nothing and stalls its whole model");
        var lastOnline = steps.Where(s => !unreachable.Contains(s.Mac)).Max(s => WaveOf(doc, s.Mac));
        steps.Where(s => unreachable.Contains(s.Mac)).Should().OnlyContain(s => WaveOf(doc, s.Mac) > lastOnline);
        doc.Notes.Should().Contain(n => n.StartsWith("9 devices were offline"));
    }

    [Fact]
    public void Plan_Fast_UpgradesEachLevelTogether_ChildrenBeforeParents()
    {
        var devices = AsPlanned(Site());
        var byMac = devices.ToDictionary(d => d.Mac, StringComparer.OrdinalIgnoreCase);

        var doc = Plan(devices, FirmwareSpacingProfile.Fast).Document;

        // A device always upgrades before whatever it reaches the console through.
        foreach (var d in devices.Where(d => !d.Offline && d.Upgradable && d.UplinkMac != null && byMac[d.UplinkMac].Upgradable))
            WaveOf(doc, d.Mac).Should().BeLessThan(WaveOf(doc, d.UplinkMac!), "{0} is below {1}", d.Name, d.UplinkMac);

        // Second-hop mesh, first-hop mesh, wired APs, access switches, aggregation: after each
        // model's canary, one wave per level, not one per device.
        var meshWaves = doc.Waves.Where(w => w.Steps.Any(s => s.Model == MeshModel && !s.IsCanary)
            && w.Steps.All(s => !devices.Single(d => d.Mac == s.Mac).Offline)).ToList();
        meshWaves.Should().HaveCount(2, "one per mesh hop");
        meshWaves.Max(w => w.Steps.Count).Should().BeGreaterThan(20);

        var nonTail = doc.Waves.Where(w => w.Steps.All(s => !byMac[s.Mac].Offline)).ToList();
        nonTail.Count.Should().BeLessThan(15, "about 120 devices in a handful of waves");
        doc.Notes.Should().Contain(n => n.StartsWith("Fast pace"));
    }

    [Fact]
    public void Plan_Conservative_TakesMeshApsOneAtATime()
    {
        var devices = AsPlanned(Site());

        var doc = Plan(devices, FirmwareSpacingProfile.Conservative).Document;

        foreach (var wave in doc.Waves.Where(w => w.Steps.Any(s => s.IsMeshParticipant
            && !devices.Single(d => d.Mac == s.Mac).Offline)))
        {
            wave.Steps.Should().ContainSingle();
        }
    }

    [Fact]
    public void Plan_Balanced_PacksMeshApsWithinTheFlatCap_AndNeverTwoChildrenOfOneParent()
    {
        var devices = AsPlanned(Site());
        var byMac = devices.ToDictionary(d => d.Mac, StringComparer.OrdinalIgnoreCase);
        var flatCap = ResolvedSpacing.For(FirmwareSpacingProfile.Balanced, null).MaxApParallelism;

        var doc = Plan(devices, FirmwareSpacingProfile.Balanced).Document;

        var meshWaves = doc.Waves.Where(w => w.Steps.Any(s => s.IsMeshParticipant && !byMac[s.Mac].Offline)).ToList();
        meshWaves.Should().Contain(w => w.Steps.Count == flatCap, "a large mesh level fills its waves");
        foreach (var wave in meshWaves)
        {
            wave.Steps.Count.Should().BeLessThanOrEqualTo(flatCap);
            wave.Steps.Where(s => byMac[s.Mac].WirelessUplink)
                .GroupBy(s => byMac[s.Mac].UplinkMac).Should().OnlyContain(g => g.Count() == 1,
                    "children of one parent would re-mesh onto it together");
        }
    }

    /// <summary>
    /// Runs the plan with every reachable device upgrading cleanly, the unreachable ones staying
    /// as they were, and the mesh model's canary dropping off after the plan was made. Returns the
    /// final steps and the simulated time it took.
    /// </summary>
    private static async Task<(List<FirmwareRolloutStep> Steps, TimeSpan Took, string Canary)> RunAsync(
        FirmwareSpacingProfile profile, Action<List<FirmwareRolloutStep>, Dictionary<string, PlannerDevice>>? eachTick = null)
    {
        const int Online = (int)UniFiDeviceState.Connected;
        const int Upgrading = (int)UniFiDeviceState.Upgrading;
        const int Offline = (int)UniFiDeviceState.Disconnected;

        var site = Site();
        var devices = AsPlanned(site);
        var byMac = devices.ToDictionary(d => d.Mac, StringComparer.OrdinalIgnoreCase);
        var result = Plan(devices, profile);

        using var harness = new RolloutHarness();
        var settings = Settings(profile);
        await harness.Repository.SaveSettingsAsync(settings);
        var plan = await harness.SeedScheduledPlanAsync(result.Document, RolloutHarness.Start, [.. result.Steps]);

        var canary = result.Document.Waves.SelectMany(w => w.Steps).Single(s => s.IsCanary && s.Model == MeshModel).Mac;
        var stateAtRun = site.ToDictionary(s => s.Device.Mac, s => s.State, StringComparer.OrdinalIgnoreCase);
        stateAtRun[canary] = Offline;

        harness.Observer.Set(GatewayMac, Online, "1.1.0", model: "SKU-GW", name: "Gateway", isGateway: true);
        foreach (var d in devices.Where(d => d.Mac != GatewayMac))
        {
            harness.Observer.Set(d.Mac, stateAtRun[d.Mac], "1.0.0", upgradeTo: "1.1.0", model: d.Model, name: d.Name,
                uplinkMac: d.UplinkMac, wirelessUplink: d.WirelessUplink);
        }

        static bool Settled(FirmwareRolloutStep s) => s.State
            is FirmwareRolloutStepState.LitmusPassed or FirmwareRolloutStepState.RegressionFlagged
            or FirmwareRolloutStepState.CheckFlagged or FirmwareRolloutStepState.Failed
            or FirmwareRolloutStepState.SkippedExcluded or FirmwareRolloutStepState.AbortedSku;

        List<FirmwareRolloutStep> steps = [];
        for (var tick = 0; tick < 3000; tick++)
        {
            await harness.TickAsync(TimeSpan.FromMinutes(1));
            steps = await harness.Repository.GetStepsAsync(plan.Id);
            eachTick?.Invoke(steps, byMac);
            if (steps.All(Settled)) break;

            foreach (var step in steps.Where(s => stateAtRun[s.DeviceMac] == Online))
            {
                var d = byMac[step.DeviceMac];
                if (step.State == FirmwareRolloutStepState.Commanded)
                    harness.Observer.Set(d.Mac, Upgrading, "1.0.0", model: d.Model, name: d.Name,
                        uplinkMac: d.UplinkMac, wirelessUplink: d.WirelessUplink);
                else if (step.State == FirmwareRolloutStepState.Down)
                    harness.Observer.Set(d.Mac, Online, "1.1.0", model: d.Model, name: d.Name,
                        uplinkMac: d.UplinkMac, wirelessUplink: d.WirelessUplink);
            }
        }

        var took = harness.Time.GetUtcNow().UtcDateTime - RolloutHarness.Start;
        return (steps, took, canary);
    }

    [Theory]
    [InlineData(FirmwareSpacingProfile.Conservative)]
    [InlineData(FirmwareSpacingProfile.Balanced)]
    [InlineData(FirmwareSpacingProfile.Fast)]
    public async Task Run_EveryReachableDeviceUpgrades_AndNothingRebootsUnderAMovingDevice(FirmwareSpacingProfile profile)
    {
        var (steps, took, canary) = await RunAsync(profile, (live, byMac) =>
        {
            // Nothing is commanded or rebooting while a device above it is commanded or rebooting.
            var rebooting = live.Where(s => s.State is FirmwareRolloutStepState.Commanded or FirmwareRolloutStepState.Down)
                .Select(s => s.DeviceMac).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var mac in rebooting)
            {
                for (var at = byMac[mac].UplinkMac; at != null; at = byMac.GetValueOrDefault(at)?.UplinkMac)
                    rebooting.Should().NotContain(at, "{0} would lose its path mid-upgrade", byMac[mac].Name);
            }
        });
        _output.WriteLine($"{profile}: {took.TotalMinutes:0} simulated minutes");
        foreach (var wave in steps.GroupBy(s => s.Wave).OrderBy(g => g.Key))
        {
            var started = wave.Where(s => s.CommandedAt != null).Select(s => s.CommandedAt!.Value).DefaultIfEmpty().Min();
            var ended = wave.Select(s => s.BackAt ?? s.CommandedAt ?? RolloutHarness.Start).Max();
            _output.WriteLine($"  wave {wave.Key,3}: {wave.Count(),3} x {wave.First().Model,-12} start {(started == default ? "-" : (started - RolloutHarness.Start).TotalMinutes.ToString("0"))} back {(ended - RolloutHarness.Start).TotalMinutes:0} {string.Join(",", wave.Select(s => s.State).Distinct())}");
        }

        var unreachable = Site().Where(s => s.State != (int)UniFiDeviceState.Connected).Select(s => s.Device.Mac).ToHashSet();
        unreachable.Add(canary);
        steps.Where(s => !unreachable.Contains(s.DeviceMac) && s.DeviceMac != GatewayMac)
            .Should().OnlyContain(s => s.State == FirmwareRolloutStepState.LitmusPassed);
        steps.Where(s => unreachable.Contains(s.DeviceMac))
            .Should().OnlyContain(s => s.State == FirmwareRolloutStepState.AbortedSku && s.Error == "Offline when its turn came",
                "unreachable devices are skipped, and their model keeps going behind an online canary");
    }

    [Fact]
    public async Task Run_EachPaceIsFasterThanTheOneBefore_AndFastIsAboutAnHour()
    {
        var conservative = (await RunAsync(FirmwareSpacingProfile.Conservative)).Took;
        var balanced = (await RunAsync(FirmwareSpacingProfile.Balanced)).Took;
        var fast = (await RunAsync(FirmwareSpacingProfile.Fast)).Took;
        _output.WriteLine($"Conservative {conservative.TotalMinutes:0} min, Balanced {balanced.TotalMinutes:0} min, Fast {fast.TotalMinutes:0} min");

        // Measured: Conservative 646 min, Balanced 130, Fast 59.
        balanced.Should().BeLessThan(conservative / 4, "Balanced packs mesh APs; Conservative takes them one at a time");
        fast.Should().BeLessThan(balanced, "Fast upgrades each level of the site together");
        balanced.Should().BeLessThan(TimeSpan.FromMinutes(150));
        fast.Should().BeLessThan(TimeSpan.FromMinutes(75));
    }
}
