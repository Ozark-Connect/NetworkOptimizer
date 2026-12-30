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
            return _devicesFail ? throw new TaskCanceledException("timed out") : Json($$"""{"meta":{"rc":"ok"},"data":[{"mac":"{{GatewayMac}}","type":"{{_deviceType}}"}{{(_secondGateway ? """,{"mac":"02:00:00:00:00:02","type":"udm"}""" : "")}}]}""");
        var read = JsonNode.Parse(body!)!;
        _reads.Add(read);
        return _refusesFilters is { } refused && Filtered(read) ? new HttpResponseMessage(refused) { Content = new StringContent("{}") } : Json("""{"data":[]}""");
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static string[] Part(JsonNode read, string name) => read[name].Deserialize<string[]>()!;

    private static bool Filtered(JsonNode read) => Part(read, "risk").Length + Part(read, "destination_port").Length > 0;

    private static bool Unfiltered(JsonNode read) => !Filtered(read) && Part(read, "action").Length + Part(read, "source_mac").Length == 0;

    private async Task<bool> CollectAsync(PublicListMatcher lists, bool everyFlow)
    {
        var geo = new GeoEnrichmentService(NullLogger<GeoEnrichmentService>.Instance);
        var service = new ThreatCollectionService(Mock.Of<IServiceScopeFactory>(), NullLogger<ThreatCollectionService>.Instance,
            new ThreatEventNormalizer(NullLogger<ThreatEventNormalizer>.Instance), geo, new KillChainClassifier(),
            new ThreatPatternAnalyzer(NullLogger<ThreatPatternAnalyzer>.Instance), Mock.Of<IAlertEventBus>(), Mock.Of<IHttpClientFactory>(),
            Mock.Of<IUniFiClientAccessor>());
        return (await service.CollectTrafficFlowsAsync(_client, lists, everyFlow, Start, Start.AddMinutes(30), int.MaxValue, default)).Read;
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
}
