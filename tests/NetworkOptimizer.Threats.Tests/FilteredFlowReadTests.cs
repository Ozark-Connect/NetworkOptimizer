using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Threats.Analysis;
using NetworkOptimizer.Threats.Blocking;
using NetworkOptimizer.Threats.Enrichment;
using NetworkOptimizer.Threats.Interfaces;
using NetworkOptimizer.Threats.Models;
using NetworkOptimizer.UniFi;
using Xunit;

namespace NetworkOptimizer.Threats.Tests;

/// <summary>What the flow collector asks the console for, against a console that records it.</summary>
public class FilteredFlowReadTests : IDisposable
{
    private const string GatewayMac = "02:00:00:00:00:01";
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly PublicListMatcher Lists = new([("203.0.113.0/24", PublicBlockLists.All[0])]);

    private readonly List<JsonNode> _reads = [];
    private readonly UniFiApiClient _client = new(NullLogger<UniFiApiClient>.Instance, "https://console.invalid", "", "", apiKey: "fixture-key");
    private string _deviceType = "udm";
    private HttpStatusCode? _refusesFilters;
    private bool _devicesFail;
    private bool _secondGateway;
    private string _secondGatewayMode = "managed_shadow_gateway";
    private string _gatewayExtra = "";
    private Func<JsonNode, string>? _flows;

    public FilteredFlowReadTests()
    {
        SetField("_httpClient", new HttpClient(new ScriptedHandler(Answer)));
        SetField("_isAuthenticated", true);
    }

    public void Dispose() => _client.Dispose();

