using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.ApAgent;
using NetworkOptimizer.WiFi.Helpers;
using NetworkOptimizer.WiFi.Models;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>
/// After a site moves, the channel recommendation leaves out everything measured at the old
/// location, and the memory collector keeps the recorded move current. With no move, every
/// input passes through untouched.
/// </summary>
public class ChannelMemorySiteMoveTests
{
    private const string Ap = "aa:bb:cc:dd:ee:01";
    private const string OtherAp = "aa:bb:cc:dd:ee:02";

    private static readonly DateTime Now = DateTime.UtcNow;
    private static readonly DateTime MovedAt = Now.AddDays(-3);
    private static readonly DateTimeOffset Moved = new(MovedAt);

    private readonly Mock<IChannelMemoryRepository> _repository = new();
    private readonly List<ApNeighborSighting> _sightings = new();
    private readonly List<ApChannelOutcome> _outcomes = new();
    private readonly List<ApSiblingSignal> _siblings = new();
    private DateTime? _recorded;

    public ChannelMemorySiteMoveTests()
    {
        // Honors the requested window, so a load that asks for too little history fails here too.
        _repository.Setup(r => r.GetNeighborSightingsSinceAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime since, CancellationToken _) => _sightings.Where(s => s.LastSeenUtc >= since).ToList());
        _repository.Setup(r => r.GetOutcomesSinceAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _outcomes.ToList());
        _repository.Setup(r => r.GetSiblingSignalsSinceAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _siblings.ToList());
        _repository.Setup(r => r.GetChangesSinceAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ApChannelChange>());
        _repository.Setup(r => r.GetLatestConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ApChannelChange>());
        _repository.Setup(r => r.GetSiteMovedAtAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _recorded);
        _repository.Setup(r => r.SetSiteMovedAtAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback((DateTime? at, CancellationToken _) => _recorded = at)
            .Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task Neighbors_from_the_old_location_are_left_out()
    {
        AddNeighborhood("00:11:22:33", MovedAt.AddDays(-10), MovedAt.AddHours(-6));
        AddNeighborhood("00:11:22:44", MovedAt, Now.AddHours(-1));

        var (neighbors, movedAt) = await Service().LoadRememberedNeighborsAsync();

        movedAt.Should().Be(Moved);
        neighbors.Should().HaveCount(3).And.OnlyContain(n => n.Bssid.StartsWith("00:11:22:44"));
    }

    [Fact]
    public async Task Without_a_move_every_neighbor_in_the_window_is_kept()
    {
        AddNeighborhood("00:11:22:33", Now.AddDays(-20), Now.AddHours(-1));
        AddNeighborhood("00:11:22:44", Now.AddDays(-15), Now.AddDays(-10));

        var (neighbors, movedAt) = await Service().LoadRememberedNeighborsAsync();

        movedAt.Should().BeNull();
        neighbors.Should().HaveCount(6);
    }

    [Fact]
    public async Task A_move_is_found_from_neighbors_older_than_the_window_the_engine_merges()
    {
        var outsideWindow = Now - ChannelMemoryHelper.NeighborMemoryWindow - TimeSpan.FromDays(2);
        AddNeighborhood("00:11:22:33", outsideWindow.AddDays(-5), outsideWindow);
        AddNeighborhood("00:11:22:44", MovedAt, Now.AddHours(-1));

        var (neighbors, movedAt) = await Service().LoadRememberedNeighborsAsync();

        movedAt.Should().Be(Moved);
        neighbors.Should().HaveCount(3);
    }

    [Fact]
    public async Task Neighbors_past_the_merge_window_stay_out_without_a_move()
    {
        var outsideWindow = Now - ChannelMemoryHelper.NeighborMemoryWindow - TimeSpan.FromDays(2);
        AddNeighborhood("00:11:22:33", outsideWindow.AddDays(-5), outsideWindow);

        var (neighbors, movedAt) = await Service().LoadRememberedNeighborsAsync();

        movedAt.Should().BeNull();
        neighbors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Channel_outcomes_from_before_the_move_are_left_out(bool moved)
    {
        _outcomes.Add(Outcome(36, MovedAt.AddDays(-2)));
        _outcomes.Add(Outcome(149, MovedAt.AddDays(1)));

        var context = await Service(connected: true).GetHistoricalContextAsync(Aps(), moved ? Moved : null);

        var channels = context!.Stress![RadioBand.Band5GHz][Ap].Keys;
        channels.Should().Contain(149);
        channels.Contains(36).Should().Be(!moved);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Old_neighbors_lower_the_trust_in_history_only_without_a_move(bool moved)
    {
        // Enough evidence to be fully trusted in quiet air, and less than that in crowded air.
        _outcomes.Add(Outcome(149, MovedAt.AddDays(1), samples: ChannelMemoryHelper.MinLongTermSamples + 2));
        for (var i = 0; i < 10; i++)
            _sightings.Add(Sighting($"00:11:22:33:{i:x2}:01", MovedAt.AddDays(-10), MovedAt.AddHours(-6), signal: -45));

        var context = await Service(connected: true).GetHistoricalContextAsync(Aps(), moved ? Moved : null);

        var trust = context!.Credibility.GetValueOrDefault(RadioBand.Band5GHz)
            ?.GetValueOrDefault(Ap)?.GetValueOrDefault(149) ?? 0;
        if (moved) trust.Should().Be(1.0);
        else trust.Should().BeLessThan(1.0);
    }

    [Theory]
    [InlineData(true, -70, 1)]
    [InlineData(false, -40, 2)]
    public async Task Ap_to_ap_signal_from_before_the_move_is_left_out(bool moved, int signal, int days)
    {
        _siblings.Add(Sibling(MovedAt.AddDays(-2), -40));
        _siblings.Add(Sibling(MovedAt.AddDays(1), -70));

        var signals = await Service().GetRememberedSiblingSignalsAsync(moved ? Moved : null);

        signals![RadioBand.Band5GHz].Should().ContainSingle()
            .Which.Value.Should().Be(new RememberedSiblingSignal(signal, days));
    }

    [Fact]
    public void Client_rates_from_before_the_move_are_left_out()
    {
        var before = new ClientRateSample(36, 80, -60, MovedAt.AddDays(-2).Date, 10, 800);
        var after = new ClientRateSample(149, 80, -60, MovedAt.AddDays(1).Date, 10, 900);
        var rates = new Dictionary<string, IReadOnlyList<ClientRateSample>> { [Ap] = new[] { before, after } };

        WiFiOptimizerService.SinceSiteMove(rates, Moved)![Ap.ToUpperInvariant()].Should().Equal(after);
        rates[Ap].Should().HaveCount(2, "the cached history is shared and must not change");
        WiFiOptimizerService.SinceSiteMove(rates, null).Should().BeSameAs(rates);
    }

    [Fact]
    public void Console_metrics_from_before_the_move_are_left_out()
    {
        var before = new SiteWiFiMetrics { Timestamp = Moved.AddMinutes(-5) };
        var after = new SiteWiFiMetrics { Timestamp = Moved };
        var metrics = new List<SiteWiFiMetrics> { before, after };

        WiFiOptimizerService.SinceSiteMove(metrics, Moved).Should().Equal(after);
        WiFiOptimizerService.SinceSiteMove(metrics, null).Should().BeSameAs(metrics);
    }

    [Fact]
    public async Task Collector_records_a_move_once()
    {
        AddNeighborhood("00:11:22:33", MovedAt.AddDays(-10), MovedAt.AddHours(-6));
        AddNeighborhood("00:11:22:44", MovedAt, Now.AddHours(-1));

        await Collector().UpdateSiteMoveAsync(Service(), CancellationToken.None);
        await Collector().UpdateSiteMoveAsync(Service(), CancellationToken.None);

        _recorded.Should().Be(MovedAt);
        VerifyWrites(1);
    }

    [Fact]
    public async Task Collector_clears_the_move_when_an_old_neighbor_is_heard_again()
    {
        _recorded = MovedAt;
        AddNeighborhood("00:11:22:33", MovedAt.AddDays(-10), Now.AddHours(-1));
        AddNeighborhood("00:11:22:44", MovedAt, Now.AddHours(-1));

        await Collector().UpdateSiteMoveAsync(Service(), CancellationToken.None);

        _recorded.Should().BeNull();
        VerifyWrites(1);
    }

    [Fact]
    public async Task Collector_keeps_the_record_after_the_old_neighbors_are_pruned()
    {
        _recorded = MovedAt;
        AddNeighborhood("00:11:22:44", MovedAt, Now.AddHours(-1));

        await Collector().UpdateSiteMoveAsync(Service(), CancellationToken.None);

        _recorded.Should().Be(MovedAt);
        VerifyWrites(0);
    }

    [Fact]
    public async Task Collector_writes_nothing_without_a_move()
    {
        AddNeighborhood("00:11:22:33", MovedAt.AddDays(-10), Now.AddHours(-1));

        await Collector().UpdateSiteMoveAsync(Service(), CancellationToken.None);

        VerifyWrites(0);
    }

    private void VerifyWrites(int count) =>
        _repository.Verify(r => r.SetSiteMovedAtAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Exactly(count));

    private void AddNeighborhood(string prefix, DateTime first, DateTime last)
    {
        for (var i = 1; i <= 3; i++)
            _sightings.Add(Sighting($"{prefix}:{i:x2}:01", first, last));
    }

    private static ApNeighborSighting Sighting(string bssid, DateTime first, DateTime last, int signal = -65) => new()
    {
        ApMac = Ap, Band = "na", Bssid = bssid, Channel = 36, WidthMhz = 80, SignalDbm = signal, SightingCount = 5,
        Ssid = "Neighbor", FirstSeenUtc = first, LastSeenUtc = last,
    };

    private static ApChannelOutcome Outcome(int channel, DateTime at, int samples = 200) => new()
    {
        ApMac = Ap, Band = "na", Channel = channel, WidthMhz = 80, BucketDate = at.Date, LastSampleUtc = at,
        SampleCount = samples, UtilizationSum = 20.0 * samples, InterferenceSum = 5.0 * samples, TxRetrySum = 2.0 * samples,
    };

    private static ApSiblingSignal Sibling(DateTime at, int signal) => new()
    {
        ObserverMac = Ap, SourceMac = OtherAp, Band = "na", BucketDate = at.Date, SignalDbm = signal, SampleCount = 1,
        LastSeenUtc = at,
    };

    private static List<AccessPointSnapshot> Aps() => new()
    {
        new AccessPointSnapshot
        {
            Mac = Ap, Name = "AP 1",
            Radios = new List<RadioSnapshot> { new() { Band = RadioBand.Band5GHz, Channel = 44, ChannelWidth = 80 } },
        },
    };

    /// <summary>
    /// Only the channel memory is real. Connected means a client that fails every console call,
    /// which leaves the history on the stored outcomes alone.
    /// </summary>
    private WiFiOptimizerService Service(bool connected = false)
    {
        var connection = (UniFiConnectionService)RuntimeHelpers.GetUninitializedObject(typeof(UniFiConnectionService));
        if (connected)
        {
            SetField(connection, "_client", RuntimeHelpers.GetUninitializedObject(typeof(UniFiApiClient)));
            SetField(connection, "_isConnected", true);
        }

        var service = (WiFiOptimizerService)RuntimeHelpers.GetUninitializedObject(typeof(WiFiOptimizerService));
        SetField(service, "_connectionService", connection);
        SetField(service, "_channelMemoryRepository", _repository.Object);
        SetField(service, "_logger", NullLogger<WiFiOptimizerService>.Instance);
        SetField(service, "_loggerFactory", NullLoggerFactory.Instance);
        SetField(service, "_siteSlug", "main");
        SetField(service, "_apAgentInsights", InsightsWithoutAgents());
        return service;
    }

    private static ApAgentInsightsRegistry InsightsWithoutAgents()
    {
        var roams = (ApAgentRoamCollector)RuntimeHelpers.GetUninitializedObject(
            typeof(ApAgentRoamCollector));
        SetField(roams, "_vapsByAp",
            new ConcurrentDictionary<string, IReadOnlyList<ApAgentVap>>());
        var registry = new ApAgentInsightsRegistry(Mock.Of<IServiceProvider>());
        var instances = (ConcurrentDictionary<string,
            ApAgentInsightsRegistry.SiteApAgentInsights>)Field(registry, "_instances").GetValue(registry)!;
        instances["main"] = new(roams, null!, null!, null!);
        return registry;
    }

    private ChannelMemoryCollectionService Collector()
    {
        var collector = (ChannelMemoryCollectionService)RuntimeHelpers.GetUninitializedObject(typeof(ChannelMemoryCollectionService));
        SetField(collector, "_repository", _repository.Object);
        SetField(collector, "_logger", NullLogger<ChannelMemoryCollectionService>.Instance);
        SetField(collector, "_siteSlug", "main");
        return collector;
    }

    private static FieldInfo Field(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException($"{target.GetType().Name} has no field {name}");

    private static void SetField(object target, string name, object? value) => Field(target, name).SetValue(target, value);
}
