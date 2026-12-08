using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Web.Services.Monitoring;
using Xunit;

namespace NetworkOptimizer.Web.Tests.CableModem;

public class CableModemAlertEvaluatorTests
{
    private const string UncorrectablesEvent = "cable_modem.uncorrectable_errors";

    private static (CableModemAlertEvaluator Evaluator, List<AlertEvent> Published) Create()
    {
        var published = new List<AlertEvent>();
        var bus = new Mock<IAlertEventBus>();
        bus.Setup(b => b.PublishAsync(It.IsAny<AlertEvent>(), It.IsAny<CancellationToken>()))
            .Callback<AlertEvent, CancellationToken>((e, _) => published.Add(e))
            .Returns(ValueTask.CompletedTask);
        return (new CableModemAlertEvaluator(bus.Object, NullLogger<CableModemAlertEvaluator>.Instance), published);
    }

    // Healthy levels, so only the uncorrectables check can publish.
    private static ValueTask Evaluate(CableModemAlertEvaluator evaluator, long totalUncorrectables, long ofdmUncorrectables) =>
        evaluator.EvaluateAsync(1, "Cable Modem", 40, 0, 44, 0, 0, totalUncorrectables, ofdmUncorrectables);

    [Fact]
    public async Task OfdmBurstUnderItsThreshold_WithNoScQamErrors_RaisesNothing()
    {
        var (evaluator, published) = Create();

        await Evaluate(evaluator, totalUncorrectables: 4_000, ofdmUncorrectables: 4_000);

        published.Should().BeEmpty();
    }

    [Fact]
    public async Task ScQamPartOverFiveHundred_Raises_AndNamesSCQam()
    {
        var (evaluator, published) = Create();

        await Evaluate(evaluator, totalUncorrectables: 501 + 4_000, ofdmUncorrectables: 4_000);

        var alert = published.Should().ContainSingle(e => e.EventType == UncorrectablesEvent).Subject;
        alert.Message.Should().Be("Cable modem Cable Modem had 501 uncorrectable FEC errors on its SC-QAM channels since the last poll, exceeding the 500 threshold.");
        (alert.MetricValue, alert.ThresholdValue).Should().Be((501.0, 500.0));
    }

    [Fact]
    public async Task OfdmPartOverFiveThousand_Raises_AndNamesOfdm()
    {
        var (evaluator, published) = Create();

        await Evaluate(evaluator, totalUncorrectables: 5_001, ofdmUncorrectables: 5_001);

        var alert = published.Should().ContainSingle(e => e.EventType == UncorrectablesEvent).Subject;
        alert.Message.Should().Be("Cable modem Cable Modem had 5,001 uncorrectable FEC errors on its OFDM channels since the last poll, exceeding the 5,000 threshold.");
        (alert.MetricValue, alert.ThresholdValue).Should().Be((5001.0, 5000.0));
        alert.Context["metric"].Should().Be("ofdm_uncorrectables_delta");
    }

    [Fact]
    public async Task BothPartsOverTheirThresholds_RaiseOneAlertNamingBoth()
    {
        var (evaluator, published) = Create();

        await Evaluate(evaluator, totalUncorrectables: 600 + 6_000, ofdmUncorrectables: 6_000);

        published.Should().ContainSingle(e => e.EventType == UncorrectablesEvent)
            .Which.Message.Should().Contain("600 uncorrectable FEC errors on its SC-QAM channels and 6,000 on its OFDM channels");
    }
}
