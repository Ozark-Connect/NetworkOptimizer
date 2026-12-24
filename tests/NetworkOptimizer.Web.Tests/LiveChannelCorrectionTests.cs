using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.WiFi;
using NetworkOptimizer.WiFi.Helpers;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class LiveChannelCorrectionTests
{
    private const string Parent = "aa:bb:cc:dd:ee:01";
    private const string Child = "aa:bb:cc:dd:ee:02";
    private const string Grandchild = "aa:bb:cc:dd:ee:03";
    private static readonly DateTime Now = new(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);

    private static AccessPointSnapshot Ap(string mac, int channel = 40, int width = 160, string? parent = null,
        RadioBand uplink = RadioBand.Band5GHz) => new()
    {
        Mac = mac.ToUpperInvariant(),
        Name = mac,
        IsMeshChild = parent != null,
        MeshParentMac = parent,
        MeshUplinkBand = parent != null ? uplink : null,
        MeshUplinkChannel = parent != null ? channel : null,
        Radios = new()
        {
            new() { Band = RadioBand.Band2_4GHz, Channel = 6, ChannelWidth = 20 },
            new() { Band = RadioBand.Band5GHz, Channel = channel, ChannelWidth = width, ExtChannel = 1, CenterChannel = 50 }
        }
    };

    private static ApChannelChange Move(string mac = Parent, int from = 40, int to = 100, int secondsAgo = 5,
        string source = ApChannelChangeSource.Applied, int fromWidth = 160, int toWidth = 160, string band = "na") => new()
    {
        ApMac = mac, Band = band, PreviousChannel = from, PreviousWidthMhz = fromWidth,
        NewChannel = to, NewWidthMhz = toWidth, ChangedAtUtc = Now.AddSeconds(-secondsAgo), Source = source
    };

    private static RadioSnapshot Five(AccessPointSnapshot ap) => ap.Radios.Single(r => r.Band == RadioBand.Band5GHz);

    [Fact]
    public void AppliedMove_WithoutAnAgent_ShowsTheNewChannelAndKeepsTheReportedOne()
    {
        var ap = Ap(Parent);

        LiveChannelCorrection.Apply([ap], [Move(toWidth: 80)], Now).Should().ContainSingle();

        var radio = Five(ap);
        (radio.Channel, radio.ChannelWidth).Should().Be((100, 80));
        (radio.ReportedChannel, radio.ReportedWidth).Should().Be((40, 160));
        radio.CenterChannel.Should().BeNull("it is the center of the block the radio left");
        radio.ExtChannel.Should().BeNull();
        ap.Radios.Single(r => r.Band == RadioBand.Band2_4GHz).ReportedChannel.Should().BeNull();
    }

    [Fact]
    public void MeshChild_FollowsItsParent_AndTheLinkStaysAPair()
    {
        var parent = Ap(Parent);
        var child = Ap(Child, parent: Parent);
        child.MeshUplinkLinks.Add(new() { Band = RadioBand.Band5GHz, Channel = 40 });
        parent.MeshChildren.Add(new() { Mac = Child, Links = { new() { Band = RadioBand.Band5GHz, Channel = 40 } } });

        LiveChannelCorrection.Apply([child, parent], [Move()], Now).Should().HaveCount(2);

        Five(child).Channel.Should().Be(100);
        Five(child).ReportedChannel.Should().Be(40);
        child.MeshUplinkUsesChannel(RadioBand.Band5GHz, 100).Should().BeTrue();
        child.MeshUplinkLinks[0].Channel.Should().Be(100);
        parent.MeshChildren[0].Links[0].Channel.Should().Be(100);
        child.Radios.Single(r => r.Band == RadioBand.Band2_4GHz).Channel.Should().Be(6);
    }

    [Fact]
    public void MeshChain_FollowsTheTopParent()
    {
        var aps = new[] { Ap(Grandchild, parent: Child), Ap(Child, parent: Parent), Ap(Parent) };
        LiveChannelCorrection.Apply(aps, [Move()], Now);
        aps.Select(a => Five(a).Channel).Should().OnlyContain(c => c == 100);
    }

    [Fact]
    public void MeshLoop_DoesNotHang()
    {
        var aps = new[] { Ap(Parent, parent: Child), Ap(Child, parent: Parent) };
        LiveChannelCorrection.Apply(aps, [Move()], Now).Should().HaveCount(2);
    }

    [Fact]
    public void NarrowerMeshChild_KeepsItsOwnWidth()
    {
        var child = Ap(Child, width: 80, parent: Parent);
        LiveChannelCorrection.Apply([Ap(Parent), child], [Move()], Now);
        (Five(child).Channel, Five(child).ChannelWidth).Should().Be((100, 80));
    }

    [Fact]
    public void NotOnTheUplinkBand_OrNotMesh_StaysPut()
    {
        var otherBand = Ap(Child, parent: Parent, uplink: RadioBand.Band6GHz);
        var wired = Ap(Grandchild);
        LiveChannelCorrection.Apply([Ap(Parent), otherBand, wired], [Move()], Now).Should().ContainSingle();
        Five(otherBand).Channel.Should().Be(40);
        Five(wired).Channel.Should().Be(40);
    }

    [Fact]
    public void StatsCaughtUpOrRadioElsewhere_IsLeftAlone()
    {
        // 52 is a radio radar pushed somewhere neither the plan nor the old config names.
        foreach (var live in new[] { 100, 52 })
        {
            var ap = Ap(Parent, channel: live);
            LiveChannelCorrection.Apply([ap], [Move()], Now).Should().BeEmpty();
            Five(ap).Channel.Should().Be(live);
            Five(ap).ReportedChannel.Should().BeNull();
        }
    }

    [Fact]
    public void AMoveThatNeverLands_GoesBackToWhatUniFiReports()
    {
        var late = (int)ChannelMemoryHelper.LiveStatsLag.TotalSeconds + 1;
        var ap = Ap(Parent);
        LiveChannelCorrection.Apply([ap, Ap(Child, parent: Parent)], [Move(secondsAgo: late)], Now).Should().BeEmpty();
        Five(ap).Channel.Should().Be(40);
    }

    [Fact]
    public void ObservedRows_AreIgnored() =>
        LiveChannelCorrection.Apply([Ap(Parent)], [Move(source: ApChannelChangeSource.Observed)], Now).Should().BeEmpty();

    [Fact]
    public void TheNewestMoveWins()
    {
        var ap = Ap(Parent);
        LiveChannelCorrection.Apply([ap], [Move(to: 100, secondsAgo: 60), Move(from: 100, to: 40, secondsAgo: 5)], Now)
            .Should().BeEmpty("the radio went back to 40, which is what the stats say");
    }

    [Fact]
    public void RunningTwice_KeepsTheReportedChannel()
    {
        var ap = Ap(Parent);
        LiveChannelCorrection.Apply([ap], [Move()], Now);
        LiveChannelCorrection.Apply([ap], [Move()], Now).Should().BeEmpty();
        Five(ap).ReportedChannel.Should().Be(40);
    }

    [Fact]
    public void StoredHistory_UsesWhatUniFiReported()
    {
        var ap = Ap(Parent);
        ChannelMemoryCollectionService.ReportedConfig(Five(ap)).Should().Be((40, 160));
        LiveChannelCorrection.Apply([ap], [Move(toWidth: 80)], Now);
        ChannelMemoryCollectionService.ReportedConfig(Five(ap)).Should().Be((40, 160));
    }
}