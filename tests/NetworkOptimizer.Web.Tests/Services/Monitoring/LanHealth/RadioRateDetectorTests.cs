using FluentAssertions;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>Mesh Rate Drop, MLO Link Rate Drop, and AP Rate Drop: one detector over a radio's mesh uplink and its clients at matched signal.</summary>
public class RadioRateDetectorTests
{
    private const string Ap = "aa:bb:cc:00:00:20";
    private const string Other = "aa:bb:cc:00:00:30";
    private const string Phone = "00:11:22:33:44:01";
    private const string Laptop = "00:11:22:33:44:02";
    private const string Tablet = "00:11:22:33:44:03";
    private static readonly DateTime Now = new(2026, 12, 12, 21, 0, 0, DateTimeKind.Utc);
    private static readonly RadioBand Six = RadioBand.Band6GHz;

    private static RadioClientHour Hour(DateTime at, string ap, string client, long kbps, int samples = 40, int bucket = -58, int width = 160, int? channel = 37) =>
        new(at, ap, Six, client, width, channel, new Dictionary<int, (long, int)> { [bucket] = (kbps, samples) });

    /// <summary>The client's normal on the other AP: two hours a day at 2400 Mbps over the reference window.</summary>
    private static IEnumerable<RadioClientHour> Reference(string client, int days = 20) =>
        Enumerable.Range(1, days).SelectMany(d => new[] { 10, 14 }.Select(h => Hour(Now.Date.AddDays(-d).AddHours(h), Other, client, 2_400_000, 20)));

    /// <summary>A 6 GHz uplink at 4.3 Gbps, with <paramref name="kbps"/> overriding hours, and a 5 GHz partner at its normal.</summary>
    private static List<RadioUplinkHour> Uplink(Func<DateTime, long?> kbps, int days = 12)
    {
        var hours = Enumerable.Range(0, days * 24).Select(i => Now.AddHours(-days * 24 + i)).ToList();
        return hours.Select(h => new RadioUplinkHour(h, Ap, Six, 5, 320, kbps(h) ?? 4_323_600))
            .Concat(hours.Select(h => new RadioUplinkHour(h, Ap, RadioBand.Band5GHz, 40, 160, 2_161_800))).ToList();
    }

    [Fact]
    public void UplinkLowAndAClientLowTheSameDay_IsOneFinding_StartingWhereTheUplinkRunDid()
    {
        var faultFrom = Now.Date.AddDays(-2).AddHours(20);
        var uplink = Uplink(h => h >= faultFrom ? 1_900_000 : null);
        var clients = Reference(Phone).Append(Hour(Now.Date.AddHours(15), Ap, Phone, 1_185_000, 38)).ToList();

        var f = RadioRateDetector.Detect(clients, uplink, [], Now).Should().ContainSingle().Subject;
        f.Band.Should().Be(Six);
        f.Start.Should().Be(faultFrom);
        f.ClearedAt.Should().BeNull();
        f.UplinkShare.Should().BeApproximately(0.44, 0.01);
        f.UplinkPartnersAtNormal.Should().Equal(RadioBand.Band5GHz);
        f.Clients.Should().ContainSingle().Which.Share.Should().BeApproximately(0.49, 0.01);
    }

    [Fact]
    public void UplinkBackAtItsNormal_ClearsTheFinding_WithoutWaitingForTheClient()
    {
        var faultFrom = Now.Date.AddDays(-2).AddHours(20);
        var fixedAt = Now.Date.AddHours(19);
        var uplink = Uplink(h => h >= faultFrom && h < fixedAt ? 1_900_000 : null);
        var clients = Reference(Phone).Append(Hour(Now.Date.AddHours(15), Ap, Phone, 1_185_000, 38)).ToList();

        RadioRateDetector.Detect(clients, uplink, [], Now).Single().ClearedAt.Should().Be(fixedAt);
    }

    /// <summary>Low from 9 AM to 2 PM today, then <paramref name="after"/> up to now (the 8 PM hour is the latest).</summary>
    private static RadioRateFinding PartRecovered(Func<DateTime, long?> after, IReadOnlyList<RadioClientHour>? clients = null, DateTime? now = null) =>
        RadioRateDetector.Detect(clients ?? [], Uplink(h => h < Now.Date.AddHours(9) ? null : h < Now.Date.AddHours(14) ? 1_600_000 : after(h)), [], now ?? Now)
            .Should().ContainSingle().Subject;

    [Fact]
    public void UplinkHoldingNearNormal_StaysOpen_ButItsTextEndsTheDropAndGivesTheRateNow()
    {
        var f = PartRecovered(_ => 3_300_000);
        f.ClearedAt.Should().BeNull("it is still short of normal, so clearing it would hide that");
        f.UplinkHold!.From.Should().Be(Now.Date.AddHours(14));
        RadioRateText.Body(f, FindingText.Utc, Now).Split('\n').Should().Equal(
            $"Degraded: {FindingText.Utc.Time(Now.Date.AddHours(9))} - {FindingText.Utc.Time(Now.Date.AddHours(14))} (5 hours)",
            "6 GHz mesh low: 1.6 Gbps, 37% of normal 4.3 Gbps",
            "6 GHz mesh now: 3.3 Gbps, 76% of normal",
            "5 GHz mesh: normal");
    }

    [Theory]
    [InlineData(2_500_000, 14)] // above half but well short of normal: still degraded
    [InlineData(3_300_000, 19)] // near normal for two hours only
    public void UplinkNotHeldNearNormal_ReadsDegradedSince(long kbps, int from)
    {
        var f = PartRecovered(h => h.Hour >= from ? kbps : 2_500_000);
        f.UplinkHold.Should().BeNull();
        RadioRateText.Body(f, FindingText.Utc, Now).Should().StartWith($"Degraded since {FindingText.Utc.Time(Now.Date.AddHours(9))}")
            .And.NotContain(" now:").And.NotContain(" low:");
    }

