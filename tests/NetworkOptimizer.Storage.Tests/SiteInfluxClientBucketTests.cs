using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using Xunit;

namespace NetworkOptimizer.Storage.Tests;

/// <summary>
/// A secondary site's InfluxDB client, built from real main and site databases: the buckets it
/// reads and writes after ReconfigureAsync.
/// </summary>
public sealed class SiteInfluxClientBucketTests : IAsyncLifetime
{
    private const string Site = "branch";

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("no-site-client-buckets-");
    private SiteDatabasePaths _paths = null!;
    private SiteDbContextFactory _siteDbFactory = null!;
    private readonly List<MonitoringInfluxClient> _clients = new();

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

    public async Task InitializeAsync()
    {
        _paths = new SiteDatabasePaths(Path.Combine(_directory.FullName, "network_optimizer.db"));
        _siteDbFactory = new SiteDbContextFactory(_paths);
        Directory.CreateDirectory(_paths.GetSiteDataDir(Site));
        foreach (var (slug, isDefault) in new[] { ("main", true), (Site, false) })
        {
            await using var db = _siteDbFactory.CreateForSite(slug, isDefault);
            await db.Database.EnsureCreatedAsync();
        }
    }

    public async Task DisposeAsync()
    {
        foreach (var client in _clients)
            await client.DisposeOwnedAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);
    }

    private async Task SetMainAsync(string primary, string longterm)
    {
        await using var db = _siteDbFactory.CreateForSite("main", isDefault: true);
        db.MonitoringSettings.Add(new MonitoringSettings
        {
            InfluxDbUrl = "http://127.0.0.1:1",
            InfluxDbToken = "shared-token",
            InfluxDbOrg = "test-org",
            InfluxDbBucket = primary,
            InfluxDbLongtermBucket = longterm,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>Adds the site's row. A row built with no names keeps the model's defaults.</summary>
    private async Task SetSiteRowAsync(string? primary = null, string? longterm = null, bool modelDefaults = false)
    {
        await using var db = _siteDbFactory.CreateForSite(Site);
        var row = new MonitoringSettings();
        if (!modelDefaults)
        {
            row.InfluxDbBucket = primary!;
            row.InfluxDbLongtermBucket = longterm!;
        }
        db.MonitoringSettings.Add(row);
        await db.SaveChangesAsync();
    }

    private async Task<MonitoringInfluxClient> ConfiguredSiteClientAsync()
    {
        var mainFactory = new TestDbFactory(new DbContextOptionsBuilder<NetworkOptimizerDbContext>()
            .UseSqlite($"Data Source={_paths.MainDbPath}").Options);
        var client = new MonitoringInfluxClient(mainFactory, new NoopCredentialProtection(),
            NullLogger<MonitoringInfluxClient>.Instance, _siteDbFactory, Site);
        _clients.Add(client);
        (await client.ReconfigureAsync(refreshSpeedTestBackfill: false)).Should().BeTrue();
        return client;
    }

    [Fact]
    public async Task Default_main_and_model_default_row_use_the_slug_prefixed_defaults()
    {
        await SetMainAsync("network_monitoring", "network_monitoring_longterm");
        await SetSiteRowAsync(modelDefaults: true);

        var client = await ConfiguredSiteClientAsync();

        client.PrimaryBucket.Should().Be("branch-network_monitoring");
        client.LongtermBucket.Should().Be("branch-network_monitoring_longterm");
    }

    [Fact]
    public async Task Default_main_and_no_site_row_use_the_slug_prefixed_defaults()
    {
        await SetMainAsync("network_monitoring", "network_monitoring_longterm");

        var client = await ConfiguredSiteClientAsync();

        client.PrimaryBucket.Should().Be("branch-network_monitoring");
        client.LongtermBucket.Should().Be("branch-network_monitoring_longterm");
    }

    [Fact]
    public async Task Default_main_and_custom_site_names_keep_the_custom_names()
    {
        await SetMainAsync("network_monitoring", "network_monitoring_longterm");
        await SetSiteRowAsync("branch-metrics", "branch-history");

        var client = await ConfiguredSiteClientAsync();

        client.PrimaryBucket.Should().Be("branch-metrics");
        client.LongtermBucket.Should().Be("branch-history");
    }

    [Fact]
    public async Task Custom_main_names_and_model_default_row_use_the_slug_prefixed_main_names()
    {
        await SetMainAsync("network-optimizer", "network-optimizer_longterm");
        await SetSiteRowAsync(modelDefaults: true);

        var client = await ConfiguredSiteClientAsync();

        client.PrimaryBucket.Should().Be("branch-network-optimizer");
        client.LongtermBucket.Should().Be("branch-network-optimizer_longterm");
    }

    [Fact]
    public async Task Custom_main_names_and_blank_row_use_the_slug_prefixed_main_names()
    {
        await SetMainAsync("network-optimizer", "network-optimizer_longterm");
        await SetSiteRowAsync("", "");

        var client = await ConfiguredSiteClientAsync();

        client.PrimaryBucket.Should().Be("branch-network-optimizer");
        client.LongtermBucket.Should().Be("branch-network-optimizer_longterm");
    }

    [Fact]
    public async Task Custom_main_names_and_custom_site_names_keep_the_custom_names()
    {
        await SetMainAsync("network-optimizer", "network-optimizer_longterm");
        await SetSiteRowAsync("branch-metrics", "branch-history");

        var client = await ConfiguredSiteClientAsync();

        client.PrimaryBucket.Should().Be("branch-metrics");
        client.LongtermBucket.Should().Be("branch-history");
    }

    [Fact]
    public async Task A_site_row_naming_mains_buckets_is_corrected()
    {
        await SetMainAsync("network-optimizer", "network-optimizer_longterm");
        await SetSiteRowAsync("network-optimizer", "NETWORK-OPTIMIZER_LONGTERM");

        var client = await ConfiguredSiteClientAsync();

        client.PrimaryBucket.Should().Be("branch-network-optimizer");
        client.LongtermBucket.Should().Be("branch-network-optimizer_longterm");
    }
}
