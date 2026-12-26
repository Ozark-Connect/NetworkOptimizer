using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Threats.Analysis;
using NetworkOptimizer.Threats.Blocking;
using NetworkOptimizer.Threats.Enrichment;
using NetworkOptimizer.Threats.Interfaces;
using NetworkOptimizer.Threats.Models;
using Xunit;

namespace NetworkOptimizer.Threats.Tests;

/// <summary>
/// A threat whose address Automatic Blocking leaves open raises an alert the default rules deliver, once a day
/// per device and signature. The console hands CyberSecure alerts over as traffic flows, which no default rule covers.
/// </summary>
public class LeftOpenAlertTests
{
    private const string Reason = "it is a shared cloud service";

    private sealed class Sink(string? reason) : IIpsOutboundSink
    {
        public bool IsBlockedOutbound(string? site, string address) => false;
        public Task<IpsOutboundOutcome?> OnIpsOutboundAlertAsync(string? site, IpsOutboundAlert alert, CancellationToken ct) =>
            Task.FromResult<IpsOutboundOutcome?>(null);
        public string? LeftOpenReason(string? site, string clientIp, string remoteIp, long signatureId) => reason;
    }

    private static (ThreatCollectionService Service, List<AlertEvent> Alerts) Build(string? reason)
    {
        var alerts = new List<AlertEvent>();
        var bus = new Mock<IAlertEventBus>();
        bus.Setup(b => b.PublishAsync(It.IsAny<AlertEvent>(), It.IsAny<CancellationToken>()))
            .Callback((AlertEvent e, CancellationToken _) => alerts.Add(e)).Returns(ValueTask.CompletedTask);
        var service = new ThreatCollectionService(Mock.Of<IServiceScopeFactory>(), NullLogger<ThreatCollectionService>.Instance,
            new ThreatEventNormalizer(NullLogger<ThreatEventNormalizer>.Instance),
            new GeoEnrichmentService(NullLogger<GeoEnrichmentService>.Instance), new KillChainClassifier(),
            new ThreatPatternAnalyzer(NullLogger<ThreatPatternAnalyzer>.Instance), bus.Object, Mock.Of<IHttpClientFactory>(),
            Mock.Of<IUniFiClientAccessor>(), ipsOutbound: new Sink(reason));
        return (service, alerts);
    }

    private static ThreatEvent Flow(string source = "192.168.1.50", string dest = "203.0.113.10", int severity = 5) => new()
    {
        EventSource = EventSource.TrafficFlow, SignatureId = 2023764, SignatureName = "ET MALWARE Example Checkin",
        Category = "emerging-malware", SourceIp = source, DestIp = dest, DestPort = 80, Protocol = "TCP",
        Severity = severity, Direction = "outgoing", Timestamp = DateTime.UtcNow,
    };

    private static Task Run(ThreatCollectionService service, params ThreatEvent[] events) =>
        service.ProcessAndSaveAsync([.. events], Mock.Of<IThreatRepository>(), new FakeSettings(), null, CancellationToken.None);

    [Fact]
    public async Task LeftOpen_IsACriticalIpsEvent_WithTheReason()
    {
        var (service, alerts) = Build(Reason);

        await Run(service, Flow(severity: 4));

        var alert = alerts.Should().ContainSingle().Subject;
        alert.EventType.Should().Be("threats.ips_event");
        alert.Severity.Should().Be(AlertSeverity.Critical);
        alert.Title.Should().Be("IPS: ET MALWARE Example Checkin");
        alert.Message.Should().EndWith($"Automatic Blocking left 203.0.113.10 open: {Reason}.");
    }

    [Fact]
    public async Task LeftOpen_AlertsOncePerDeviceAndSignature_WhateverTheAddress()
    {
        var (service, alerts) = Build(Reason);

        await Run(service, Flow(), Flow(dest: "203.0.113.11"));
        await Run(service, Flow(dest: "203.0.113.12"));
        await Run(service, Flow(source: "192.168.1.51"));

        alerts.Where(a => a.EventType == "threats.ips_event").Select(a => a.DeviceIp).Should().Equal("192.168.1.50", "192.168.1.51");
        alerts.Where(a => a.EventType == "threats.traffic_flow").Should().HaveCount(2, "a rule on traffic flows still sees every one");
    }

    [Fact]
    public async Task OtherFlows_KeepTheirEventType()
    {
        var (service, alerts) = Build(null);

        await Run(service, Flow());

        var alert = alerts.Should().ContainSingle().Subject;
        alert.EventType.Should().Be("threats.traffic_flow");
        alert.Message.Should().NotContain("left");
    }
}