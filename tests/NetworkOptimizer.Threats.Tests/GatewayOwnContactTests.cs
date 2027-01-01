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
using Xunit;

namespace NetworkOptimizer.Threats.Tests;

/// <summary>
/// The gateway's own connection to a listed address can be recorded twice, by its agent and as a flow. It is
/// saved and alerted on once, whichever arrives first.
/// </summary>
public class GatewayOwnContactTests
{
    private const string Gateway = "203.0.113.5", Listed = "198.51.100.7";
    private static readonly DateTime Start = DateTime.UtcNow.AddMinutes(-5);

    private readonly List<ThreatEvent> _saved = [];
    private readonly List<AlertEvent> _alerts = [];
    private readonly ThreatCollectionService _service;
    private readonly IThreatRepository _repository;

    private bool _ownBlock;

    public GatewayOwnContactTests()
    {
        var bus = new Mock<IAlertEventBus>();
        bus.Setup(b => b.PublishAsync(It.IsAny<AlertEvent>(), It.IsAny<CancellationToken>()))
            .Callback((AlertEvent e, CancellationToken _) => _alerts.Add(e)).Returns(ValueTask.CompletedTask);
        var sink = new Mock<IIpsOutboundSink>();
        sink.Setup(s => s.IsBlockedOutbound(It.IsAny<string?>(), It.IsAny<string>())).Returns(() => _ownBlock);
        _service = new ThreatCollectionService(Mock.Of<IServiceScopeFactory>(), NullLogger<ThreatCollectionService>.Instance,
            new ThreatEventNormalizer(NullLogger<ThreatEventNormalizer>.Instance),
            new GeoEnrichmentService(NullLogger<GeoEnrichmentService>.Instance), new KillChainClassifier(),
            new ThreatPatternAnalyzer(NullLogger<ThreatPatternAnalyzer>.Instance), bus.Object, Mock.Of<IHttpClientFactory>(),
            Mock.Of<IUniFiClientAccessor>(), ipsOutbound: sink.Object);
        var repository = new Mock<IThreatRepository>();
        repository.Setup(r => r.SaveEventsAsync(It.IsAny<List<ThreatEvent>>(), It.IsAny<CancellationToken>()))
            .Callback((List<ThreatEvent> e, CancellationToken _) => _saved.AddRange(e)).Returns(Task.CompletedTask);
        repository.Setup(r => r.HasEventAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<EventSource?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string s, string d, DateTime from, DateTime to, EventSource? source, string? category, string? prefix, CancellationToken _) =>
                _saved.Any(e => e.SourceIp == s && e.DestIp == d && e.Timestamp >= from && e.Timestamp <= to
                    && (source == null || e.EventSource == source) && (category == null || e.Category == category)
                    && (prefix == null || e.InnerAlertId.StartsWith(prefix))));
        _repository = repository.Object;
    }

    private static ThreatEvent Contact(string id, DateTime at, string source = Gateway, ThreatAction action = ThreatAction.Detected, long? durationMs = null) => new()
    {
        EventSource = EventSource.TrafficFlow, Category = PublicListContact.Category, SignatureName = "", SourceIp = source, DestIp = Listed,
        DestPort = 82, Protocol = "TCP", Direction = "outgoing", Action = action, Timestamp = at, InnerAlertId = id, FlowDurationMs = durationMs,
    };

    private static ThreatEvent Agent(DateTime at) => Contact($"gateway-own:{at.Ticks}", at);

    private Task Run(ThreatEvent e) => _service.ProcessAndSaveAsync([e], _repository, new FakeSettings(), null, CancellationToken.None);

    [Fact]
    public async Task AgentReport_IsSavedAndAlertedAsReached()
    {
        await Run(Agent(Start));

        _saved.Should().ContainSingle().Which.SignatureName.Should().StartWith("Reached an address on");
        _alerts.Should().ContainSingle().Which.EventType.Should().Be("threats.public_list_contact");
    }

    [Theory]
    [InlineData(ThreatAction.Detected, " reached a blocked address")]
    [InlineData(ThreatAction.Blocked, " tried to reach a blocked address")]
    public async Task AddressAutomaticBlockingBlocksItself_TitleSaysWhetherItGotThrough(ThreatAction action, string ending)
    {
        _ownBlock = true;

        await Run(Contact("gateway-own:1", Start, action: action));

        _alerts.Should().ContainSingle().Which.Title.Should().StartWith("Automatic Blocking: ").And.EndWith(ending);
    }

    [Theory]
    [InlineData(1, 60_000)]    // an ordinary flow, dated at its end
    [InlineData(60, 3_600_000)] // an hour-long one still reaches back to the report
    public async Task FlowAfterTheAgentReport_IsNotRecordedAgain(int endsAfterMinutes, int durationMs)
    {
        await Run(Agent(Start));
        await Run(Contact("flow-1", Start.AddMinutes(endsAfterMinutes), durationMs: durationMs));

        _saved.Should().ContainSingle();
        _alerts.Should().ContainSingle();
    }

    [Fact]
    public async Task AgentReportAfterTheFlow_IsNotRecordedAgain()
    {
        await Run(Contact("flow-1", Start.AddMinutes(2), durationMs: 120_000));
        await Run(Agent(Start));

        _saved.Should().ContainSingle().Which.InnerAlertId.Should().Be("flow-1");
    }

    [Fact]
    public async Task LaterConnections_AndOtherDevices_AreStillRecorded()
    {
        await Run(Agent(Start.AddHours(-1)));
        await Run(Agent(Start));
        await Run(Contact("flow-1", Start, source: "192.0.2.20"));
        await Run(Contact("gateway-agent:1", Start, action: ThreatAction.Blocked));

        _saved.Should().HaveCount(4);
    }
}