    [Fact]
    public void UplinkThatDropsAgainBeforeItClears_IsTheSameFinding_DegradedSinceItsFirstDrop()
    {
        var f = PartRecovered(h => h.Hour >= 18 ? 1_600_000 : 3_300_000);
        f.Start.Should().Be(Now.Date.AddHours(9));
        f.ClearedAt.Should().BeNull();
        f.UplinkHold.Should().BeNull();
    }

    [Theory]
    [InlineData(3_300_000, 14)] // near normal from 2 PM: the span it showed while open
    [InlineData(2_500_000, 19)] // short of normal until the hour it cleared
    public void ClearedFinding_EndsTheDropWhereTheUplinkCameBackNearNormal(long before, int endHour)
    {
        var f = PartRecovered(h => h.Hour >= 19 ? null : before);
        f.ClearedAt.Should().Be(Now.Date.AddHours(19), "when it clears does not move");
        var body = RadioRateText.Body(f, FindingText.Utc, Now);
        body.Should().StartWith($"Degraded: {FindingText.Utc.Time(Now.Date.AddHours(9))} - {FindingText.Utc.Time(Now.Date.AddHours(endHour))} (");
        body.Should().Contain("6 GHz mesh: 1.6 Gbps").And.NotContain(" now:");
    }

    [Fact]
    public void UplinkWithNoRecentHour_ClaimsNoRateNow() =>
        PartRecovered(_ => 3_300_000, now: Now.AddHours(2)).UplinkHold.Should().BeNull();

    [Theory]
    [InlineData(3_020_000, 14, false)] // just under 70%
    [InlineData(3_030_000, 14, true)]  // just over
    [InlineData(3_300_000, 18, true)]  // the third hour in a row
    public void UplinkHold_StartsAt70PercentForThreeHours(long kbps, int from, bool held) =>
        (PartRecovered(h => h.Hour >= from ? kbps : 2_500_000).UplinkHold != null).Should().Be(held);

    /// <summary>Five low hours <paramref name="daysAgo"/> days before now, then <paramref name="after"/> of normal ever since.</summary>
    private static RadioRateFinding? StuckAfterADrop(double after, double daysAgo)
    {
        var drop = Now.AddHours(-Math.Round(daysAgo * 24));
        return RadioRateDetector.Detect([], Uplink(h => h < drop ? null : h < drop.AddHours(5) ? 1_600_000 : (long)(4_323_600 * after), days: 25), [], Now).SingleOrDefault();
    }

    [Theory]
    [InlineData(0.78)]
    [InlineData(0.55)]
    [InlineData(0.36)]
    public void UplinkStuckShortOfNormal_StaysOpenAgainstItsNormalBeforeTheDrop_For14Days(double stuckAt)
    {
        foreach (var days in new[] { 5, 9, 11, 13.9 })
        {
            var f = StuckAfterADrop(stuckAt, days);
            f.Should().NotBeNull($"{days} days in");
            f!.ClearedAt.Should().BeNull($"{days} days in, nothing got better");
            f.UplinkNormalKbps.Should().Be(4_323_600);
        }
        var over = StuckAfterADrop(stuckAt, 16)!;
        over.ClearedAt.Should().Be(Now.AddDays(-2), "after 14 days the lower rate is its normal");
        StuckAfterADrop(stuckAt, 22).Should().BeNull("a cleared finding leaves after 7 days");
    }

    [Fact]
    public void UplinkStuckShortOfNormal_ShowsTheRateNowAgainstTheNormalBeforeTheDrop() =>
        RadioRateText.Body(StuckAfterADrop(0.78, 10)!, FindingText.Utc, Now).Should().Contain("6 GHz mesh now: 3.4 Gbps, 78% of normal");

    [Fact]
    public void UplinkBackAfterDaysShortOfNormal_Clears_WhenItIsReallyBack()
    {
        var drop = Now.Date.AddDays(-9).AddHours(9);
        var back = Now.Date.AddDays(-1).AddHours(12);
        RadioRateDetector.Detect([], Uplink(h => h < drop || h >= back ? null : h < drop.AddHours(5) ? 1_600_000 : 3_300_000, days: 25), [], Now)
            .Should().ContainSingle().Which.ClearedAt.Should().Be(back);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(8)]
    [InlineData(11)]
    public void BothBandsLowForDays_IsNeitherBandsOwnDrop(int daysAgo)
    {
        var moved = Now.Date.AddDays(-daysAgo).AddHours(9);
        var uplink = Uplink(_ => null, days: 25).Select(u => u.Hour < moved ? u : u with { PeakKbps = (long)(u.PeakKbps * 0.45) }).ToList();
        RadioRateDetector.Detect([], uplink, [], Now).Should().BeEmpty();
    }

    [Theory]
    [InlineData(100, 1)] // one hour while it is stuck
    [InlineData(0, 3)]   // the hours that confirm the drop
    public void UplinkStuckShortOfNormal_StaysOpen_WhenHoursNameNoChannel(int from, int hours)
    {
        var drop = Now.Date.AddDays(-6).AddHours(9);
        var uplink = Uplink(h => h < drop ? null : h < drop.AddHours(5) ? 1_600_000 : 3_300_000, days: 25)
            .Select(u => u.Band == Six && u.Hour >= drop.AddHours(from) && u.Hour < drop.AddHours(from + hours) ? u with { Channel = null } : u).ToList();
        RadioRateDetector.Detect([], uplink, [], Now).Should().ContainSingle().Which.ClearedAt.Should().BeNull();
    }

