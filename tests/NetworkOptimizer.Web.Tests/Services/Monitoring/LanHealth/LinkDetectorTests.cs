using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>
/// The per-link detectors not covered by the replay and calibration tests: each fires on its signature and
/// stays quiet on its near miss.
/// </summary>
public class LinkDetectorTests
{
    private static readonly DateTime T0 = new(2026, 11, 21, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T1 = T0.AddHours(48);

    private static LinkRecord Fabric(int speed = 2500, bool forced = false, int? cap = null, bool? fullDuplex = true,
        DeviceType down = DeviceType.AccessPoint, PortConfig? port = null) => new()
    {
        Id = "sw|5-ap|1",
        Kind = LinkKind.FabricWired,
        Upstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:02", DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 5 },
        Downstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:03", DeviceName = "AP 1", DeviceType = down, PortIdx = 1 },
        SpeedMbps = speed,
        Forced = forced,
        CapabilityMbps = cap,
        FullDuplex = fullDuplex,
        UpstreamPort = port ?? new PortConfig(),
        ClientsBehind = 6,
    };

    private static LinkRecord Access(int speed = 1000, bool? fullDuplex = true, int macs = 1) => new()
    {
        Id = "sw|7-client",
        Kind = LinkKind.Access,
        Upstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:02", DeviceName = "Switch A", DeviceType = DeviceType.Switch, PortIdx = 7 },
        Downstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:99", DeviceName = "PC 1" },
        SpeedMbps = speed,
        FullDuplex = fullDuplex,
        UpstreamPort = new PortConfig { MacTableCount = macs },
        ClientsBehind = 1,
    };

    private static LinkEvidence Ev(LinkRecord link, Action<LinkEvidenceBuilderShim>? set = null)
    {
        var s = new LinkEvidenceBuilderShim();
        set?.Invoke(s);
        return new LinkEvidence
        {
            Link = link, From = T0, To = T1,
            Upstream = s.Up, Downstream = s.Down, Hours = s.Hours, BaselineHours = s.Baseline, Speeds = s.Speeds,
            UsualSpeedMbps = s.Usual, Mesh = s.Mesh, MeshBaseline = s.MeshBaseline,
            PoeDraw = s.Poe, ProbeLossPct = s.Loss, ParentProbeLossPct = s.ParentLoss,
            SfpRxPowerDbm = s.Rx, SfpRxPowerBestDbm = s.RxBest, SfpTemperatureC = s.Temp, SpeedTests = s.Tests,
        };
    }

    /// <summary>Mutable bag for the evidence a test sets; LinkEvidence itself is init-only.</summary>
    public sealed class LinkEvidenceBuilderShim
    {
        public EndCounters Up { get; } = new();
        public EndCounters Down { get; } = new();
        public List<LinkHourSample> Hours { get; } = [];
        public List<LinkHourSample> Baseline { get; } = [];
        public List<SpeedReading> Speeds { get; } = [];
        public int? Usual { get; set; }
        public List<MeshReading> Mesh { get; } = [];
        public List<MeshReading> MeshBaseline { get; } = [];
        public List<DateTime> Reboots { get; } = [];
        public List<(DateTime, double)> Poe { get; } = [];
        public double? Loss { get; set; }
        public double? ParentLoss { get; set; }
        public double? Rx { get; set; }
        public double? RxBest { get; set; }
        public double? Temp { get; set; }
        public List<LinkSpeedTest> Tests { get; } = [];
    }

    private static LinkIncident Incident(IncidentKind kind, DateTime at, double count = 1) =>
        new() { Start = at, End = at.AddSeconds(3), Kind = kind, Count = count };

    private static LinkHourSample Hour(int i, double? meanIn = null, double? bcast = null, double? discards = null, double? txPackets = null) =>
        new(T0.AddHours(i), meanIn, null, meanIn, null, bcast, null, null, discards, null, txPackets);

    // ---- Speed downshift ----

    [Fact]
    public void SpeedDownshift_FabricBelowItsUsualSpeed()
    {
        var f = LanHealthDetectors.SpeedDownshift(Ev(Fabric(1000), s => { s.Usual = 2500; s.Speeds.Add(new(T0.AddHours(3), 2500, true, LinkSource.PortTableState)); }), FindingText.Utc)!;
        f.Class.Should().Be("Link Speed Degraded");
        f.Body.Should().StartWith("Linked at 1 Gbps since");
        f.Chips.Should().Contain("Speed downshift");
    }

    [Fact]
    public void SpeedDownshift_AlternatingSpeedsAreNamed()
    {
        var f = LanHealthDetectors.SpeedDownshift(Ev(Fabric(1000), s =>
        {
            s.Usual = 2500;
            s.Speeds.AddRange([new(T0, 2500, true, LinkSource.PortTableState), new(T0.AddHours(1), 1000, true, LinkSource.PortTableState), new(T0.AddHours(2), 100, true, LinkSource.PortTableState)]);
        }), FindingText.Utc)!;
        f.Chips.Should().Contain("Alternating speed");
    }

    [Fact]
    public void SpeedDownshift_NotOnAForcedPortOrAnAccessPortOrAtSpeed()
    {
        LanHealthDetectors.SpeedDownshift(Ev(Fabric(1000, forced: true), s => s.Usual = 2500), FindingText.Utc).Should().BeNull();
        LanHealthDetectors.SpeedDownshift(Ev(Access(100), s => s.Usual = 1000), FindingText.Utc).Should().BeNull("access ports are AccessDegraded's");
        LanHealthDetectors.SpeedDownshift(Ev(Fabric(2500), s => s.Usual = 2500), FindingText.Utc).Should().BeNull();
    }

    // ---- Duplex ----

    [Fact]
    public void DuplexMismatch_HalfDuplexOrLateCollisions()
    {
        LanHealthDetectors.DuplexMismatch(Ev(Fabric(fullDuplex: false)))!.Body.Should().StartWith("Half duplex.");
        LanHealthDetectors.DuplexMismatch(Ev(Fabric(), s => s.Up.LateCollisions = 12))!.Body.Should().StartWith("12 late collisions: the far end");
        LanHealthDetectors.DuplexMismatch(Ev(Fabric())).Should().BeNull();
    }

    [Fact]
    public void DuplexMismatch_LeavesAHubOnAnAccessPortToHiddenSwitch() =>
        LanHealthDetectors.DuplexMismatch(Ev(Access(fullDuplex: false, macs: 5))).Should().BeNull();

    // ---- Errors and which end ----

    [Fact]
    public void StableLinkErrors_AboveTheFloor_NamesTheReceivingEnd()
    {
        var incidents = new[] { Incident(IncidentKind.ErrorBurst, T0.AddHours(1), 40) };
        var f = LanHealthDetectors.StableLinkErrors(Ev(Fabric(), s => { s.Up.RxErrors = 0; s.Down.RxErrors = 40; s.Down.RxPackets = 4_000_000; }), incidents, FindingText.Utc)!;
        f.Detector.Should().Be(Detectors.ErrorAsymmetry);
        f.Body.Should().Contain("40 receive errors").And.Contain("(10 per million packets)").And.Contain(", all at AP 1.");
    }

    [Fact]
    public void StableLinkErrors_BothEnds_IsTheSymmetricFinding()
    {
        var incidents = new[] { Incident(IncidentKind.ErrorBurst, T0.AddHours(1), 40) };
        LanHealthDetectors.StableLinkErrors(Ev(Fabric(), s => { s.Up.RxErrors = 20; s.Down.RxErrors = 20; }), incidents, FindingText.Utc)!
            .Detector.Should().Be(Detectors.StableLinkErrors);
    }

    [Fact]
    public void StableLinkErrors_AtOrUnderFivePerDay_IsNothing() =>
        LanHealthDetectors.StableLinkErrors(Ev(Fabric()), [Incident(IncidentKind.ErrorBurst, T0, 10)], FindingText.Utc).Should().BeNull("10 over two days is 5 a day");

    [Fact]
    public void ErrorAsymmetry_TrustsABlindGatewayEnd()
    {
        LanHealthDetectors.ErrorAsymmetry(Ev(Fabric(), s => { s.Up.ErrorsBlind = true; s.Down.RxErrors = 9; }))!.Value.End.Should().Be("AP 1");
        LanHealthDetectors.ErrorAsymmetry(Ev(Fabric(), s => s.Down.RxErrors = 9)).Should().BeNull("an end that reports nothing is not an end with none");
    }

    // ---- Loss with no counter evidence ----

    [Fact]
    public void LossWithoutEvidence_ThreeBurstsTheParentDoesNotShare()
    {
        var bursts = Enumerable.Range(0, 3).Select(i => Incident(IncidentKind.LossBurst, T0.AddHours(i))).ToList();
        LanHealthDetectors.LossWithoutEvidence(Ev(Fabric(), s => { s.Loss = 0.4; s.ParentLoss = 0.05; }), bursts, FindingText.Utc)!.Class.Should().Be("Packet Loss");
        LanHealthDetectors.LossWithoutEvidence(Ev(Fabric(), s => { s.Loss = 0.4; s.ParentLoss = 0.3; }), bursts, FindingText.Utc).Should().BeNull("upstream's loss");
        LanHealthDetectors.LossWithoutEvidence(Ev(Fabric(down: DeviceType.Switch)), bursts, FindingText.Utc).Should().BeNull("a switch answers ICMP from its control plane");
        LanHealthDetectors.LossWithoutEvidence(Ev(Fabric()), bursts.Take(2).ToList(), FindingText.Utc).Should().BeNull();
    }

    [Fact]
    public void LossWithoutEvidence_NamesAMarkedRepair_AndOneTheLossOutlived()
    {
        var bursts = Enumerable.Range(0, 3).Select(i => Incident(IncidentKind.LossBurst, T0.AddHours(i))).ToList();
        var after = Ev(Fabric());
        after.Repairs = [new LinkRepair(T0.AddHours(4), "User1", null)];
        var f = LanHealthDetectors.LossWithoutEvidence(after, bursts, FindingText.Utc)!;
        f.RepairedAt.Should().Be(T0.AddHours(4));
        f.Body.Should().Contain("Repaired: ");

        var outlived = Ev(Fabric());
        outlived.Repairs = [new LinkRepair(T0.AddMinutes(90), "User1", null)];
        var g = LanHealthDetectors.LossWithoutEvidence(outlived, bursts, FindingText.Utc)!;
        g.RepairedAt.Should().BeNull();
        g.RepairOutlivedAt.Should().Be(T0.AddMinutes(90));
        g.Body.Should().Contain("repair: still losing packets");
        g.Points.Should().BeGreaterThan(0);
    }

    // ---- Microbursts ----

    [Fact]
    public void Microbursts_UnusualDiscardsOnAQuietLink()
    {
        // A switch port's normal is 10 per million; 500 discards over 1M packets is 500.
        var f = LanHealthDetectors.Microbursts(Ev(Fabric(1000), s => { s.Up.TxDiscards = 500; s.Up.TxPackets = 1_000_000; s.Hours.Add(Hour(0, meanIn: 50e6)); }))!;
        f.Body.Should().StartWith("500 packets discarded while the link averaged under 5% of its speed:");
        LanHealthDetectors.Microbursts(Ev(Fabric(1000), s => { s.Up.TxDiscards = 500; s.Up.TxPackets = 1_000_000; s.Hours.Add(Hour(0, meanIn: 600e6)); }))
            .Should().BeNull("a busy link's discards are load");
    }

    // ---- Broadcast storm ----

    [Fact]
    public void Storm_TenTimesItsNormalAndOverTheFloor()
    {
        var f = LanHealthDetectors.Storm(Ev(Fabric(port: new PortConfig { StormControlBroadcast = false }), s =>
        {
            s.Baseline.AddRange(Enumerable.Range(-48, 48).Select(i => Hour(i, bcast: 5)));
            s.Hours.AddRange([Hour(0, bcast: 6), Hour(1, bcast: 400)]);
        }), FindingText.Utc)!;
        f.Body.Should().StartWith("Broadcast hit 400 packets per second, against a normal of 5").And.EndWith("Storm control is off for this port.");
        LanHealthDetectors.Storm(Ev(Fabric(), s => s.Hours.Add(Hour(0, bcast: 40))), FindingText.Utc).Should().BeNull("under 50 pps");
    }

    // ---- Optics ----

    [Fact]
    public void Optics_DriftHeatOrLowPower()
    {
        LanHealthDetectors.Optics(Ev(Fabric(), s => { s.Rx = -9; s.RxBest = -5; }))!.Body.Should().StartWith("Receive power: -9 dBm, 4 dB below this week's best\n");
        LanHealthDetectors.Optics(Ev(Fabric(), s => s.Rx = -26))!.Body.Should().StartWith("Receive power: -26 dBm\n");
        LanHealthDetectors.Optics(Ev(Fabric(), s => s.Temp = 80))!.Body.Should().Contain("Module temperature: 80 °C\n");
        LanHealthDetectors.Optics(Ev(Fabric(), s => { s.Rx = -6; s.RxBest = -5; s.Temp = 50; })).Should().BeNull();
    }

    [Fact]
    public void Optics_PartialDdm_JudgesOnlyWhatIsThere()
    {
        LanHealthDetectors.Optics(Ev(Fabric())).Should().BeNull("no DDM at all");
        LanHealthDetectors.Optics(Ev(Fabric(), s => s.RxBest = -2)).Should().BeNull("a best with no reading now is no drift");
        LanHealthDetectors.Optics(Ev(Fabric(), s => s.Rx = -12)).Should().BeNull("no best to drift from, and not low");
        LanHealthDetectors.Optics(Ev(Fabric(), s => s.Temp = 74.9)).Should().BeNull();
        LanHealthDetectors.Optics(Ev(Fabric(), s => s.Temp = 75))!.Body.Should().Be("Module temperature: 75 °C\nClean the connectors or check the fiber's bends");
    }

    [Fact]
    public void Optics_DriftAndLowAtTheirThresholds()
    {
        LanHealthDetectors.Optics(Ev(Fabric(), s => { s.Rx = -7.9; s.RxBest = -5; })).Should().BeNull("2.9 dB is inside the 3 dB band");
        LanHealthDetectors.Optics(Ev(Fabric(), s => { s.Rx = -8; s.RxBest = -5; })).Should().NotBeNull();
        LanHealthDetectors.Optics(Ev(Fabric(), s => s.Rx = -24.9)).Should().BeNull();
        LanHealthDetectors.Optics(Ev(Fabric(), s => s.Rx = -25))!.Body.Should().StartWith("Receive power: -25 dBm\n");
        LanHealthDetectors.Optics(Ev(Fabric(), s => { s.Rx = -28; s.RxBest = -20; s.Temp = 78; }))!.Body
            .Should().Be("Receive power: -28 dBm, 8 dB below this week's best\nModule temperature: 78 °C\nClean the connectors or check the fiber's bends");
    }

    // ---- Below capability ----

    [Fact]
    public void BelowCapability_BothEndsCanDoMore()
    {
        LanHealthDetectors.BelowCapability(Ev(Fabric(1000, cap: 2500)))!.Body.Should().StartWith("Both ends support 2.5 Gbps, but the link runs at 1 Gbps.");
        LanHealthDetectors.BelowCapability(Ev(Fabric(1000, cap: 2500, forced: true))).Should().BeNull();
        LanHealthDetectors.BelowCapability(Ev(Fabric(2500, cap: 2500))).Should().BeNull();
    }

    // ---- PoE ----

    [Fact]
    public void PoeCycling_CountsOnlyPowerLossReboots()
    {
        LinkIncident Reboot(int h, string cause) => new() { Start = T0.AddHours(h), End = T0.AddHours(h).AddSeconds(40), Kind = IncidentKind.Drop, Explained = ExplainReason.DeviceRebooted, ExplainedDetail = cause };
        var powered = new PortConfig { PoeMode = "auto", PoePowerW = 9 };
        var f = LanHealthDetectors.PoeCycling(Ev(Fabric(port: powered)), [Reboot(1, "PowerLoss"), Reboot(9, "PowerLoss")])!;
        f.Body.Should().Be("AP 1 lost power 2 times. Check Switch A's PoE budget and the cable.");
        LanHealthDetectors.PoeCycling(Ev(Fabric(port: powered)), [Reboot(1, "Watchdog"), Reboot(9, "CommandedReboot")]).Should().BeNull("a crash or a restart is not a power fault");
        LanHealthDetectors.PoeCycling(Ev(Fabric(port: powered)), [Reboot(1, "PowerLoss")]).Should().BeNull("one power loss alone");
    }

    [Fact]
    public void PoeCycling_ZeroDrawOnASwitchPoweredPort()
    {
        var incidents = new[] { new LinkIncident { Start = T0.AddHours(1), End = T0.AddHours(1), Kind = IncidentKind.Drop, Explained = ExplainReason.DeviceRebooted, ExplainedDetail = "PowerLoss" } };
        LanHealthDetectors.PoeCycling(Ev(Fabric(port: new PortConfig { PoeMode = "auto" }), s => s.Poe.AddRange([(T0, 9.0), (T0.AddHours(1), 0.0)])), incidents)!
            .Body.Should().Be("AP 1 lost power 1 time, and its PoE draw dropped to 0 W. Check Switch A's PoE budget and the cable.");
    }

    [Fact]
    public void PoeCycling_OnAPortThatSuppliesNoPower_PointsAtTheInjector()
    {
        var incidents = Enumerable.Range(0, 2).Select(h => new LinkIncident { Start = T0.AddHours(h), End = T0.AddHours(h), Kind = IncidentKind.Drop, Explained = ExplainReason.DeviceRebooted, ExplainedDetail = "PowerLoss" }).ToList();
        LanHealthDetectors.PoeCycling(Ev(Fabric(port: new PortConfig { PoeMode = "off" })), incidents)!
            .Body.Should().Be("AP 1 lost power 2 times. Check its injector or power supply, and the cable.");
    }
    // ---- Speed-specific flapping ----

    [Fact]
    public void SpeedSpecificFlapping_DropsOnlyAtTheTopSpeed()
    {
        var drops = Enumerable.Range(0, 3).Select(i => Incident(IncidentKind.Drop, T0.AddHours(20 + i))).ToList();
        var lowerEarlier = new Action<LinkEvidenceBuilderShim>(s => s.Speeds.AddRange([new(T0.AddHours(2), 1000, true, LinkSource.PortTableState), new(T0.AddHours(10), 1000, true, LinkSource.PortTableState)]));
        var f = LanHealthDetectors.SpeedSpecificFlapping(Ev(Fabric(2500), lowerEarlier), drops)!;
        f.Body.Should().Be("The link only drops at 2.5 Gbps. Set the port to 1 Gbps and see if the drops stop.");
        f.Chips.Should().Equal("Drops at 2.5G only");
        var dropWhileSlower = drops.Append(Incident(IncidentKind.Drop, T0.AddHours(5))).ToList();
        LanHealthDetectors.SpeedSpecificFlapping(Ev(Fabric(2500), lowerEarlier), dropWhileSlower).Should().BeNull();
        LanHealthDetectors.SpeedSpecificFlapping(Ev(Fabric(1000), lowerEarlier), drops).Should().BeNull("1G is not a top-speed case");
    }

    // ---- Speed tests ----

    [Fact]
    public void SpeedTestBelowNorm_AveragesTestsOutsideIncidents()
    {
        LinkSpeedTest Test(double down, bool during = false, double up = 900) => new(T0, down, up, null, "wired-1hop", "ServerToDevice", 900, 900, during);
        LanHealthDetectors.SpeedTestBelowNorm(Ev(Fabric(), s => s.Tests.AddRange([Test(300), Test(350)])))!
            .Body.Should().Be("2 speed tests across this link averaged 36% of what similar paths normally get.");
        LanHealthDetectors.SpeedTestBelowNorm(Ev(Fabric(), s => s.Tests.AddRange([Test(300), Test(100, during: true)]))).Should().BeNull("one test left outside incidents");
        LanHealthDetectors.SpeedTestBelowNorm(Ev(Fabric(), s => s.Tests.AddRange([Test(800), Test(850)]))).Should().BeNull();
        LanHealthDetectors.SpeedTestBelowNorm(Ev(Fabric(), s => s.Tests.AddRange([Test(900, up: 300), Test(900, up: 350)])))!
            .Body.Should().Be("2 speed tests across this link averaged 36% of what similar paths normally get.", "a normal download never hides a slow upload");
    }

    [Theory]
    [InlineData(2300, 1200, 2300, 2300, 0.5217)]
    [InlineData(1200, 2300, 2300, 2300, 0.5217)]
    [InlineData(2300, 0, 2300, 2300, 1.0)]
    [InlineData(0, 1150, 2300, 2300, 0.5)]
    [InlineData(1150, 2300, 2300, 0, 0.5)]
    public void ShareOfNorm_IsTheWorseDirectionThatRan(double down, double up, double normDown, double normUp, double expected) =>
        LinkSpeedTest.Share(down, up, normDown, normUp)!.Value.Should().BeApproximately(expected, 0.001);

    [Fact]
    public void ShareOfNorm_NullWithoutANormForADirectionThatRan()
    {
        LinkSpeedTest.Share(900, 900, null, null).Should().BeNull();
        LinkSpeedTest.Share(0, 900, 900, null).Should().BeNull();
    }

    // ---- Mesh, against its own normal ----

    private static LinkRecord MeshLink(int depth = 1, List<MloMember>? mlo = null) => new()
    {
        Id = "mesh", Kind = mlo is { Count: > 1 } ? LinkKind.FabricMeshMlo : LinkKind.FabricMesh,
        Upstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:10", DeviceName = "AP Parent", DeviceType = DeviceType.AccessPoint },
        Downstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:20", DeviceName = "AP Child", DeviceType = DeviceType.AccessPoint },
        UplinkDepth = depth, Mlo = mlo ?? [], MeshRadio = "na",
    };

    private static List<string> MeshClasses(LinkEvidence ev) => LanHealthDetectors.Mesh(ev).Select(f => f.Class).ToList();

    [Fact]
    public void Mesh_SignalAgainstItsOwnNormal_AndTheRateAsARadioRateDrop()
    {
        var ev = Ev(MeshLink(), s =>
        {
            s.MeshBaseline.AddRange(Enumerable.Range(1, 24).Select(i => new MeshReading(T0.AddHours(-i), -50, 866_000, 1, "p1")));
            s.Mesh.AddRange(Enumerable.Range(0, 3).Select(i => new MeshReading(T0.AddHours(i), -60, 300_000, 1, "p1")));
        });
        MeshClasses(ev).Should().Equal("Mesh Signal Drop");
        var rate = LanHealthDetectors.RadioRate(ev, FindingText.Utc).Single();
        rate.Class.Should().Be(RadioRateText.MeshClass);
        rate.Title.Should().Be("Mesh Rate Drop: AP Parent to AP Child");
        rate.Body.Should().StartWith("Degraded since Nov 21 00:00 UTC").And.EndWith("\n5 GHz mesh: 300 Mbps, 35% of normal 866 Mbps");
        rate.Points.Should().Be(15, "a single-radio backhaul at under half its rate scores as Mesh Rate Drop did");
        rate.Severity.Should().Be(FindingSeverity.Warning);
        rate.Onset.Should().Be(T0);
        rate.ClearedAt.Should().BeNull();
    }

    [Fact]
    public void RadioRate_OnsetIsTheFirstHourOfTheLowRun()
    {
        var ev = Ev(MeshLink(), s =>
        {
            s.MeshBaseline.AddRange(Enumerable.Range(1, 30).Select(i => new MeshReading(T0.AddHours(-i), -45, i <= 2 ? 2_000_000 : 6_000_000, 1, "p1")));
            s.Mesh.AddRange(Enumerable.Range(0, 3).Select(i => new MeshReading(T0.AddHours(i), -45, 2_000_000, 1, "p1")));
        });
        LanHealthDetectors.RadioRate(ev, FindingText.Utc).Single().Onset.Should().Be(T0.AddHours(-2));
    }

    [Fact]
    public void RadioRate_BackToNormal_ListsAsResolvedWithItsSpan_AndScoresNothing()
    {
        var ev = Ev(MeshLink(), s =>
        {
            s.MeshBaseline.AddRange(Enumerable.Range(1, 24).Select(i => new MeshReading(T0.AddHours(-i), -45, 866_000, 1, "p1")));
            s.Mesh.AddRange(Enumerable.Range(0, 6).Select(i => new MeshReading(T0.AddHours(i), -45, i < 3 ? 300_000 : 860_000, 1, "p1")));
        });
        var rate = LanHealthDetectors.RadioRate(ev, FindingText.Utc).Single();
        rate.ClearedAt.Should().Be(T0.AddHours(3));
        rate.Points.Should().Be(0);
        rate.Severity.Should().Be(FindingSeverity.Info);
        rate.Body.Split('\n').Should().Equal("Degraded: Nov 21 00:00 UTC - Nov 21 03:00 UTC (3 hours)", "5 GHz mesh: 300 Mbps, 35% of normal 866 Mbps");
    }

    [Fact]
    public void Mesh_ParentChangesMloLossAndDepth()
    {
        var mlo = new List<MloMember> { new("6e", 5, -40, 4_323_600, 4_323_600), new("na", 40, -62, 2_161_800, 1_729_400) };
        var ev = Ev(MeshLink(depth: 2, mlo: mlo), s =>
        {
            s.MeshBaseline.AddRange(Enumerable.Range(0, 24).Select(i => new MeshReading(T0.AddHours(-i), -45, 6_000_000, 2, "p1")));
            s.Mesh.AddRange([new(T0, -45, 6_000_000, 2, "p1"), new(T0.AddHours(1), -45, 6_000_000, 2, "p2"), new(T0.AddHours(2), -45, 6_000_000, 1, "p1")]);
        });
        var f = LanHealthDetectors.Mesh(ev).ToList();
        f.Select(x => x.Class).Should().Equal(["Mesh Parent Change", "MLO Member Lost", "Mesh Depth"], "the live 22 dB gap between bands, with no history, is no finding");
        f[0].Body.Should().Be("The mesh backhaul switched parent APs 2 times in this window.");
        f[1].Body.Should().Be("The MLO backhaul is running on 1 of its normal 2 links.");
    }

    // Two MLO links, each at its own rate: 5 GHz on 160 MHz, 6 GHz on 320 MHz.
    private static List<MloRate> Rates(long naKbps, long sixKbps, int sixWidth = 320, int sixChannel = 5) =>
        [new("na", 40, 160, naKbps), new("6e", sixChannel, sixWidth, sixKbps)];

    private static LinkEvidence MloEv(Func<int, List<MloRate>> recent, Func<int, List<MloRate>>? normal = null, int normalHours = 24) =>
        Ev(MeshLink(mlo: [new("6e", 5, -56, 4_323_600, 4_323_600, 320), new("na", 40, -42, 2_161_800, 2_161_800, 160)]), s =>
        {
            s.MeshBaseline.AddRange(Enumerable.Range(1, normalHours).Select(i =>
                new MeshReading(T0.AddHours(-i), -45, 4_323_600, 2, "p1", (normal ?? (_ => Rates(2_161_800, 4_323_600)))(i))));
            s.Mesh.AddRange(Enumerable.Range(0, 3).Select(i => new MeshReading(T0.AddHours(i), -45, 4_323_600, 2, "p1", recent(i))));
        });

    private static List<LinkFinding> MloRate(LinkEvidence ev) => LanHealthDetectors.RadioRate(ev, FindingText.Utc).ToList();

    [Fact]
    public void RadioRate_EachMloLinkAtItsOwnNormal_IsBalancedWhateverTheBandGap()
    {
        MloRate(MloEv(_ => Rates(2_161_800, 4_323_600))).Should().BeEmpty();
        // A narrower 6 GHz link with a lower rate than its partner is still at its own normal.
        MloRate(MloEv(_ => Rates(2_161_800, 1_200_000, 80), _ => Rates(2_161_800, 1_200_000, 80))).Should().BeEmpty();
    }

    [Fact]
    public void RadioRate_OneMloLinkFallsWhileItsPartnerHolds_NamesIt()
    {
        var six = MloRate(MloEv(_ => Rates(2_161_800, 1_300_000))).Single();
        six.Body.Split('\n').Skip(1).Should().Equal("6 GHz mesh: 1.3 Gbps, 30% of normal 4.3 Gbps", "5 GHz mesh: normal");
        six.Body.Should().StartWith("Degraded since Nov 21 00:00 UTC");
        six.Points.Should().Be(0, "one MLO link low while the other carries the traffic costs nothing, as MLO Link Rate Drop did");
        six.Severity.Should().Be(FindingSeverity.Warning);
        MloRate(MloEv(_ => Rates(650_000, 4_323_600))).Single().Body.Should()
            .Contain("\n5 GHz mesh: 650 Mbps, 30% of normal 2.2 Gbps\n6 GHz mesh: normal");
    }

    [Fact]
    public void RadioRate_MloNeedsAFallBelowHalfAndAHealthyPartner()
    {
        MloRate(MloEv(_ => Rates(2_161_800, 2_400_000))).Should().BeEmpty("55% of normal is not below half");
        MloRate(MloEv(_ => Rates(1_080_000, 2_161_800))).Should().BeEmpty("both fell together: Mesh Signal Drop covers it");
        MloRate(MloEv(_ => Rates(1_600_000, 1_300_000))).Should().BeEmpty("the partner at 74% is not at its normal");
    }

    [Fact]
    public void RadioRate_MloOnsetIsTheFirstHourOfTheLowRun()
    {
        // Normal 4.3 Gbps on 6 GHz until three hours before T0, then low through the window.
        var ev = MloEv(_ => Rates(2_161_800, 1_300_000), i => i <= 3 ? Rates(2_161_800, 1_300_000) : Rates(2_161_800, 4_323_600), normalHours: 30);
        MloRate(ev).Single().Onset.Should().Be(T0.AddHours(-3));
    }

    [Fact]
    public void RadioRate_OneLowHourIsNotEnough()
    {
        MloRate(MloEv(i => i == 2 ? Rates(2_161_800, 1_300_000) : Rates(2_161_800, 4_323_600))).Should().BeEmpty();
    }

    [Fact]
    public void RadioRate_HoldingShortOfNormal_StillWarnsAndScores()
    {
        var hours = (int)(T1 - T0).TotalHours;
        var f = LanHealthDetectors.RadioRate(Ev(MeshLink(), s =>
        {
            s.MeshBaseline.AddRange(Enumerable.Range(1, 7 * 24).Select(i => new MeshReading(T0.AddHours(-i), -50, 866_000, 1, "p1")));
            s.Mesh.AddRange(Enumerable.Range(0, hours).Select(i => new MeshReading(T0.AddHours(i), -50, i < 3 ? 300_000 : 650_000, 1, "p1")));
        }), FindingText.Utc).Single();
        f.Body.Should().Contain("mesh now: 650 Mbps, 75% of normal");
        f.ClearedAt.Should().BeNull();
        f.Severity.Should().Be(FindingSeverity.Warning, "the text gives the drop an end, but the link is still short of normal");
        f.Points.Should().Be(15);
    }

    [Fact]
    public void RadioRate_ANewChannelOrWidthStartsANewNormal()
    {
        MloRate(MloEv(_ => Rates(2_161_800, 2_000_000, 160))).Should().BeEmpty("320 to 160 MHz has no normal yet");
        MloRate(MloEv(_ => Rates(2_161_800, 1_300_000, sixChannel: 37))).Should().BeEmpty("a new channel has no normal yet");
        MloRate(MloEv(_ => Rates(2_161_800, 1_300_000), normalHours: 23)).Should().BeEmpty("under a day of normal");
    }

    [Fact]
    public void MloRates_TakeEachLinksPeakInEitherDirection_WithItsChannelAndTheParentsWidth()
    {
        const string child = "aa:bb:cc:00:00:20";
        var link = MeshLink(mlo: [new("na", 40, -42, 0, 0, 160), new("6e", 5, -56, 0, 0, 320)]);
        var x = new LanHealthEvidenceBuilder.HourInputs
        {
            Hour = T0,
            Devices =
            [
                (T0, child, InfluxFieldNames.UplinkMloField(0, "radio"), null, "na", null, T0),
                (T0, child, InfluxFieldNames.UplinkMloField(0, "channel"), 40, 40L, 40, T0),
                (T0, child, InfluxFieldNames.UplinkMloField(1, "radio"), null, "6e", null, T0),
                (T0, child, InfluxFieldNames.UplinkMloField(1, "channel"), 5, 5L, 5, T0),
                (T0, child, InfluxFieldNames.UplinkMloField(0, "signal_dbm"), -42.6, -42L, -43, T0),
            ],
            DevicePeaks =
            [
                (T0, child, InfluxFieldNames.UplinkMloField(0, "tx_rate_kbps"), 1_921_600),
                (T0, child, InfluxFieldNames.UplinkMloField(0, "rx_rate_kbps"), 2_161_800),
                (T0, child, InfluxFieldNames.UplinkMloField(1, "tx_rate_kbps"), 4_323_600),
                (T0, "aa:bb:cc:00:00:99", InfluxFieldNames.UplinkMloField(1, "rx_rate_kbps"), 9_000_000),
            ],
        };
        LanHealthEvidenceBuilder.MloRates(link, x).Should().Equal(new MloRate("na", 40, 160, 2_161_800, -43), new MloRate("6e", 5, 320, 4_323_600));
    }

    [Fact]
    public void Mesh_RunsBothMloFindingsUnderTheirOwnNames()
    {
        var rate = LanHealthDetectors.RadioRate(MloEv(_ => Rates(2_161_800, 1_300_000)), FindingText.Utc).Single(f => f.Class == RadioRateText.MloClass);
        rate.Points.Should().Be(0);
        var signal = LanHealthDetectors.Mesh(SigEv(-43, -66)).Single(f => f.Class == "MLO Signal Mismatch");
        signal.Points.Should().Be(0);
        LanHealthDetectors.Mesh(SigEv(-43, -66)).Should().NotContain(f => f.Class == "MLO Imbalance");
    }

    // An MLO backhaul with every hour's signal on 5 GHz (160 MHz) and 6 GHz (320 MHz), read by firmware on the 8.9 basis.
    private static LinkEvidence SigEv(int five, int six, int hours = 6, string? firmware = "8.9.4.15000", int fiveWidth = 160, int sixWidth = 320,
        DateTime? since = null, Func<int, (int Five, int Six)>? perHour = null) => new()
    {
        Link = new LinkRecord
        {
            Id = "mesh", Kind = LinkKind.FabricMeshMlo, MeshFirmware = firmware,
            Upstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:10", DeviceName = "AP Parent", DeviceType = DeviceType.AccessPoint },
            Downstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:20", DeviceName = "AP Child", DeviceType = DeviceType.AccessPoint },
            Mlo = [new("6e", 5, six, 4_323_600, 4_323_600, sixWidth), new("na", 40, five, 2_161_800, 2_161_800, fiveWidth)],
        },
        From = T0, To = T1, MeshSignalSince = since,
        Mesh = Enumerable.Range(0, hours).Select(i =>
        {
            var (f, s) = perHour?.Invoke(i) ?? (five, six);
            return new MeshReading(T0.AddHours(i), f, 2_161_800, 2, "p1",
                [new MloRate("na", 40, fiveWidth, 2_161_800, f), new MloRate("6e", 5, sixWidth, 4_323_600, s)]);
        }).ToList(),
    };

    [Fact]
    public void MloSignalMismatch_AHealthySplitIsQuiet()
    {
        // 12 dB apart against 9 expected (6 for the band, 3 for 320 over 160 MHz on 8.9): 3 dB beyond.
        LanHealthDetectors.MloSignalMismatch(SigEv(-43, -55)).Should().BeNull();
        LanHealthDetectors.MloSignalMismatch(SigEv(-42, -57)).Should().BeNull("6 dB beyond");
    }

    [Fact]
    public void MloSignalMismatch_NamesTheWeakBandEitherWay()
    {
        LanHealthDetectors.MloSignalMismatch(SigEv(-43, -66)).Should().Be(
            "The 6 GHz link reads -66 dBm, 14 dB weaker against the 5 GHz link than the bands and widths explain. Check that link's antenna aim and what stands between the APs.");
        LanHealthDetectors.MloSignalMismatch(SigEv(-58, -55)).Should().Be(
            "The 5 GHz link reads -58 dBm, 12 dB weaker against the 6 GHz link than the bands and widths explain. Check that link's antenna aim and what stands between the APs.");
    }

    [Fact]
    public void MloSignalMismatch_FlagsAtTenDbBeyondNotNine()
    {
        LanHealthDetectors.MloSignalMismatch(SigEv(-43, -62)).Should().NotBeNull("19 apart, 10 beyond");
        LanHealthDetectors.MloSignalMismatch(SigEv(-43, -61)).Should().BeNull("18 apart, 9 beyond");
        LanHealthDetectors.MloSignalMismatch(SigEv(-52, -43)).Should().NotBeNull("6 GHz 9 dB above 5 GHz, 18 beyond the other way");
        LanHealthDetectors.MloSignalMismatch(SigEv(-43, -44)).Should().BeNull("1 apart, 8 short of expected");
    }

    [Fact]
    public void MloSignalMismatch_AddsTheWidthTermOnlyOnTheWidebandBasis()
    {
        // 16 dB apart: 10 beyond the band alone, 7 beyond band plus width.
        LanHealthDetectors.MloSignalMismatch(SigEv(-43, -59, firmware: "8.8.12.14000")).Should().NotBeNull("8.8 reads 20 MHz frames: no width term");
        LanHealthDetectors.MloSignalMismatch(SigEv(-43, -59, firmware: null)).Should().NotBeNull("an unknown version gets no width term");
        LanHealthDetectors.MloSignalMismatch(SigEv(-43, -59)).Should().BeNull();
        LanHealthDetectors.MloSignalMismatch(SigEv(-43, -59, sixWidth: 160)).Should().NotBeNull("equal widths: no width term");
        LanHealthDetectors.MloSignalMismatch(SigEv(-43, -59, fiveWidth: 80)).Should().BeNull("320 over 80 MHz: 6 dB width term, 4 beyond");
    }

    [Fact]
    public void MloSignalMismatch_ReadsMediansOverEnoughHoursOnTheCurrentBasis()
    {
        LanHealthDetectors.MloSignalMismatch(SigEv(-43, -66, hours: 5)).Should().BeNull("under 6 hours");
        LanHealthDetectors.MloSignalMismatch(SigEv(-43, -55, hours: 7, perHour: i => i == 3 ? (-43, -75) : (-43, -55))).Should().BeNull("one bad hour is not the median");
        LanHealthDetectors.MloSignalMismatch(SigEv(-43, -55, hours: 12, since: T0.AddHours(6), perHour: i => i < 6 ? (-33, -60) : (-43, -55)))
            .Should().BeNull("hours before the basis change are not read");
    }

    [Fact]
    public void MloSignalMismatch_NeedsBothA5And6GhzLink()
    {
        var ev = SigEv(-43, -66);
        var fiveOnly = new LinkEvidence { Link = ev.Link, From = T0, To = T1, Mesh = ev.Mesh.Select(m => m with { MloRates = m.MloRates!.Where(r => r.Radio == "na").ToList() }).ToList() };
        LanHealthDetectors.MloSignalMismatch(fiveOnly).Should().BeNull();
    }

    [Theory]
    [InlineData("8.9.4.15000", true)]
    [InlineData("8.9.0", true)]
    [InlineData("9.0.1", true)]
    [InlineData("8.8.12.14000", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void MeshSignalBasis_ReadsWidebandFrom89(string? version, bool expected) =>
        MeshSignalBasis.ReadsWideband(version).Should().Be(expected);

    [Fact]
    public void MloRates_LeaveOutAMemberThatMovedBandOrChannelInTheHour()
    {
        const string child = "aa:bb:cc:00:00:20";
        var link = MeshLink(mlo: [new("na", 40, -42, 0, 0, 160), new("6e", 5, -56, 0, 0, 320)]);
        LanHealthEvidenceBuilder.HourInputs Hour(params (DateTime, string, string)[] moved) => new()
        {
            Hour = T0,
            Devices =
            [
                (T0, child, InfluxFieldNames.UplinkMloField(0, "radio"), null, "na", null, T0),
                (T0, child, InfluxFieldNames.UplinkMloField(1, "radio"), null, "6e", null, T0),
            ],
            DevicePeaks =
            [
                (T0, child, InfluxFieldNames.UplinkMloField(0, "rx_rate_kbps"), 4_804_000),
                (T0, child, InfluxFieldNames.UplinkMloField(1, "rx_rate_kbps"), 4_804_000),
            ],
            DeviceFieldChanges = moved,
        };
        LanHealthEvidenceBuilder.MloRates(link, Hour()).Select(r => r.Radio).Should().Equal("na", "6e");
        // Member 0 carried the 6 GHz link for part of the hour: its 4.8 Gbps peak is not a 5 GHz reading.
        LanHealthEvidenceBuilder.MloRates(link, Hour((T0, child, InfluxFieldNames.UplinkMloField(0, "radio")))).Select(r => r.Radio).Should().Equal("6e");
        LanHealthEvidenceBuilder.MloRates(link, Hour((T0, child, InfluxFieldNames.UplinkMloField(1, "channel")))).Select(r => r.Radio).Should().Equal("na");
        LanHealthEvidenceBuilder.MloRates(link, Hour((T0, "aa:bb:cc:00:00:99", InfluxFieldNames.UplinkMloField(0, "radio")))).Should().HaveCount(2, "another AP's move");
    }

    [Fact]
    public void MloRateJson_RoundTrips()
    {
        var rates = new List<MloRate> { new("na", 40, 160, 2_161_800, -43), new("6e", 5, 320, 4_323_600, null) };
        MloRateJson.Deserialize(MloRateJson.Serialize(rates)).Should().Equal(rates);
        MloRateJson.Deserialize("[{\"R\":\"na\",\"C\":40,\"W\":160,\"K\":2161800}]").Should().Equal(new MloRate("na", 40, 160, 2_161_800)); // a row written before signal was stored
        MloRateJson.Serialize([]).Should().BeNull();
        MloRateJson.Deserialize("not json").Should().BeEmpty();
    }

    private static LinkIncident Relink(DateTime at, ExplainReason? why) =>
        new() { Start = at, End = at.AddSeconds(5), Kind = IncidentKind.Relink, Count = 1, Explained = why };

    private static LinkEvidence FailoverAndBack() => Ev(MeshLink(), s =>
        s.Mesh.AddRange([new(T0, -45, 866_000, 1, "p1"), new(T0.AddHours(1), -45, 866_000, 1, "p2"), new(T0.AddHours(2), -45, 866_000, 1, "p1")]));

    [Fact]
    public void Mesh_AParentChangeWhoseRelinksAreAllExplained_IsNotCounted()
    {
        // The parent rebooted in a rollout: the child failed over in one hour and came back in the next.
        var incidents = new[]
        {
            Relink(T0.AddHours(1).AddMinutes(59), ExplainReason.FirmwareRolloutWave),
            Relink(T0.AddHours(2).AddMinutes(3), ExplainReason.FirmwareRolloutWave),
        };
        LanHealthDetectors.Mesh(FailoverAndBack(), incidents).Select(f => f.Class).Should().NotContain("Mesh Parent Change");
    }

    [Fact]
    public void Mesh_AParentChangeWithAnUnexplainedRelink_StillCounts()
    {
        var incidents = new[]
        {
            Relink(T0.AddHours(1).AddMinutes(10), ExplainReason.FirmwareRolloutWave),
            Relink(T0.AddHours(1).AddMinutes(40), null),
            Relink(T0.AddHours(2).AddMinutes(3), ExplainReason.FirmwareRolloutWave),
        };
        LanHealthDetectors.Mesh(FailoverAndBack(), incidents).Single(f => f.Class == "Mesh Parent Change")
            .Body.Should().Be("The mesh backhaul switched parent APs 1 time in this window.");
    }

    [Fact]
    public void Mesh_AParentChangeWithNoRelinkSeen_StillCounts() =>
        LanHealthDetectors.Mesh(FailoverAndBack(), []).Single(f => f.Class == "Mesh Parent Change")
            .Body.Should().Be("The mesh backhaul switched parent APs 2 times in this window.");

    [Fact]
    public void RolloutAffected_TakesTheMeshChildThatFailedOverToAnotherParent()
    {
        // Back Yard is upgrading; Front Yard (and the AP behind it) now hang off Main Kitchen.
        LinkRecord Mesh(string up, string down) => new()
        {
            Id = $"{up}|{down}", Kind = LinkKind.FabricMesh,
            Upstream = new LinkEnd { DeviceMac = up, DeviceType = DeviceType.AccessPoint },
            Downstream = new LinkEnd { DeviceMac = down, DeviceType = DeviceType.AccessPoint },
        };
        const string backYard = "aa:bb:cc:00:00:01", kitchen = "aa:bb:cc:00:00:02", frontYard = "aa:bb:cc:00:00:03", behind = "aa:bb:cc:00:00:04";
        var topology = new LanHealthEngine.Topology { Links = [Mesh(kitchen, frontYard), Mesh(frontYard, behind)] };

        LanHealthEngine.RolloutAffected(backYard, topology, []).Should().BeEquivalentTo([backYard]);
        LanHealthEngine.RolloutAffected(backYard, topology, [frontYard]).Should().BeEquivalentTo([backYard, frontYard, behind]);
        LanHealthEngine.RolloutAffected(backYard, topology, [frontYard]).Should().NotContain(kitchen, "the new parent did not reboot");
    }

    [Fact]
    public void UniFiOsUpdate_ExplainsTheConsoleAndEveryDeviceBelowIt()
    {
        // A UniFi OS-only plan writes no step row; its downtime lives in the plan document.
        const string gw = "aa:bb:cc:00:00:01", ap = "aa:bb:cc:00:00:02", other = "aa:bb:cc:00:00:09";
        var topology = new LanHealthEngine.Topology
        {
            Devices = [new() { Mac = gw, Type = "udm" }, new() { Mac = ap, Type = "uap" }],
            Links = [new LinkRecord
            {
                Id = $"{gw}|{ap}", Kind = LinkKind.FabricWired,
                Upstream = new LinkEnd { DeviceMac = gw, DeviceType = DeviceType.Gateway },
                Downstream = new LinkEnd { DeviceMac = ap, DeviceType = DeviceType.AccessPoint },
            }],
        };
        var down = T0.AddMinutes(2);
        var doc = new NetworkOptimizer.Web.Services.Firmware.RolloutPlanDocument { IncludesUniFiOsUpdate = true, ConsoleMac = "AA:BB:CC:00:00:01" };
        doc.UniFiOsUpdate.WentDownAt = down;
        doc.UniFiOsUpdate.BackAt = down.AddMinutes(4);
        doc.UniFiOsUpdate.TargetVersion = "6.0.19";
        var plan = new NetworkOptimizer.Storage.Models.FirmwareRolloutPlan { PlanJson = System.Text.Json.JsonSerializer.Serialize(doc), StartedAt = T0, CompletedAt = down.AddMinutes(5) };

        var windows = LanHealthEngine.UniFiOsUpdateWindows([plan], topology, T0.AddHours(1)).ToList();

        windows.Select(w => w.DeviceMac).Should().BeEquivalentTo([gw, ap]).And.NotContain(other);
        windows.Should().OnlyContain(w => w.Reason == ExplainReason.FirmwareRolloutWave && w.Detail == "6.0.19");
        windows[0].Covers(down.AddSeconds(4), down.AddSeconds(15)).Should().BeTrue("a drop while the gateway reboots");
        windows[0].Covers(down.AddMinutes(20), down.AddMinutes(20)).Should().BeFalse();

        var serverHosted = new LanHealthEngine.Topology { Devices = [topology.Devices[1]], Links = topology.Links };
        LanHealthEngine.UniFiOsUpdateWindows([plan], serverHosted, T0.AddHours(1)).Should().BeEmpty("a UniFi OS Server host is not a gateway");

        doc.IncludesUniFiOsUpdate = false;
        plan.PlanJson = System.Text.Json.JsonSerializer.Serialize(doc);
        LanHealthEngine.UniFiOsUpdateWindows([plan], topology, T0.AddHours(1)).Should().BeEmpty("a Network app update only restarts the app");
    }

    [Fact]
    public void Mesh_NothingOnAWiredLink() => MeshClasses(Ev(Fabric())).Should().BeEmpty();

    [Fact]
    public void LinkDrops_CostLessWhenTheLinkIsNormallyIdle()
    {
        // Busy 09:00 to 17:00 UTC, idle otherwise, over two days of baseline.
        LinkHourSample H(int i) { var at = T0.AddHours(i); return new(at, null, null, at.Hour is >= 9 and < 17 ? 500e6 : 0, 0, null, null, null, null, null); }
        var utc = TimeZoneInfo.Utc;
        var profile = LanHealthScorer.UsageProfile(Enumerable.Range(-48, 48).Select(H), utc);
        LanHealthScorer.UsageWeight(profile, T0.AddHours(12), utc).Should().Be(1.0);
        LanHealthScorer.UsageWeight(profile, T0.AddHours(3), utc).Should().Be(LanHealthScorer.UsageWeightFloor);
        LanHealthScorer.UsageProfile(Enumerable.Range(0, 10).Select(H), utc).Should().BeNull("under a day of hours");
        LanHealthScorer.UsageWeight(null, T0.AddHours(3), utc).Should().Be(1.0);
    }

    [Fact]
    public void LinkDrops_NameDebounceWhenTheSwitchMissedDrops_AndFlagTheEeeTest()
    {
        LinkIncident Drop(int h, bool switchMissed)
        {
            var i = new LinkIncident { Start = T0.AddHours(h), End = T0.AddHours(h).AddSeconds(3), Kind = IncidentKind.Drop };
            i.SeenBy.Add(LinkSource.ApKernelLog);
            if (switchMissed) i.MissedBy.Add(LinkSource.SwitchLinkDownCount);
            return i;
        }
        var port = new PortConfig { LinkDebounce = "Auto", Eee = true };
        var ev = Ev(Fabric(port: port), s => s.Hours.AddRange(Enumerable.Range(0, 6).Select(i => Hour(i, meanIn: i < 4 ? 50_000 : 400e6))));
        var f = LanHealthDetectors.LinkDrops(ev, [Drop(1, true), Drop(2, true), Drop(3, false), Drop(5, false)], FindingText.Utc)!;
        f.Body.Should().Contain("Link Debounce: Auto, so the switch's own count can miss short drops");
        f.EeeTest.Should().BeTrue();
        f.IdleDrops.Should().BeTrue("three of four drops came in idle hours");
        var quiet = LanHealthDetectors.LinkDrops(Ev(Fabric(port: new PortConfig { LinkDebounce = "Off" })), [Drop(1, true), Drop(2, true), Drop(3, true)], FindingText.Utc)!;
        quiet.Body.Should().NotContain("Link Debounce");
        quiet.EeeTest.Should().BeFalse();
    }

    [Fact]
    public void SpeedKeepsDropping_IgnoresARunThatStartedWithASpeedSettingChange()
    {
        var link = Fabric(2500);
        // Two spells at 1G, each starting as the port's speed was set: the setting, not a drop.
        var hours = Enumerable.Range(0, 168).Select(i => (link.Id, T0.AddHours(i), i is >= 10 and < 40 or >= 100 and < 130 ? 1000 : 2500)).ToList();
        LanHealthReportBuilder.SpeedHistories([link], hours)[link.Id].DegradedEpisodes.Should().Be(2, "without the records every drop counts");
        var changes = new Dictionary<string, List<DateTime>> { [link.Id] = [T0.AddHours(10).AddMinutes(20), T0.AddHours(40), T0.AddHours(100).AddMinutes(45)] };
        LanHealthReportBuilder.SpeedHistories([link], hours, changes)[link.Id].DegradedEpisodes.Should().Be(0);
        // Set to 1 Gbps, but it fell to 100 Mbps for three hours inside the spell: that is still a drop.
        var fell = hours.Select(h => (h.Item1, h.Item2, h.Item2 >= T0.AddHours(20) && h.Item2 < T0.AddHours(23) ? 100 : h.Item3)).ToList();
        LanHealthReportBuilder.SpeedHistories([link], fell, changes)[link.Id].DegradedEpisodes.Should().Be(1);
        // A drop days after the setting went back to auto-negotiation is a drop.
        var later = hours.Select(h => (h.Item1, h.Item2, h.Item2 >= T0.AddHours(150) && h.Item2 < T0.AddHours(153) ? 1000 : h.Item3)).ToList();
        LanHealthReportBuilder.SpeedHistories([link], later, changes)[link.Id].DegradedEpisodes.Should().Be(1);
    }

    [Fact]
    public void SpeedKeepsDropping_APortSetByHandNow_LeavesOutItsTrailingRunAtThatSpeed()
    {
        var link = Fabric(1000, forced: true);
        var hours = Enumerable.Range(0, 48).Select(i => (link.Id, T0.AddHours(i), i >= 30 ? 1000 : 2500)).ToList();
        LanHealthReportBuilder.SpeedHistories([link], hours)[link.Id].DegradedEpisodes.Should().Be(0);
        LanHealthReportBuilder.SpeedHistories([Fabric(1000)], hours)[link.Id].DegradedEpisodes.Should().Be(1, "on auto-negotiation the fall to 1G is a drop");
    }

    [Fact]
    public void SpeedSettingChanges_ReadsSpeedAutonegAndProfileOnEitherPort_AndTheProfilesSpeed()
    {
        var link = Fabric(port: new PortConfig { PortProfileId = "prof" });
        var macById = new Dictionary<string, string> { ["sw"] = "aa:bb:cc:00:00:02", ["ap"] = "aa:bb:cc:00:00:03", ["other"] = "aa:bb:cc:00:00:09" };
        static string Field(string path) => $$"""[{"Path":"{{path}}","Label":"x","Old":"a","New":"b"}]""";
        var objects = new List<ConfigChangeObject>
        {
            new() { ChangeId = 1, Collection = "device", ObjectId = "sw", FieldsJson = Field("port_overrides[port_idx=5].speed") },
            new() { ChangeId = 2, Collection = "device", ObjectId = "sw", FieldsJson = Field("port_overrides[port_idx=5].autoneg") },
            new() { ChangeId = 3, Collection = "device", ObjectId = "ap", FieldsJson = Field("port_overrides[port_idx=1].portconf_id") },
            new() { ChangeId = 4, Collection = "portconf", ObjectId = "prof", FieldsJson = Field("speed") },
            new() { ChangeId = 5, Collection = "device", ObjectId = "sw", FieldsJson = Field("port_overrides[port_idx=6].speed") },
            new() { ChangeId = 6, Collection = "device", ObjectId = "other", FieldsJson = Field("port_overrides[port_idx=5].speed") },
            new() { ChangeId = 7, Collection = "portconf", ObjectId = "prof2", FieldsJson = Field("speed") },
            new() { ChangeId = 8, Collection = "device", ObjectId = "sw", FieldsJson = Field("port_overrides[port_idx=5].name") },
            new() { ChangeId = 9, Collection = "device", ObjectId = "sw", FieldsJson = "port_overrides[port_idx=5].speed: not json" },
        };
        var at = Enumerable.Range(1, 9).ToDictionary(i => i, i => T0.AddHours(i));
        LanHealthEngine.SpeedSettingChanges(link, at, objects, macById).Should().Equal(T0.AddHours(1), T0.AddHours(2), T0.AddHours(3), T0.AddHours(4));
    }
    [Fact]
    public void SpeedKeepsDropping_UsesConfigOptimizersWanCheckOnTheLinksHourlySpeeds()
    {
        var link = Fabric(2500);
        // Two drops to 1G, each held three hours, over a week of hourly minimums; a one-hour blip does not count.
        var hours = Enumerable.Range(0, 168).Select(i => (link.Id, T0.AddHours(i), i is >= 10 and < 13 or >= 50 and < 53 ? 1000 : i == 90 ? 100 : 2500)).ToList();
        var history = LanHealthReportBuilder.SpeedHistories([link], hours)[link.Id];
        history.DegradedEpisodes.Should().Be(2);
        var ev = new LinkEvidence { Link = link, SpeedHistory = history };
        LanHealthDetectors.SpeedKeepsDropping(ev, null)!.Body.Should().Be(
            "Dropped below its usual 2.5 Gbps 2 times in the last 7 days, as low as 1 Gbps, for about 6 hours in total. Set the port's speed to 2.5 Gbps instead of auto-negotiation. If it still drops, replace the cable.");
        LanHealthDetectors.SpeedKeepsDropping(new LinkEvidence { Link = Fabric(2500, forced: true), SpeedHistory = history }, null)!.Body
            .Should().EndWith("The port's speed is already set manually: check or replace the cable.");
        LanHealthDetectors.SpeedKeepsDropping(ev, new LinkFinding()).Should().BeNull("a link below its usual speed now is the downshift finding's");
    }
}