using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Repositories;
using NetworkOptimizer.Threats.Models;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>
/// Compaction of repeated Traffic Flow events, and every aggregate reading the same numbers before and after it.
/// </summary>
public class ThreatEventCompactionTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Cutoff = T0.AddHours(6);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly NetworkOptimizerDbContext _db;
    private readonly ThreatRepository _repository;

    public ThreatEventCompactionTests()
    {
        _connection.Open();
        _db = new NetworkOptimizerDbContext(new DbContextOptionsBuilder<NetworkOptimizerDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _repository = new ThreatRepository(_db, NullLogger<ThreatRepository>.Instance);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private static ThreatEvent Flow(double minutes, string src = "192.0.2.10", string dst = "203.0.113.5", int port = 443,
        int srcPort = 50000, string proto = "TCP", string sig = "Flow: HTTPS outgoing blocked",
        ThreatAction action = ThreatAction.Blocked, KillChainStage stage = KillChainStage.Monitored,
        EventSource source = EventSource.TrafficFlow, int severity = 2, long? bytes = 100, string? country = null) => new()
    {
        Timestamp = T0.AddMinutes(minutes),
        SourceIp = src,
        SourcePort = srcPort,
        DestIp = dst,
        DestPort = port,
        Protocol = proto,
        SignatureName = sig,
        Category = "test",
        Severity = severity,
        Action = action,
        KillChainStage = stage,
        EventSource = source,
        Direction = "outgoing",
        BytesTotal = bytes,
        FlowDurationMs = 20,
        CountryCode = country,
        InnerAlertId = Guid.NewGuid().ToString()
    };

    private void Seed(params ThreatEvent[] events)
    {
        _db.ThreatEvents.AddRange(events);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private List<ThreatEvent> Rows() => _db.ThreatEvents.AsNoTracking().OrderBy(e => e.Id).ToList();

    [Fact]
    public async Task Folds_same_key_rows_of_one_hour_into_the_earliest()
    {
        Seed(Flow(5, srcPort: 50001, bytes: 10), Flow(20, srcPort: 50002, bytes: null), Flow(50, srcPort: 50003, bytes: 30));

        var r = await _repository.CompactEventsAsync(Cutoff);

        r.Should().BeEquivalentTo(new { RowsBefore = 3, RowsAfter = 1, Batches = 1, ResumeFrom = (DateTime?)null });
        var row = Rows().Should().ContainSingle().Subject;
        row.Timestamp.Should().Be(T0.AddMinutes(5));
        row.LastSeen.Should().Be(T0.AddMinutes(50));
        row.Occurrences.Should().Be(3);
        row.BytesTotal.Should().Be(40);
        row.FlowDurationMs.Should().BeNull();
        row.SourcePort.Should().Be(0);
    }

    [Fact]
    public async Task Keeps_distinct_keys_hours_recent_rows_IPS_and_WAF_apart()
    {
        Seed(
            Flow(5), Flow(6, port: 80), Flow(7, dst: "203.0.113.6"), Flow(8, action: ThreatAction.Detected),
            Flow(9, sig: "Other"), Flow(10, stage: KillChainStage.Reconnaissance), Flow(11, severity: 3),
            Flow(65), Flow(66),                                   // next hour: folds on its own
            Flow(360), Flow(361),                                 // at the cutoff hour: stays raw
            Flow(12, source: EventSource.Ips), Flow(13, source: EventSource.Ips),
            Flow(14, source: EventSource.Waf), Flow(15, source: EventSource.Waf));

        await _repository.CompactEventsAsync(Cutoff);

        var rows = Rows();
        rows.Should().HaveCount(14);
        rows.Where(e => e.Occurrences == 2).Should().ContainSingle().Which.Timestamp.Should().Be(T0.AddMinutes(65));
        rows.Count(e => e.EventSource != EventSource.TrafficFlow).Should().Be(4);
        rows.Where(e => e.Timestamp >= Cutoff).Should().HaveCount(2).And.OnlyContain(e => e.LastSeen == null);
    }

    [Fact]
    public async Task Never_folds_a_partial_hour_at_the_cutoff()
    {
        Seed(Flow(361), Flow(362));

        await _repository.CompactEventsAsync(Cutoff.AddMinutes(30));

        Rows().Should().HaveCount(2).And.OnlyContain(e => e.Occurrences == 1);
    }

    [Fact]
    public async Task Server_source_port_stays_in_the_key_and_sequences_do_not_change()
    {
        // UDP from 443 to an ephemeral port is a late reply: Attack Sequences drops it. Ephemeral sources fold to 0.
        Seed(
            Flow(5, src: "198.51.100.1", proto: "UDP", srcPort: 443, port: 61635, stage: KillChainStage.Reconnaissance),
            Flow(6, src: "198.51.100.1", proto: "UDP", srcPort: 443, port: 61635, stage: KillChainStage.Reconnaissance),
            Flow(7, src: "198.51.100.1", proto: "UDP", srcPort: 51000, port: 61635, stage: KillChainStage.Monitored),
            Flow(8, src: "198.51.100.1", proto: "UDP", srcPort: 52000, port: 61635, stage: KillChainStage.Monitored),
            Flow(9, src: "198.51.100.2", srcPort: 40000, port: 22, stage: KillChainStage.Reconnaissance),
            Flow(10, src: "198.51.100.2", srcPort: 40001, port: 22, stage: KillChainStage.Reconnaissance),
            Flow(11, src: "198.51.100.2", srcPort: 40002, port: 23, stage: KillChainStage.Monitored));
        var before = Json(await _repository.GetAttackSequencesAsync(T0, Cutoff));

        await _repository.CompactEventsAsync(Cutoff);

        Rows().Where(e => e.Occurrences > 1).Select(e => e.SourcePort).Should().BeEquivalentTo([443, 0, 0]);
        Json(await _repository.GetAttackSequencesAsync(T0, Cutoff)).Should().Be(before);
    }

    [Fact]
    public async Task A_late_row_folds_into_the_compacted_row()
    {
        Seed(Flow(20, bytes: 1), Flow(30, bytes: 2));
        await _repository.CompactEventsAsync(Cutoff);
        Seed(Flow(10, bytes: 4), Flow(55, bytes: 8));

        var r = await _repository.CompactEventsAsync(Cutoff);

        r.RowsBefore.Should().Be(3);
        var row = Rows().Should().ContainSingle().Subject;
        row.Timestamp.Should().Be(T0.AddMinutes(10));
        row.LastSeen.Should().Be(T0.AddMinutes(55));
        row.Occurrences.Should().Be(4);
        row.BytesTotal.Should().Be(15);
    }

    [Fact]
    public async Task A_second_run_with_nothing_new_changes_nothing()
    {
        Seed(Flow(5), Flow(6), Flow(70));
        await _repository.CompactEventsAsync(Cutoff);
        var rows = Json(Rows());

        var r = await _repository.CompactEventsAsync(Cutoff);

        r.RowsBefore.Should().Be(0);
        Json(Rows()).Should().Be(rows);
    }

    [Fact]
    public async Task A_spent_budget_leaves_the_rest_for_the_next_run()
    {
        Seed(Flow(5), Flow(6), Flow(65), Flow(66));

        var first = await _repository.CompactEventsAsync(Cutoff, budget: TimeSpan.Zero);
        var second = await _repository.CompactEventsAsync(Cutoff, first.ResumeFrom, TimeSpan.FromMinutes(1));

        first.Should().BeEquivalentTo(new { Batches = 0, ResumeFrom = (DateTime?)T0 });
        second.Should().BeEquivalentTo(new { RowsBefore = 4, RowsAfter = 2, Batches = 1, ResumeFrom = (DateTime?)null });
        Rows().Should().HaveCount(2);
    }

    [Fact]
    public async Task Small_batches_end_on_whole_hours_and_resume_where_they_stopped()
    {
        // Hours 0, 1, and 3 each hold three same-key rows; with two rows a batch, no batch may split an hour.
        // Batches: hour 0, hour 1, hours 2-3, then the empty rest up to the cutoff.
        Seed(Flow(5), Flow(6), Flow(7), Flow(65), Flow(66), Flow(67), Flow(185), Flow(186), Flow(187), Flow(361));
        var repo = new ThreatRepository(_db, NullLogger<ThreatRepository>.Instance) { CompactionBatchRows = 2 };

        var all = await repo.CompactEventsAsync(Cutoff);

        all.Should().BeEquivalentTo(new { RowsBefore = 9, RowsAfter = 3, Batches = 4, ResumeFrom = (DateTime?)null });
        Rows().Where(e => e.Timestamp < Cutoff).Select(e => e.Occurrences).Should().Equal(3, 3, 3);
    }

    [Fact]
    public async Task Outside_WAL_batches_use_the_smaller_size()
    {
        // The test database is in-memory (journal mode "memory"), so the non-WAL size applies.
        Seed(Flow(5), Flow(6), Flow(7), Flow(65), Flow(66), Flow(67), Flow(185), Flow(186), Flow(187));
        var repo = new ThreatRepository(_db, NullLogger<ThreatRepository>.Instance) { CompactionBatchRows = 100, NonWalBatchRows = 2 };

        var r = await repo.CompactEventsAsync(Cutoff);

        r.Should().BeEquivalentTo(new { RowsBefore = 9, RowsAfter = 3, Batches = 4, ResumeFrom = (DateTime?)null });
    }
    [Fact]
    public async Task Noise_filters_still_hide_compacted_rows()
    {
        Seed(Flow(5), Flow(6), Flow(7, src: "192.0.2.20"));
        await _repository.CompactEventsAsync(Cutoff);
        _repository.SetNoiseFilters([new ThreatNoiseFilter { SourceIp = "192.0.2.10", DestPort = 443, Enabled = true }]);

        var summary = await _repository.GetThreatSummaryAsync(T0, Cutoff);

        summary.TotalEvents.Should().Be(1);
        summary.UniqueSourceIps.Should().Be(1);
    }

    [Fact]
    public async Task Every_aggregate_reads_the_same_before_and_after()
    {
        Seed(MixedFixture());
        var before = await SnapshotAsync();

        var r = await _repository.CompactEventsAsync(Cutoff);
        r.RowsBefore.Should().BeGreaterThan(r.RowsAfter);
        _db.ThreatEvents.Count().Should().BeLessThan(MixedFixture().Length);

        var after = await SnapshotAsync();
        after.Should().Equal(before);
    }

    // Repeats across sources, ports, signatures, actions, stages, countries, and three hours, plus raw rows past the cutoff.
    private static ThreatEvent[] MixedFixture()
    {
        var list = new List<ThreatEvent>();
        var sources = new[] { "192.0.2.10", "192.0.2.11", "198.51.100.7" };
        var ports = new[] { 443, 22, 80 };
        var sigs = new[] { "Sig A", "Sig B" };
        var i = 0;
        for (var hour = 0; hour < 3; hour++)
        foreach (var src in sources)
        foreach (var port in ports)
        foreach (var sig in sigs)
        {
            var repeats = 1 + (i++ % 4);
            for (var n = 0; n < repeats; n++)
                list.Add(Flow(hour * 60 + 3 + n * 7 + (i % 5), src: src, port: port, sig: sig, srcPort: 40000 + n,
                    action: i % 3 == 0 ? ThreatAction.Detected : ThreatAction.Blocked,
                    stage: port == 22 ? KillChainStage.Reconnaissance : KillChainStage.Monitored,
                    severity: 1 + (i % 5), country: src.StartsWith("198.") ? "NL" : null));
        }
        list.Add(Flow(400)); list.Add(Flow(401));
        list.Add(Flow(5, source: EventSource.Ips, sig: "ET SCAN")); list.Add(Flow(6, source: EventSource.Ips, sig: "ET SCAN"));
        return list.ToArray();
    }

    private async Task<List<string>> SnapshotAsync()
    {
        var from = T0;
        var to = T0.AddHours(8);
        return
        [
            Json(await _repository.GetThreatSummaryAsync(from, to)),
            Json(await _repository.GetTopTargetedPortsAsync(from, to, 10)),
            Json(await _repository.GetTimelineAsync(from, to, 60)),
            Json((await _repository.GetKillChainDistributionAsync(from, to)).OrderBy(k => k.Key)),
            Json(await _repository.GetTopSourcesAsync(from, to, 10)),
            Json((await _repository.GetCountryDistributionAsync(from, to)).OrderBy(k => k.Key)),
            Json(await _repository.GetAttackSequencesAsync(from, to, 50)),
            Json(await _repository.GetTopDestinationIpsAsync(from, to, 50)),
            Json((await _repository.GetThreatCountsByPortAsync(from, to)).OrderBy(k => k.Key)),
            Json(await _repository.GetThreatCountByPortAsync(443, from, to)),
            Json(await _repository.SearchIpsAsync(from, to, ipPrefix: "192.0.2.")),
        ];
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value);
}
