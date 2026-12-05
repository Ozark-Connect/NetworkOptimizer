using FluentAssertions;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>
/// A different client on an access port explains the hour's drops: the unplug, the plug-in, and the new
/// client's boot. The same client, a server port, or a port with no earlier hour explains nothing.
/// </summary>
public class LanHealthClientChangeExplainTests
{
    private const string SwitchMac = "aa:bb:cc:00:00:01";
    private const string OldClient = "00:11:22:33:44:01";
    private const string NewClient = "00:11:22:33:44:02";
    private static readonly DateTime Hour = new(2026, 1, 4, 18, 0, 0, DateTimeKind.Utc);

    private static LinkRecord Port(string? client = NewClient, bool server = false) => new()
    {
        Id = LanLinkBuilder.AccessId(SwitchMac, 2),
        Kind = LinkKind.Access,
        Upstream = new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Gateway" },
        Downstream = new LinkEnd { DeviceMac = client ?? "", DeviceName = "TV" },
        ClientMac = client,
        ServerOnPort = server,
    };

    private static Dictionary<string, (string Mac, int Clients)> Before(string mac, int clients = 1) => new() { [Port().Id] = (mac, clients) };

    private static List<ExplainWindow> Windows(LinkRecord link, Dictionary<string, (string Mac, int Clients)> before, Dictionary<string, string>? stored = null) =>
        LanHealthEngine.ClientChangeWindows(Hour, [link], before, stored ?? []).ToList();

    private static List<LinkEvent> DropAt(DateTime at, double seconds) =>
    [
        new(at, at.AddSeconds(1), LinkEventType.LinkDown, LinkSource.PortTableState, LinkSide.Upstream),
        new(at.AddSeconds(seconds), at.AddSeconds(seconds + 1), LinkEventType.LinkUp, LinkSource.PortTableState, LinkSide.Upstream, SpeedMbps: 1000),
    ];

    [Fact]
    public void ANewClient_OpensAWindowOverTheHour_OnThatPort()
    {
        var w = Windows(Port(), Before(OldClient)).Should().ContainSingle().Subject;

        w.Reason.Should().Be(ExplainReason.ClientChanged);
        w.DeviceMac.Should().Be(NewClient);
        w.Start.Should().Be(Hour);
        w.End.Should().Be(Hour.AddHours(1));
        w.Detail.Should().Be(OldClient);
    }

    [Fact]
    public void TheSwapsDrops_AreExplained()
    {
        // The unplug, then the new unit's two blips while it boots.
        var events = DropAt(Hour.AddMinutes(58), 18).Concat(DropAt(Hour.AddMinutes(58).AddSeconds(22), 3)).ToList();
        var incidents = LinkEventAligner.Align(events, Windows(Port(), Before(OldClient)), [], new HashSet<string> { SwitchMac, NewClient });

        incidents.Should().NotBeEmpty().And.OnlyContain(i => i.Explained == ExplainReason.ClientChanged);
    }

    [Fact]
    public void TheSameClient_ExplainsNothing()
    {
        Windows(Port(), Before(NewClient.ToUpperInvariant())).Should().BeEmpty("case differs, same MAC");
    }

    [Fact]
    public void NoEarlierHour_OrNoClient_ExplainsNothing()
    {
        Windows(Port(), []).Should().BeEmpty();
        Windows(Port(client: null), Before(OldClient)).Should().BeEmpty();
    }

    [Fact]
    public void AServerPort_OrSeveralClientsBefore_ExplainsNothing()
    {
        Windows(Port(server: true), Before(OldClient)).Should().BeEmpty("its VMs take turns as the named client");
        Windows(Port(), Before(OldClient, clients: 3)).Should().BeEmpty("behind an unmanaged switch the named client changes with no swap");
    }

    [Fact]
    public void ARecomputedHour_JudgesByItsStoredClient()
    {
        // Recomputed days later, after the swap: the hour's own row still names the old client.
        Windows(Port(), Before(OldClient), new() { [Port().Id] = OldClient }).Should().BeEmpty();
        // The swap hour itself, recomputed: its row names the new client.
        Windows(Port(), Before(OldClient), new() { [Port().Id] = NewClient }).Should().ContainSingle();
    }

    [Fact]
    public void StoredReasonValue_DoesNotMove()
    {
        ((int)ExplainReason.ClientChanged).Should().Be(11);
    }
}
