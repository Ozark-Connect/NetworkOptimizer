using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.AgentProtocol;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using Xunit;
using static NetworkOptimizer.Storage.Services.MonitoringInfluxClient;

namespace NetworkOptimizer.Web.Tests.Services.Monitoring.LanHealth;

/// <summary>
/// A whole roll-up hour, from the stats, events and raw readings Influx returns to the stored row and the Link Score.
/// The trunk replays a real hour: 286 errors under load tests, then a reseat that dropped the link once.
/// </summary>
public class LanHealthHourBuilderTests
{
    private const string GatewayMac = "aa:bb:cc:00:00:01";
    private const string SwitchMac = "aa:bb:cc:00:00:02";
    private static readonly DateTime Hour = new(2026, 1, 1, 19, 0, 0, DateTimeKind.Utc);

    private sealed record Reading(string Mac, DateTime Time, string IfName, string PortId, string Field, double Value);

    private static LinkRecord Link(LinkKind kind, bool server = false) => new()
    {
        Id = $"{GatewayMac}|5-{SwitchMac}|9", Kind = kind, SpeedMbps = 10000, FullDuplex = true, ClientsBehind = 3, ServerOnPort = server,
        Upstream = new LinkEnd { DeviceMac = GatewayMac, DeviceName = "Gateway", DeviceType = DeviceType.Gateway, PortIdx = 5, IfName = "eth4" },
        Downstream = kind == LinkKind.Access ? new LinkEnd { DeviceName = "Server", IsUniFi = false }
            : new LinkEnd { DeviceMac = SwitchMac, DeviceName = "Switch", DeviceType = DeviceType.Switch, PortIdx = 9, IfName = "Port 9" },
    };

    private static DateTime T(int minute, int second) => Hour.AddMinutes(minute).AddSeconds(second);

    /// <summary>A counter's readings: 0 at the start of the hour, then each rise with the reading just before it, then flat.</summary>
    private static IEnumerable<Reading> Counter(string mac, string ifName, string portId, string field, params (DateTime Before, DateTime At, double Rise)[] rises)
    {
        double v = 0;
        yield return new(mac, Hour, ifName, portId, field, v);
        foreach (var (before, at, rise) in rises)
        {
            yield return new(mac, before, ifName, portId, field, v);
            yield return new(mac, at, ifName, portId, field, v += rise);
        }
        yield return new(mac, T(59, 50), ifName, portId, field, v);
    }

    private static List<Reading> TrunkErrors() =>
    [
        .. Counter(GatewayMac, "eth4", "eth4", InfluxFieldNames.PortRxErrors, (T(17, 45), T(18, 43), 40), (T(18, 46), T(19, 43), 92), (T(21, 46), T(22, 13), 6)),
        .. Counter(SwitchMac, "Port 9", "0/9", "errors_in", (T(1, 5), T(1, 7), 1), (T(16, 14), T(16, 16), 1), (T(17, 47), T(17, 49), 25), (T(18, 51), T(18, 53), 51),
            (T(20, 25), T(20, 28), 35), (T(21, 28), T(21, 31), 7), (T(21, 58), T(22, 1), 27), (T(23, 33), T(23, 36), 1)),
        new(GatewayMac, T(18, 0), "eth4", "eth4", "rate_out_bps", 9.4e9),
    ];

    /// <summary>Builds the hour with one drop at 25:12, back in 21 s, as the gateway's switch chip reports it.</summary>
    private static async Task<LanHealthEvidenceBuilder.LinkHour> BuildAsync(LinkRecord link, List<Reading> readings, bool readFails = false)
    {
        var all = readings.Concat(Counter(GatewayMac, "eth4", "eth4", "ucast_pkts_in", (T(1, 0), T(50, 0), 500_000_000))).ToList();
        var stats = all.GroupBy(r => (r.Mac, r.IfName, r.PortId, r.Field)).Select(g => new PortFieldStats(Hour, g.Key.Mac, g.Key.IfName, g.Key.PortId, g.Key.Field,
            g.First().Value, g.Last().Value, g.Min(r => r.Value), g.Max(r => r.Value), null)).ToList();
        stats.Add(new PortFieldStats(Hour, GatewayMac, "eth4", "swchip:eth4", InfluxFieldNames.ChipLinkSpeedMbps, 10000, 10000, 10000, 10000, null));
        // Traffic, or an access port reads as asleep and its drop is explained.
        foreach (var rate in LanHealthBurstLoad.RateFields)
            stats.Add(new PortFieldStats(Hour, GatewayMac, "eth4", "eth4", rate, 1e8, 1e8, 1e8, 1e8, 1e8));
        var x = new LanHealthEvidenceBuilder.HourInputs
        {
            Hour = Hour, Ports = stats,
            Events =
            [
                new LanEventPoint(T(25, 12), GatewayMac, SwitchPortLinkSink.LinkDownEvent, "eth4", null, null, null),
                new LanEventPoint(T(25, 33), GatewayMac, SwitchPortLinkSink.LinkUpEvent, "eth4", null, "10000", null),
            ],
        };
        Task<IReadOnlyList<(DateTime, string, string, string, double)>> Read(string mac, DateTime from, DateTime to, IReadOnlyList<string> fields, IReadOnlyCollection<string> keys)
        {
            if (readFails) throw new HttpRequestException("timeout");
            return Task.FromResult<IReadOnlyList<(DateTime, string, string, string, double)>>(all
                .Where(r => r.Mac == mac && r.Time >= from && r.Time < to && fields.Contains(r.Field) && (keys.Contains(r.IfName) || keys.Contains(r.PortId)))
                .Select(r => (r.Time, r.IfName, r.PortId, r.Field, r.Value)).ToList());
        }
        return (await LanHealthHourBuilder.BuildAsync([link], x, new Dictionary<string, LinkRecord> { [SwitchMac] = link },
            new Dictionary<string, HashSet<string>>(), 1, Read, NullLogger.Instance, CancellationToken.None)).Single();
    }

