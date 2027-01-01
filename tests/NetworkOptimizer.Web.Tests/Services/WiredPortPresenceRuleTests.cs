using NetworkOptimizer.Web.Services.WiredPortPresence;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class WiredPortPresenceRuleTests
{
    private static readonly DateTime Now = new(2026, 9, 9, 17, 0, 0, DateTimeKind.Utc);
    private const string Switch = "aa:bb:cc:dd:ee:01";
    private const string Client = "00:11:22:33:44:55";

    private static PortSighting Sighting(string client = Client, int port = 1, TimeSpan? ago = null, string sw = Switch) =>
        new(sw, port, client, Now - (ago ?? TimeSpan.FromHours(2)), "192.0.2.10", "Server1");

    private static IReadOnlyList<WiredPortPresence> Run(
        IReadOnlyList<PortSighting> sightings,
        IEnumerable<string>? listed = null,
        IEnumerable<(string, int)>? occupied = null,
        Func<string, int, bool?>? portUp = null,
        IEnumerable<(string, int)>? uplinks = null,
        Func<string, int, bool?>? unicast = null) =>
        WiredPortPresenceRule.Evaluate(
            sightings,
            new HashSet<string>(listed ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase),
            new HashSet<(string, int)>(occupied ?? Array.Empty<(string, int)>()),
            portUp ?? ((_, _) => true),
            unicast ?? ((_, _) => true),
            new HashSet<(string, int)>(uplinks ?? Array.Empty<(string, int)>()),
            Now);

    [Fact]
    public void ALinkedPortWithNoUnicastInIsNotPresence()
    {
        // A sleeping NIC keeps its link; only unicast from the host says it is awake.
        Assert.Empty(Run(new[] { Sighting() }, unicast: (_, _) => false));
    }

    [Fact]
    public void APortWithNoCountersIsNotPresence()
    {
        Assert.Empty(Run(new[] { Sighting() }, unicast: (_, _) => null));
    }

    [Fact]
    public void ADroppedClientOnAnUpPortIsPresent()
    {
        var result = Run(new[] { Sighting() });

        var p = Assert.Single(result);
        Assert.Equal(Client, p.ClientMac);
        Assert.Equal(Switch, p.SwitchMac);
        Assert.Equal(1, p.Port);
        Assert.Equal("192.0.2.10", p.Ip);
        Assert.Equal("Server1", p.Name);
    }

    [Fact]
    public void AListedClientIsLeftToTheConsole()
    {
        Assert.Empty(Run(new[] { Sighting() }, listed: new[] { Client }));
    }

    [Fact]
    public void ADownPortIsNotPresence()
    {
        Assert.Empty(Run(new[] { Sighting() }, portUp: (_, _) => false));
    }

    [Fact]
    public void AnUnknownPortStateIsNotPresence()
    {
        Assert.Empty(Run(new[] { Sighting() }, portUp: (_, _) => null));
    }

    [Fact]
    public void APortAnotherListedClientOccupiesIsNotPresence()
    {
        Assert.Empty(Run(new[] { Sighting() }, occupied: new[] { (Switch, 1) }));
    }

    [Fact]
    public void APortThatCarriedTwoClientsIsNobodys()
    {
        var sightings = new[]
        {
            Sighting(ago: TimeSpan.FromDays(3)),
            Sighting(client: "00:11:22:33:44:66", ago: TimeSpan.FromDays(1)),
        };
        // Port counters cannot say which of the two sent the unicast.
        Assert.Empty(Run(sightings));
    }

    [Fact]
    public void ASecondClientOutsideTheLookbackDoesNotSharePort()
    {
        var sightings = new[]
        {
            Sighting(client: "00:11:22:33:44:66", ago: WiredPortPresenceRule.Lookback + TimeSpan.FromDays(1)),
            Sighting(ago: TimeSpan.FromDays(1)),
        };
        var p = Assert.Single(Run(sightings));
        Assert.Equal(Client, p.ClientMac);
    }

    [Fact]
    public void AnUplinkPortIsNotPresence()
    {
        Assert.Empty(Run(new[] { Sighting() }, uplinks: new[] { (Switch, 1) }));
    }

    [Fact]
    public void APlacementOlderThanTheLookbackIsNotPresence()
    {
        Assert.Empty(Run(new[] { Sighting(ago: WiredPortPresenceRule.Lookback + TimeSpan.FromHours(1)) }));
    }

    [Fact]
    public void AClientMovedBetweenPortsIsPresentOnItsNewestOne()
    {
        var sightings = new[]
        {
            Sighting(port: 3, ago: TimeSpan.FromDays(2)),
            Sighting(port: 1, ago: TimeSpan.FromHours(1)),
        };
        var p = Assert.Single(Run(sightings));
        Assert.Equal(1, p.Port);
    }

    private static (string, int)? OwnPortOf(int listedPort, params (string Mac, int Port, double HoursAgo)[] seen)
    {
        const string client = "aa:bb:cc:dd:ee:01", gateway = "aa:bb:cc:dd:ee:10";
        var now = new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        // Another client on the gateway's own LAN port is never an answer for this one.
        var sightings = seen.Select(s => new PortSighting(s.Mac, s.Port, client, now.AddHours(-s.HoursAgo), null, null))
            .Append(new PortSighting(gateway, 5, "aa:bb:cc:dd:ee:02", now, null, null));
        var own = WiredPortPresenceRule.OwnPort(sightings, client, (gateway, listedPort), new HashSet<(string, int)> { (gateway, 4) }, now);
        return own == null ? null : (own.SwitchMac, own.Port);
    }

    [Fact]
    public void A_client_listed_on_an_uplink_port_sits_on_its_own_newest_port()
    {
        const string gateway = "aa:bb:cc:dd:ee:10", sw = "aa:bb:cc:dd:ee:20";

        Assert.Equal((sw, 2), OwnPortOf(4, (gateway, 4, 0), (sw, 2, 0.1), (sw, 7, 5)));
        // Nothing of its own, or too long ago: the console's listing stands.
        Assert.Null(OwnPortOf(4, (gateway, 4, 0)));
        Assert.Null(OwnPortOf(4, (gateway, 4, 0), (sw, 2, 30)));
        // Really moved to a client port on the gateway.
        Assert.Null(OwnPortOf(5, (gateway, 5, 0), (sw, 2, 0.1)));
    }
}