    [Fact]
    public void ADropOnANewChannel_IsHeldToo_WhileOneOnTheOldChannelNeverCameBack()
    {
        var first = Now.Date.AddDays(-12).AddHours(9);
        var moved = first.AddDays(3);
        var second = Now.Date.AddDays(-5).AddHours(9);
        var uplink = Uplink(h => h < first || h >= moved && h < second ? null : h < first.AddHours(5) || h >= second && h < second.AddHours(5) ? 1_600_000 : 3_300_000, days: 25)
            .Select(u => u.Band == Six && u.Hour >= moved ? u with { Channel = 37 } : u).ToList();
        var f = RadioRateDetector.Detect([], uplink, [], Now).Should().ContainSingle().Subject;
        f.Start.Should().Be(second);
        f.ClearedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(16)]
    public void OneLowHourAfterAFindingCleared_DoesNotReopenIt(int daysAgo)
    {
        var drop = Now.Date.AddDays(-daysAgo).AddHours(9);
        var found = RadioRateDetector.Detect([], Uplink(h => h >= drop && h < drop.AddHours(5) || h == Now.AddHours(-2) ? 1_600_000 : null, days: 25), [], Now);
        if (daysAgo > 7) found.Should().BeEmpty();
        else found.Should().ContainSingle().Which.ClearedAt.Should().Be(drop.AddHours(5));
    }

    [Fact]
    public void PartnerStuckShortOfNormalForDays_DoesNotHideADropOnTheOtherBand()
    {
        var drop = Now.Date.AddDays(-8).AddHours(9);
        var uplink = Uplink(h => h < drop ? null : h < drop.AddHours(5) ? 1_600_000 : 3_300_000, days: 25)
            .Select(u => u.Band == RadioBand.Band5GHz && u.Hour >= Now.Date.AddHours(9) ? u with { PeakKbps = 600_000 } : u).ToList();
        RadioRateDetector.Detect([], uplink, [], Now).Select(f => f.Band).Should().BeEquivalentTo([Six, RadioBand.Band5GHz]);
    }

    [Fact]
    public void UplinkHold_StartsOverAfterAnHourWithNoReading()
    {
        var gap = Now.Date.AddHours(16);
        var uplink = Uplink(h => h < Now.Date.AddHours(9) ? null : h < Now.Date.AddHours(14) ? 1_600_000 : 3_300_000).Where(h => h.Hour != gap).ToList();
        RadioRateDetector.Detect([], uplink, [], Now).Single().UplinkHold!.From.Should().Be(gap.AddHours(1));
    }

    [Fact]
    public void ClearedFindingItsClientsConfirmed_EndsWhereTheyCameBack_NotWhereTheUplinkDid()
    {
        var low = Now.Date.AddDays(-1);
        var uplink = Uplink(h => h >= low.AddHours(9) && h < low.AddHours(14) ? 1_600_000 : null);
        var back = Now.Date.AddHours(11);
        var clients = Reference(Phone).Concat(Reference(Laptop)).Concat(new[] { Phone, Laptop }.SelectMany(c => new[]
            { Hour(low.AddHours(10), Ap, c, 1_185_000), Hour(back, Ap, c, 2_400_000) })).ToList();
        var f = RadioRateDetector.Detect(clients, uplink, [], Now).Should().ContainSingle().Subject;
        f.ClearedAt.Should().Be(back);
        f.DropEndedAt.Should().Be(back);
    }

    [Fact]
    public void ClientsThatConfirmedItToo_KeepItDegraded_WhileTheUplinkHoldsNearNormal()
    {
        var clients = Reference(Phone).Concat(Reference(Laptop))
            .Append(Hour(Now.Date.AddHours(10), Ap, Phone, 1_185_000)).Append(Hour(Now.Date.AddHours(10), Ap, Laptop, 1_185_000)).ToList();
        PartRecovered(_ => 3_300_000, clients).UplinkHold.Should().BeNull();
    }

    [Fact]
    public void ADropAfterAnEarlierOneCleared_IsANewFinding_WithItsOwnStartAndFirmware()
    {
        var firstFrom = Now.Date.AddDays(-4).AddHours(12);
        var firstFixed = Now.Date.AddDays(-2).AddHours(12);
        var againFrom = Now.Date.AddHours(9);
        var uplink = Uplink(h => (h >= firstFrom && h < firstFixed) || h >= againFrom ? 1_900_000 : null);
        RadioFirmwareChange[] firmware =
        [
            new(Ap, firstFrom.AddHours(-1), "8.8.16", "8.9.3"),
            new(Ap, firstFixed.AddHours(-1), "8.9.3", "8.8.16"),
            new(Ap, againFrom.AddHours(-1), "8.8.16", "8.9.3"),
        ];

        var f = RadioRateDetector.Detect([], uplink, firmware, Now).Should().ContainSingle().Subject;
        f.Start.Should().Be(againFrom);
        f.ClearedAt.Should().BeNull();
        f.FirmwareBefore!.At.Should().Be(againFrom.AddHours(-1));
    }