    /// <summary>The link as the report scores it from its stored row, an hour after.</summary>
    private static LinkHealth Scored(LinkRecord link, LanHealthLinkHour row) => LanHealthReportBuilder.Build([link],
        new Dictionary<string, List<LanHealthLinkHour>> { [link.Id] = [row] }, new Dictionary<string, List<LanHealthLinkHour>>(),
        [], false, null, FindingText.Utc, Hour.AddHours(-46), Hour.AddHours(2)).Links.Single();

    [Fact]
    public async Task ATrunksErrorsBeforeADrop_ScoreAsLinkErrors()
    {
        var link = Link(LinkKind.FabricWired);
        var hour = await BuildAsync(link, TrunkErrors());

        hour.Row.Drops.Should().Be(1);
        hour.Row.ErrorBursts.Should().Be(286);
        var stored = LanHealthIncidentJson.Deserialize(hour.Row.IncidentsJson);
        stored.Single(i => i.Kind == IncidentKind.Drop).AttachedErrors.Should().Be(0);
        stored.Where(i => i.Kind == IncidentKind.ErrorBurst).Select(i => i.Count).Should().BeEquivalentTo([138.0, 148.0]);
        stored.Where(i => i.Kind == IncidentKind.ErrorBurst).Should().OnlyContain(i => i.ErrorsAt < T(25, 0) && i.LoadDownBps == 9.4e9);

        var health = Scored(link, hour.Row);
        var finding = health.Findings.Should().ContainSingle(f => f.Points > 0).Subject;
        finding.Class.Should().Be("Link Errors");
        finding.Severity.Should().Be(FindingSeverity.Warning);
        // 286 errors over two days: 143 a day.
        health.Score.Should().BeApproximately(74.8, 0.1);
    }

    [Fact]
    public async Task ADropsOwnErrors_DoNotScore()
    {
        var link = Link(LinkKind.FabricWired);
        var hour = await BuildAsync(link, [.. Counter(SwitchMac, "Port 9", "0/9", "errors_in", (T(25, 10), T(25, 40), 200), (T(26, 30), T(27, 20), 86))]);

        hour.Row.ErrorBursts.Should().Be(0);
        LanHealthIncidentJson.Deserialize(hour.Row.IncidentsJson).Should().ContainSingle().Which.AttachedErrors.Should().Be(286);
        Scored(link, hour.Row).Score.Should().Be(100);
    }

    [Fact]
    public async Task AFailedRawRead_LeavesTheHourAsItWas()
    {
        var hour = await BuildAsync(Link(LinkKind.FabricWired), TrunkErrors(), readFails: true);

        hour.Row.ErrorBursts.Should().Be(0);
        LanHealthIncidentJson.Deserialize(hour.Row.IncidentsJson).Should().ContainSingle().Which.AttachedErrors.Should().Be(286);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAccessPortsErrorsBeforeADrop_AreItsOwnBurst(bool server)
    {
        // A server's port goes through the drop split, an end client's through its restart timing.
        var hour = await BuildAsync(Link(LinkKind.Access, server), TrunkErrors());

        hour.Row.ErrorBursts.Should().Be(138);
        var stored = LanHealthIncidentJson.Deserialize(hour.Row.IncidentsJson);
        stored.Single(i => i.Kind == IncidentKind.Drop).Steps.Should().Match(s => server ? s == null : s != null);
        stored.Single(i => i.Kind == IncidentKind.ErrorBurst).ErrorsAt.Should().Be(T(18, 43));
    }
}