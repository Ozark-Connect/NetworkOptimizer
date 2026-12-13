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

    private const string DsPowerEvent = "cable_modem.ds_power_out_of_range";
    private const string ChannelLossEvent = "cable_modem.channel_loss";

    private static ValueTask EvaluatePower(CableModemAlertEvaluator evaluator, double dsPower, CmDsPowerRange? range = null) =>
        evaluator.EvaluateAsync(1, "Cable Modem", 40, dsPower, 44, 0, 0, 0, dsPowerRange: range);

    [Fact]
    public async Task DsPowerInsideTheDefaultRange_RaisesNothing()
    {
        var (evaluator, published) = Create();

        await EvaluatePower(evaluator, 7.5);
        await EvaluatePower(evaluator, -7.5);

        published.Should().BeEmpty();
    }

    [Fact]
    public async Task DsPowerPastTheDefaultRange_Raises_AndNamesTheRange()
    {
        var (evaluator, published) = Create();

        await EvaluatePower(evaluator, 9.4);

        var alert = published.Should().ContainSingle(e => e.EventType == DsPowerEvent).Subject;
        alert.Message.Should().Be("Cable modem Cable Modem downstream power averaged 9.4 dBmV, outside the -8 to 8 dBmV alert range.");
        alert.ThresholdValue.Should().Be(8.0);
    }

    [Fact]
    public async Task ASiteRange_ReplacesTheDefault()
    {
        var (evaluator, published) = Create();
        var range = new CmDsPowerRange(-6, 11);

        await EvaluatePower(evaluator, 9.4, range);
        published.Should().BeEmpty();

        await EvaluatePower(evaluator, -6.5, range);
        published.Should().ContainSingle(e => e.EventType == DsPowerEvent)
            .Which.Message.Should().EndWith("outside the -6 to 11 dBmV alert range.");
    }

    [Fact]
    public async Task DsPowerAlert_RearmsOnlyTwoDbInsideTheRange()
    {
        var (evaluator, published) = Create();

        await EvaluatePower(evaluator, 9);
        await EvaluatePower(evaluator, 6.5);
        await EvaluatePower(evaluator, 9);
        published.Should().ContainSingle();

        await EvaluatePower(evaluator, 6);
        await EvaluatePower(evaluator, 9);
        published.Where(e => e.EventType == DsPowerEvent).Should().HaveCount(2);
    }

    private static List<NetworkOptimizer.Monitoring.Models.DsChannel> Channels(int count, params int[] missing) =>
        Enumerable.Range(1, count).Where(id => !missing.Contains(id))
            .Select(id => new NetworkOptimizer.Monitoring.Models.DsChannel
            {
                ChannelId = id, Frequency = 393_000_000 + id * 6_000_000L, Modulation = "QAM256", LockStatus = "Locked"
            }).ToList();

    private static ValueTask EvaluateChannels(CableModemAlertEvaluator evaluator, List<NetworkOptimizer.Monitoring.Models.DsChannel> channels) =>
        evaluator.EvaluateAsync(1, "Cable Modem", 40, 0, 44, channels.Count, 4, 0, downstreamChannels: channels);

    [Fact]
    public async Task ChannelsBlankedForAFewPolls_RaiseNoChannelLoss()
    {
        var (evaluator, published) = Create();
        await EvaluateChannels(evaluator, Channels(30));

        await EvaluateChannels(evaluator, Channels(30, 27, 28, 29, 30));
        await EvaluateChannels(evaluator, Channels(30, 27, 28, 29, 30));
        await EvaluateChannels(evaluator, Channels(30));

        published.Should().BeEmpty();
    }

    [Fact]
    public async Task ChannelsMissingPastTheHold_RaiseChannelLoss()
    {
        var (evaluator, published) = Create();
        await EvaluateChannels(evaluator, Channels(30));

        for (var poll = 0; poll <= CmLockTracker.HoldPolls; poll++)
            await EvaluateChannels(evaluator, Channels(30, 27, 28, 29, 30));

        published.Should().ContainSingle(e => e.EventType == ChannelLossEvent)
            .Which.Message.Should().Be("Cable modem Cable Modem dropped from 30 to 26 locked downstream channels (4 lost).");
    }

    [Fact]
    public async Task ChannelsMovedToNewFrequencies_RaiseNothing_AndALaterLossStillRaises()
    {
        var (evaluator, published) = Create();
        await EvaluateChannels(evaluator, Channels(30));

        var moved = Channels(30);
        for (var i = 26; i < 30; i++)
            moved[i] = new NetworkOptimizer.Monitoring.Models.DsChannel
            {
                ChannelId = i + 1, Frequency = 900_000_000 + i * 6_000_000L, Modulation = "QAM256", LockStatus = "Locked"
            };
        for (var poll = 0; poll <= CmLockTracker.HoldPolls + 1; poll++)
            await EvaluateChannels(evaluator, moved);
        published.Should().BeEmpty();

        var lost = moved.Take(26).ToList();
        for (var poll = 0; poll <= CmLockTracker.HoldPolls; poll++)
            await EvaluateChannels(evaluator, lost);
        published.Should().ContainSingle(e => e.EventType == ChannelLossEvent)
            .Which.Message.Should().Be("Cable modem Cable Modem dropped from 30 to 26 locked downstream channels (4 lost).");
    }

    [Fact]
    public async Task WithoutTheChannelList_ADropRaisesAtOnce()
    {
        var (evaluator, published) = Create();

        await evaluator.EvaluateAsync(1, "Cable Modem", 40, 0, 44, 30, 4, 0);
        await evaluator.EvaluateAsync(1, "Cable Modem", 40, 0, 44, 26, 4, 0);

        published.Should().ContainSingle(e => e.EventType == ChannelLossEvent);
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