    private void SetField(string name, object value) =>
        typeof(UniFiApiClient).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_client, value);

    private HttpResponseMessage Answer(HttpRequestMessage request, string? body)
    {
        if (!request.RequestUri!.AbsolutePath.EndsWith("/traffic-flows"))
            return _devicesFail ? throw new TaskCanceledException("timed out") : Json($$"""{"meta":{"rc":"ok"},"data":[{"mac":"{{GatewayMac}}","type":"{{_deviceType}}"{{_gatewayExtra}}}{{(_secondGateway ? $$""",{"mac":"02:00:00:00:00:02","type":"udm","device_mode_override":"{{_secondGatewayMode}}" }""" : "")}}]}""");
        var read = JsonNode.Parse(body!)!;
        _reads.Add(read);
        return _refusesFilters is { } refused && Filtered(read) ? new HttpResponseMessage(refused) { Content = new StringContent("{}") } : Json(_flows?.Invoke(read) ?? """{"data":[]}""");
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static string[] Part(JsonNode read, string name) => read[name].Deserialize<string[]>()!;

    private static bool Filtered(JsonNode read) => Part(read, "risk").Length + Part(read, "destination_port").Length + Part(read, "destination_ip").Length + Part(read, "source_ip").Length > 0;

    private static bool Unfiltered(JsonNode read) => !Filtered(read) && Part(read, "action").Length + Part(read, "source_mac").Length == 0;

    private async Task<bool> CollectAsync(PublicListMatcher lists, bool everyFlow) =>
        (await CollectAsync(lists, everyFlow ? null : [])).Read;

    private Task<(List<ThreatEvent> Events, bool Read)> CollectAsync(PublicListMatcher lists, IReadOnlyList<FlowInterestFilter.FlowReadFilter>? contactReads) =>
        CollectAsync(Service(), lists, contactReads, 30);

    private Task<(List<ThreatEvent> Events, bool Read)> CollectAsync(ThreatCollectionService service, PublicListMatcher lists,
        IReadOnlyList<FlowInterestFilter.FlowReadFilter>? contactReads, int minutes) =>
        service.CollectTrafficFlowsAsync(_client, null, lists, contactReads, Start, Start.AddMinutes(minutes), int.MaxValue, default);

    private static ThreatCollectionService Service()
    {
        var geo = new GeoEnrichmentService(NullLogger<GeoEnrichmentService>.Instance);
        return new ThreatCollectionService(Mock.Of<IServiceScopeFactory>(), NullLogger<ThreatCollectionService>.Instance,
            new ThreatEventNormalizer(NullLogger<ThreatEventNormalizer>.Instance), geo, new KillChainClassifier(),
            new ThreatPatternAnalyzer(NullLogger<ThreatPatternAnalyzer>.Instance), Mock.Of<IAlertEventBus>(), Mock.Of<IHttpClientFactory>(),
            Mock.Of<IUniFiClientAccessor>());
    }

    /// <summary>Several filtered requests cost a quiet site's console more than the one page that holds everything.</summary>
    [Theory]
    [InlineData(100, 30, true)]
    [InlineData(499, 30, true)]
    [InlineData(100, 300, false)]
    [InlineData(600, 30, false)]
    [InlineData(600, 5, true)]
    public async Task EveryFlowIsRead_WhileOnePageHoldsThem(int recordsIn30Minutes, int nextRange, bool everyFlow)
    {
        var service = Service();
        _flows = read => Unfiltered(read)
            ? new JsonObject { ["data"] = new JsonArray(Enumerable.Range((int)read["pageNumber"]! * 500, Math.Clamp(recordsIn30Minutes - (int)read["pageNumber"]! * 500, 0, 500))
                .Select(i => JsonNode.Parse($$"""{"id":"{{i}}","action":"allowed","risk":"low","direction":"outgoing"}""")).ToArray()) }.ToJsonString()
            : """{"data":[]}""";
        await CollectAsync(service, Lists, null, 30);
        _reads.Clear();

        await CollectAsync(service, Lists, [], nextRange);

        _reads.Any(Unfiltered).Should().Be(everyFlow);
        _reads.Any(Filtered).Should().Be(!everyFlow);
    }

    [Fact]
    public async Task ListsBlockedOutbound_ReadsTheGatewaysOwnConnections_AndNothingUnfiltered()
    {
        (await CollectAsync(Lists, everyFlow: false)).Should().BeTrue();

        _reads.Should().HaveCount(5).And.NotContain(r => Unfiltered(r));
        _reads.Should().ContainSingle(r => Part(r, "source_mac").SequenceEqual(new[] { GatewayMac }));
    }

    [Fact]
    public async Task NoLists_ReadsNoGatewayConnections()
    {
        await CollectAsync(PublicListMatcher.Empty, everyFlow: false);

        _reads.Should().HaveCount(4).And.NotContain(r => Unfiltered(r) || Part(r, "source_mac").Length > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownGateway_ReadsEveryFlow(bool devicesFail)
    {
        _deviceType = "usw";
        _devicesFail = devicesFail;

        await CollectAsync(Lists, everyFlow: false);

        _reads.Should().HaveCount(2).And.ContainSingle(r => Unfiltered(r));
    }

    /// <summary>An Express adopted as an access point passes no WAN traffic, so the site still has one gateway.</summary>
    [Fact]
    public async Task GatewayInAccessPointMode_IsNotASecondGateway()
    {
        _secondGateway = true;
        _secondGatewayMode = "mesh";

        await CollectAsync(Lists, everyFlow: false);

        _reads.Should().NotContain(r => Unfiltered(r));
        Part(_reads.Single(r => Part(r, "source_mac").Length > 0), "source_mac").Should().Equal(GatewayMac);
    }

    [Fact]
    public async Task TwoGateways_ReadsEveryFlow()
    {
        _secondGateway = true;

        await CollectAsync(Lists, everyFlow: false);

        _reads.Should().HaveCount(2).And.ContainSingle(r => Unfiltered(r));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task FiltersRefused_ReadsEveryFlow_AndDoesNotAskAgain(HttpStatusCode refusal)
    {
        _refusesFilters = refusal;

        (await CollectAsync(PublicListMatcher.Empty, everyFlow: false)).Should().BeTrue();
        _reads.Should().HaveCount(3).And.ContainSingle(r => Unfiltered(r));

        _reads.Clear();
        (await CollectAsync(PublicListMatcher.Empty, everyFlow: false)).Should().BeTrue();
        _reads.Should().HaveCount(2).And.NotContain(r => Filtered(r));
    }

    [Fact]
    public async Task GatewaysOwnIPv6_IsReadByItsAddresses_InBothWritings()
    {
        _gatewayExtra = ""","wan1":{"ipv6":["2a00:1450::5","fe80::1"]},"network_table":[{"ipv6_subnets":["2a00:1450:1::1/64","fd00::1/64"]}]""";

        await CollectAsync(Lists, everyFlow: false);

        _reads.Should().Contain(r => Part(r, "source_mac").Length > 0);
        Part(_reads.Single(r => Part(r, "source_ip").Length > 0), "source_ip").Should().BeEquivalentTo(
            "2a00:1450::5", "2a00:1450:0:0:0:0:0:5", "2a00:1450:1::1", "2a00:1450:1:0:0:0:0:1");
    }

    /// <summary>Without the fallback a refused address read would hold the sync point, poll after poll, until it gave up.</summary>
    [Fact]
    public async Task AddressFilterRefused_ReadsEveryFlow()
    {
        _flows = null;
        _refusesFilters = HttpStatusCode.BadRequest;

        (await CollectAsync(Lists, [new(Direction: ["outgoing"], DestinationIps: ["203.0.113.5"])])).Read.Should().BeTrue();

        _client.TrafficFlowFiltersRejected.Should().BeTrue();
        _reads.Should().ContainSingle(r => Unfiltered(r));
    }

    [Fact]
    public async Task FiltersIgnored_ReadsEveryFlowOnce_AndDoesNotAskAgain()
    {
        _flows = _ => """{"data":[{"id":"1","action":"allowed","risk":"low","direction":"outgoing","time":1767268900000,"source":{"ip":"192.0.2.10","port":50000},"destination":{"ip":"203.0.113.5","port":443}}]}""";

        var (events, read) = await CollectAsync(Lists, []);

        read.Should().BeTrue();
        events.Should().ContainSingle("the device reached a listed address, and only the full read could show it");
        _reads.Should().HaveCount(3, "one filtered read, then the full one and the blocked one");
        _reads.Clear();
        await CollectAsync(Lists, []);
        _reads.Should().HaveCount(2).And.NotContain(r => Filtered(r));
    }

    /// <summary>
    /// A console holding every kind of flow, with the listed address of each excepted or newly added. What the
    /// filtered reads keep must be what the full read keeps, except flows the agent blocked, which cannot exist.
    /// </summary>
    [Fact]
    public async Task FilteredReads_KeepWhatTheFullReadKeeps()
    {
        var listed = new[] { "203.0.113.5", "203.0.113.6", "203.0.113.7", "203.0.113.8" };
        var lists = new PublicListMatcher(listed.Select(a => (a, PublicBlockLists.All[0])));
        var start = Start.UtcDateTime;
        var exceptions = new[]
        {
            new BlockingException { Direction = ExceptionDirection.Outbound, Protocol = ExceptionProtocol.Tcp, PortFrom = 22067, PortTo = 22067 },
            new BlockingException { Direction = ExceptionDirection.Outbound, Device = "192.0.2.77" },
        };
        var before = OutboundListCoverage.Next(null, lists, listed[..3], exceptions, start.AddHours(-1), start.AddHours(-1));
        var coverage = OutboundListCoverage.Next(before, lists, listed, exceptions, start.AddMinutes(3), start.AddMinutes(5));

        var flows = new List<JsonNode>();
        var id = 0;
        foreach (var action in new[] { "allowed", "blocked" })
        foreach (var risk in new[] { "low", "medium", "high" })
        foreach (var direction in new[] { "incoming", "outgoing", "local" })
        foreach (var port in new[] { 22, 443, 4444, 22067 })
        foreach (var zone in new[] { "", "External" })
        foreach (var source in new[] { "192.0.2.10", "192.0.2.77", "gateway" })
        foreach (var destination in listed.Append("198.51.100.20"))
        {
            // The agent let an allowed flow to a listed address out only through an exception, before it held a new
            // entry, or from the gateway itself.
            if (action == "allowed" && listed[..3].Contains(destination)
                && source == "192.0.2.10" && port != 22067) continue;
            flows.Add(JsonNode.Parse($$"""{"id":"{{++id}}","action":"{{action}}","risk":"{{risk}}","direction":"{{direction}}","time":1767268900000,"source":{"ip":"{{(source == "gateway" ? "192.0.2.1" : source)}}","mac":"{{(source == "gateway" ? GatewayMac : "02:00:00:00:00:99")}}","port":50000},"destination":{"ip":"{{destination}}","port":{{port}},"zone_name":"{{zone}}"} }""")!);
        }
        bool Has(JsonNode read, string name, string? value) => Part(read, name) is not { Length: > 0 } wanted || wanted.Contains(value);
        _flows = read => new JsonObject
        {
            ["data"] = new JsonArray(flows.Where(f => Has(read, "action", (string?)f["action"]) && Has(read, "risk", (string?)f["risk"])
                && Has(read, "direction", (string?)f["direction"]) && Has(read, "destination_port", f["destination"]!["port"]!.ToString())
                && Has(read, "destination_ip", (string?)f["destination"]!["ip"]) && Has(read, "source_ip", (string?)f["source"]!["ip"])
                && Has(read, "source_mac", (string?)f["source"]!["mac"])).Skip((int)read["pageNumber"]! * 500).Take(500).Select(f => f.DeepClone()).ToArray()),
        }.ToJsonString();

        var full = await CollectAsync(lists, null);
        _reads.Clear();
        var filtered = await CollectAsync(lists, coverage.Reads(start));

        _reads.Should().NotContain(r => Unfiltered(r));
        full.Events.Should().NotBeEmpty();
        filtered.Events.Select(e => e.InnerAlertId).Should().BeEquivalentTo(full.Events.Select(e => e.InnerAlertId));
    }
}