    [Fact]
    public void UplinkSendingAtHalfRate_WhileItStillReceivesAtFullRate_IsAFinding()
    {
        var faultFrom = Now.Date.AddDays(-2).AddHours(20);
        var hours = Enumerable.Range(0, 12 * 24).Select(i => Now.AddHours(-12 * 24 + i)).ToList();
        var uplink = hours.Select(h => new RadioUplinkHour(h, Ap, Six, 5, 320, h >= faultFrom ? 1_850_000 : 4_340_000))
            .Concat(hours.Select(h => new RadioUplinkHour(h, Ap, Six, 5, 320, 4_500_000, Receive: true)))
            .Concat(hours.Select(h => new RadioUplinkHour(h, Ap, RadioBand.Band5GHz, 40, 160, 1_930_000)))
            .ToList();

        var f = RadioRateDetector.Detect([], uplink, [], Now).Should().ContainSingle().Subject;
        f.Band.Should().Be(Six);
        f.Start.Should().Be(faultFrom);
        f.UplinkShare.Should().BeApproximately(0.43, 0.01);
        f.UplinkKbps.Should().Be(1_850_000);
        f.UplinkNormalKbps.Should().Be(4_340_000, "each direction is judged against its own normal");
    }

    [Fact]
    public void BackhaulRateHours_JudgesEachMloLinkPerDirection_AndSkipsAMemberThatMoved()
    {
        var link = new LinkRecord
        {
            Id = "mesh", Kind = LinkKind.FabricMeshMlo,
            Upstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:10" },
            Downstream = new LinkEnd { DeviceMac = Ap },
            Mlo = [new("6e", 5, -55, 4_804_000, 4_804_000, 320), new("na", 40, -42, 2_161_800, 2_161_800, 160)],
            MeshRadio = "6e",
        };
        var at = Now.AddHours(-1);
        var rows = new List<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.MeshUplinkRateHour>
        {
            new(at, Ap, 0, "na", 40, false, 1_930_000, 2_130_000),
            new(at, Ap, 1, "6e", 5, false, 1_850_000, 4_500_000),
            new(at, Ap, -1, null, null, false, 3_780_000, 6_630_000),
            new(at.AddHours(-1), Ap, 1, "6e", 37, true, 900_000, 900_000),
            new(at, Other, 0, "na", 40, false, 1_000_000, 1_000_000),
            new(at.AddHours(-2), Ap, -1, null, null, false, 6_200_000, 6_600_000),
        };

        var hours = LanHealthDetectors.BackhaulRateHours(link, rows);

        hours.Should().HaveCount(4, "the summed uplink fields (even in an hour with no link fields), the moved member, and another AP's rows stay out");
        hours.Should().ContainSingle(h => h.Band == Six && !h.Receive).Which.Should().Match<RadioUplinkHour>(h => h.PeakKbps == 1_850_000 && h.WidthMhz == 320);
        hours.Should().ContainSingle(h => h.Band == Six && h.Receive).Which.PeakKbps.Should().Be(4_500_000);
    }

    [Fact]
    public void BackhaulRateHours_ASingleRadioUplink_UsesItsOwnFieldsOnItsBand()
    {
        var link = new LinkRecord
        {
            Id = "mesh", Kind = LinkKind.FabricMesh,
            Upstream = new LinkEnd { DeviceMac = "aa:bb:cc:00:00:10" },
            Downstream = new LinkEnd { DeviceMac = Ap },
            MeshRadio = "na",
        };
        var rows = new List<NetworkOptimizer.Storage.Services.MonitoringInfluxClient.MeshUplinkRateHour>
        {
            new(Now, Ap, -1, null, null, false, 720_000, null),
        };

        LanHealthDetectors.BackhaulRateHours(link, rows).Should().ContainSingle()
            .Which.Should().Be(new RadioUplinkHour(Now, Ap, RadioBand.Band5GHz, null, null, 720_000));
    }

    [Fact]
    public void OneClientLowOnOneDay_WithNoUplink_RaisesNothing()
    {
        var clients = Reference(Phone).Append(Hour(Now.Date.AddHours(15), Ap, Phone, 1_185_000, 38)).ToList();
        RadioRateDetector.Detect(clients, [], [], Now).Should().BeEmpty("one client on one day is too often the client itself");
    }

    [Fact]
    public void TwoClientsLowTheSameDay_OnAWiredAp_IsAFinding()
    {
        var clients = Reference(Phone).Concat(Reference(Laptop))
            .Append(Hour(Now.Date.AddHours(15), Ap, Phone, 1_200_000))
            .Append(Hour(Now.Date.AddHours(16), Ap, Laptop, 1_000_000)).ToList();

        var f = RadioRateDetector.Detect(clients, [], [], Now).Single();
        f.UplinkLow.Should().BeFalse();
        f.Clients.Select(c => c.ClientMac).Should().BeEquivalentTo([Phone, Laptop]);
        f.Start.Should().Be(Now.Date.AddHours(15));
    }

    [Fact]
    public void OneClientLowEveryDay_NeverFlagsARadioAnotherClientIsFineOn()
    {
        var clients = Reference(Phone, 24).Concat(Reference(Laptop, 24))
            .Concat(Enumerable.Range(0, 8).SelectMany(d => new[]
            {
                Hour(Now.Date.AddDays(-d).AddHours(9), Ap, Phone, 400_000),
                Hour(Now.Date.AddDays(-d).AddHours(10), Ap, Laptop, 2_350_000),
            })).ToList();
        RadioRateDetector.Detect(clients, [], [], Now).Should().BeEmpty("the laptop at its normal says the radio is fine");
    }

    [Fact]
    public void TwoClientsLowOnDifferentDays_IsAFinding_FromTheFirstLowDay_NamingBoth()
    {
        var first = Now.Date.AddDays(-2).AddHours(9);
        var clients = Reference(Phone).Concat(Reference(Laptop))
            .Append(Hour(first, Ap, Phone, 1_200_000))
            .Append(Hour(Now.Date.AddHours(9), Ap, Laptop, 1_000_000)).ToList();

        var f = RadioRateDetector.Detect(clients, [], [], Now).Single();
        f.Start.Should().Be(first);
        f.ClearedAt.Should().BeNull();
        f.Clients.Select(c => c.ClientMac).Should().BeEquivalentTo([Phone, Laptop]);
    }

