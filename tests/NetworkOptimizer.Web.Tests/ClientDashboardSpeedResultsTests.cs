using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

/// <summary>Client Performance re-reads a client's results every few seconds, so the raw iperf3 output stays in the database.</summary>
public sealed class ClientDashboardSpeedResultsTests : IDisposable
{
    private const string Mac = "aa:bb:cc:dd:ee:ff";
    private const string Host = "192.0.2.10";
    private static readonly DateTime T0 = new(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"client-results-{Guid.NewGuid():N}");
    private readonly ClientDashboardService _service;

    public ClientDashboardSpeedResultsTests()
    {
        Directory.CreateDirectory(_dir);
        var paths = new SiteDatabasePaths(Path.Combine(_dir, "test.db"));
        var factory = new SiteDbContextFactory(paths);
        var site = new SiteContextService(new HttpContextAccessor(), paths);
        using (var db = factory.CreateForSite(site.Slug, site.IsDefault))
        {
            db.Database.EnsureCreated();
            db.Iperf3Results.AddRange(Row(SpeedTestDirection.BrowserToServer), Row(SpeedTestDirection.OpenSpeedTestWan));
            db.SaveChanges();
        }
        // Seeded with empty services: building a site's real ones needs the whole app.
        var registry = new SpeedTestServiceRegistry(null!, null!);
        var instances = (ConcurrentDictionary<string, SpeedTestServiceRegistry.SiteSpeedTestServices>)typeof(SpeedTestServiceRegistry)
            .GetField("_instances", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(registry)!;
        instances[site.Slug] = new(null!, null!, null!, null!, null!, null!);
        // The results read never touches the console, so its connection is never initialized.
        _service = new ClientDashboardService(NullLogger<ClientDashboardService>.Instance, factory,
            (UniFiConnectionService)RuntimeHelpers.GetUninitializedObject(typeof(UniFiConnectionService)),
            registry, new ConfigurationBuilder().Build(), null!, site,
            new MonitoringLiveStatsRegistry(null!), null!);
    }

    private static Iperf3Result Row(SpeedTestDirection direction) => new()
    {
        ClientMac = Mac, DeviceHost = Host, Direction = direction, Success = true, TestTime = T0,
        DownloadBitsPerSecond = 940_000_000, RawDownloadJson = "{\"raw\":1}", RawUploadJson = "{\"raw\":2}",
    };

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task The_pages_reads_leave_the_raw_output_and_keep_the_rest()
    {
        DateTime from = T0.AddHours(-1), to = T0.AddHours(1);
        List<Iperf3Result>[] reads =
        [
            await _service.GetSpeedResultsAsync(Mac, from, to),
            await _service.GetWanSpeedResultsAsync(Mac, from, to),
            await _service.GetSpeedResultsByHostAsync(Host, from, to),
            await _service.GetWanSpeedResultsByHostAsync(Host, from, to),
        ];

        foreach (var read in reads)
        {
            var row = read.Should().ContainSingle().Subject;
            row.RawDownloadJson.Should().BeNull();
            row.RawUploadJson.Should().BeNull();
            row.DownloadMbps.Should().Be(940);
            row.TestTime.Should().Be(T0);
        }
    }

    [Fact]
    public async Task The_api_read_keeps_the_raw_output()
    {
        var rows = await _service.GetSpeedResultsAsync(Mac, T0.AddHours(-1), T0.AddHours(1), includeRawJson: true);

        rows.Should().ContainSingle().Which.RawDownloadJson.Should().Be("{\"raw\":1}");
    }
}
