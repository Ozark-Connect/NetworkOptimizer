using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>
/// A site whose buckets were never provisioned fails every read, every few seconds. The first
/// failure warns; after it the bucket is not asked for again until the hold passes or setup reconfigures.
/// </summary>
public sealed class MonitoringInfluxClientFailureLogTests : IDisposable
{
    private const string MissingBucket = "failed to initialize execute state: could not find bucket \"test-network_monitoring\"";

    private readonly HttpListener _influx = new();
    private readonly string _url;
    private int _queries;
    private volatile bool _bucketExists;

    public MonitoringInfluxClientFailureLogTests()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        _url = $"http://localhost:{port}/";
        _influx.Prefixes.Add(_url);
        _influx.Start();
        _ = AnswerNotFoundAsync();
    }

    private async Task AnswerNotFoundAsync()
    {
        while (_influx.IsListening)
        {
            HttpListenerContext context;
            try { context = await _influx.GetContextAsync(); }
            catch { return; }

            if (_bucketExists)
            {
                context.Response.StatusCode = context.Request.Url!.AbsolutePath == "/ping" ? 204 : 200;
                if (context.Response.StatusCode == 200)
                {
                    Interlocked.Increment(ref _queries);
                    context.Response.ContentType = "text/csv";
                }
                context.Response.Close();
                continue;
            }

            Interlocked.Increment(ref _queries);
            var body = Encoding.UTF8.GetBytes($"{{\"code\":\"not found\",\"message\":\"{MissingBucket.Replace("\"", "\\\"")}\"}}");
            context.Response.StatusCode = 404;
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(body);
            context.Response.Close();
        }
    }

    public void Dispose() => _influx.Close();

    private sealed class TestDbFactory : IDbContextFactory<NetworkOptimizerDbContext>
    {
        private readonly DbContextOptions<NetworkOptimizerDbContext> _options;
        public TestDbFactory(DbContextOptions<NetworkOptimizerDbContext> options) => _options = options;
        public NetworkOptimizerDbContext CreateDbContext() => new(_options);
    }

    private sealed class NoopCredentialProtection : ICredentialProtectionService
    {
        public string Encrypt(string plaintext) => plaintext;
        public string Decrypt(string encrypted) => encrypted;
        public bool IsEncrypted(string? value) => false;
        public void EnsureKeyExists() { }
    }

    private sealed class RecordingLogger : ILogger<MonitoringInfluxClient>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    [Fact]
    public async Task A_repeated_query_failure_warns_once()
    {
        var (client, logger) = await ConfiguredClientAsync();
        try
        {
            (await client.ReconfigureAsync(refreshSpeedTestBackfill: false)).Should().BeTrue();

            for (var i = 0; i < 3; i++)
                (await client.QueryWifiClientBandsAsync(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow)).Should().BeEmpty();

            _queries.Should().Be(1, "a missing bucket is not asked for again");

            (await client.ReconfigureAsync(refreshSpeedTestBackfill: false)).Should().BeTrue();
            (await client.QueryWifiClientBandsAsync(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow)).Should().BeEmpty();
            _queries.Should().Be(2, "setup may have created the bucket");

            Failures(logger).Select(e => e.Level).Should().Equal(LogLevel.Warning, LogLevel.Debug);
        }
        finally
        {
            await client.DisposeOwnedAsync();
        }
    }

    [Fact]
    public async Task A_passing_health_check_ends_the_hold()
    {
        var (client, _) = await ConfiguredClientAsync();
        try
        {
            (await client.ReconfigureAsync(refreshSpeedTestBackfill: false)).Should().BeTrue();
            await client.QueryWifiClientBandsAsync(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow);

            // AP Telemetry creates the bucket and checks health, with no reconfigure.
            _bucketExists = true;
            (await client.CheckHealthAsync()).Reachable.Should().BeTrue();
            var before = _queries;
            await client.QueryWifiClientBandsAsync(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow);

            _queries.Should().Be(before + 1, "the bucket answers now");
        }
        finally
        {
            await client.DisposeOwnedAsync();
        }
    }

    [Fact]
    public async Task A_missing_bucket_never_warns_while_Monitoring_is_off()
    {
        var (client, logger) = await ConfiguredClientAsync(monitoringOn: false);
        try
        {
            (await client.ReconfigureAsync(refreshSpeedTestBackfill: false)).Should().BeTrue();
            (await client.QueryWifiClientBandsAsync(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow)).Should().BeEmpty();

            Failures(logger).Select(e => e.Level).Should().Equal(LogLevel.Debug);
        }
        finally
        {
            await client.DisposeOwnedAsync();
        }
    }

    [Fact]
    public async Task A_rollup_still_fails_while_its_bucket_is_held()
    {
        var (client, _) = await ConfiguredClientAsync();
        try
        {
            (await client.ReconfigureAsync(refreshSpeedTestBackfill: false)).Should().BeTrue();
            var rollup = () => client.QueryFirstUsageRollupHourAsync(1);

            await rollup.Should().ThrowAsync<InfluxDB.Client.Core.Exceptions.NotFoundException>();
            // Held now, so nothing is sent. "No data" here would mark the hours as rolled for good.
            await rollup.Should().ThrowAsync<InfluxDB.Client.Core.Exceptions.NotFoundException>();
            _queries.Should().Be(1);
        }
        finally
        {
            await client.DisposeOwnedAsync();
        }
    }

    private static List<(LogLevel Level, string Message)> Failures(RecordingLogger logger)
    {
        lock (logger.Entries)
            return logger.Entries.Where(e => e.Message.Contains("InfluxDB query failed")).ToList();
    }

    [Fact]
    public async Task Concurrent_query_failures_warn_once()
    {
        var (client, logger) = await ConfiguredClientAsync();
        try
        {
            (await client.ReconfigureAsync(refreshSpeedTestBackfill: false)).Should().BeTrue();

            await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
                client.QueryWifiClientBandsAsync(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow))));

            Failures(logger).Count(e => e.Level == LogLevel.Warning).Should().Be(1);
        }
        finally
        {
            await client.DisposeOwnedAsync();
        }
    }

    [Fact]
    public async Task A_repeated_flush_failure_logs_an_error_once()
    {
        var (client, logger) = await ConfiguredClientAsync();
        try
        {
            (await client.ReconfigureAsync(refreshSpeedTestBackfill: false)).Should().BeTrue();

            for (var i = 0; i < 3; i++)
            {
                await client.WriteLinkSpeedAsync("aa:bb:cc:dd:ee:ff", "eth0", 1000, true, DateTime.UtcNow);
                await client.FlushAsync();
            }

            _queries.Should().Be(3, "each flush sends its one point");
            List<(LogLevel Level, string Message)> drops;
            lock (logger.Entries)
                drops = logger.Entries.Where(e => e.Message.Contains("Failed to flush monitoring points")).ToList();
            drops.Should().HaveCount(3);
            drops.Count(e => e.Level == LogLevel.Error).Should().Be(1);
            drops.Skip(1).Should().OnlyContain(e => e.Level == LogLevel.Debug);
        }
        finally
        {
            await client.DisposeOwnedAsync();
        }
    }

    private async Task<(MonitoringInfluxClient Client, RecordingLogger Logger)> ConfiguredClientAsync(bool monitoringOn = true)
    {
        var options = new DbContextOptionsBuilder<NetworkOptimizerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using (var db = new NetworkOptimizerDbContext(options))
        {
            db.MonitoringSettings.Add(new MonitoringSettings
            {
                Enabled = monitoringOn,
                InfluxDbUrl = _url,
                InfluxDbLongtermBucket = "test-network_monitoring",
                InfluxDbOrg = "test-org",
                InfluxDbToken = "test-token",
                InfluxDbBucket = "test-network_monitoring",
            });
            await db.SaveChangesAsync();
        }

        var logger = new RecordingLogger();
        return (new MonitoringInfluxClient(new TestDbFactory(options), new NoopCredentialProtection(), logger), logger);
    }
}