    [Fact]
    public void AClientBackAtItsRateBeforeTheSecondWentLow_IsNotEvidence()
    {
        var clients = Reference(Phone).Concat(Reference(Laptop))
            .Append(Hour(Now.Date.AddDays(-2).AddHours(9), Ap, Phone, 1_200_000))
            .Append(Hour(Now.Date.AddDays(-1).AddHours(9), Ap, Phone, 2_350_000))
            .Append(Hour(Now.Date.AddHours(9), Ap, Laptop, 1_000_000)).ToList();
        RadioRateDetector.Detect(clients, [], [], Now).Should().BeEmpty();
    }

    /// <summary>Both clients low on one day, <paramref name="daysAgo"/> days back, and neither seen on the radio since.</summary>
    private static IEnumerable<RadioClientHour> BothLowThenGone(int daysAgo) => Reference(Phone, 24).Concat(Reference(Laptop, 24))
        .Append(Hour(Now.Date.AddDays(-daysAgo).AddHours(15), Ap, Phone, 1_200_000))
        .Append(Hour(Now.Date.AddDays(-daysAgo).AddHours(16), Ap, Laptop, 1_000_000));

    [Fact]
    public void ClientsThatLeftTheRadio_ClearTheFindingAfterTheQuietPeriod_AndItsTextEndsWhereTheyWereLastLow()
    {
        var lowUntil = Now.Date.AddDays(-4).AddHours(17);
        var f = RadioRateDetector.Detect(BothLowThenGone(4).ToList(), [], [], Now).Single();
        f.ClearedAt.Should().Be(lowUntil + RadioRateDetector.ClientQuiet);
        f.DropEndedAt.Should().Be(lowUntil, "the days nobody measured the radio are not days it was low");
        RadioRateText.Body(f, FindingText.Utc, Now).Should().StartWith(
            $"Degraded: {FindingText.Utc.Time(lowUntil.AddHours(-2))} - {FindingText.Utc.Time(lowUntil)} (2 hours)");
    }

    [Fact]
    public void ClientsThatLeftTheRadio_KeepTheFindingOpenInsideTheQuietPeriod() =>
        RadioRateDetector.Detect(BothLowThenGone(2).ToList(), [], [], Now).Single().ClearedAt.Should().BeNull();

    [Fact]
    public void OneClientStillLow_DoesNotHoldTheFindingOpen()
    {
        // Never on another AP since: nothing says the phone itself is fine.
        var drop = Now.Date.AddDays(-8).AddHours(15);
        var clients = BothLowThenGone(8).Where(h => h.ClientMac != Phone || h.ApMac == Ap || h.Hour < drop)
            .Concat(Enumerable.Range(0, 8).Select(d => Hour(Now.Date.AddDays(-d).AddHours(9), Ap, Phone, 1_000_000))).ToList();
        var f = RadioRateDetector.Detect(clients, [], [], Now).Single();
        f.ClearedAt.Should().NotBeNull();
        f.ClearedAt.Should().BeBefore(Now.AddDays(-2));
    }

    [Fact]
    public void AClientLowAgainAfterTheFindingCleared_NeverReopensItAlone()
    {
        var back = Now.Date.AddDays(-2).AddHours(9);
        var clients = BothLowThenGone(3)
            .Append(Hour(back, Ap, Phone, 2_350_000)).Append(Hour(back, Ap, Laptop, 2_350_000))
            .Append(Hour(Now.Date.AddHours(9), Ap, Phone, 1_000_000)).ToList();
        RadioRateDetector.Detect(clients, [], [], Now).Single().ClearedAt.Should().Be(back);
    }

    [Fact]
    public void ASecondClientDrop_StartsAfterTheFirstCleared()
    {
        var again = Now.Date.AddHours(9);
        var clients = BothLowThenGone(4)
            .Append(Hour(again, Ap, Phone, 1_000_000)).Append(Hour(again.AddHours(1), Ap, Laptop, 1_000_000)).ToList();
        var f = RadioRateDetector.Detect(clients, [], [], Now).Single();
        f.Start.Should().Be(again);
        f.ClearedAt.Should().BeNull();
    }

    [Fact]
    public void AClientWithANarrowerLinkOfItsOwn_IsNotTheRadioChangingWidth()
    {
        var clients = Reference(Phone).Concat(Reference(Laptop))
            .Concat(Enumerable.Range(1, 20).Select(d => Hour(Now.Date.AddDays(-d).AddHours(11), Other, Tablet, 300_000, width: 40)))
            .Append(Hour(Now.Date.AddDays(-3).AddHours(9), Ap, Phone, 2_350_000))
            .Append(Hour(Now.Date.AddHours(9), Ap, Phone, 1_000_000))
            .Concat(Enumerable.Range(10, 5).Select(h => Hour(Now.Date.AddHours(h), Ap, Tablet, 60_000, width: 40))).ToList();
        var f = RadioRateDetector.Detect(clients, [], [], Now).Single();
        (f.WidthBefore, f.WidthDuring).Should().Be((160, 160), "the 40 MHz client was not there before, so it says nothing");
    }

