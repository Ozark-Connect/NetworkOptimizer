using FluentAssertions;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;
using static NetworkOptimizer.Storage.Services.MonitoringInfluxClient;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>
/// A client restarting relinks its access port several times in under a minute, often at a lower speed first. Link
/// Flapping counts that as one event, and still counts every drop of anything that does not look like a restart.
/// </summary>
public class LanHealthRestartTests
{
    private const string SwitchMac = "aa:bb:cc:00:00:02";
    private static readonly DateTime Now = new(2026, 1, 22, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Hour = Now.AddHours(-3);
    private static readonly IReadOnlyDictionary<(string, string), int> NoNames = new Dictionary<(string, string), int>();

    private static LinkRecord Port(LinkKind kind = LinkKind.Access, bool server = false, bool alwaysOn = false, bool gateway = false) => new()
    {
        Id = $"{SwitchMac}|4", Kind = kind, SpeedMbps = 2500, ServerOnPort = server, AlwaysOnClient = alwaysOn, ClientsBehind = 1, DevicesBehind = 2,
        Upstream = new LinkEnd
        {
            DeviceMac = SwitchMac, DeviceName = "Switch A", DeviceType = gateway ? DeviceType.Gateway : DeviceType.Switch,
            PortIdx = 4, IfName = gateway ? "eth3" : null,
        },
        Downstream = kind == LinkKind.Access ? new LinkEnd { DeviceName = "Desktop", IsUniFi = false }
            : new LinkEnd { DeviceMac = "aa:bb:cc:00:00:03", DeviceName = "Switch B", DeviceType = DeviceType.Switch, PortIdx = 1 },
    };

    // ---------- Fixtures: incidents as the detector reads them ----------

    /// <summary>A gateway port's timed drop.</summary>
    private static LinkIncident Drop(DateTime at, int speedAfter, double down = 3, double errors = 0, LinkSource seenBy = LinkSource.GatewaySwitchChip)
    {
        var i = new LinkIncident { Start = at, End = at.AddSeconds(down), Kind = IncidentKind.Drop, SpeedAfterMbps = speedAfter };
        i.SeenBy.Add(seenBy);
        i.Events.Add(new LinkEvent(at, at, LinkEventType.LinkDown, seenBy, LinkSide.Upstream));
        i.Events.Add(new LinkEvent(at.AddSeconds(down), at.AddSeconds(down), LinkEventType.LinkUp, seenBy, LinkSide.Upstream, SpeedMbps: speedAfter));
        i.Steps = [new DropStep(i.End, 1, speedAfter, errors)];
        return i;
    }

    /// <summary>A boot on a gateway port: three 3 s drops in half a minute, stepping up to full speed.</summary>
    private static List<LinkIncident> Boot(DateTime at, params int[] speeds) =>
        (speeds.Length > 0 ? speeds : [10, 100, 2500]).Select((s, n) => Drop(at.AddSeconds(n * 13), s)).ToList();

    /// <summary>A switch port's hourly relink with the readings its drops showed at.</summary>
    private static LinkIncident Relink(DateTime hour, params DropStep[] steps)
    {
        var i = new LinkIncident { Start = hour, End = hour.AddHours(1), Kind = IncidentKind.Relink, Count = steps.Sum(s => s.Count), Steps = [.. steps] };
        i.SeenBy.Add(LinkSource.SwitchLinkDownCount);
        return i;
    }

    private static LinkEvidence Evidence(LinkRecord link, IEnumerable<LinkIncident> incidents, double windowErrors = 0) => new()
    {
        Link = link, From = Now.AddHours(-48), To = Now, UsualSpeedMbps = 2500,
        TroubleSince = incidents.Select(i => i.Start).DefaultIfEmpty(Now).Min(),
        Upstream = new EndCounters { RxErrors = windowErrors, TxErrors = 0 },
    };

    private static LanHealthRestarts.Tally Tally(LinkRecord link, List<LinkIncident> incidents, double windowErrors = 0) =>
        LanHealthRestarts.Count(Evidence(link, incidents, windowErrors), incidents, incidents.Where(LanHealthRestarts.IsDrop).ToList());

    private static LinkFinding? Finding(LinkRecord link, List<LinkIncident> incidents, double windowErrors = 0) =>
        LanHealthDetectors.LinkDrops(Evidence(link, incidents, windowErrors), incidents, FindingText.Utc);

    private static List<LinkIncident> Boots(int n, TimeSpan apart, params int[] speeds) =>
        Enumerable.Range(0, n).SelectMany(k => Boot(Now.AddHours(-2) - apart * (n - 1 - k), speeds)).ToList();

    // ---------- Rules 1, 2 and 6: a restart counts once ----------

    [Fact]
    public void ARestart_CountsOnce_AndTwoOfThemAreNoFinding()
    {
        var two = Boots(2, TimeSpan.FromHours(4));

        two.Should().HaveCount(6, "six drops used to reach the access threshold");
        Tally(Port(gateway: true), two).Count.Should().Be(2);
        Finding(Port(gateway: true), two).Should().BeNull();
    }

    [Fact]
    public void SixRestarts_AreCappedAndQuiet_AndCountRestartsNotDrops()
    {
        var f = Finding(Port(gateway: true), Boots(6, TimeSpan.FromHours(4)))!;

        f.Points.Should().BeInRange(0.1, LanHealthDetectors.RestartPointsCap);
        f.Quiet.Should().BeTrue();
        f.Body.Should().StartWith("Restarts: 6 in 48h, back at 2.5 Gbps");
    }

    [Theory]
    [InlineData(120, 1)]
    [InlineData(121, 2)]
    public void DropsWithinTwoMinutes_AreOneBurst(int secondsApart, int expected)
    {
        var at = Hour.AddMinutes(5);
        Tally(Port(), [Relink(Hour, new DropStep(at, 1, 2500, 0), new DropStep(at.AddSeconds(secondsApart), 1, 2500, 0))]).Count.Should().Be(expected);
    }

    [Theory]
    [InlineData(4, 1)]
    [InlineData(5, 6)]
    public void ABurstOverFiveMinutes_CountsEveryDrop(int gaps, int expected)
    {
        // Every 75 s: four gaps are exactly 5 minutes, five are past it.
        var steps = Enumerable.Range(0, gaps + 1).Select(n => new DropStep(Hour.AddMinutes(5).AddSeconds(75 * n), 1, 2500, 0)).ToArray();
        Tally(Port(), [Relink(Hour, steps)]).Count.Should().Be(expected);
    }

    [Fact]
    public void ARestartAcrossTheHour_IsStillOne()
    {
        var before = Relink(Hour, new DropStep(Hour.AddMinutes(59).AddSeconds(40), 2, 1000, 0));
        var after = Relink(Hour.AddHours(1), new DropStep(Hour.AddMinutes(60).AddSeconds(10), 1, 2500, 0));
        Tally(Port(), [before, after]).Count.Should().Be(1);
    }

    [Fact]
    public void MixedDrops_CountRestartsOnceAndTheRestInFull_AndReadAsFlapping()
    {
        // Two restarts, and five lone 3 s drops at full speed an hour apart.
        List<LinkIncident> all = [.. Boots(2, TimeSpan.FromHours(12)), .. Enumerable.Range(3, 5).Select(h => Drop(Now.AddHours(-h).AddMinutes(20), 2500))];
        var f = Finding(Port(gateway: true), all)!;

        f.Body.Should().StartWith("Drops: 7 in 48h");
        f.Quiet.Should().BeFalse();
        f.Points.Should().BeGreaterThan(LanHealthDetectors.RestartPointsCap);
    }

    [Fact]
    public void ExplainedDrops_AreNeverCounted()
    {
        var boot = Boot(Hour.AddMinutes(5));
        foreach (var i in boot) i.Explained = ExplainReason.DeviceAsleep;
        Tally(Port(gateway: true), boot).Count.Should().Be(0);
    }

    // ---------- Rule 3: the speed it settles at ----------

    [Fact]
    public void ABootThatStartsAtOneGig_IsARestart() =>
        Tally(Port(), [Relink(Hour, new DropStep(Hour.AddMinutes(5), 3, 1000, 0), new DropStep(Hour.AddMinutes(5.5), 1, 2500, 0))]).Count.Should().Be(1);

    [Fact]
    public void ABurstThatSettlesBelowTheUsualSpeed_CountsEveryDrop() =>
        Tally(Port(), [Relink(Hour, new DropStep(Hour.AddMinutes(5), 3, 2500, 0), new DropStep(Hour.AddMinutes(5.5), 1, 1000, 0))]).Count.Should().Be(4);

    [Fact]
    public void ABurstWithNoSpeedReading_CountsEveryDrop() =>
        Tally(Port(), [Relink(Hour, new DropStep(Hour.AddMinutes(5), 4, null, 0))]).Count.Should().Be(4);

    // ---------- Rule 4: errors near the burst ----------

    [Fact]
    public void AnErrorHoursAway_DoesNotDisqualify() =>
        Tally(Port(), [ErrorBurst(Hour.AddHours(-12), Hour.AddHours(-12).AddMinutes(3)), Relink(Hour, new DropStep(Hour.AddMinutes(5), 4, 2500, 0))], windowErrors: 1)
            .Count.Should().Be(1);

    [Fact]
    public void AnErrorInTheBurst_CountsEveryDrop() =>
        Tally(Port(), [Relink(Hour, new DropStep(Hour.AddMinutes(5), 4, 2500, 1))], windowErrors: 1).Count.Should().Be(4);

    [Theory]
    [InlineData(60, 4)]
    [InlineData(61, 1)]
    public void AnErrorBurst_DisqualifiesWithinAMinute(int secondsAfter, int expected)
    {
        var at = Hour.AddMinutes(5);
        Tally(Port(), [Relink(Hour, new DropStep(at, 4, 2500, 0)), ErrorBurst(Hour, at.AddSeconds(secondsAfter))]).Count.Should().Be(expected);
    }

    [Fact]
    public void AnUntimedErrorBurst_DisqualifiesItsWholeHour() =>
        Tally(Port(), [Relink(Hour, new DropStep(Hour.AddMinutes(5), 4, 2500, 0)), ErrorBurst(Hour, null)]).Count.Should().Be(4);

    private static LinkIncident ErrorBurst(DateTime hour, DateTime? at)
    {
        var i = new LinkIncident { Start = hour, End = hour.AddHours(1), Kind = IncidentKind.ErrorBurst, Count = 1, ErrorsAt = at };
        i.SeenBy.Add(LinkSource.SnmpCounters);
        return i;
    }

    // ---------- Rule 5: short drops ----------

    [Fact]
    public void AShortBurstThatNeverChangesSpeed_CountsEveryDrop() =>
        Tally(Port(gateway: true), Boot(Hour.AddMinutes(5), 2500, 2500, 2500)).Count.Should().Be(3);

    [Fact]
    public void ALoneShortDrop_IsNotARestart()
    {
        var six = Enumerable.Range(3, 6).Select(h => Drop(Now.AddHours(-h), 2500)).ToList();
        Finding(Port(gateway: true), six)!.Quiet.Should().BeFalse();
    }

    [Fact]
    public void ALoneLongDrop_IsARestart()
    {
        var six = Enumerable.Range(3, 6).Select(h => Drop(Now.AddHours(-h), 2500, down: 45)).ToList();
        Finding(Port(gateway: true), six)!.Quiet.Should().BeTrue();
    }

    [Fact]
    public void ProbeLoss_StillDisqualifies()
    {
        var boot = Boot(Hour.AddMinutes(5));
        boot[1].SeenBy.Add(LinkSource.FabricProbe);
        Tally(Port(gateway: true), boot).Count.Should().Be(3);

        var loss = new LinkIncident { Start = Hour.AddMinutes(40), End = Hour.AddMinutes(41), Kind = IncidentKind.LossBurst };
        Tally(Port(gateway: true), [.. Boot(Hour.AddMinutes(5)), loss]).Count.Should().Be(3);
    }

    // ---------- Rule 7: too many restarts in a day ----------

    [Fact]
    public void FifteenRestartsInADay_AreRestarts_SixteenAreFlapping()
    {
        var fifteen = Finding(Port(gateway: true), Boots(15, TimeSpan.FromHours(1.5)))!;
        fifteen.Quiet.Should().BeTrue();

        var sixteen = Finding(Port(gateway: true), Boots(16, TimeSpan.FromHours(1.5)))!;
        sixteen.Quiet.Should().BeFalse();
        sixteen.Body.Should().StartWith("Drops: 48 in 48h");
        sixteen.Points.Should().BeGreaterThan(LanHealthDetectors.RestartPointsCap);
    }

    [Fact]
    public void SixteenRestartsSpreadPastADay_AreRestarts() =>
        Finding(Port(gateway: true), Boots(16, TimeSpan.FromHours(1.7)))!.Quiet.Should().BeTrue();

    // ---------- Scope ----------

    [Theory]
    [InlineData("server")]
    [InlineData("always-on")]
    [InlineData("fabric")]
    [InlineData("mesh")]
    public void OutsideAnEndClientsPort_EveryDropCounts(string which)
    {
        var link = which switch
        {
            "server" => Port(server: true),
            "always-on" => Port(alwaysOn: true),
            "fabric" => Port(LinkKind.FabricWired),
            _ => Port(LinkKind.FabricMesh),
        };
        var two = Boots(2, TimeSpan.FromHours(4));

        Tally(link, two).Count.Should().Be(6);
        var f = Finding(link, two)!;
        f.Body.Should().StartWith("Drops: 6 in 48h");
        f.Points.Should().BeGreaterThan(LanHealthDetectors.RestartPointsCap);
    }

    // ---------- Roll-up: timing the drops from raw readings ----------

    private static PortFieldStats S(double minute, string field, double v, string portId = "pt:4") =>
        LanHealthBurstLoad.Sample(Hour.AddMinutes(minute), SwitchMac, "Port 4", portId, field, v);

    private static LinkIncident HourRelink(double count, double errors = 0)
    {
        var i = new LinkIncident { Start = Hour, End = Hour.AddHours(1), Kind = IncidentKind.Relink, Count = count, AttachedErrors = errors };
        i.SeenBy.Add(LinkSource.SwitchLinkDownCount);
        if (errors > 0) i.Events.Add(new LinkEvent(Hour, Hour.AddHours(1), LinkEventType.ErrorBurst, LinkSource.SnmpCounters, LinkSide.Upstream, Count: errors));
        return i;
    }

    /// <summary>A boot on a switch port: three drops in one poll at 1 GbE, a fourth in the next at 2.5 GbE.</summary>
    private static List<PortFieldStats> BootReadings() =>
    [
        S(10, InfluxFieldNames.LinkDownCount, 7), S(10.5, InfluxFieldNames.LinkDownCount, 10), S(11, InfluxFieldNames.LinkDownCount, 11), S(11.5, InfluxFieldNames.LinkDownCount, 11),
        S(10, InfluxFieldNames.LinkSpeedMbps, 2500), S(10.5, InfluxFieldNames.LinkSpeedMbps, 1000), S(11, InfluxFieldNames.LinkSpeedMbps, 2500), S(11.5, InfluxFieldNames.LinkSpeedMbps, 2500),
    ];

    private static bool Attach(List<LinkIncident> incidents, List<PortFieldStats> samples, LinkRecord? link = null) =>
        LanHealthRestarts.AttachSteps(link ?? Port(), incidents, samples, NoNames, Hour, Hour.AddHours(1));

    [Fact]
    public void Steps_AreTheReadingsThatRose_WithTheSpeedAfterEach()
    {
        List<LinkIncident> incidents = [HourRelink(4)];

        Attach(incidents, BootReadings()).Should().BeTrue();

        incidents.Should().ContainSingle();
        incidents[0].Count.Should().Be(4, "the hour's own count does not change");
        incidents[0].Steps.Should().Equal(new DropStep(Hour.AddMinutes(10.5), 3, 1000, 0), new DropStep(Hour.AddMinutes(11), 1, 2500, 0));
        Tally(Port(), incidents).Count.Should().Be(1);
    }

    [Fact]
    public void ADropAtTheEndOfTheHour_ReadsTheSpeedAfterIt()
    {
        List<LinkIncident> incidents = [HourRelink(1)];
        Attach(incidents, [S(59, InfluxFieldNames.LinkDownCount, 1), S(59.8, InfluxFieldNames.LinkDownCount, 2), S(60.3, InfluxFieldNames.LinkSpeedMbps, 2500),
            S(60.3, InfluxFieldNames.LinkDownCount, 5)]);
        incidents[0].Steps.Should().Equal(new DropStep(Hour.AddMinutes(59.8), 1, 2500, 0));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ADropOnTheFirstReadingOfTheHour_IsTimed(int hourCount)
    {
        // The hour may count that drop (link_down_count and a later one) or miss it.
        List<LinkIncident> incidents = [HourRelink(hourCount)];
        Attach(incidents, [S(-0.9, InfluxFieldNames.LinkDownCount, 6), S(0.1, InfluxFieldNames.LinkDownCount, 7), S(0.1, InfluxFieldNames.LinkSpeedMbps, 2500),
            .. hourCount == 4 ? BootReadings() : []]).Should().BeTrue();
        incidents[0].Steps!.Sum(s => s.Count).Should().Be(hourCount);
        incidents[0].Steps![0].At.Should().Be(Hour.AddMinutes(hourCount == 1 ? 0.1 : 10.5));
    }

    [Fact]
    public void AChangeBeforeTheHour_IsNotOneOfItsDrops()
    {
        List<LinkIncident> incidents = [HourRelink(1)];
        Attach(incidents, [S(-1.5, InfluxFieldNames.LastChange, 1), S(-1, InfluxFieldNames.LastChange, 2), S(0.1, InfluxFieldNames.LastChange, 3)]).Should().BeTrue();
        incidents[0].Steps!.Select(s => s.At).Should().Equal(Hour.AddMinutes(0.1));
    }

    [Fact]
    public void ReadingsThatDoNotAddUp_LeaveTheDropsUntimed()
    {
        List<LinkIncident> incidents = [HourRelink(9)];
        Attach(incidents, BootReadings()).Should().BeFalse();
        incidents[0].Steps.Should().BeNull();
    }

    [Fact]
    public void ASwitchWithoutLinkDownCount_TimesFromLastChange_AndKeepsItsCountOfOne()
    {
        List<LinkIncident> incidents = [HourRelink(1)];
        Attach(incidents, [S(10, InfluxFieldNames.LastChange, 100), S(10.5, InfluxFieldNames.LastChange, 5000), S(11, InfluxFieldNames.LastChange, 8000),
            S(11.1, InfluxFieldNames.LinkSpeedMbps, 2500)]).Should().BeTrue();
        incidents[0].Steps!.Select(s => s.Count).Should().Equal(1, 0);
        Tally(Port(), incidents).Count.Should().Be(1);
    }

    [Fact]
    public void ALinkDownCountThatDidNotMove_LeavesLastChangeToTimeTheDrop()
    {
        List<LinkIncident> incidents = [HourRelink(1)];
        Attach(incidents, [S(10, InfluxFieldNames.LinkDownCount, 7), S(11, InfluxFieldNames.LinkDownCount, 7),
            S(10, InfluxFieldNames.LastChange, 100), S(10.5, InfluxFieldNames.LastChange, 5000), S(11, InfluxFieldNames.LinkSpeedMbps, 2500)]).Should().BeTrue();
        incidents[0].Steps.Should().Equal(new DropStep(Hour.AddMinutes(10.5), 1, 2500, 0));
    }

    [Fact]
    public void WithNoLastChange_TimesFromTheReturnToUp()
    {
        List<LinkIncident> incidents = [HourRelink(1)];
        Attach(incidents, [S(10, "oper_status", 1), S(10.1, "oper_status", 2), S(10.6, "oper_status", 1), S(10.7, InfluxFieldNames.LinkSpeedMbps, 2500)]).Should().BeTrue();
        incidents[0].Steps.Should().Equal(new DropStep(Hour.AddMinutes(10.6), 1, 2500, 0));
    }

    [Fact]
    public void ErrorsBesideTheDrop_StayOnIt()
    {
        List<LinkIncident> incidents = [HourRelink(4, errors: 6)];
        Attach(incidents, [.. BootReadings(), S(10.5, "errors_in", 2, "4"), S(11, "errors_in", 8, "4")]);

        incidents.Should().ContainSingle().Which.AttachedErrors.Should().Be(6);
        incidents[0].Steps!.Sum(s => s.Errors).Should().Be(6);
        Tally(Port(), incidents).Count.Should().Be(4);
    }

    [Fact]
    public void ErrorsAtAnotherTimeInTheHour_BecomeTheirOwnErrorBurst()
    {
        List<LinkIncident> incidents = [HourRelink(4, errors: 6)];
        Attach(incidents, [.. BootReadings(), S(40, "errors_in", 2, "4"), S(40.5, "errors_in", 8, "4")]);

        var relink = incidents.Single(i => i.Kind == IncidentKind.Relink);
        relink.AttachedErrors.Should().Be(0);
        var burst = incidents.Single(i => i.Kind == IncidentKind.ErrorBurst);
        burst.Count.Should().Be(6, "Link Errors still scores them");
        burst.ErrorsAt.Should().Be(Hour.AddMinutes(40.5));
        LanHealthBurstLoad.SideOf(burst).Should().Be(LinkSide.Upstream);
        Tally(Port(), incidents, windowErrors: 6).Count.Should().Be(1);
    }

    [Fact]
    public void ErrorsWithNoReadingToPlaceThem_CountAgainstTheDrop()
    {
        List<LinkIncident> incidents = [HourRelink(4, errors: 6)];
        Attach(incidents, BootReadings());
        incidents.Should().ContainSingle().Which.AttachedErrors.Should().Be(6);
        Tally(Port(), incidents).Count.Should().Be(4);
    }

    [Fact]
    public void TransmitErrorsBesideTheDrop_Disqualify_AndAGatewaysSnmpCountNever()
    {
        List<PortFieldStats> samples = [.. BootReadings(), S(10.5, "errors_out", 0, "4"), S(11, "errors_out", 3, "4")];
        List<LinkIncident> onSwitch = [HourRelink(4)], onGateway = [HourRelink(4)];

        Attach(onSwitch, samples);
        Tally(Port(), onSwitch).Count.Should().Be(4);
        Attach(onGateway, samples, Port(gateway: true));
        Tally(Port(gateway: true), onGateway).Count.Should().Be(1);
    }

    [Fact]
    public void AGatewaysTimedDrops_GetTheirErrorsPlaced()
    {
        var boot = Boot(Hour.AddMinutes(10));
        foreach (var i in boot) i.Steps = null;
        boot[0].AttachedErrors = 2;
        boot[0].Events.Add(new LinkEvent(Hour, Hour.AddHours(1), LinkEventType.ErrorBurst, LinkSource.PortTableCounters, LinkSide.Upstream, Count: 2));

        Attach(boot, [S(50, InfluxFieldNames.PortRxErrors, 0), S(50.5, InfluxFieldNames.PortRxErrors, 2)], Port(gateway: true)).Should().BeTrue();

        boot.Where(i => i.Kind == IncidentKind.Drop).Should().OnlyContain(i => i.Steps!.Count == 1 && i.AttachedErrors == 0);
        boot.Single(i => i.Kind == IncidentKind.ErrorBurst).Count.Should().Be(2);
        Tally(Port(gateway: true), boot, windowErrors: 2).Count.Should().Be(1);
    }

    [Theory]
    [InlineData("fabric")]
    [InlineData("server")]
    [InlineData("explained")]
    [InlineData("too many")]
    public void NothingIsTimed(string which)
    {
        var link = which switch { "fabric" => Port(LinkKind.FabricWired), "server" => Port(server: true), _ => Port() };
        var relink = HourRelink(which == "too many" ? LanHealthRestarts.MaxSteps + 1 : 4);
        if (which == "explained") relink.Explained = ExplainReason.DeviceAsleep;
        Attach([relink], BootReadings(), link).Should().BeFalse();
        relink.Steps.Should().BeNull();
    }

    // ---------- Storage ----------

    [Fact]
    public void Steps_RoundTripThroughStorage_AndHoursStoredWithoutThemStillRead()
    {
        var relink = Relink(Hour, new DropStep(Hour.AddMinutes(5), 3, 1000, 2), new DropStep(Hour.AddMinutes(6), 1, null, 0));
        LanHealthIncidentJson.Deserialize(LanHealthIncidentJson.Serialize([relink])).Single().Steps.Should().Equal(relink.Steps);

        relink.Steps = null;
        var json = LanHealthIncidentJson.Serialize([relink]);
        json.Should().NotContain("\"St\"");
        LanHealthIncidentJson.Deserialize(json).Single().Steps.Should().BeNull();
    }

    [Fact]
    public void AStoredBoot_StillReadsAsARestart()
    {
        var back = LanHealthIncidentJson.Deserialize(LanHealthIncidentJson.Serialize(Boot(Hour.AddMinutes(5))));
        Tally(Port(gateway: true), back).Count.Should().Be(1);
    }
}