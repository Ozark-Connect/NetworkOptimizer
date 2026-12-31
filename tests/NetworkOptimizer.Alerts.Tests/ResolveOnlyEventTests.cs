using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Alerts.Interfaces;
using NetworkOptimizer.Alerts.Models;
using NetworkOptimizer.Core.Enums;
using Xunit;

namespace NetworkOptimizer.Alerts.Tests;

/// <summary>
/// An event marked <see cref="AlertEvent.ResolveOnly"/>, run through the whole processor: it closes the open
/// alert, and no rule sees it, so nothing is stored or delivered.
/// </summary>
public class ResolveOnlyEventTests
{
    private const string Port = "aa:bb:cc:dd:ee:ff/eth3";

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task WanLinkSpeed_ClosesTheOpenAlert_AndIsStoredOnlyAsARecovery(bool resolveOnly, int stored)
    {
        var repository = await RunAsync(new AlertEvent
        {
            EventType = "wan.link_speed_recovered", Source = "wan", Title = "t", DeviceId = Port, ResolveOnly = resolveOnly,
        });

        repository.Verify(r => r.ResolveActiveAlertsAsync(
            It.Is<IReadOnlyCollection<string>>(t => t.Single() == "wan.link_speed_degraded"), Port, It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(r => r.SaveAlertAsync(It.IsAny<AlertHistoryEntry>(), It.IsAny<CancellationToken>()), Times.Exactly(stored));
    }

    [Fact]
    public async Task Starlink_ClosesOnlyTheConditionItNames()
    {
        var repository = await RunAsync(new AlertEvent
        {
            EventType = "starlink.recovered", Source = "starlink", Title = "t", DeviceId = "starlink:1", ResolveOnly = true,
            Context = new() { ["recovered_type"] = "starlink.eth_speed_degraded" },
        });

        repository.Verify(r => r.ResolveActiveAlertsAsync(
            It.Is<IReadOnlyCollection<string>>(t => t.Single() == "starlink.eth_speed_degraded"), "starlink:1", It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(r => r.SaveAlertAsync(It.IsAny<AlertHistoryEntry>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task<Mock<IAlertRepository>> RunAsync(AlertEvent alertEvent)
    {
        var repository = new Mock<IAlertRepository>();
        repository.Setup(r => r.ResolveActiveAlertsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        // A user's own catch-all rule: it must not see the event either.
        repository.Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AlertRule { Id = 1, Name = "Everything", EventTypePattern = "*", IsEnabled = true, MinSeverity = AlertSeverity.Info }]);

        var services = new ServiceCollection();
        services.AddScoped(_ => repository.Object);
        services.AddScoped(_ => Mock.Of<IAlertSiteScope>());
        var cooldowns = new AlertCooldownTracker();
        var service = new AlertProcessingService(
            NullLogger<AlertProcessingService>.Instance, new OneEventBus(alertEvent),
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new AlertRuleEvaluator(cooldowns, NullLogger<AlertRuleEvaluator>.Instance),
            new AlertCorrelationService(NullLogger<AlertCorrelationService>.Instance),
            [], cooldowns, Mock.Of<IAlertSiteNameResolver>(), Mock.Of<IConfiguration>());

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!;
        return repository;
    }

    private sealed class OneEventBus(AlertEvent alertEvent) : IAlertEventBus
    {
        public ValueTask PublishAsync(AlertEvent e, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public async IAsyncEnumerable<AlertEvent> ConsumeAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return alertEvent;
        }
    }
}