    [Fact]
    public void ARadioThatNarrowed_SaysSo_ThoughAClientWasAlreadyNarrower()
    {
        var narrow = Enumerable.Range(0, 5).Select(d => Hour(Now.Date.AddDays(-d).AddHours(8), Ap, Tablet, 300_000, width: 40));
        var clients = Reference(Phone).Concat(Reference(Laptop)).Concat(narrow)
            .Concat(new[] { Phone, Laptop }.SelectMany(c => Enumerable.Range(1, 20).Select(d => Hour(Now.Date.AddDays(-d).AddHours(12), Other, c, 1_200_000, width: 80))))
            .Append(Hour(Now.Date.AddDays(-3).AddHours(9), Ap, Phone, 2_350_000))
            .Append(Hour(Now.Date.AddHours(9), Ap, Phone, 500_000, width: 80))
            .Append(Hour(Now.Date.AddHours(10), Ap, Laptop, 500_000, width: 80)).ToList();
        var f = RadioRateDetector.Detect(clients, [], [], Now).Single();
        (f.WidthBefore, f.WidthDuring).Should().Be((160, 80));
    }

    [Fact]
    public void ClientsBackAboveTheirShare_ClearTheFinding()
    {
        var clients = Reference(Phone).Concat(Reference(Laptop))
            .Append(Hour(Now.Date.AddDays(-3).AddHours(15), Ap, Phone, 1_200_000))
            .Append(Hour(Now.Date.AddDays(-3).AddHours(16), Ap, Laptop, 1_000_000))
            .Append(Hour(Now.Date.AddDays(-1).AddHours(12), Ap, Phone, 2_350_000))
            .Append(Hour(Now.Date.AddDays(-1).AddHours(13), Ap, Laptop, 2_300_000)).ToList();

        RadioRateDetector.Detect(clients, [], [], Now).Single().ClearedAt.Should().Be(Now.Date.AddDays(-1).AddHours(12));
    }

    [Fact]
    public void AFindingClearedPastTheRetention_IsNoLongerListed()
    {
        var clients = Reference(Phone, 24).Concat(Reference(Laptop, 24))
            .Append(Hour(Now.Date.AddDays(-9).AddHours(15), Ap, Phone, 1_200_000))
            .Append(Hour(Now.Date.AddDays(-9).AddHours(16), Ap, Laptop, 1_000_000))
            .Append(Hour(Now.Date.AddDays(-8).AddHours(12), Ap, Phone, 2_350_000))
            .Append(Hour(Now.Date.AddDays(-8).AddHours(13), Ap, Laptop, 2_300_000)).ToList();

        RadioRateDetector.Detect(clients, [], [], Now).Should().BeEmpty();
    }

    [Fact]
    public void AClientSeenOnlyOnThisAp_HasNoReference()
    {
        var clients = new[] { Phone, Laptop }.SelectMany(c => Enumerable.Range(0, 3)
            .Select(d => Hour(Now.Date.AddDays(-d).AddHours(9), Ap, c, 1_000_000))).ToList();
        RadioRateDetector.Detect(clients, [], [], Now).Should().BeEmpty("the reference is the same client on the site's other radios");
    }

    [Fact]
    public void TooFewComparedSamples_DoNotCount()
    {
        var clients = Reference(Phone).Concat(Reference(Laptop))
            .Append(Hour(Now.Date.AddHours(15), Ap, Phone, 1_200_000, RadioRateDetector.MinComparedSamples - 1))
            .Append(Hour(Now.Date.AddHours(16), Ap, Laptop, 1_000_000, RadioRateDetector.MinComparedSamples - 1)).ToList();
        RadioRateDetector.Detect(clients, [], [], Now).Should().BeEmpty();
    }

    [Fact]
    public void ADifferentWidthOrSignalBucket_IsNotCompared()
    {
        var clients = Reference(Phone).Concat(Reference(Laptop))
            .Append(Hour(Now.Date.AddHours(15), Ap, Phone, 1_200_000, width: 320))
            .Append(Hour(Now.Date.AddHours(16), Ap, Laptop, 1_000_000, bucket: -64)).ToList();
        RadioRateDetector.Detect(clients, [], [], Now).Should().BeEmpty();
    }

    [Fact]
    public void NamesTheFirmwareChangeAndWidthChangeBeforeTheStart()
    {
        var faultFrom = Now.Date.AddDays(-2).AddHours(20);
        var upgrade = new RadioFirmwareChange(Ap, Now.Date.AddDays(-8), "8.8.16", "8.9.3");
        var clients = Reference(Phone)
            .Append(Hour(Now.Date.AddDays(-4).AddHours(9), Ap, Phone, 2_350_000, width: 320, channel: 37))
            .Append(Hour(Now.Date.AddHours(15), Ap, Phone, 1_185_000, 38)).ToList();

        var f = RadioRateDetector.Detect(clients, Uplink(h => h >= faultFrom ? 1_900_000 : null), [upgrade], Now).Single();
        f.FirmwareBefore.Should().Be(upgrade);
        (f.WidthBefore, f.WidthDuring).Should().Be((320, 160));
    }

    [Fact]
    public void ABackhaulDropThatLastsAWeek_NeverBecomesItsOwnNormal()
    {
        var faultFrom = Now.AddDays(-6);
        var f = RadioRateDetector.Detect([], Uplink(h => h >= faultFrom ? 1_900_000 : null, days: 14), [], Now).Single();
        f.ClearedAt.Should().BeNull();
        f.Start.Should().Be(faultFrom);
        f.UplinkNormalKbps.Should().Be(4_323_600);
    }

    [Fact]
    public void AClientRunOlderThanTheEvaluatedDays_KeepsItsRealStart_AndItsUpgrade()
    {
        var first = Now.Date.AddDays(-12).AddHours(9);
        var upgrade = new RadioFirmwareChange(Ap, first.AddDays(-1), "8.8.16.17202", "8.9.3.17834");
        var clients = Reference(Phone, 24).Concat(Reference(Laptop, 24))
            .Concat(Enumerable.Range(0, 13).SelectMany(d => new[]
            {
                Hour(first.AddDays(d), Ap, Phone, 1_000_000),
                Hour(first.AddDays(d).AddHours(1), Ap, Laptop, 1_000_000),
            })).ToList();

        var f = RadioRateDetector.Detect(clients, [], [upgrade], Now).Single();
        f.Start.Should().Be(first);
        f.FirmwareBefore.Should().Be(upgrade);
    }

