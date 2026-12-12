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
    public void OneClientLowOnTwoOfThreeDays_IsAFinding_FromTheFirstLowDay()
    {
        var first = Now.Date.AddDays(-2).AddHours(9);
        var clients = Reference(Phone)
            .Append(Hour(first, Ap, Phone, 1_200_000))
            .Append(Hour(Now.Date.AddDays(-1).AddHours(9), Ap, Phone, 2_300_000))
            .Append(Hour(Now.Date.AddHours(9), Ap, Phone, 1_200_000)).ToList();

        RadioRateDetector.Detect(clients, [], [], Now).Single().Start.Should().Be(first);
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
        RadioRateText.Body(f, FindingText.Utc).Should().StartWith("The backhaul runs at 300 Mbps, 35% of its normal 866 Mbps.");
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
        RadioRateText.Body(f, FindingText.Utc).Should().Be(
            "The 6 GHz backhaul ran at 1.9 Gbps, 44% of its normal 4.3 Gbps. The 5 GHz link was at its normal. "
            + "A client on 6 GHz got 49% of the rate it gets at the same signal on other access points. "
            + "Back to normal: Dec 10 20:00 UTC - Dec 12 11:00 UTC (1 day, 15 hours). "
            + "Started after the firmware upgrade from 8.8.16 to 8.9.3 on Dec 4 20:00 UTC.");
    }
}
