using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Repositories;
using NetworkOptimizer.Threats.Interfaces;
using NetworkOptimizer.Threats.Models;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>
/// The Threat Intelligence aggregate and drill-down queries on SQLite, which the InMemory provider cannot
/// translate-check: the one-pass summary, the top-signature step of Top Targeted Ports, and the IP drill-down.
/// </summary>
public class ThreatRepositoryQueryTests : IDisposable
{
    private const string Ip = "203.0.113.10";
    private static readonly DateTime T0 = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly NetworkOptimizerDbContext _db;
    private readonly ThreatRepository _repository;

    public ThreatRepositoryQueryTests()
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

    private static ThreatEvent Event(int minutes, string src, string dst, int port, string proto = "TCP",
        string sig = "Sig A", ThreatAction action = ThreatAction.Blocked) => new()
    {
        Timestamp = T0.AddMinutes(minutes),
        SourceIp = src,
        DestIp = dst,
        DestPort = port,
        Protocol = proto,
        SignatureName = sig,
        Category = "test",
        Severity = 2,
        Action = action,
        InnerAlertId = Guid.NewGuid().ToString()
    };

    private void Seed(params ThreatEvent[] events)
    {
        _db.ThreatEvents.AddRange(events);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Summary_counts_every_figure_in_one_pass_with_noise_filters_applied()
    {
        Seed(
            Event(1, "198.51.100.1", "192.0.2.1", 22),
            Event(2, "198.51.100.1", "192.0.2.1", 22, action: ThreatAction.Detected),
            Event(3, "198.51.100.2", "192.0.2.1", 443),
            Event(4, "198.51.100.9", "192.0.2.1", 8080));
        _repository.SetNoiseFilters([new ThreatNoiseFilter { SourceIp = "198.51.100.9", Enabled = true }]);

        var summary = await _repository.GetThreatSummaryAsync(T0, T0.AddHours(1));

        summary.TotalEvents.Should().Be(3);
        summary.BlockedCount.Should().Be(2);
        summary.DetectedCount.Should().Be(1);
        summary.UniqueSourceIps.Should().Be(2);
        summary.UniqueDestPorts.Should().Be(2);
    }

    [Fact]
    public async Task Summary_of_an_empty_range_is_all_zero()
    {
        Seed(Event(1, "198.51.100.1", "192.0.2.1", 22));

        var summary = await _repository.GetThreatSummaryAsync(T0.AddDays(1), T0.AddDays(2));

        summary.Should().BeEquivalentTo(new ThreatSummary());
    }

    [Fact]
    public async Task Top_targeted_ports_name_the_most_frequent_signature_per_port_and_protocol()
    {
        Seed(
            Event(1, "198.51.100.1", "192.0.2.1", 22, sig: "SSH scan"),
            Event(2, "198.51.100.2", "192.0.2.1", 22, sig: "SSH scan"),
            Event(3, "198.51.100.3", "192.0.2.1", 22, sig: "SSH brute force"),
            Event(4, "198.51.100.1", "192.0.2.1", 0, proto: "ICMP", sig: "Ping sweep"),
            Event(5, "198.51.100.1", "192.0.2.1", 0, proto: "GRE", sig: "Tunnel probe"),
            Event(6, "198.51.100.1", "192.0.2.1", 0, proto: "GRE", sig: "Another probe"));

        var ports = await _repository.GetTopTargetedPortsAsync(T0, T0.AddHours(1), 10);

        ports.Select(p => (p.Port, p.Protocol, p.EventCount, p.UniqueSourceIps, p.TopSignature)).Should().BeEquivalentTo(new[]
        {
            (22, (string?)"TCP", 3, 3, "SSH scan"),
            (0, (string?)"GRE", 2, 1, "Another probe"), // a tie goes to the first name in ordinal order
            (0, (string?)"ICMP", 1, 1, "Ping sweep"),
        });
    }

    [Fact]
    public async Task Ip_drilldown_returns_the_newest_events_from_both_sides_once_each()
    {
        Seed(
            Event(1, Ip, "192.0.2.1", 22),
            Event(2, "198.51.100.1", Ip, 22),
            Event(3, Ip, "192.0.2.1", 22),
            Event(4, "198.51.100.1", Ip, 22),
            Event(5, Ip, "192.0.2.1", 22),
            Event(6, Ip, Ip, 22),
            Event(7, "198.51.100.1", "192.0.2.1", 22));

        var events = await _repository.GetEventsByIpAsync(Ip, T0, T0.AddHours(1), limit: 4);

        events.Select(e => e.Timestamp).Should().Equal(T0.AddMinutes(6), T0.AddMinutes(5), T0.AddMinutes(4), T0.AddMinutes(3));
    }

    [Fact]
    public async Task Ip_drilldown_applies_noise_filters_to_both_sides()
    {
        Seed(
            Event(1, Ip, "192.0.2.1", 443),
            Event(2, Ip, "192.0.2.1", 22),
            Event(3, "198.51.100.1", Ip, 443),
            Event(4, "198.51.100.1", Ip, 22));
        _repository.SetNoiseFilters([new ThreatNoiseFilter { DestPort = 443, Enabled = true }]);

        var events = await _repository.GetEventsByIpAsync(Ip, T0, T0.AddHours(1));

        events.Select(e => e.DestPort).Should().Equal(22, 22);
    }
}