    [Fact]
    public void ABackhaulThatNamesNoRadio_IsStillJudged()
    {
        var hours = Enumerable.Range(0, 48).Select(i => Now.AddHours(-48 + i))
            .Select(h => new RadioUplinkHour(h, Ap, RadioBand.Unknown, null, null, h >= Now.AddHours(-4) ? 300_000 : 866_000)).ToList();
        var f = RadioRateDetector.Detect([], hours, [], Now).Single();
        RadioRateText.Body(f, FindingText.Utc, Now).Split('\n')[1].Should().Be("Mesh: 300 Mbps, 35% of normal 866 Mbps");
    }

    [Fact]
    public void TheClassNamesWhatConfirmedIt()
    {
        RadioRateFinding F(double? uplinkShare) => new(Ap, Six, Now, null, uplinkShare, null, null, [], null, null, null, null, null);
        RadioRateText.ClassFor(F(0.4), mlo: false).Should().Be("Mesh Rate Drop");
        RadioRateText.ClassFor(F(0.4), mlo: true).Should().Be("MLO Link Rate Drop");
        RadioRateText.ClassFor(F(null), mlo: false).Should().Be("AP Rate Drop", "clients alone confirmed it, so the backhaul is not the claim");
        RadioRateText.ClassFor(F(null), mlo: true).Should().Be("AP Rate Drop");
    }

    [Fact]
    public void Body_ReadsTheSameWhereverItShows()
    {
        var start = new DateTime(2026, 12, 10, 20, 0, 0, DateTimeKind.Utc);
        var f = new RadioRateFinding(Ap, Six, start, start.AddHours(39), 0.44, 1_900_000, 4_323_600,
            [new RadioLowClient(Phone, 0.49, 1_185_000, 2_400_000, 38)], new RadioFirmwareChange(Ap, start.AddDays(-6), "8.8.16.17202", "8.9.3.17834"),
            160, 160, 5, 5, [RadioBand.Band5GHz]);
        RadioRateText.Body(f, FindingText.Utc, Now).Split('\n').Should().Equal(
            "Degraded: Dec 10 20:00 UTC - Dec 12 11:00 UTC (1 day, 15 hours)",
            "6 GHz mesh: 1.9 Gbps, 44% of normal 4.3 Gbps",
            "5 GHz mesh: normal",
            $"{Phone} (6 GHz): 49% of usual rate at same signal",
            "6 days after upgrade from 8.8.16 to 8.9.3 (Dec 4 20:00 UTC)");
    }

    [Fact]
    public void Body_WhileActive_SaysSinceWhen_AndCountsSeveralClients()
    {
        var start = Now.AddDays(-2);
        var f = new RadioRateFinding(Ap, Six, start, null, null, null, null,
            [new RadioLowClient(Phone, 0.49, 1_185_000, 2_400_000, 38), new RadioLowClient(Laptop, 0.55, 1_300_000, 2_400_000, 40),
             new RadioLowClient(Tablet, 0.58, 1_400_000, 2_400_000, 31), new RadioLowClient("00:11:22:33:44:04", 0.59, 1_400_000, 2_400_000, 31)],
            new RadioFirmwareChange(Ap, start.AddMinutes(-20), "8.8.16.17202", "8.9.3.17834"), 160, 80, 37, 5);
        RadioRateText.Body(f, FindingText.Utc, Now).Split('\n').Should().Equal(
            $"Degraded since {FindingText.Utc.Time(start)} (2 days)",
            "6 GHz clients (4): median 58% of usual rate at same signal",
            $"After upgrade from 8.8.16 to 8.9.3 ({FindingText.Utc.Time(start.AddMinutes(-20))})",
            "Width: 160 to 80 MHz",
            "Channel: 37 to 5");
    }

    [Fact]
    public void Body_NamesUpToThreeClients_LowestFirst_AndFallsBackToTheMac()
    {
        var f = new RadioRateFinding(Ap, Six, Now.AddDays(-2), null, null, null, null,
            [new RadioLowClient(Laptop, 0.55, 1_300_000, 2_400_000, 40), new RadioLowClient(Phone, 0.2, 480_000, 2_400_000, 38)], null, null, null, null, null);
        RadioRateText.Body(f, FindingText.Utc with { ClientName = mac => mac == Phone ? "Phone" : null }, Now).Split('\n').Skip(1).Should().Equal(
            "Phone (6 GHz): 20% of usual rate at same signal",
            $"{Laptop} (6 GHz): 55% of usual rate at same signal");
    }

