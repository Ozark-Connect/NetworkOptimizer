using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>
/// A rollup InfluxDB refuses must fail, never report zero points: zero marks the unit as rolled, and the saved
/// cursor keeps it that way.
/// </summary>
public sealed class RollupRefusalTests : IDisposable
{
    private readonly HttpListener _influx = new();
    private readonly string _url;
    private volatile int _queryStatus = 401;

    public RollupRefusalTests()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _url = $"http://localhost:{port}/";
        _influx.Prefixes.Add(_url);
        _influx.Start();
        _ = AnswerAsync();
    }

    public void Dispose() => _influx.Close();

    private async Task AnswerAsync()
    {
        while (_influx.IsListening)
        {
            HttpListenerContext context;
            try { context = await _influx.GetContextAsync(); }
            catch { return; }
            var query = context.Request.Url!.AbsolutePath.EndsWith("/api/v2/query", StringComparison.Ordinal);
            context.Response.StatusCode = query ? _queryStatus : 200;
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{\"code\":\"x\",\"message\":\"refused\"}"));
            context.Response.Close();
        }
    }

    private sealed class DbFactory(DbContextOptions<NetworkOptimizerDbContext> options) : IDbContextFactory<NetworkOptimizerDbContext>
    {
        public NetworkOptimizerDbContext CreateDbContext() => new(options);
    }

    private sealed class PlainCredentials : ICredentialProtectionService
    {
        public string Encrypt(string plaintext) => plaintext;
        public string Decrypt(string encrypted) => encrypted;
        public bool IsEncrypted(string? value) => false;
        public void EnsureKeyExists() { }
    }

    private static MonitoringInfluxClient NewClient(DbContextOptions<NetworkOptimizerDbContext> options) =>
        new(new DbFactory(options), new PlainCredentials(), NullLogger<MonitoringInfluxClient>.Instance);

    private static DbContextOptions<NetworkOptimizerDbContext> NewDb() =>
        new DbContextOptionsBuilder<NetworkOptimizerDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private static IEnumerable<(string Name, Func<Task<int>> Run)> Rollups(MonitoringInfluxClient client) =>
        typeof(MonitoringInfluxClient).GetMethods()
            .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(RollupUnit)))
            .Select(m => (m.Name, (Func<Task<int>>)(() => (Task<int>)m.Invoke(client,
                [new RollupUnit(new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc)), CancellationToken.None])!)));

    [Fact]
    public async Task Every_rollup_fails_when_the_read_is_refused()
    {
        var options = NewDb();
        await using (var db = new NetworkOptimizerDbContext(options))
        {
            db.MonitoringSettings.Add(new MonitoringSettings
            {
                InfluxDbUrl = _url, InfluxDbOrg = "network-optimizer", InfluxDbToken = "test-token",
                InfluxDbBucket = "network_monitoring", InfluxDbLongtermBucket = "network_monitoring_longterm",
            });
            await db.SaveChangesAsync();
        }
        var client = NewClient(options);
        (await client.ReconfigureAsync(refreshSpeedTestBackfill: false)).Should().BeTrue();
        try
        {
            Rollups(client).Should().HaveCountGreaterThanOrEqualTo(5);
            foreach (var status in new[] { 401, 404 })
            {
                _queryStatus = status;
                foreach (var (name, run) in Rollups(client))
                    await run.Should().ThrowAsync<Exception>($"{name} must not read a {status} as an empty hour");
                await client.Invoking(c => c.QueryLastUsageRollupHourAsync(1)).Should().ThrowAsync<Exception>();
            }
        }
        finally
        {
            await client.DisposeOwnedAsync();
        }
    }

    [Fact]
    public async Task Every_rollup_fails_when_InfluxDB_is_not_configured()
    {
        var client = NewClient(NewDb());
        foreach (var (name, run) in Rollups(client))
            await run.Should().ThrowAsync<InvalidOperationException>(name);
    }
}