    /// <summary>
    /// The phone alone on the radio, low on the days in <paramref name="lowDaysAgo"/> from 9 AM, with its rate on the other AP
    /// two hours a day: 2400 Mbps before the first of them, <paramref name="elsewhere"/> after (null: never there again).
    /// </summary>
    private static List<RadioClientHour> PhoneAlone(long? elsewhere, params int[] lowDaysAgo)
    {
        var drop = Now.Date.AddDays(-lowDaysAgo.Max()).AddHours(9);
        return Reference(Phone, 24).Append(Hour(Now.Date.AddHours(12), Other, Phone, 2_400_000, 20))
            .Where(h => h.Hour < drop || elsewhere != null)
            .Select(h => h.Hour < drop ? h : Hour(h.Hour, Other, Phone, elsewhere!.Value, 20))
            .Concat(lowDaysAgo.Select(d => Hour(Now.Date.AddDays(-d).AddHours(9), Ap, Phone, 1_200_000))).ToList();
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    public void OneClientLowOnTwoDays_StillAtItsNormalOnAnotherAp_IsAFinding_NamingIt(int first, int second)
    {
        var f = RadioRateDetector.Detect(PhoneAlone(2_400_000, first, second), [], [], Now).Single();
        f.Start.Should().Be(Now.Date.AddDays(-first).AddHours(9));
        f.ClearedAt.Should().BeNull();
        f.UplinkLow.Should().BeFalse();
        f.Clients.Should().ContainSingle().Which.ClientMac.Should().Be(Phone);
    }

    [Fact]
    public void OneClientLowOnTwoDays_AndJustAsSlowOnAnotherAp_IsItsOwnFault() =>
        RadioRateDetector.Detect(PhoneAlone(1_200_000, 1, 0), [], [], Now).Should().BeEmpty();

    [Fact]
    public void OneClientLowOnTwoDays_NeverOnAnotherApSince_RaisesNothing() =>
        RadioRateDetector.Detect(PhoneAlone(null, 1, 0), [], [], Now).Should().BeEmpty("its normal from before the drop cannot say it is still fine");

    [Fact]
    public void OneClientLowOnOneDay_ThoughAtItsNormalOnAnotherAp_RaisesNothing() =>
        RadioRateDetector.Detect(PhoneAlone(2_400_000, 0), [], [], Now).Should().BeEmpty();

    [Fact]
    public void OneLowClient_IsNotEnough_WhileAnotherIsAtItsNormalOnTheRadio()
    {
        // The laptop was compared two days ago only, inside the same three days.
        var clients = PhoneAlone(2_400_000, 1, 0).Concat(Reference(Laptop, 24)).Append(Hour(Now.Date.AddDays(-2).AddHours(9), Ap, Laptop, 2_350_000)).ToList();
        RadioRateDetector.Detect(clients, [], [], Now).Should().BeEmpty();
    }

    [Fact]
    public void AReadingElsewhereFromTheHourTheDropBegan_IsNotProof()
    {
        var drop = Now.Date.AddDays(-1).AddHours(9);
        var clients = PhoneAlone(null, 1, 0).Append(Hour(drop, Other, Phone, 2_400_000, 40)).ToList();
        RadioRateDetector.Detect(clients, [], [], Now).Should().BeEmpty("it can be from before the drop");
    }

    [Fact]
    public void TooFewReadingsElsewhereSinceTheDrop_AreNotProof()
    {
        var clients = PhoneAlone(null, 1, 0).Append(Hour(Now.Date.AddHours(12), Other, Phone, 2_400_000, RadioRateDetector.MinReferenceSamples - 1)).ToList();
        RadioRateDetector.Detect(clients, [], [], Now).Should().BeEmpty();
    }

    [Fact]
    public void AFindingOneClientRaised_ClearsWhenThatClientIsBackAtItsRate()
    {
        var back = Now.Date.AddHours(9);
        var clients = PhoneAlone(2_400_000, 3, 2).Append(Hour(back, Ap, Phone, 2_350_000)).ToList();
        RadioRateDetector.Detect(clients, [], [], Now).Single().ClearedAt.Should().Be(back);
    }

    [Fact]
    public void AFindingOneClientRaised_ClearsAfterTheQuietPeriod_WhenItLeaves()
    {
        var f = RadioRateDetector.Detect(PhoneAlone(2_400_000, 6, 5), [], [], Now).Single();
        f.DropEndedAt.Should().Be(Now.Date.AddDays(-5).AddHours(10));
        f.ClearedAt.Should().Be(f.DropEndedAt + RadioRateDetector.ClientQuiet);
    }

    [Fact]
    public void TheLowDaysOfAClearedFinding_NeverCountTowardTheNextOne()
    {
        // Low twice, back to normal, then low once: one low day since it cleared.
        var back = Now.Date.AddDays(-1).AddHours(9);
        var clients = PhoneAlone(2_400_000, 3, 2, 0).Append(Hour(back, Ap, Phone, 2_350_000)).ToList();
        RadioRateDetector.Detect(clients, [], [], Now).Single().ClearedAt.Should().Be(back);
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void TwoClientsLow_AreOneDrop_OnlyInsideTheQuietPeriod(int daysApart, bool raised)
    {
        // Nobody else was compared between them, so both are in the last three compared days either way.
        var clients = Reference(Phone, 24).Concat(Reference(Laptop, 24))
            .Append(Hour(Now.Date.AddDays(-daysApart).AddHours(9), Ap, Phone, 1_200_000))
            .Append(Hour(Now.Date.AddHours(9), Ap, Laptop, 1_000_000)).ToList();
        RadioRateDetector.Detect(clients, [], [], Now).Any().Should().Be(raised);
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void OneClientsTwoLowDays_AreOneDrop_OnlyInsideTheQuietPeriod(int daysApart, bool raised) =>
        RadioRateDetector.Detect(PhoneAlone(2_400_000, daysApart, 0), [], [], Now).Any().Should().Be(raised);

    [Fact]
    public void AClientAtItsNormalPastTheQuietPeriod_NoLongerClearsTheRadio()
    {
        var clients = PhoneAlone(2_400_000, 1, 0).Concat(Reference(Laptop, 24)).Append(Hour(Now.Date.AddDays(-4).AddHours(9), Ap, Laptop, 2_350_000)).ToList();
        RadioRateDetector.Detect(clients, [], [], Now).Single().Clients.Should().ContainSingle().Which.ClientMac.Should().Be(Phone);
    }
}
