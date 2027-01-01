using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfluxDB.Client;
using InfluxDB.Client.Api.Domain;
using InfluxDB.Client.Writes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetworkOptimizer.Core;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Core.Models;
using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Storage.Services;

/// <summary>
/// Owns the lifecycle of the InfluxDB client used by the monitoring subsystem. The client
/// is built lazily from the user-configured connection details persisted in
/// <see cref="MonitoringSettings"/>, and can be reconfigured at runtime via
/// <see cref="ReconfigureAsync"/> when the user updates settings.
///
/// Provides schema-aligned write helpers for the Gate 1 measurements
/// (interface_counters, device_health, latency, wifi_client, sfp, events). Writes are
/// buffered and flushed on a 5 s timer or when the buffer hits the size cap, matching the
/// STM batching pattern.
/// </summary>
public partial class MonitoringInfluxClient : IAsyncDisposable
{
    private readonly IDbContextFactory<NetworkOptimizerDbContext> _dbFactory;
    private readonly ICredentialProtectionService _credentialProtection;
    private readonly ILogger<MonitoringInfluxClient> _logger;

    private readonly SemaphoreSlim _configLock = new(1, 1);
    private readonly SemaphoreSlim _speedTestMutationLock = new(1, 1);
    private readonly ConcurrentQueue<BufferedPoint> _writeBuffer = new();
    private readonly SemaphoreSlim _flushSemaphore = new(1, 1);
    private readonly CancellationTokenSource _timerCts = new();
    private readonly object _backfillCancellationLock = new();
    private CancellationTokenSource _backfillCancellation = new();
    private int _pendingBackfillRefreshes;

    // When each query or flush failure message last logged. A site whose buckets were never
    // provisioned fails every read and write, so a repeat logs at Debug until the interval passes.
    private readonly ConcurrentDictionary<string, DateTime> _failureLoggedAt = new(StringComparer.Ordinal);
    private static readonly TimeSpan FailureLogInterval = TimeSpan.FromHours(1);
    private const int MaxTrackedFailures = 256;

    // Buckets the server said do not exist, and until when to stop asking. A site that never turned
    // Monitoring on has none, and its background jobs would ask on every run.
    private readonly ConcurrentDictionary<string, DateTime> _missingBuckets = new(StringComparer.Ordinal);
    private static readonly TimeSpan MissingBucketHold = TimeSpan.FromMinutes(10);
    private static readonly System.Text.RegularExpressions.Regex MissingBucketMessage =
        new("could not find bucket \"([^\"]+)\"", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private InfluxDBClient? _client;
    private WriteApiAsync? _writeApi;
    // Direct HTTP client for the high-volume raw-CSV reads (see QueryRawLinesAsync). Built and torn
    // down alongside _client from the same settings; holds the token only in its Authorization
    // header, the same in-memory exposure as the InfluxDB client itself.
    private HttpClient? _rawQueryHttp;
    private string? _org;
    private string? _bucket;
    private string? _longtermBucket;
    private string? _url;
    private PeriodicTimer? _flushTimer;
    private Task? _flushTask;
    private int _maxBufferSize = 1000;
    private int _flushIntervalSeconds = 5;
    private bool _disposed;
    private bool _initialized;
    private string? _tokenHash;
    private long _configurationVersion;

    private readonly SiteDbContextFactory? _siteDbFactory;
    private readonly string? _siteSlug;

    /// <param name="siteSlug">
    /// Non-default site whose database holds this client's MonitoringSettings
    /// (URL, token, slug-prefixed bucket names). Null/empty = the default
    /// site, configured from the main database as before.
    /// </param>
    public MonitoringInfluxClient(
        IDbContextFactory<NetworkOptimizerDbContext> dbFactory,
        ICredentialProtectionService credentialProtection,
        ILogger<MonitoringInfluxClient> logger,
        SiteDbContextFactory? siteDbFactory = null,
        string? siteSlug = null)
    {
        _dbFactory = dbFactory;
        _credentialProtection = credentialProtection;
        _logger = logger;
        _siteDbFactory = siteDbFactory;
        _siteSlug = string.IsNullOrEmpty(siteSlug) ? null : siteSlug;
    }

    /// <summary>Context for the database holding this client's settings row.</summary>
    private async Task<NetworkOptimizerDbContext> CreateSettingsContextAsync(CancellationToken ct)
    {
        if (_siteSlug != null && _siteDbFactory != null)
            return _siteDbFactory.CreateForSite(_siteSlug, isDefault: false);
        return await _dbFactory.CreateDbContextAsync(ct);
    }

    public string? CurrentUrl => _url;
    public bool IsConfigured => _client != null && !string.IsNullOrEmpty(_bucket);
    /// <summary>Changes when connection settings change or an explicit refresh requests a backfill check.</summary>
    public long ConfigurationVersion => Interlocked.Read(ref _configurationVersion);

    /// <summary>The primary bucket this client actually reads/writes, after resolution
    /// (slug-prefixed for non-default sites; collisions with main are corrected). Null
    /// until configured. Use this for display so the UI matches the real target bucket
    /// rather than the raw stored value.</summary>
    public string? PrimaryBucket => _bucket;

    /// <summary>The long-term bucket this client actually reads/writes, after resolution.</summary>
    public string? LongtermBucket => _longtermBucket;

    /// <summary>
    /// Build (or rebuild) the client from current MonitoringSettings. Safe to call repeatedly.
    /// Returns true if a usable client was constructed.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="refreshSpeedTestBackfill">False for lifecycle checks; explicit setup/health refreshes also recheck bucket metadata.</param>
    public async Task<bool> ReconfigureAsync(CancellationToken ct = default, bool refreshSpeedTestBackfill = true)
    {
        if (!refreshSpeedTestBackfill)
            return await ReconfigureCoreAsync(ct, refreshSpeedTestBackfill: false);

        ct.ThrowIfCancellationRequested();
        CancellationTokenSource previous;
        lock (_backfillCancellationLock)
        {
            _pendingBackfillRefreshes++;
            previous = _backfillCancellation;
            _backfillCancellation = new CancellationTokenSource();
        }
        try
        {
            await previous.CancelAsync();
            return await ReconfigureCoreAsync(ct, refreshSpeedTestBackfill: true);
        }
        finally
        {
            previous.Dispose();
            lock (_backfillCancellationLock)
                _pendingBackfillRefreshes--;
        }
    }

    private async Task<bool> ReconfigureCoreAsync(CancellationToken ct, bool refreshSpeedTestBackfill)
    {
        await _configLock.WaitAsync(ct);
        // Setup reconfigures after it creates the buckets, so reads start at once.
        _missingBuckets.Clear();
        var wasConfigured = IsConfigured;
        var ownsFlushGate = false;
        try
        {
            await _flushSemaphore.WaitAsync(ct);
            ownsFlushGate = true;
            if (refreshSpeedTestBackfill)
                Interlocked.Increment(ref _configurationVersion);
            await using var db = await CreateSettingsContextAsync(ct);
            var settings = await db.MonitoringSettings.AsNoTracking().FirstOrDefaultAsync(ct);

            // One InfluxDB server per NO server, many buckets. A non-default site NEVER
            // holds its own connection: server, org, and token always come from the main
            // site (whose org-scoped token can write every site's buckets). A site only
            // chooses its bucket NAMES. Resolving them here - the single point every read
            // and write is configured from - means no DB/scripted/edited state can ever
            // point a site's client at main's buckets.
            if (_siteSlug != null)
            {
                await using var mainDb = await _dbFactory.CreateDbContextAsync(ct);
                var main = await mainDb.MonitoringSettings.AsNoTracking().FirstOrDefaultAsync(ct);
                if (!HasInfluxConfig(main))
                {
                    _logger.LogDebug("Main site has no shared InfluxDB connection yet; site {Slug} client not configured", _siteSlug);
                    await DisposeClientAsync();
                    _initialized = false;
                    return false;
                }

                var derived = new MonitoringSettings
                {
                    InfluxDbUrl = main!.InfluxDbUrl,
                    InfluxDbToken = main.InfluxDbToken,
                    InfluxDbOrg = main.InfluxDbOrg,
                    InfluxDbBucket = SiteInfluxBuckets.ResolvePrimary(_siteSlug, settings?.InfluxDbBucket, main.InfluxDbBucket, main.InfluxDbLongtermBucket),
                    InfluxDbLongtermBucket = SiteInfluxBuckets.ResolveLongterm(_siteSlug, settings?.InfluxDbLongtermBucket, main.InfluxDbBucket, main.InfluxDbLongtermBucket)
                };
                return await ApplyConfigAsync(derived, ct);
            }

            if (settings == null)
            {
                _logger.LogDebug("MonitoringSettings row not yet created; InfluxDB client not configured");
                await DisposeClientAsync();
                return false;
            }

            return await ApplyConfigAsync(settings, ct);
        }
        finally
        {
            if (wasConfigured && !IsConfigured)
                Interlocked.Increment(ref _configurationVersion);
            if (ownsFlushGate)
                _flushSemaphore.Release();
            _configLock.Release();
        }
    }

    private static bool HasInfluxConfig(MonitoringSettings? settings) =>
        settings != null
        && !string.IsNullOrWhiteSpace(settings.InfluxDbUrl)
        && !string.IsNullOrWhiteSpace(settings.InfluxDbToken)
        && !string.IsNullOrWhiteSpace(settings.InfluxDbOrg)
        && !string.IsNullOrWhiteSpace(settings.InfluxDbBucket);

    private async Task<bool> ApplyConfigAsync(MonitoringSettings settings, CancellationToken ct)
    {
        var url = settings.InfluxDbUrl?.Trim();
        var token = settings.InfluxDbToken;
        var org = settings.InfluxDbOrg?.Trim();
        var bucket = settings.InfluxDbBucket?.Trim();
        var longterm = settings.InfluxDbLongtermBucket?.Trim();

        if (string.IsNullOrWhiteSpace(url) ||
            string.IsNullOrWhiteSpace(token) ||
            string.IsNullOrWhiteSpace(org) ||
            string.IsNullOrWhiteSpace(bucket))
        {
            _logger.LogDebug("InfluxDB config incomplete (url/token/org/bucket missing) — client not built");
            await DisposeClientAsync();
            _initialized = false;
            return false;
        }

        string plainToken;
        try
        {
            plainToken = _credentialProtection.Decrypt(token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to decrypt InfluxDB token");
            await DisposeClientAsync();
            return false;
        }

        var currentTokenHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(plainToken)))[..16];

        if (_initialized &&
            _url == url &&
            _org == org &&
            _bucket == bucket &&
            _longtermBucket == longterm &&
            _tokenHash == currentTokenHash)
        {
            return true;
        }

        await DisposeClientAsync();

        try
        {
            var options = new InfluxDBClientOptions.Builder()
                .Url(url)
                .AuthenticateToken(plainToken)
                .LogLevel(InfluxDB.Client.Core.LogLevel.None)
                // The client default query timeout (~10 s) cancels heavy reads (e.g. a 48 h ISP Health
                // window on a slow spinning-disk NAS with a Comcast-style hop-heavy path - see #941)
                // before they finish, surfacing as a TaskCanceledException that reads as a hard failure.
                // Raise it well past ISP Health's own per-compute budget so that budget is the single
                // authority on when to give up (and fall back to a shorter window), not the transport.
                .TimeOut(TimeSpan.FromSeconds(60))
                .Build();

            _client = new InfluxDBClient(options);
            _writeApi = _client.GetWriteApiAsync();

            // Sibling client for the streamed raw-CSV reads. Same wire behavior as the InfluxDB
            // client's transport (RestSharp defaults to requesting compressed responses) and the
            // same 60 s timeout - which here bounds only the wait for response headers, so the
            // body read stays governed by the caller's token (ISP Health's compute budget),
            // exactly the "budget is the single authority" intent of the 60 s bump above.
            _rawQueryHttp = new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All
            })
            {
                BaseAddress = new Uri(url.EndsWith('/') ? url : url + "/"),
                Timeout = TimeSpan.FromSeconds(60)
            };
            _rawQueryHttp.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Token", plainToken);
            _url = url;
            _org = SanitizeFluxString(org);
            _bucket = SanitizeFluxString(bucket);
            _longtermBucket = SanitizeFluxString(string.IsNullOrWhiteSpace(longterm) ? bucket : longterm);
            _tokenHash = currentTokenHash;
            _initialized = true;
            Interlocked.Increment(ref _configurationVersion);

            _flushTimer = new PeriodicTimer(TimeSpan.FromSeconds(_flushIntervalSeconds));
            _flushTask = RunFlushLoopAsync(_timerCts.Token);

            _logger.LogInformation(
                "Monitoring InfluxDB client configured (url={Url}, org={Org}, bucket={Bucket}, longterm={Longterm})",
                _url, _org, _bucket, _longtermBucket);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build InfluxDB client");
            await DisposeClientAsync();
            return false;
        }
    }

    /// <summary>
    /// Ping InfluxDB and persist the result to MonitoringSettings for UI display.
    /// </summary>
    public async Task<InfluxHealthResult> CheckHealthAsync(CancellationToken ct = default)
    {
        if (!IsConfigured)
        {
            var configured = await ReconfigureAsync(ct);
            if (!configured)
            {
                await PersistHealthAsync(false, "InfluxDB connection not configured", ct);
                return new InfluxHealthResult(false, "InfluxDB connection not configured");
            }
        }

        // /ping only validates the server is up. The stored scoped token might be invalid
        // (revoked, or scoped to a bucket the user deleted) and writes will silently fail
        // while the UI keeps saying "Connected". Do a small query against the primary
        // bucket so the health probe actually exercises the credentials + the bucket
        // existence the agent depends on.
        try
        {
            var pinged = await _client!.PingAsync();
            if (!pinged)
            {
                await PersistHealthAsync(false, "InfluxDB ping returned false", ct);
                return new InfluxHealthResult(false, "InfluxDB ping returned false");
            }

            var queryApi = _client.GetQueryApi();

            // Probe the primary bucket
            var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)}) |> range(start: -1m) |> limit(n: 1)";
            await queryApi.QueryAsync(flux, _org, ct);

            // Probe the longterm bucket too - SFP/modem charts query it and users
            // get confused by 500s when only this one is missing.
            if (!string.IsNullOrEmpty(_longtermBucket) && _longtermBucket != _bucket)
            {
                var ltFlux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)}) |> range(start: -1m) |> limit(n: 1)";
                await queryApi.QueryAsync(ltFlux, _org, ct);
            }

            await PersistHealthAsync(true, null, ct);
            // The next failure must log and store again, or the stored state keeps saying healthy.
            _failureLoggedAt.Clear();
            // Both buckets just answered. AP Telemetry creates them with no reconfigure, only this check.
            _missingBuckets.Clear();
            return new InfluxHealthResult(true, null);
        }
        catch (InfluxDB.Client.Core.Exceptions.UnauthorizedException ex)
        {
            // Most common case after the user revokes the token or deletes the buckets
            // the token was scoped to. Surface a specific message; the wizard can be
            // re-run to provision fresh.
            var msg = $"Token is no longer authorized for bucket '{_bucket}'. Re-run InfluxDB setup. ({ex.Message})";
            _logger.LogWarning(ex, "InfluxDB health check: unauthorized");
            await PersistHealthAsync(false, msg, ct);
            return new InfluxHealthResult(false, msg);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "InfluxDB health check failed");
            await PersistHealthAsync(false, ex.Message, ct);
            return new InfluxHealthResult(false, ex.Message);
        }
    }

    /// <summary>
    /// True when this failure message has not logged within <see cref="FailureLogInterval"/>,
    /// and records it as logged now.
    /// </summary>
    private bool ShouldLogFailure(string message)
    {
        var now = DateTime.UtcNow;
        // Record with TryUpdate/TryAdd, not an indexer write: concurrent failures of one query
        // must produce one warning, so exactly one caller wins the slot.
        if (_failureLoggedAt.TryGetValue(message, out var last))
        {
            if (now - last < FailureLogInterval)
                return false;
            // TryAdd covers a Clear that removed the key after the read.
            return _failureLoggedAt.TryUpdate(message, now, last) || _failureLoggedAt.TryAdd(message, now);
        }
        // Bounded: distinct messages are few, but a server that varies them must not grow this forever.
        if (_failureLoggedAt.Count >= MaxTrackedFailures) _failureLoggedAt.Clear();
        return _failureLoggedAt.TryAdd(message, now);
    }

    private async Task PersistHealthAsync(bool reachable, string? error, CancellationToken ct)
    {
        try
        {
            await using var db = await CreateSettingsContextAsync(ct);
            var settings = await db.MonitoringSettings.FirstOrDefaultAsync(ct);
            if (settings == null) return;
            settings.InfluxDbReachable = reachable;
            settings.LastInfluxDbCheck = DateTime.UtcNow;
            settings.LastInfluxDbError = reachable ? null : Truncate(error, 500);
            settings.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to persist InfluxDB health state");
        }
    }

    // ---- Schema-aligned write helpers (Gate 1) ----

    /// <summary>
    /// Replays saved history once per destination and retention policy. Unlike live
    /// buffered exports, completion is persisted only after acknowledged writes.
    /// </summary>
    public async Task<bool> BackfillSpeedTestResultsAsync(CancellationToken ct = default)
    {
        using var cancellation = CreateBackfillCancellation(ct);
        try
        {
            return await BackfillSpeedTestResultsCoreAsync(cancellation.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && cancellation.IsCancellationRequested)
        {
            _logger.LogInformation("Speed test InfluxDB backfill interrupted by configuration refresh for site {Site}; will retry",
                _siteSlug ?? SiteSlugs.Default);
            return false;
        }
    }

    private CancellationTokenSource CreateBackfillCancellation(CancellationToken ct)
    {
        lock (_backfillCancellationLock)
        {
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _backfillCancellation.Token);
            // A new pass must not slip ahead of an explicit refresh that is waiting for the config lock.
            if (_pendingBackfillRefreshes > 0)
                cancellation.Cancel();
            return cancellation;
        }
    }

    private async Task<bool> BackfillSpeedTestResultsCoreAsync(CancellationToken ct)
    {
        await using var db = await CreateSettingsContextAsync(ct);
        var lastId = await db.Iperf3Results.MaxAsync(r => (int?)r.Id, ct);
        if (!lastId.HasValue) return true;

        await _configLock.WaitAsync(ct);
        try
        {
            if (!IsConfigured || _client == null || _writeApi == null)
                return false;

            var buckets = await _client.GetBucketsApi().FindBucketsAsync(
                org: _org, name: _longtermBucket, cancellationToken: ct);
            var bucket = buckets.SingleOrDefault()
                ?? throw new InvalidOperationException($"Speed test backfill bucket '{_longtermBucket}' was not found.");
            var retentionSeconds = bucket.RetentionRules?
                .Where(r => r.Type == BucketRetentionRules.TypeEnum.Expire)
                .Select(r => r.EverySeconds ?? 0).SingleOrDefault() ?? 0;
            if (retentionSeconds < 0)
                throw new InvalidOperationException("Speed test backfill bucket has a negative retention period.");
            var destination = JsonSerializer.Serialize(new { Url = _url?.TrimEnd('/'), Org = _org, Bucket = _longtermBucket });
            var key = SystemSettingKeys.SpeedTestInfluxBackfillPrefix
                + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(destination)));
            var marker = await db.SystemSettings.FindAsync(new object[] { key }, ct);
            SpeedTestBackfillCompletion? previous = null;
            if (marker?.Value != null)
            {
                try
                {
                    previous = JsonSerializer.Deserialize<SpeedTestBackfillCompletion>(marker.Value);
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Invalid speed test InfluxDB backfill marker for site {Site}; replaying history",
                        _siteSlug ?? SiteSlugs.Default);
                }
            }
            if (previous?.BucketId == bucket.Id && previous.RetentionSeconds == retentionSeconds)
                return true;

            var exported = 0;
            var skipped = 0;
            // Hold the write gate before reading SQLite: earlier live writes go first,
            // and updates queued during the replay go afterwards, never before stale history.
            await _flushSemaphore.WaitAsync(ct);
            try
            {
                await FlushBufferedPointsBestEffortAsync(ct);
                var cursor = 0;
                while (cursor < lastId.Value)
                {
                    var results = await db.Iperf3Results.AsNoTracking()
                        .Where(r => r.Id > cursor && r.Id <= lastId.Value)
                        .OrderBy(r => r.Id).Take(500)
                        .Select(r => new Iperf3Result
                        {
                            Id = r.Id,
                            TestTime = r.TestTime,
                            Direction = r.Direction,
                            DeviceHost = r.DeviceHost,
                            DeviceName = r.DeviceName,
                            DeviceType = r.DeviceType,
                            WanNetworkGroup = r.WanNetworkGroup,
                            WanName = r.WanName,
                            ExternalServerName = r.ExternalServerName,
                            Success = r.Success,
                            DownloadBitsPerSecond = r.DownloadBitsPerSecond,
                            UploadBitsPerSecond = r.UploadBitsPerSecond,
                            DurationSeconds = r.DurationSeconds,
                            ParallelStreams = r.ParallelStreams,
                            PingMs = r.PingMs,
                            JitterMs = r.JitterMs,
                            DownloadLatencyMs = r.DownloadLatencyMs,
                            DownloadJitterMs = r.DownloadJitterMs,
                            UploadLatencyMs = r.UploadLatencyMs,
                            UploadJitterMs = r.UploadJitterMs,
                            IdleLossPercent = r.IdleLossPercent,
                            IdleLossProbes = r.IdleLossProbes,
                            DownloadLossPercent = r.DownloadLossPercent,
                            DownloadLossProbes = r.DownloadLossProbes,
                            UploadLossPercent = r.UploadLossPercent,
                            UploadLossProbes = r.UploadLossProbes,
                            BackgroundDownloadMbps = r.BackgroundDownloadMbps,
                            BackgroundUploadMbps = r.BackgroundUploadMbps,
                            ExpectedDownloadMbps = r.ExpectedDownloadMbps,
                            ExpectedUploadMbps = r.ExpectedUploadMbps,
                            BackgroundLoadInvalid = r.BackgroundLoadInvalid
                        }).ToListAsync(ct);
                    if (results.Count == 0) break;
                    cursor = results[^1].Id;
                    var points = new List<PointData>();
                    var cutoff = retentionSeconds > 0 ? DateTime.UtcNow.AddSeconds(-retentionSeconds) : DateTime.MinValue;
                    foreach (var result in results)
                    {
                        var timestamp = DateTimeUtilities.AsUtc(result.TestTime);
                        if (timestamp < cutoff)
                        {
                            skipped++;
                            continue;
                        }
                        try
                        {
                            var unixTicks = timestamp.Ticks - DateTime.UnixEpoch.Ticks;
                            if (unixTicks < long.MinValue / 100 || unixTicks > long.MaxValue / 100
                                || new double?[]
                                {
                                    result.DownloadBitsPerSecond, result.UploadBitsPerSecond,
                                    result.PingMs, result.JitterMs, result.DownloadLatencyMs,
                                    result.DownloadJitterMs, result.UploadLatencyMs, result.UploadJitterMs,
                                    result.IdleLossPercent, result.DownloadLossPercent, result.UploadLossPercent,
                                    result.BackgroundDownloadMbps * 1_000_000, result.BackgroundUploadMbps * 1_000_000,
                                    result.ExpectedDownloadMbps * 1_000_000, result.ExpectedUploadMbps * 1_000_000
                                }.Any(value => value.HasValue && !double.IsFinite(value.Value)))
                                throw new ArgumentException("Historical speed test has an invalid timestamp or non-finite measurement.");
                            points.Add(BuildSpeedTestPoint(result));
                        }
                        catch (ArgumentException ex)
                        {
                            skipped++;
                            _logger.LogWarning(ex, "Skipping invalid historical speed test {ResultId} during InfluxDB backfill", result.Id);
                        }
                    }
                    if (points.Count == 0) continue;
                    await _writeApi.WritePointsAsync(points, _longtermBucket, _org, ct);
                    exported += points.Count;
                }

                var completion = new SpeedTestBackfillCompletion(bucket.Id, retentionSeconds, DateTime.UtcNow, exported, skipped);
                if (marker == null)
                {
                    marker = new SystemSetting { Key = key };
                    db.SystemSettings.Add(marker);
                }
                marker.Value = JsonSerializer.Serialize(completion);
                marker.UpdatedAt = completion.CompletedAt;
                await db.SaveChangesAsync(ct);
            }
            finally
            {
                _flushSemaphore.Release();
            }
            _logger.LogInformation("Speed test InfluxDB backfill complete for site {Site}: {Exported} exported, {Skipped} skipped",
                _siteSlug ?? SiteSlugs.Default, exported, skipped);
            return true;
        }
        catch (InfluxDB.Client.Core.Exceptions.HttpException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        finally
        {
            _configLock.Release();
        }
    }

    private sealed record SpeedTestBackfillCompletion(
        string BucketId, long RetentionSeconds, DateTime CompletedAt, int Exported, int Skipped);

    /// <summary>Export a saved speed test to the existing long-term bucket.</summary>
    public Task WriteSpeedTestResultAsync(Iperf3Result result) =>
        EnqueueSpeedTestAsync(result, BuildSpeedTestPoint);

    private async Task EnqueueSpeedTestAsync(Iperf3Result result, Func<Iperf3Result, PointData?> build)
    {
        await _speedTestMutationLock.WaitAsync();
        try
        {
            if (!IsConfigured) return;
            await using var db = await CreateSettingsContextAsync(CancellationToken.None);
            var current = await db.Iperf3Results.AsNoTracking().Where(r => r.Id == result.Id)
                .Select(r => new { r.Direction, r.DeviceHost, r.WanNetworkGroup, r.TestTime }).SingleOrDefaultAsync();
            if (current == null || current.Direction != result.Direction || current.DeviceHost != result.DeviceHost
                || current.WanNetworkGroup != result.WanNetworkGroup
                || DateTimeUtilities.AsUtc(current.TestTime) != DateTimeUtilities.AsUtc(result.TestTime))
                return;
            var point = build(result);
            if (point != null) Enqueue(point, longterm: true);
        }
        finally { _speedTestMutationLock.Release(); }
    }

    public async Task SynchronizeSpeedTestMutationAsync(Iperf3Result original)
    {
        await _configLock.WaitAsync();
        try
        {
            if (!IsConfigured || _client == null || _writeApi == null) return;
            await _speedTestMutationLock.WaitAsync();
            try
            {
                await _flushSemaphore.WaitAsync();
                try
                {
                    await FlushBufferedPointsBestEffortAsync();
                    var (testType, runner, provider) = SpeedTestTags(original.Direction);
                    static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
                    var predicate = $"_measurement=\"speed_test\" AND test_type={Quote(testType)} AND runner={Quote(runner)} AND provider={Quote(provider)}";
                    if (testType == "lan")
                        predicate += $" AND target_host={Quote(original.DeviceHost)}";
                    else if (!string.IsNullOrWhiteSpace(original.WanNetworkGroup) || original.Direction != SpeedTestDirection.OpenSpeedTestWan)
                        predicate += $" AND wan_network_group={Quote(string.IsNullOrWhiteSpace(original.WanNetworkGroup) ? "unknown" : original.WanNetworkGroup)}";
                    var time = DateTimeUtilities.AsUtc(original.TestTime);
                    await _client.GetDeleteApi().Delete(time, time.AddTicks(1), predicate, _longtermBucket, _org);
                    await using var db = await CreateSettingsContextAsync(CancellationToken.None);
                    var current = await db.Iperf3Results.AsNoTracking().SingleOrDefaultAsync(r => r.Id == original.Id);
                    if (current != null)
                        await _writeApi.WritePointsAsync(new List<PointData> { BuildSpeedTestPoint(current) }, _longtermBucket, _org);
                }
                finally { _flushSemaphore.Release(); }
            }
            finally { _speedTestMutationLock.Release(); }
        }
        finally { _configLock.Release(); }
    }

    public async Task ClearSpeedTestHistoryAsync(IReadOnlyList<Iperf3Result> cleared)
    {
        if (cleared.Count == 0) return;
        var from = cleared.Min(r => DateTimeUtilities.AsUtc(r.TestTime));
        var to = cleared.Max(r => DateTimeUtilities.AsUtc(r.TestTime)).AddTicks(1);
        await _configLock.WaitAsync();
        try
        {
            if (!IsConfigured || _client == null || _writeApi == null) return;
            await _speedTestMutationLock.WaitAsync();
            try
            {
                await _flushSemaphore.WaitAsync();
                try
                {
                    await FlushBufferedPointsBestEffortAsync();
                    await _client.GetDeleteApi().Delete(from, to, "_measurement=\"speed_test\" AND test_type=\"lan\"",
                        _longtermBucket, _org);
                    // A concurrent SQLite save may fall inside the cleared time range.
                    // Restore survivors before queued live exports are allowed to resume.
                    await using var db = await CreateSettingsContextAsync(CancellationToken.None);
                    var lastId = await db.Iperf3Results.MaxAsync(r => (int?)r.Id) ?? 0;
                    var cursor = 0;
                    while (true)
                    {
                        var survivors = await db.Iperf3Results.AsNoTracking()
                            .Where(r => r.Id > cursor && r.Id <= lastId && r.TestTime >= from && r.TestTime < to
                                && (r.Direction == SpeedTestDirection.ServerToDevice
                                    || r.Direction == SpeedTestDirection.ClientToServer
                                    || r.Direction == SpeedTestDirection.BrowserToServer))
                            .OrderBy(r => r.Id).Take(500).ToListAsync();
                        if (survivors.Count == 0) break;
                        cursor = survivors[^1].Id;
                        await _writeApi.WritePointsAsync(survivors.Select(BuildSpeedTestPoint).ToList(), _longtermBucket, _org);
                    }
                }
                finally { _flushSemaphore.Release(); }
            }
            finally { _speedTestMutationLock.Release(); }
        }
        finally { _configLock.Release(); }
    }

    internal static PointData BuildSpeedTestPoint(Iperf3Result result)
    {
        var point = BuildSpeedTestIdentity(result, out var isWan)
            .Field("result_id", result.Id)
            .Field("success", result.Success)
            .Field("download_bps", result.DownloadBitsPerSecond)
            .Field("upload_bps", result.UploadBitsPerSecond)
            .Field("duration_s", result.DurationSeconds)
            .Field("parallel_streams", result.ParallelStreams);

        if (isWan && result.Success)
        {
            if (result.Direction == SpeedTestDirection.OpenSpeedTestWan)
            {
                if (!string.IsNullOrWhiteSpace(result.ExternalServerName))
                    point = point.Field("server_name", result.ExternalServerName);
            }
            else if (!string.IsNullOrWhiteSpace(result.DeviceHost) && result.DeviceHost != "UWN Test")
            {
                point = point.Field("server_host", result.DeviceHost);
            }
            if (!string.IsNullOrEmpty(result.WanName)) point = point.Field("wan_name", result.WanName);
        }

        point = AddSpeedTestMetadata(point, result, isWan);
        if (result.PingMs.HasValue) point = point.Field("ping_ms", result.PingMs.Value);
        if (result.JitterMs.HasValue) point = point.Field("jitter_ms", result.JitterMs.Value);
        if (result.DownloadLatencyMs.HasValue) point = point.Field("download_latency_ms", result.DownloadLatencyMs.Value);
        if (result.DownloadJitterMs.HasValue) point = point.Field("download_jitter_ms", result.DownloadJitterMs.Value);
        if (result.UploadLatencyMs.HasValue) point = point.Field("upload_latency_ms", result.UploadLatencyMs.Value);
        if (result.UploadJitterMs.HasValue) point = point.Field("upload_jitter_ms", result.UploadJitterMs.Value);
        if (isWan)
        {
            if (result.IdleLossPercent.HasValue) point = point.Field("idle_loss_percent", result.IdleLossPercent.Value);
            if (result.IdleLossProbes.HasValue) point = point.Field("idle_loss_probes", result.IdleLossProbes.Value);
            if (result.DownloadLossPercent.HasValue) point = point.Field("download_loss_percent", result.DownloadLossPercent.Value);
            if (result.DownloadLossProbes.HasValue) point = point.Field("download_loss_probes", result.DownloadLossProbes.Value);
            if (result.UploadLossPercent.HasValue) point = point.Field("upload_loss_percent", result.UploadLossPercent.Value);
            if (result.UploadLossProbes.HasValue) point = point.Field("upload_loss_probes", result.UploadLossProbes.Value);
            if (HasSpeedTestBackgroundLoad(result)) point = AddSpeedTestBackgroundLoad(point, result);
        }
        return point;
    }

    public Task WriteSpeedTestBackgroundLoadAsync(Iperf3Result result) =>
        EnqueueSpeedTestAsync(result, BuildSpeedTestBackgroundLoadPoint);

    internal static PointData? BuildSpeedTestBackgroundLoadPoint(Iperf3Result result)
    {
        if (!HasSpeedTestBackgroundLoad(result)) return null;
        var point = BuildSpeedTestIdentity(result, out var isWan);
        return isWan ? AddSpeedTestBackgroundLoad(point, result) : null;
    }

    private static bool HasSpeedTestBackgroundLoad(Iperf3Result result) =>
        result.BackgroundDownloadMbps.HasValue || result.BackgroundUploadMbps.HasValue
        || result.ExpectedDownloadMbps.HasValue || result.ExpectedUploadMbps.HasValue || result.BackgroundLoadInvalid;

    private static PointData AddSpeedTestBackgroundLoad(PointData point, Iperf3Result result)
    {
        if (result.BackgroundDownloadMbps.HasValue)
            point = point.Field("background_download_bps", result.BackgroundDownloadMbps.Value * 1_000_000);
        if (result.BackgroundUploadMbps.HasValue)
            point = point.Field("background_upload_bps", result.BackgroundUploadMbps.Value * 1_000_000);
        if (result.ExpectedDownloadMbps.HasValue)
            point = point.Field("expected_download_bps", result.ExpectedDownloadMbps.Value * 1_000_000);
        if (result.ExpectedUploadMbps.HasValue)
            point = point.Field("expected_upload_bps", result.ExpectedUploadMbps.Value * 1_000_000);
        if (result.BackgroundDownloadMbps.HasValue || result.BackgroundUploadMbps.HasValue || result.BackgroundLoadInvalid)
            point = point.Field("background_load_invalid", result.BackgroundLoadInvalid);
        return point;
    }

    public Task WriteSpeedTestMetadataAsync(Iperf3Result result) =>
        EnqueueSpeedTestAsync(result, BuildSpeedTestMetadataPoint);

    internal static PointData? BuildSpeedTestMetadataPoint(Iperf3Result result)
    {
        if (!result.Success || (string.IsNullOrWhiteSpace(result.DeviceName) && string.IsNullOrWhiteSpace(result.DeviceType)))
            return null;
        var point = BuildSpeedTestIdentity(result, out var isWan);
        if (isWan)
        {
            if (result.Direction == SpeedTestDirection.OpenSpeedTestWan || !HasSpeedTestServerName(result))
                return null;
        }
        return AddSpeedTestMetadata(point, result, isWan);
    }

    private static PointData AddSpeedTestMetadata(PointData point, Iperf3Result result, bool isWan)
    {
        if (!result.Success) return point;
        if (isWan)
        {
            if (result.Direction != SpeedTestDirection.OpenSpeedTestWan && HasSpeedTestServerName(result))
                point = point.Field("server_name", result.DeviceName);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(result.DeviceName)) point = point.Field("target_name", result.DeviceName);
            if (!string.IsNullOrWhiteSpace(result.DeviceType)) point = point.Field("target_type", result.DeviceType);
        }
        return point;
    }

    private static bool HasSpeedTestServerName(Iperf3Result result) =>
        !string.IsNullOrWhiteSpace(result.DeviceName)
        && !(result.Direction is SpeedTestDirection.UwnWan or SpeedTestDirection.UwnWanGateway && result.DeviceName == "UWN");

    private static PointData BuildSpeedTestIdentity(Iperf3Result result, out bool isWan)
    {
        var (testType, runner, provider) = SpeedTestTags(result.Direction);
        isWan = testType == "wan";
        // SQLite reads UTC timestamps back with Unspecified kind.
        var timestamp = DateTimeUtilities.AsUtc(result.TestTime);
        var point = PointData.Measurement("speed_test")
            .Tag("test_type", testType)
            .Tag("runner", runner)
            .Tag("provider", provider)
            .Timestamp(timestamp, WritePrecision.Ns);

        if (isWan)
        {
            if (!string.IsNullOrWhiteSpace(result.WanNetworkGroup))
                point = point.Tag("wan_network_group", result.WanNetworkGroup);
            else if (result.Direction != SpeedTestDirection.OpenSpeedTestWan)
                point = point.Tag("wan_network_group", "unknown");
        }
        else
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(result.DeviceHost);
            point = point.Tag("target_host", result.DeviceHost);
        }

        return point;
    }

    private static (string TestType, string Runner, string Provider) SpeedTestTags(SpeedTestDirection direction) =>
        direction switch
        {
            SpeedTestDirection.CloudflareWan => ("wan", "server", "cloudflare"),
            SpeedTestDirection.CloudflareWanGateway => ("wan", "gateway", "cloudflare"),
            SpeedTestDirection.UwnWan => ("wan", "server", "uwn"),
            SpeedTestDirection.UwnWanGateway => ("wan", "gateway", "uwn"),
            SpeedTestDirection.OpenSpeedTestWan => ("wan", "client", "openspeedtest"),
            SpeedTestDirection.ServerToDevice => ("lan", "server", "iperf3"),
            SpeedTestDirection.ClientToServer => ("lan", "client", "iperf3"),
            SpeedTestDirection.BrowserToServer => ("lan", "client", "openspeedtest"),
            _ => throw new ArgumentOutOfRangeException(nameof(direction), direction,
                "Unsupported speed test direction.")
        };

    public Task WriteInterfaceCountersAsync(
        string deviceMac,
        string ifName,
        string? portId,
        InterfaceDirection direction,
        long bytesIn,
        long bytesOut,
        double? rateInBps,
        double? rateOutBps,
        long? speedBps,
        int operStatus,
        long? errorsIn,
        long? errorsOut,
        long? discardsIn,
        long? discardsOut,
        bool hcCounters,
        long? ucastPktsIn,
        long? ucastPktsOut,
        long? mcastPktsIn,
        long? mcastPktsOut,
        long? bcastPktsIn,
        long? bcastPktsOut,
        DateTime timestamp,
        long? lastChange = null)
    {
        if (!IsConfigured) return Task.CompletedTask;
        var point = PointData.Measurement("interface_counters")
            .Tag("device_mac", NormalizeMac(deviceMac))
            .Tag("if_name", ifName)
            .Tag("port_id", portId ?? "")
            .Tag("direction", direction.ToString().ToLowerInvariant())
            .Field("bytes_in", bytesIn)
            .Field("bytes_out", bytesOut)
            .Field("oper_status", operStatus)
            .Field("hc_counters", hcCounters)
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);

        if (rateInBps.HasValue) point = point.Field("rate_in_bps", rateInBps.Value);
        if (rateOutBps.HasValue) point = point.Field("rate_out_bps", rateOutBps.Value);
        if (speedBps.HasValue) point = point.Field("speed_bps", speedBps.Value);
        // A counter the device does not keep stays absent, so LAN Health reads "not reported", never 0 errors.
        if (errorsIn.HasValue) point = point.Field("errors_in", errorsIn.Value);
        if (errorsOut.HasValue) point = point.Field("errors_out", errorsOut.Value);
        if (discardsIn.HasValue) point = point.Field("discards_in", discardsIn.Value);
        if (discardsOut.HasValue) point = point.Field("discards_out", discardsOut.Value);
        if (ucastPktsIn is > 0) point = point.Field("ucast_pkts_in", ucastPktsIn.Value);
        if (ucastPktsOut is > 0) point = point.Field("ucast_pkts_out", ucastPktsOut.Value);
        if (mcastPktsIn is > 0) point = point.Field("mcast_pkts_in", mcastPktsIn.Value);
        if (mcastPktsOut is > 0) point = point.Field("mcast_pkts_out", mcastPktsOut.Value);
        if (bcastPktsIn is > 0) point = point.Field("bcast_pkts_in", bcastPktsIn.Value);
        if (bcastPktsOut is > 0) point = point.Field("bcast_pkts_out", bcastPktsOut.Value);
        // ifLastChange (hundredths since boot): a change between two polls is a relink in that window.
        if (lastChange is > 0) point = point.Field(InfluxFieldNames.LastChange, lastChange.Value);

        Enqueue(point, longterm: false);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Writes a port's negotiated link speed as the UniFi Console reports it, on the interface's
    /// own series. Separate from <c>speed_bps</c>, which stays raw SNMP: on a gateway's built-in
    /// switch ports SNMP reports the 10G switch conduit, never the port's negotiated rate.
    /// </summary>
    /// <param name="deviceMac">Device the port belongs to.</param>
    /// <param name="ifName">Interface name, matching the SNMP series' <c>if_name</c>.</param>
    /// <param name="linkSpeedMbps">Negotiated speed in Mbps.</param>
    /// <param name="fullDuplex">Negotiated duplex, when the console reports it.</param>
    /// <param name="timestamp">When the snapshot was taken, on this server's clock.</param>
    public Task WriteLinkSpeedAsync(
        string deviceMac,
        string ifName,
        int linkSpeedMbps,
        bool? fullDuplex,
        DateTime timestamp)
    {
        if (!IsConfigured) return Task.CompletedTask;
        var point = PointData.Measurement("interface_counters")
            .Tag("device_mac", NormalizeMac(deviceMac))
            .Tag("if_name", ifName)
            .Tag("port_id", ifName)
            .Tag("direction", "unknown")
            .Field(InfluxFieldNames.LinkSpeedMbps, linkSpeedMbps)
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);
        if (fullDuplex.HasValue) point = point.Field(InfluxFieldNames.LinkFullDuplex, fullDuplex.Value);

        Enqueue(point, longterm: false);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Writes a console port_table snapshot for one port as additive fields on
    /// <c>interface_counters</c>. The series is the port's console series (<paramref name="portId"/>
    /// distinct from the SNMP one), so no field here ever shares a series with an SNMP counter.
    /// </summary>
    public Task WritePortSnapshotAsync(
        string deviceMac, string ifName, string portId,
        IReadOnlyList<KeyValuePair<string, object>> fields, DateTime timestamp)
    {
        if (!IsConfigured || fields.Count == 0) return Task.CompletedTask;
        var point = PointData.Measurement("interface_counters")
            .Tag("device_mac", NormalizeMac(deviceMac))
            .Tag("if_name", ifName)
            .Tag("port_id", portId)
            .Tag("direction", "unknown")
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);
        point = AddFields(point, fields);
        Enqueue(point, longterm: false);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Writes additive device-level fields on <c>device_health</c>. <paramref name="deviceType"/> must be
    /// the same spelling the health writer uses, or the fields land on a second series.
    /// </summary>
    public Task WriteDeviceFieldsAsync(
        string deviceMac, string deviceType,
        IReadOnlyList<KeyValuePair<string, object>> fields, DateTime timestamp)
    {
        if (!IsConfigured || fields.Count == 0) return Task.CompletedTask;
        var point = PointData.Measurement("device_health")
            .Tag("device_mac", NormalizeMac(deviceMac))
            .Tag("device_type", deviceType.ToLowerInvariant())
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);
        point = AddFields(point, fields);
        Enqueue(point, longterm: false);
        return Task.CompletedTask;
    }

    private static PointData AddFields(PointData point, IReadOnlyList<KeyValuePair<string, object>> fields)
    {
        foreach (var (name, value) in fields)
        {
            point = value switch
            {
                long l => point.Field(name, l),
                int i => point.Field(name, (long)i),
                double d when double.IsFinite(d) => point.Field(name, d),
                bool b => point.Field(name, b),
                string s => point.Field(name, s),
                _ => point,
            };
        }
        return point;
    }

    /// <summary>A device's directly connected clients, an additive <c>device_health</c> field.</summary>
    public const string ClientCountField = "client_count";

    public Task WriteDeviceHealthAsync(
        string deviceMac,
        string deviceType,
        double? cpuPercent,
        long? memoryTotalKb,
        long? memoryUsedKb,
        double? memoryUsedPercent,
        double? temperatureC,
        long? uptimeSeconds,
        DateTime timestamp,
        int? fanSpeedRpm = null)
    {
        if (!IsConfigured) return Task.CompletedTask;
        var point = PointData.Measurement("device_health")
            .Tag("device_mac", NormalizeMac(deviceMac))
            .Tag("device_type", deviceType.ToLowerInvariant())
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);

        if (cpuPercent.HasValue) point = point.Field("cpu_percent", cpuPercent.Value);
        if (memoryTotalKb.HasValue) point = point.Field("memory_total_kb", memoryTotalKb.Value);
        if (memoryUsedKb.HasValue) point = point.Field("memory_used_kb", memoryUsedKb.Value);
        if (memoryUsedPercent.HasValue) point = point.Field("memory_used_percent", memoryUsedPercent.Value);
        if (temperatureC.HasValue) point = point.Field("temperature_c", temperatureC.Value);
        if (uptimeSeconds.HasValue) point = point.Field("uptime_seconds", uptimeSeconds.Value);
        if (fanSpeedRpm.HasValue) point = point.Field(InfluxFieldNames.FanSpeedRpm, (long)fanSpeedRpm.Value);

        Enqueue(point, longterm: false);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Write custom OID values as additional fields on an existing measurement.
    /// Tag set must match the standard write for the same measurement so the
    /// fields land on the same InfluxDB series.
    /// </summary>
    public Task WriteCustomFieldsAsync(
        string measurement,
        string deviceMac,
        Dictionary<string, object> customFields,
        string? deviceType,
        string? ifName,
        string? portId,
        DateTime timestamp)
    {
        if (!IsConfigured || customFields.Count == 0) return Task.CompletedTask;

        var point = PointData.Measurement(measurement)
            .Tag("device_mac", NormalizeMac(deviceMac))
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);

        if (!string.IsNullOrEmpty(deviceType))
            point = point.Tag("device_type", deviceType.ToLowerInvariant());
        if (!string.IsNullOrEmpty(ifName))
            point = point.Tag("if_name", ifName);
        if (!string.IsNullOrEmpty(portId))
            point = point.Tag("port_id", portId);
        if (measurement == "interface_counters")
            point = point.Tag("direction", "unknown");

        foreach (var (name, value) in customFields)
        {
            point = value switch
            {
                long l => point.Field(name, l),
                double d => point.Field(name, d),
                string s => point.Field(name, s),
                int i => point.Field(name, (long)i),
                _ => point.Field(name, value.ToString() ?? "")
            };
        }

        Enqueue(point, longterm: false);
        return Task.CompletedTask;
    }

    public Task WriteLatencyAsync(
        string targetId,
        string vantagePoint,
        MonitoringTargetType targetType,
        ProbeMode probeMode,
        double? rttMinMs,
        double? rttAvgMs,
        double? rttMaxMs,
        double? jitterMs,
        double lossPercent,
        bool success,
        int sent,
        int received,
        DateTime timestamp,
        string? wanContext = null)
    {
        if (!IsConfigured) return Task.CompletedTask;
        var point = PointData.Measurement("latency")
            .Tag("target_id", targetId)
            .Tag("vantage_point", vantagePoint)
            .Tag("target_type", targetType.ToString().ToLowerInvariant())
            .Field("loss_percent", lossPercent)
            .Field("success", success)
            // Raw burst counts: sent + received per probe burst. Lets dashboards
            // reconstruct "total probes sent" and verify the burst configuration
            // independent of the loss_percent field (STM parity).
            .Field("sent", sent)
            .Field("received", received)
            .Field("probe_mode", probeMode.ToString().ToLowerInvariant())
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);

        if (rttMinMs.HasValue) point = point.Field("rtt_min_ms", rttMinMs.Value);
        if (rttAvgMs.HasValue) point = point.Field("rtt_avg_ms", rttAvgMs.Value);
        if (rttMaxMs.HasValue) point = point.Field("rtt_max_ms", rttMaxMs.Value);
        if (jitterMs.HasValue) point = point.Field("jitter_ms", jitterMs.Value);
        // Multi-WAN context tag, emitted only for non-default contexts so the
        // schema stays additive-only: single-WAN installs never see it. The value
        // is the context's UniFi WAN key where it has one (WanContext.InfluxWanTag),
        // so renaming a context does not orphan its own history under the old tag.
        if (!string.IsNullOrEmpty(wanContext)) point = point.Tag("wan", wanContext);

        Enqueue(point, longterm: false);
        return Task.CompletedTask;
    }

    public Task WriteWifiClientAsync(
        string apMac,
        string band,
        string clientMac,
        double? signalDbm,
        double? noiseDbm,
        long? txRateKbps,
        long? rxRateKbps,
        int? channel,
        int? channelWidth,
        int? satisfaction,
        int? rssi,
        long? txBytes,
        long? rxBytes,
        double? txThroughputBps,
        double? rxThroughputBps,
        bool? isMlo,
        DateTime timestamp,
        long? txRetries = null,
        long? txAttempts = null,
        long? txDropped = null,
        double? latencyAvgMs = null,
        double? latencyMaxMs = null,
        long? tcpStalls = null,
        double? tcpLatAvgMs = null,
        int? ccq = null,
        int? nss = null,
        long? idleSeconds = null,
        int? satisfactionReason = null,
        string? satisfactionSubscores = null)
    {
        if (!IsConfigured) return Task.CompletedTask;
        var point = PointData.Measurement("wifi_client")
            .Tag("device_mac", NormalizeMac(apMac))
            .Tag("band", band.ToLowerInvariant())
            .Field("client_mac", NormalizeMac(clientMac))
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);

        if (signalDbm.HasValue) point = point.Field("signal_dbm", signalDbm.Value);
        if (noiseDbm.HasValue) point = point.Field("noise_dbm", noiseDbm.Value);
        if (txRateKbps.HasValue) point = point.Field("tx_rate_kbps", txRateKbps.Value);
        if (rxRateKbps.HasValue) point = point.Field("rx_rate_kbps", rxRateKbps.Value);
        if (channel.HasValue) point = point.Field("channel", channel.Value);
        if (channelWidth.HasValue) point = point.Field("channel_width", channelWidth.Value);
        if (satisfaction.HasValue) point = point.Field("satisfaction", satisfaction.Value);
        if (rssi.HasValue) point = point.Field("rssi", rssi.Value);
        if (txBytes.HasValue) point = point.Field("tx_bytes", txBytes.Value);
        if (rxBytes.HasValue) point = point.Field("rx_bytes", rxBytes.Value);
        if (txThroughputBps.HasValue) point = point.Field("tx_throughput_bps", txThroughputBps.Value);
        if (rxThroughputBps.HasValue) point = point.Field("rx_throughput_bps", rxThroughputBps.Value);
        if (isMlo.HasValue) point = point.Field("is_mlo", isMlo.Value);

        // Additive fields, written only by the AP Agent path: the console's stat/sta does not
        // report any of them. The tag set is deliberately unchanged - device_mac and band stay the
        // tags and client_mac stays a field, because promoting it would explode the series count on
        // a measurement whose per-client queries already cost 33 s.
        if (txRetries.HasValue) point = point.Field("tx_retries", txRetries.Value);
        if (txAttempts.HasValue) point = point.Field("tx_attempts", txAttempts.Value);
        if (txDropped.HasValue) point = point.Field("tx_dropped", txDropped.Value);
        if (latencyAvgMs.HasValue) point = point.Field("latency_avg_ms", latencyAvgMs.Value);
        if (latencyMaxMs.HasValue) point = point.Field("latency_max_ms", latencyMaxMs.Value);
        if (tcpStalls.HasValue) point = point.Field("tcp_stalls", tcpStalls.Value);
        if (tcpLatAvgMs.HasValue) point = point.Field("tcp_lat_avg_ms", tcpLatAvgMs.Value);
        if (ccq.HasValue) point = point.Field("ccq", ccq.Value);
        if (nss.HasValue) point = point.Field("nss", nss.Value);

        // Additive: older points carry no idle and readers fall back to recency.
        if (idleSeconds.HasValue) point = point.Field("idle_seconds", idleSeconds.Value);

        // Additive: why satisfaction is below 100 (a bitmask), and the AP's per-reason scores as a
        // comma-joined list, written only while one of them is below 100.
        if (satisfactionReason.HasValue) point = point.Field("satisfaction_reason", satisfactionReason.Value);
        if (!string.IsNullOrEmpty(satisfactionSubscores)) point = point.Field("satisfaction_subscores", satisfactionSubscores);

        Enqueue(point, longterm: false);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Writes throughput and/or presence alone, between the full points.
    ///
    /// With throughput, this stores a rate as often as it is measured without paying for the rest
    /// of the point. With throughput null it is a presence point: this client was connected here at
    /// this instant and moved nothing. Both are needed, because a client that is merely idle used
    /// to write nothing at all and so read back as departed - the one axis where we were worse than
    /// the console, which shows it connected throughout.
    ///
    /// Same measurement and same tags, so these land in the existing series and every reader picks
    /// them up unchanged - fields are sparse, and the historic query pivots on whatever a row has.
    /// Throughput and signal only: the rest describe how a client is connected rather than what it
    /// is doing, and none change meaningfully inside one interval, so repeating all 23 would roughly
    /// triple the measurement to add nothing.
    ///
    /// Signal rides along even though it is slow-moving, because the per-client history query
    /// aggregates on a window that floors at 5 s - so on any range under about 75 minutes there are
    /// windows holding only these points, and a window with no signal sample renders as a gap in
    /// the signal line rather than a flat one. Filling forward in Flux cannot fix it: after the
    /// pivot, rows for different clients on one access point and band interleave, so a fill would
    /// carry one client's signal onto another's row.
    /// </summary>
    public Task WriteWifiClientThroughputAsync(
        string apMac,
        string band,
        string clientMac,
        double? txThroughputBps,
        double? rxThroughputBps,
        double? signalDbm,
        DateTime timestamp,
        long? txRateKbps = null,
        long? rxRateKbps = null)
    {
        if (!IsConfigured) return Task.CompletedTask;

        var point = PointData.Measurement("wifi_client")
            .Tag("device_mac", NormalizeMac(apMac))
            .Tag("band", band.ToLowerInvariant())
            .Field("client_mac", NormalizeMac(clientMac))
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);

        if (txThroughputBps.HasValue) point = point.Field("tx_throughput_bps", txThroughputBps.Value);
        if (rxThroughputBps.HasValue) point = point.Field("rx_throughput_bps", rxThroughputBps.Value);
        if (signalDbm.HasValue) point = point.Field("signal_dbm", signalDbm.Value);

        // PHY rides along with signal. Without it signal is 10 s and the rates are 30 s, so a reader
        // pairs a fresh signal with a rate up to a window old - and a speed test short enough to sit
        // between two full points has no rate to match against at all.
        if (txRateKbps is > 0) point = point.Field("tx_rate_kbps", txRateKbps.Value);
        if (rxRateKbps is > 0) point = point.Field("rx_rate_kbps", rxRateKbps.Value);

        Enqueue(point, longterm: false);
        return Task.CompletedTask;
    }

    /// <summary>
    /// A mesh child's backhaul on <c>wifi_client</c> under its parent and band, in <c>backhaul_*</c> fields of its
    /// own: a mesh AP is not a client, and every client reader (counts, PHY by band, rollups) reads the client fields.
    /// Only the maps' playback reads these, to scrub a mesh link's speed.
    /// </summary>
    public Task WriteMeshBackhaulAsync(string parentMac, string band, string childMac, double? signalDbm,
        long? txRateKbps, long? rxRateKbps, DateTime timestamp)
    {
        if (!IsConfigured) return Task.CompletedTask;
        Enqueue(BuildMeshBackhaulPoint(parentMac, band, childMac, signalDbm, txRateKbps, rxRateKbps, timestamp), longterm: false);
        return Task.CompletedTask;
    }

    /// <summary>The point <see cref="WriteMeshBackhaulAsync"/> writes.</summary>
    public static PointData BuildMeshBackhaulPoint(string parentMac, string band, string childMac, double? signalDbm,
        long? txRateKbps, long? rxRateKbps, DateTime timestamp)
    {
        var point = PointData.Measurement("wifi_client")
            .Tag("device_mac", NormalizeMac(parentMac))
            .Tag("band", band.ToLowerInvariant())
            .Field(InfluxFieldNames.BackhaulChildMac, NormalizeMac(childMac))
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);
        if (signalDbm.HasValue) point = point.Field(InfluxFieldNames.BackhaulSignalDbm, signalDbm.Value);
        if (txRateKbps is > 0) point = point.Field(InfluxFieldNames.BackhaulTxRateKbps, txRateKbps.Value);
        if (rxRateKbps is > 0) point = point.Field(InfluxFieldNames.BackhaulRxRateKbps, rxRateKbps.Value);
        return point;
    }

    /// <summary>
    /// One live ping of a client, written as added fields on <c>wifi_client</c> under its access point and band, or
    /// <c>wired_client</c> under its switch and port, tagged <c>client_mac</c>. Read it with <c>r._field =~ /^ping_/</c>
    /// and <c>r.client_mac</c>. <c>ping_received</c> is 1 or 0,
    /// <c>ping_rtt_ms</c> is present only with a reply, and <c>ping_vantage</c> names where it came from. Written
    /// only while someone has the client's Client Performance open, so the samples have gaps by design.
    /// </summary>
    public Task WriteClientPingAsync(
        string clientMac,
        bool wired,
        string parentMac,
        string? band,
        int? port,
        double? rttMs,
        string vantage,
        DateTime timestamp)
    {
        if (!IsConfigured) return Task.CompletedTask;
        if (BuildClientPingPoint(clientMac, wired, parentMac, band, port, rttMs, vantage, timestamp) is { } point)
            Enqueue(point, longterm: false);
        return Task.CompletedTask;
    }

    /// <summary>The point <see cref="WriteClientPingAsync"/> writes, or null without a client, a parent, or a Wi-Fi band.</summary>
    internal static PointData? BuildClientPingPoint(
        string clientMac, bool wired, string parentMac, string? band, int? port, double? rttMs, string vantage, DateTime timestamp)
    {
        if (string.IsNullOrEmpty(clientMac) || string.IsNullOrEmpty(parentMac)) return null;
        if (!wired && string.IsNullOrEmpty(band)) return null;
        var point = PointData.Measurement(wired ? "wired_client" : "wifi_client")
            .Tag("device_mac", NormalizeMac(parentMac));
        if (wired)
        {
            if (port is > 0) point = point.Tag("port", port.Value.ToString());
        }
        else
        {
            point = point.Tag("band", band!.ToLowerInvariant());
        }
        // The client is a TAG here, never the client_mac field: readers of these measurements pivot on that field
        // and would take a ping point for a sample with no throughput or signal. The usage rollup tags it the same way.
        point = point
            .Tag("client_mac", NormalizeMac(clientMac))
            .Field("ping_received", rttMs.HasValue ? 1L : 0L)
            .Field("ping_vantage", vantage)
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);
        if (rttMs is double ms) point = point.Field("ping_rtt_ms", ms);
        return point;
    }

    public Task WriteWiredClientAsync(
        string switchMac,
        string clientMac,
        double? txThroughputBps,
        double? rxThroughputBps,
        DateTime timestamp,
        int? port = null,
        string? clientIp = null,
        string? clientName = null)
    {
        if (!IsConfigured) return Task.CompletedTask;
        var point = PointData.Measurement("wired_client")
            .Tag("device_mac", NormalizeMac(switchMac))
            .Field("client_mac", NormalizeMac(clientMac))
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);

        // Port tag (additive, absent on pre-2.0 points): lets playback reconstruct
        // which client sat on which port at a given instant (the Port Statistics
        // Client column). Series growth is bounded by physical ports in use per
        // device. client_ip / client_name are fields (no cardinality impact) so a
        // historical scrub can label the client without consulting the live client
        // registry, whose names may have drifted since.
        if (port is > 0) point = point.Tag("port", port.Value.ToString());
        if (!string.IsNullOrEmpty(clientIp)) point = point.Field("client_ip", clientIp);
        if (!string.IsNullOrEmpty(clientName)) point = point.Field("client_name", clientName);

        if (txThroughputBps.HasValue) point = point.Field("tx_throughput_bps", txThroughputBps.Value);
        if (rxThroughputBps.HasValue) point = point.Field("rx_throughput_bps", rxThroughputBps.Value);

        Enqueue(point, longterm: false);
        return Task.CompletedTask;
    }

    // ---- Gateway conntrack: per-client WAN usage (client_wan measurement) ----
    // A new data domain that fits no existing measurement's series key (no AP, no band, no
    // interface): the on-gateway agent's measured per-client WAN byte deltas. Tags client_mac
    // and wan (omitted for the default WAN, like latency), so per-client reads are cheap and
    // the rollup groups trivially. The wire carries window deltas differenced at the source,
    // so reads are pure sum() - none of the counter pitfalls (32-bit recovery, resets,
    // high-water marks) can exist here by shape.

    /// <summary>The client_mac tag value for WAN bytes conntrack could not attribute to a client.</summary>
    public const string ClientWanUnattributed = "unattributed";

    /// <summary>
    /// Whether a client_mac tag is <see cref="ClientWanUnattributed"/>. Never drop "abed": earlier builds ran
    /// the identity through the MAC strip, which kept only its hex letters, and those rows stay in the buckets.
    /// </summary>
    public static bool IsClientWanUnattributed(string? clientMac) => clientMac is ClientWanUnattributed or "abed";

    /// <summary>The client_mac tag value of the site-level coverage heartbeat: one point per
    /// aggregated batch whose window_seconds says the feed covered that stretch, traffic or not.</summary>
    public const string ClientWanCoverageMarker = "_coverage";

    public Task WriteClientWanUsageAsync(
        string clientMac, string? wanKey, long downBytes, long upBytes, int windowSeconds, int flows, DateTime timestamp,
        long reconDownBytes = 0, long reconUpBytes = 0)
    {
        if (!IsConfigured) return Task.CompletedTask;
        var point = PointData.Measurement("client_wan")
            .Tag("client_mac", clientMac is ClientWanCoverageMarker or ClientWanUnattributed ? clientMac : NormalizeMac(clientMac))
            .Field("down_bytes", downBytes)
            .Field("up_bytes", upBytes)
            .Field("window_seconds", (long)windowSeconds)
            .Field("flows", (long)flows)
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);
        // Destroy-event reconcile bytes: exact per-flow totals that can land minutes late
        // (TIME_WAIT), so they are separate fields - usage readers add them, rate readers
        // (playback, the chart overlay) never see them and cannot draw a phantom burst.
        if (reconDownBytes > 0) point = point.Field("recon_down_bytes", reconDownBytes);
        if (reconUpBytes > 0) point = point.Field("recon_up_bytes", reconUpBytes);
        if (!string.IsNullOrEmpty(wanKey)) point = point.Tag("wan", wanKey);
        Enqueue(point, longterm: false);
        return Task.CompletedTask;
    }

    /// <summary>One conntrack bucket: measured WAN bytes toward and from the client.</summary>
    public sealed record ClientWanPoint(DateTime Time, long DownBytes, long UpBytes);

    /// <summary>One raw conntrack window as a rate: the window's bytes over its own length.</summary>
    public sealed record ClientWanRateSample(DateTime Time, double DownBps, double UpBps);

    /// <summary>
    /// One client's raw measured WAN windows over a short span, as rates (WANs summed per
    /// window). The coverage markers merge in as zero-byte rows at the same batch timestamps,
    /// so an idle-but-covered stretch reads as zero-rate windows rather than a gap - only a
    /// true coverage lapse leaves a hole. Feeds the Client Performance live chart's WAN
    /// overlay history; the span is minutes, and client_mac is a tag, so this is a
    /// single-series prune.
    /// </summary>
    public async Task<IReadOnlyList<ClientWanRateSample>> QueryClientWanRateWindowsAsync(
        string clientMac, DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<ClientWanRateSample>();
        var mac = NormalizeMac(clientMac);
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""client_wan"" and (r.client_mac == {FluxLiteral.Quote(mac)} or r.client_mac == {FluxLiteral.Quote(ClientWanCoverageMarker)}))
  |> filter(fn: (r) => r._field == ""down_bytes"" or r._field == ""up_bytes"" or r._field == ""window_seconds"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.down_bytes and exists r.window_seconds and r.window_seconds > 0)
  |> group(columns: [""_time""])
  |> reduce(fn: (r, accumulator) => ({{down: accumulator.down + r.down_bytes, up: accumulator.up + r.up_bytes, win: r.window_seconds}}), identity: {{down: 0, up: 0, win: 0}})
  |> group()
  |> sort(columns: [""_time""])";
        var samples = new List<ClientWanRateSample>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var time = record.GetTimeInDateTime();
            var window = AsDoubleOrNull(record.GetValueByKey("win")) ?? 0;
            if (time == null || window <= 0) continue;
            samples.Add(new ClientWanRateSample(ToUtc(time.Value),
                (AsDoubleOrNull(record.GetValueByKey("down")) ?? 0) * 8 / window,
                (AsDoubleOrNull(record.GetValueByKey("up")) ?? 0) * 8 / window));
        }
        return samples;
    }

    /// <summary>One client's measured WAN total over a window.</summary>
    public sealed record ClientWanTotal(string ClientMac, long DownBytes, long UpBytes);

    /// <summary>
    /// Stamped on client_wan rollup points as <c>rollup_v</c>. Independent of
    /// <see cref="RollupVersion"/> on purpose: bumping the wifi/port rollup arithmetic must
    /// never re-roll conntrack data or vice versa - the two feeds age on their own terms.
    /// 2: destroy-event reconcile bytes folded into the hourly totals.
    /// </summary>
    public const int ClientWanRollupVersion = 2;

    /// <summary>Rolls one hour of client_wan windows into the longterm bucket: a pure per-series
    /// sum (the deltas were differenced at the source), plus the summed coverage seconds.</summary>
    public async Task<int> RollupClientWanUsageHourAsync(RollupUnit unit, CancellationToken ct = default)
    {
        ThrowIfCannotRoll();
        var hourStart = unit.Start;
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(hourStart)}, stop: {ToFluxInstant(hourStart.AddHours(1))})
  |> filter(fn: (r) => r._measurement == ""client_wan"")
  |> filter(fn: (r) => r._field == ""down_bytes"" or r._field == ""up_bytes"" or r._field == ""window_seconds"" or r._field == ""recon_down_bytes"" or r._field == ""recon_up_bytes"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.down_bytes and exists r.up_bytes)
  |> map(fn: (r) => ({{r with down_bytes: r.down_bytes + (if exists r.recon_down_bytes then r.recon_down_bytes else 0), up_bytes: r.up_bytes + (if exists r.recon_up_bytes then r.recon_up_bytes else 0)}}))
  |> group(columns: [""client_mac"", ""wan""])
  |> reduce(fn: (r, accumulator) => ({{down: accumulator.down + r.down_bytes, up: accumulator.up + r.up_bytes, cov: accumulator.cov + r.window_seconds}}), identity: {{down: 0, up: 0, cov: 0}})
  |> group()";
        var written = 0;
        await foreach (var record in QueryFluxAsync(flux, ct, refusalThrows: true))
        {
            var mac = record.GetValueByKey("client_mac") as string;
            if (string.IsNullOrEmpty(mac)) continue;
            var point = PointData.Measurement("client_wan")
                .Tag("client_mac", mac)
                .Field("down_bytes_1h", (long)(AsDoubleOrNull(record.GetValueByKey("down")) ?? 0))
                .Field("up_bytes_1h", (long)(AsDoubleOrNull(record.GetValueByKey("up")) ?? 0))
                .Field("coverage_seconds_1h", (long)(AsDoubleOrNull(record.GetValueByKey("cov")) ?? 0))
                .Field("rollup_v", (long)ClientWanRollupVersion)
                .Timestamp(hourStart.ToUniversalTime(), WritePrecision.Ns);
            if (record.GetValueByKey("wan") is string wan && wan.Length > 0) point = point.Tag("wan", wan);
            Enqueue(point, longterm: true);
            written++;
        }
        return written;
    }

    /// <summary>The newest hour the client_wan rollup has written at the current version, or null.</summary>
    public Task<DateTime?> QueryLastClientWanRollupHourAsync(CancellationToken ct = default) =>
        ClientWanRollupEdgeAsync("max", ct);

    /// <summary>The oldest such hour, or null.</summary>
    public Task<DateTime?> QueryFirstClientWanRollupHourAsync(CancellationToken ct = default) =>
        ClientWanRollupEdgeAsync("min", ct);

    private async Task<DateTime?> ClientWanRollupEdgeAsync(string edge, CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket)) return null;
        var flux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: -400d)
  |> filter(fn: (r) => r._measurement == ""client_wan"" and r._field == ""rollup_v"" and r._value >= {ClientWanRollupVersion})
  |> keep(columns: [""_time""])
  |> group()
  |> {edge}(column: ""_time"")";
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var t = record.GetTimeInDateTime();
            if (t != null) return ToUtc(t.Value);
        }
        return null;
    }

    /// <summary>
    /// One client's measured WAN bytes per bucket from the raw windows (fast bucket), WANs
    /// summed. Cheap even over days: client_mac is a tag here, so storage prunes to one series.
    /// </summary>
    public async Task<IReadOnlyList<ClientWanPoint>> QueryClientWanUsageAsync(
        string clientMac, DateTime from, DateTime to, TimeSpan bucket, CancellationToken ct = default)
    {
        if (!IsConfigured || IsEmptyRange(from, to)) return Array.Empty<ClientWanPoint>();
        var mac = NormalizeMac(clientMac);
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""client_wan"" and r.client_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => r._field == ""down_bytes"" or r._field == ""up_bytes"" or r._field == ""recon_down_bytes"" or r._field == ""recon_up_bytes"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.down_bytes and exists r.up_bytes)
  |> map(fn: (r) => ({{r with down_bytes: r.down_bytes + (if exists r.recon_down_bytes then r.recon_down_bytes else 0), up_bytes: r.up_bytes + (if exists r.recon_up_bytes then r.recon_up_bytes else 0)}}))
  |> truncateTimeColumn(unit: {ToFluxDuration(bucket)})
  |> group(columns: [""_time""])
  |> reduce(fn: (r, accumulator) => ({{down: accumulator.down + r.down_bytes, up: accumulator.up + r.up_bytes}}), identity: {{down: 0, up: 0}})
  |> group()
  |> sort(columns: [""_time""])";
        return await ReadClientWanPointsAsync(flux, ct);
    }

    /// <summary>One client's rolled-up WAN bytes per hour from the longterm bucket, WANs summed.</summary>
    public async Task<IReadOnlyList<ClientWanPoint>> QueryClientWanUsageRollupAsync(
        string clientMac, DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket)) return Array.Empty<ClientWanPoint>();
        var mac = NormalizeMac(clientMac);
        var flux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""client_wan"" and r.client_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => r._field == ""down_bytes_1h"" or r._field == ""up_bytes_1h"" or r._field == ""rollup_v"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.down_bytes_1h and exists r.rollup_v and r.rollup_v >= {ClientWanRollupVersion})
  |> group(columns: [""_time""])
  |> reduce(fn: (r, accumulator) => ({{down: accumulator.down + r.down_bytes_1h, up: accumulator.up + r.up_bytes_1h}}), identity: {{down: 0, up: 0}})
  |> group()
  |> sort(columns: [""_time""])";
        return await ReadClientWanPointsAsync(flux, ct);
    }

    private async Task<IReadOnlyList<ClientWanPoint>> ReadClientWanPointsAsync(string flux, CancellationToken ct)
    {
        var points = new List<ClientWanPoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var time = record.GetTimeInDateTime();
            if (time == null) continue;
            points.Add(new ClientWanPoint(ToUtc(time.Value),
                (long)(AsDoubleOrNull(record.GetValueByKey("down")) ?? 0),
                (long)(AsDoubleOrNull(record.GetValueByKey("up")) ?? 0)));
        }
        return points;
    }

    /// <summary>
    /// Every client's measured WAN bytes over a window, raw windows and rollup summed together -
    /// callers bound the window to the coverage the interleave rule chose, so double counting
    /// cannot arise from the union (raw and rolled hours never overlap when bounded by
    /// <see cref="QueryLastClientWanRollupHourAsync"/>). Coverage marker and unattributed rows
    /// come back too, keyed by their literal tag values; callers route them.
    /// </summary>
    public async Task<IReadOnlyList<ClientWanTotal>> QueryAllClientWanUsageAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<ClientWanTotal>();
        var totals = new Dictionary<string, (long Down, long Up)>(StringComparer.OrdinalIgnoreCase);
        var rolledThrough = from;
        if (!string.IsNullOrEmpty(_longtermBucket) && to - from > TimeSpan.FromHours(2))
        {
            // Rolled hours first, then the raw windows from the first un-rolled hour on. The
            // boundary comes from the rollup's own cursor, so the two ranges cannot overlap.
            var lastRolled = await QueryLastClientWanRollupHourAsync(ct);
            // Never past the hour the window ends in: a rolled hour is a whole hour, and a
            // playback window ending mid-hour takes that hour's raw windows instead.
            var hourOfTo = new DateTime(to.Ticks - to.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc);
            if (lastRolled is { } lr && lr >= from && hourOfTo > from)
            {
                rolledThrough = lr.AddHours(1) < hourOfTo ? lr.AddHours(1) : hourOfTo;
                var flux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(rolledThrough)})
  |> filter(fn: (r) => r._measurement == ""client_wan"")
  |> filter(fn: (r) => r._field == ""down_bytes_1h"" or r._field == ""up_bytes_1h"" or r._field == ""rollup_v"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.down_bytes_1h and exists r.rollup_v and r.rollup_v >= {ClientWanRollupVersion})
  |> group(columns: [""client_mac""])
  |> reduce(fn: (r, accumulator) => ({{down: accumulator.down + r.down_bytes_1h, up: accumulator.up + r.up_bytes_1h}}), identity: {{down: 0, up: 0}})
  |> group()";
                await foreach (var record in QueryFluxAsync(flux, ct))
                {
                    var mac = record.GetValueByKey("client_mac") as string;
                    if (string.IsNullOrEmpty(mac)) continue;
                    var sum = totals.TryGetValue(mac, out var t) ? t : (0L, 0L);
                    totals[mac] = (sum.Item1 + (long)(AsDoubleOrNull(record.GetValueByKey("down")) ?? 0),
                        sum.Item2 + (long)(AsDoubleOrNull(record.GetValueByKey("up")) ?? 0));
                }
            }
        }
        // A playback window entirely inside the rolled hours has no raw stretch; Flux rejects an
        // empty range rather than returning nothing.
        if (IsEmptyRange(rolledThrough, to))
            return totals.Select(kv => new ClientWanTotal(kv.Key, kv.Value.Down, kv.Value.Up)).ToList();
        var rawFlux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(rolledThrough)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""client_wan"")
  |> filter(fn: (r) => r._field == ""down_bytes"" or r._field == ""up_bytes"" or r._field == ""recon_down_bytes"" or r._field == ""recon_up_bytes"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.down_bytes and exists r.up_bytes)
  |> map(fn: (r) => ({{r with down_bytes: r.down_bytes + (if exists r.recon_down_bytes then r.recon_down_bytes else 0), up_bytes: r.up_bytes + (if exists r.recon_up_bytes then r.recon_up_bytes else 0)}}))
  |> group(columns: [""client_mac""])
  |> reduce(fn: (r, accumulator) => ({{down: accumulator.down + r.down_bytes, up: accumulator.up + r.up_bytes}}), identity: {{down: 0, up: 0}})
  |> group()";
        await foreach (var record in QueryFluxAsync(rawFlux, ct))
        {
            var mac = record.GetValueByKey("client_mac") as string;
            if (string.IsNullOrEmpty(mac)) continue;
            var sum = totals.TryGetValue(mac, out var t) ? t : (0L, 0L);
            totals[mac] = (sum.Item1 + (long)(AsDoubleOrNull(record.GetValueByKey("down")) ?? 0),
                sum.Item2 + (long)(AsDoubleOrNull(record.GetValueByKey("up")) ?? 0));
        }
        return totals.Select(kv => new ClientWanTotal(kv.Key, kv.Value.Down, kv.Value.Up)).ToList();
    }

    /// <summary>A client's measured WAN rate at a playback instant, from the aggregate window
    /// that covered it.</summary>
    public sealed record ClientWanRateAt(string ClientMac, double DownBps, double UpBps);

    /// <summary>
    /// Every client's measured WAN rate at one instant, from the raw ~6s aggregates: for each
    /// client, the point whose window covers <paramref name="at"/> (stamped at window END, so the
    /// candidate range reaches one window past the instant). Null when the coverage heartbeat has
    /// no window covering the instant - the feed was not running then, and the caller falls back
    /// to the estimated split rather than reading absence as idle.
    /// </summary>
    public async Task<IReadOnlyList<ClientWanRateAt>?> QueryClientWanRatesAtAsync(
        DateTime at, CancellationToken ct = default)
    {
        if (!IsConfigured) return null;
        // Windows are ~6s but a stretched cadence can run longer; 90s of slack bounds the scan.
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(at.AddSeconds(-90))}, stop: {ToFluxInstant(at.AddSeconds(90))})
  |> filter(fn: (r) => r._measurement == ""client_wan"")
  |> filter(fn: (r) => r._field == ""down_bytes"" or r._field == ""up_bytes"" or r._field == ""window_seconds"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.window_seconds)";
        // Nearest covering window per (client, wan) series - edge slack can make two sequential
        // windows on one series both qualify, and only one may count - then WANs sum per client.
        var bySeries = new Dictionary<(string Mac, string Wan), (double DistanceMs, double Down, double Up)>();
        var covered = false;
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var time = record.GetTimeInDateTime();
            var mac = record.GetValueByKey("client_mac") as string;
            if (time == null || string.IsNullOrEmpty(mac)) continue;
            var end = ToUtc(time.Value);
            var window = AsDoubleOrNull(record.GetValueByKey("window_seconds")) ?? 0;
            if (window <= 0) continue;
            // A little slack on each edge: windows are stamped when the flush runs, a beat
            // after the last sample they cover.
            if (at < end.AddSeconds(-window - 5) || at > end.AddSeconds(5)) continue;
            if (mac == ClientWanCoverageMarker)
            {
                covered = true;
                continue;
            }
            var down = (AsDoubleOrNull(record.GetValueByKey("down_bytes")) ?? 0) * 8 / window;
            var up = (AsDoubleOrNull(record.GetValueByKey("up_bytes")) ?? 0) * 8 / window;
            var distance = Math.Abs((end - at).TotalMilliseconds);
            var key = (mac.ToLowerInvariant(), record.GetValueByKey("wan") as string ?? "");
            if (!bySeries.TryGetValue(key, out var seen) || distance < seen.DistanceMs)
                bySeries[key] = (distance, down, up);
        }
        if (!covered) return null;
        return bySeries
            .GroupBy(kv => kv.Key.Mac)
            .Select(g => new ClientWanRateAt(g.Key, g.Sum(kv => kv.Value.Down), g.Sum(kv => kv.Value.Up)))
            .ToList();
    }

    /// <summary>
    /// Per-hour conntrack coverage seconds over a window, from the coverage heartbeat series -
    /// raw windows and rolled hours merged (max wins where both answer). The interleave rule
    /// reads this to pick client_wan or the DPI report per stretch. <paramref name="rawFrom"/>
    /// starts the raw scan later than the window when the rollup already answers for the
    /// hours before it; the raw heartbeat over a month is seconds of scan for nothing new.
    /// </summary>
    public async Task<IReadOnlyDictionary<DateTime, long>> QueryClientWanCoverageHoursAsync(
        DateTime from, DateTime to, DateTime? rawFrom = null, CancellationToken ct = default)
    {
        var coverage = new Dictionary<DateTime, long>();
        if (!IsConfigured) return coverage;
        var rawStart = rawFrom.HasValue && rawFrom.Value > from ? rawFrom.Value : from;
        // A playback window that ends before the rolled edge has no raw stretch; Flux rejects an
        // empty range rather than returning nothing.
        if (!IsEmptyRange(rawStart, to))
        {
            var rawFlux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(rawStart)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""client_wan"" and r.client_mac == {FluxLiteral.Quote(ClientWanCoverageMarker)})
  |> filter(fn: (r) => r._field == ""window_seconds"")
  |> truncateTimeColumn(unit: 1h)
  |> group(columns: [""_time""])
  |> sum()
  |> group()";
            await foreach (var record in QueryFluxAsync(rawFlux, ct))
            {
                var time = record.GetTimeInDateTime();
                if (time == null) continue;
                var hour = ToUtc(time.Value);
                var seconds = (long)(AsDoubleOrNull(record.GetValueByKey("_value")) ?? 0);
                coverage[hour] = Math.Max(coverage.TryGetValue(hour, out var c) ? c : 0, seconds);
            }
        }
        if (!string.IsNullOrEmpty(_longtermBucket))
        {
            var rolledFlux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""client_wan"" and r.client_mac == {FluxLiteral.Quote(ClientWanCoverageMarker)})
  |> filter(fn: (r) => r._field == ""coverage_seconds_1h"")
  |> group(columns: [""_time""])
  |> sum()
  |> group()";
            await foreach (var record in QueryFluxAsync(rolledFlux, ct))
            {
                var time = record.GetTimeInDateTime();
                if (time == null) continue;
                var hour = ToUtc(time.Value);
                var seconds = (long)(AsDoubleOrNull(record.GetValueByKey("_value")) ?? 0);
                coverage[hour] = Math.Max(coverage.TryGetValue(hour, out var c) ? c : 0, seconds);
            }
        }
        return coverage;
    }

    /// <summary>A wired client resolved to a device port at a playback instant.</summary>
    public class WiredPortClientPoint
    {
        public string DeviceMac { get; init; } = "";
        public int Port { get; init; }
        public string ClientMac { get; init; } = "";
        public string? ClientIp { get; init; }
        public string? ClientName { get; init; }
    }

    /// <summary>
    /// The single wired client on each (device, port) around a historic instant,
    /// from port-tagged <c>wired_client</c> points - the playback counterpart of
    /// the live GetPortClient map. Ports that saw more than one distinct client
    /// MAC in the window are omitted, matching the live map's rule of never
    /// labelling an uplink/trunk with an arbitrary client. Points written before
    /// the port tag existed (pre-2.0) carry no tag and simply yield no rows.
    /// </summary>
    public async Task<IReadOnlyList<WiredPortClientPoint>> QueryWiredPortClientsAsync(
        IReadOnlyList<string>? deviceMacs,
        DateTime at,
        CancellationToken ct = default) =>
        (await QueryWiredPortClientsWindowAsync(deviceMacs, at, ct)).Clients;

    /// <summary>The clients around a historic instant, and how many clients shared each port that had more than one.</summary>
    public sealed record WiredPortClientWindow(IReadOnlyList<WiredPortClientPoint> Clients, IReadOnlyDictionary<(string DeviceMac, int Port), int> SharedPorts);

    /// <summary><see cref="QueryWiredPortClientsAsync"/>, with the shared ports it leaves out.</summary>
    public async Task<WiredPortClientWindow> QueryWiredPortClientsWindowAsync(
        IReadOnlyList<string>? deviceMacs,
        DateTime at,
        CancellationToken ct = default)
    {
        var shared = new Dictionary<(string, int), int>();
        if (!IsConfigured) return new WiredPortClientWindow(Array.Empty<WiredPortClientPoint>(), shared);

        // Same snapshot window as QueryPortStatsAsync so the Client column lines up
        // with the counters shown at the same scrub point.
        var center = at.ToUniversalTime();
        var rangeClause = $"range(start: {ToFluxInstant(center.AddSeconds(-90))}, stop: {ToFluxInstant(center.AddSeconds(30))})";

        var macFilter = "";
        if (deviceMacs != null && deviceMacs.Count > 0)
        {
            var macs = deviceMacs.Select(NormalizeMac).Distinct().ToList();
            macFilter = "\n  |> filter(fn: (r) => " +
                string.Join(" or ", macs.Select(m => $@"r.device_mac == {FluxLiteral.Quote(m)}")) + ")";
        }

        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> {rangeClause}
  |> filter(fn: (r) => r._measurement == ""wired_client"")
  |> filter(fn: (r) => exists r.port)
  |> filter(fn: (r) => r._field == ""client_mac"" or r._field == ""client_ip"" or r._field == ""client_name""){macFilter}
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var rows = new List<(string DeviceMac, int Port, DateTime Time, string ClientMac, string? Ip, string? Name)>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            // Normalize on read so grouping (and the caller's dictionary key) can
            // never split one device across case variants, matching the sibling
            // QueryPortStatsAsync's case-insensitive grouping.
            var deviceMac = NormalizeMac(record.GetValueByKey("device_mac") as string ?? "");
            var clientMac = record.GetValueByKey("client_mac") as string ?? "";
            if (deviceMac.Length == 0 || clientMac.Length == 0) continue;
            if (!int.TryParse(record.GetValueByKey("port") as string, out var port) || port <= 0) continue;
            rows.Add((deviceMac, port, ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                clientMac,
                record.GetValueByKey("client_ip") as string,
                record.GetValueByKey("client_name") as string));
        }

        var result = new List<WiredPortClientPoint>();
        foreach (var group in rows.GroupBy(r => (r.DeviceMac, r.Port)))
        {
            var distinct = group.Select(r => r.ClientMac).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            if (distinct != 1)
            {
                shared[group.Key] = distinct; // multiple clients in the window - never one client's label
                continue;
            }
            // Nearest to the scrub instant, matching the counter selection in
            // QueryPortStatsAsync (name/IP can change across the window).
            var nearest = group.OrderBy(r => Math.Abs((r.Time - center).Ticks)).First();
            result.Add(new WiredPortClientPoint
            {
                DeviceMac = nearest.DeviceMac,
                Port = nearest.Port,
                ClientMac = nearest.ClientMac,
                ClientIp = nearest.Ip,
                ClientName = nearest.Name,
            });
        }
        return new WiredPortClientWindow(result, shared);
    }

    /// <summary>
    /// The last wired client recorded on each of <paramref name="ports"/> before a historic instant, within
    /// <paramref name="lookback"/>: the playback counterpart of a port's last connection, for a port whose
    /// client was asleep or unlisted at the instant. A port that carried more than one client in the pass
    /// it was last written in (a hypervisor's VMs) is omitted, as <see cref="QueryWiredPortClientsAsync"/> omits it.
    /// </summary>
    public async Task<IReadOnlyList<WiredPortClientPoint>> QueryLastWiredPortClientsAsync(
        IReadOnlyCollection<(string DeviceMac, int Port)> ports,
        DateTime at,
        TimeSpan lookback,
        CancellationToken ct = default)
    {
        if (!IsConfigured || ports.Count == 0) return Array.Empty<WiredPortClientPoint>();
        var wanted = ports.Select(p => (NormalizeMac(p.DeviceMac), p.Port)).ToHashSet();
        var macFilter = string.Join(" or ", wanted.Select(p => p.Item1).Distinct().Select(m => $"r.device_mac == {FluxLiteral.Quote(m)}"));
        var portFilter = string.Join(" or ", wanted.Select(p => p.Port).Distinct().Select(p => $"r.port == {FluxLiteral.Quote(p.ToString())}"));
        var stop = at.ToUniversalTime();

        // One series per (device, port), so last() is pushed down: the newest point on each port.
        var lastFlux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(stop - lookback)}, stop: {ToFluxInstant(stop)})
  |> filter(fn: (r) => r._measurement == ""wired_client"" and r._field == ""client_mac"")
  |> filter(fn: (r) => {macFilter})
  |> filter(fn: (r) => {portFilter})
  |> last()
";
        var lastSeen = new Dictionary<(string, int), DateTime>();
        await foreach (var record in QueryFluxAsync(lastFlux, ct))
        {
            var deviceMac = NormalizeMac(record.GetValueByKey("device_mac") as string ?? "");
            if (!int.TryParse(record.GetValueByKey("port") as string, out var port) || !wanted.Contains((deviceMac, port))) continue;
            if (record.GetTimeInDateTime() is { } t) lastSeen[(deviceMac, port)] = ToUtc(t);
        }
        if (lastSeen.Count == 0) return Array.Empty<WiredPortClientPoint>();

        // That last pass on each port: every client written in it, so a shared port names no one. A pass writes
        // its clients nanoseconds apart, and passes are tens of seconds apart, so a few seconds holds exactly one.
        // One small range per port, unioned into a single round trip.
        var streams = lastSeen.Select(kv => $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(kv.Value - TimeSpan.FromSeconds(5))}, stop: {ToFluxInstant(kv.Value.AddSeconds(1))})
  |> filter(fn: (r) => r._measurement == ""wired_client"" and r.device_mac == {FluxLiteral.Quote(kv.Key.Item1)} and r.port == {FluxLiteral.Quote(kv.Key.Item2.ToString())})
  |> filter(fn: (r) => r._field == ""client_mac"" or r._field == ""client_ip"" or r._field == ""client_name"")").ToList();
        var passFlux = streams.Count == 1
            ? streams[0] + "\n  |> pivot(rowKey:[\"_time\"], columnKey: [\"_field\"], valueColumn: \"_value\")"
            : $"union(tables: [\n{string.Join(",\n", streams)}\n])\n  |> pivot(rowKey:[\"_time\"], columnKey: [\"_field\"], valueColumn: \"_value\")";
        var rows = new List<(string DeviceMac, int Port, DateTime Time, string ClientMac, string? Ip, string? Name)>();
        await foreach (var record in QueryFluxAsync(passFlux, ct))
        {
            var deviceMac = NormalizeMac(record.GetValueByKey("device_mac") as string ?? "");
            var clientMac = record.GetValueByKey("client_mac") as string ?? "";
            if (clientMac.Length == 0 || !int.TryParse(record.GetValueByKey("port") as string, out var port)) continue;
            if (!lastSeen.TryGetValue((deviceMac, port), out var last)) continue;
            rows.Add((deviceMac, port, ToUtc(record.GetTimeInDateTime() ?? last), clientMac,
                record.GetValueByKey("client_ip") as string, record.GetValueByKey("client_name") as string));
        }

        var result = new List<WiredPortClientPoint>();
        foreach (var group in rows.GroupBy(r => (r.DeviceMac, r.Port)))
        {
            if (group.Select(r => r.ClientMac).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1) continue;
            var newest = group.OrderByDescending(r => r.Time).First();
            result.Add(new WiredPortClientPoint
            {
                DeviceMac = newest.DeviceMac,
                Port = newest.Port,
                ClientMac = newest.ClientMac,
                ClientIp = newest.Ip,
                ClientName = newest.Name,
            });
        }
        return result;
    }

    /// <summary>
    /// Whether a switch port linked faster than <paramref name="mbps"/> in any hour a wired client was on it, within
    /// <paramref name="lookback"/>: evidence that a slow link to that client is a fault rather than the device's own
    /// speed. Reads the console's negotiated speed on the port's console series (<c>pt:N</c>) and the client's
    /// port-tagged <c>wired_client</c> points, each as one series reduced per hour (about 50 ms each for 30 days).
    /// Null when InfluxDB is not configured.
    /// </summary>
    public async Task<bool?> PortRanFasterWithClientAsync(
        string switchMac, int port, string clientMac, int mbps, TimeSpan lookback, CancellationToken ct = default)
    {
        if (!IsConfigured) return null;
        var device = FluxLiteral.Quote(NormalizeMac(switchMac));
        var range = $"range(start: {ToFluxInstant(DateTime.UtcNow - lookback)})";

        var fasterFlux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> {range}
  |> filter(fn: (r) => r._measurement == ""interface_counters"" and r.device_mac == {device} and r.port_id == {FluxLiteral.Quote($"pt:{port}")} and r._field == {FluxLiteral.Quote(InfluxFieldNames.LinkSpeedMbps)})
  |> aggregateWindow(every: 1h, fn: max, createEmpty: false)
  |> filter(fn: (r) => r._value > {mbps})
  |> keep(columns: [""_time""])
";
        var fasterHours = new HashSet<DateTime>();
        await foreach (var record in QueryFluxAsync(fasterFlux, ct))
            if (record.GetTimeInDateTime() is { } t) fasterHours.Add(ToUtc(t));
        if (fasterHours.Count == 0) return false;

        var clientFlux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> {range}
  |> filter(fn: (r) => r._measurement == ""wired_client"" and r.device_mac == {device} and r.port == {FluxLiteral.Quote(port.ToString())} and r._field == ""client_mac"")
  |> filter(fn: (r) => r._value == {FluxLiteral.Quote(NormalizeMac(clientMac))})
  |> aggregateWindow(every: 1h, fn: count, createEmpty: false)
  |> keep(columns: [""_time""])
";
        await foreach (var record in QueryFluxAsync(clientFlux, ct))
            if (record.GetTimeInDateTime() is { } t && fasterHours.Contains(ToUtc(t))) return true;
        return false;
    }

    /// <summary>The latest persisted DDM reading of one SFP port (see <see cref="QueryLatestSfpAsync"/>).</summary>
    public class SfpLatestPoint
    {
        public string DeviceMac { get; init; } = "";
        public string PortName { get; init; } = "";
        public double? RxPowerDbm { get; init; }
        public double? TxPowerDbm { get; init; }
        public double? TxBiasMa { get; init; }
        public double? TemperatureC { get; init; }
        public double? VoltageV { get; init; }
        public DateTime Time { get; init; }
    }

    /// <summary>
    /// Latest persisted DDM reading per (device, port) from the <c>sfp</c>
    /// measurement, used to warm the live SFP cache after a restart so the
    /// Optical tables aren't blank until the slow tier's first cycle (up to
    /// several minutes on agent-backed sites, whose first tick usually fires
    /// before the tunnel console reconnects). Window bounded to recent history:
    /// a module that stopped reporting long ago should not resurrect as "live".
    /// </summary>
    public async Task<IReadOnlyList<SfpLatestPoint>> QueryLatestSfpAsync(CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket)) return Array.Empty<SfpLatestPoint>();

        var flux = $@"
from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: -6h)
  |> filter(fn: (r) => r._measurement == ""sfp"")
  |> last()
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new List<SfpLatestPoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var deviceMac = record.GetValueByKey("device_mac") as string ?? "";
            var portName = record.GetValueByKey("port_name") as string ?? "";
            if (deviceMac.Length == 0 || portName.Length == 0) continue;
            results.Add(new SfpLatestPoint
            {
                DeviceMac = deviceMac,
                PortName = portName,
                RxPowerDbm = AsDoubleOrNull(record.GetValueByKey("rx_power_dbm")),
                TxPowerDbm = AsDoubleOrNull(record.GetValueByKey("tx_power_dbm")),
                TxBiasMa = AsDoubleOrNull(record.GetValueByKey("tx_bias_ma")),
                TemperatureC = AsDoubleOrNull(record.GetValueByKey("temperature_c")),
                VoltageV = AsDoubleOrNull(record.GetValueByKey("voltage_v")),
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
            });
        }
        return results;
    }

    public Task WriteSfpAsync(
        string deviceMac,
        string portName,
        double? rxPowerDbm,
        double? txPowerDbm,
        double? txBiasMa,
        double? temperatureC,
        double? voltageV,
        int? sfpLinkSpeedMbps,
        DateTime timestamp)
    {
        if (!IsConfigured) return Task.CompletedTask;
        var point = PointData.Measurement("sfp")
            .Tag("device_mac", NormalizeMac(deviceMac))
            .Tag("port_name", portName)
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);

        if (rxPowerDbm.HasValue) point = point.Field("rx_power_dbm", rxPowerDbm.Value);
        if (txPowerDbm.HasValue) point = point.Field("tx_power_dbm", txPowerDbm.Value);
        if (txBiasMa.HasValue) point = point.Field("tx_bias_ma", txBiasMa.Value);
        if (temperatureC.HasValue) point = point.Field("temperature_c", temperatureC.Value);
        if (voltageV.HasValue) point = point.Field("voltage_v", voltageV.Value);
        if (sfpLinkSpeedMbps.HasValue) point = point.Field("sfp_link_speed_mbps", sfpLinkSpeedMbps.Value);

        Enqueue(point, longterm: true);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Write supplemental PON-layer stats onto the sfp measurement, merging with the
    /// DDM point CollectSfpForDevice writes for the same module and timestamp (same
    /// series + timestamp = field union in InfluxDB). pon_link_status / fec_errors /
    /// bip_errors reuse the ont measurement's field names and encodings so display
    /// and alert logic can treat SFP-slot and standalone ONTs uniformly.
    /// </summary>
    /// <summary>
    /// The PON field set, read identically off the sfp and ont measurements. Paired with
    /// WritePonFields, which puts them there.
    /// </summary>
    private static readonly string[] PonFieldNames =
    {
        "pon_link_status", "pon_link_status_prev", "onu_id", "ds_fec_enabled", "us_fec_enabled",
        "onu_response_time", "sfp_uptime_s", "ploam_elapsed_ms", "bip_errors", "fec_errors", "fec_corrected_words",
        "hec_corrected", "hec_uncorrected", "bwmap_corrected", "bwmap_uncorrected",
        "gem_tx_frames", "gem_tx_idle_frames", "gem_rx_frames", "gem_rx_idle_frames", "ds_superframe", "gem_rx_dropped",
        "alloc_total", "gem_tx_bytes", "us_bursts", "us_dbru", "o5_seconds", "not_o5_seconds", "o5_exits",
        "los_events", "los_seconds", "lof_events", "lof_seconds", "olt_deactivations", "boot_count", "last_reset_reason",
        "ont_bias_ma", "bias_warn_high_ma", "transceiver_alarm_count", "transceiver_alarms", "fec_corrected_bits", "omci_rx_frames", "mib_data_sync", "omci_up", "omci_services", "ploam_request_key", "ploam_key_switch", "ploam_ranging_time", "td_pir_bytes_s", "td_cir_bytes_s", "host_link_up", "eqd_bits", "pon_id_age_s", "cpu_busy_s", "cpu_total_s",
        "ont_tx_power_dbm", "ont_temperature_c",
        "ds_superframe_sampled", "gem_rx_bytes", "olt_launch_power_dbm", "odn_class", "reach_extender", "path_loss_db",
        "alloc_lost", "lan_link_status", "lan_mode",
        "lan_rx_fcs_err", "lan_tx_drop_events", "lan_buffer_overflow",
        "olt_vendor_id", "registration_status", "key_exchange_status", "firmware_version",
        "olt_equipment_id", "olt_version", "aes_active", "gem_ports_encrypted", "gem_ports",
    };

    private static readonly string PonFieldFilter =
        string.Join(" or ", PonFieldNames.Select(f => $@"r._field == {FluxLiteral.Quote(f)}"));

    /// <summary>
    /// The PON fields the PON load map reads: the idle frames against the superframe counter, the
    /// FEC state that sets the payload, the uptime that marks a reboot, and the ONT's own bytes.
    /// A month of points at this width instead of the whole PON set.
    /// </summary>
    private static readonly string PonLoadFieldFilter = string.Join(" or ", new[]
    {
        "gem_rx_idle_frames", "ds_superframe", "ds_superframe_sampled", "ds_fec_enabled", "sfp_uptime_s", "gem_rx_bytes",
    }.Select(f => $@"r._field == {FluxLiteral.Quote(f)}"));

    /// <summary>Null when the row carries no PON field at all, which is every DDM-only module.</summary>
    private static PonSeriesPoint? ReadPonPoint(InfluxDB.Client.Core.Flux.Domain.FluxRecord record, DateTime time)
    {
        if (PonFieldNames.All(f => record.GetValueByKey(f) is null)) return null;
        return new PonSeriesPoint
        {
            Time = time,
            PonLinkStatus = record.GetValueByKey("pon_link_status") as string,
            PonLinkStatusPrev = record.GetValueByKey("pon_link_status_prev") as string,
            OnuId = AsLongOrNull(record.GetValueByKey("onu_id")),
            DsFecEnabled = AsLongOrNull(record.GetValueByKey("ds_fec_enabled")),
            UsFecEnabled = AsLongOrNull(record.GetValueByKey("us_fec_enabled")),
            OnuResponseTime = AsLongOrNull(record.GetValueByKey("onu_response_time")),
            SfpUptimeS = AsLongOrNull(record.GetValueByKey("sfp_uptime_s")),
            PloamElapsedMs = AsLongOrNull(record.GetValueByKey("ploam_elapsed_ms")),
            BipErrors = AsLongOrNull(record.GetValueByKey("bip_errors")),
            FecErrors = AsLongOrNull(record.GetValueByKey("fec_errors")),
            FecCorrectedWords = AsLongOrNull(record.GetValueByKey("fec_corrected_words")),
            HecCorrected = AsLongOrNull(record.GetValueByKey("hec_corrected")),
            HecUncorrected = AsLongOrNull(record.GetValueByKey("hec_uncorrected")),
            BwmapCorrected = AsLongOrNull(record.GetValueByKey("bwmap_corrected")),
            BwmapUncorrected = AsLongOrNull(record.GetValueByKey("bwmap_uncorrected")),
            GemTxFrames = AsLongOrNull(record.GetValueByKey("gem_tx_frames")),
            GemTxIdleFrames = AsLongOrNull(record.GetValueByKey("gem_tx_idle_frames")),
            GemRxFrames = AsLongOrNull(record.GetValueByKey("gem_rx_frames")),
            GemRxIdleFrames = AsLongOrNull(record.GetValueByKey("gem_rx_idle_frames")),
            DsSuperframe = AsLongOrNull(record.GetValueByKey("ds_superframe")),
            DsSuperframeSampled = AsLongOrNull(record.GetValueByKey("ds_superframe_sampled")),
            GemRxBytes = AsLongOrNull(record.GetValueByKey("gem_rx_bytes")),
            OltLaunchPowerDbm = AsDoubleOrNull(record.GetValueByKey("olt_launch_power_dbm")),
            OdnClass = AsLongOrNull(record.GetValueByKey("odn_class")),
            ReachExtender = AsLongOrNull(record.GetValueByKey("reach_extender")),
            PathLossDb = AsDoubleOrNull(record.GetValueByKey("path_loss_db")),
            AllocTotal = AsLongOrNull(record.GetValueByKey("alloc_total")),
            BiasMa = AsDoubleOrNull(record.GetValueByKey("ont_bias_ma")),
            BiasWarnHighMa = AsDoubleOrNull(record.GetValueByKey("bias_warn_high_ma")),
            TransceiverAlarmCount = AsLongOrNull(record.GetValueByKey("transceiver_alarm_count")),
            TransceiverAlarms = record.GetValueByKey("transceiver_alarms") as string,
            FecCorrectedBits = AsLongOrNull(record.GetValueByKey("fec_corrected_bits")),
            OmciRxFrames = AsLongOrNull(record.GetValueByKey("omci_rx_frames")),
            MibDataSync = AsLongOrNull(record.GetValueByKey("mib_data_sync")),
            OmciUp = AsLongOrNull(record.GetValueByKey("omci_up")),
            OmciServices = AsLongOrNull(record.GetValueByKey("omci_services")),
            PloamRequestKey = AsLongOrNull(record.GetValueByKey("ploam_request_key")),
            PloamKeySwitch = AsLongOrNull(record.GetValueByKey("ploam_key_switch")),
            PloamRangingTime = AsLongOrNull(record.GetValueByKey("ploam_ranging_time")),
            TrafficPirBytesPerSecond = AsLongOrNull(record.GetValueByKey("td_pir_bytes_s")),
            TrafficCirBytesPerSecond = AsLongOrNull(record.GetValueByKey("td_cir_bytes_s")),
            HostLinkUp = AsLongOrNull(record.GetValueByKey("host_link_up")),
            EqdBits = AsLongOrNull(record.GetValueByKey("eqd_bits")),
            PonIdAgeSeconds = AsDoubleOrNull(record.GetValueByKey("pon_id_age_s")),
            CpuBusySeconds = AsDoubleOrNull(record.GetValueByKey("cpu_busy_s")),
            CpuTotalSeconds = AsDoubleOrNull(record.GetValueByKey("cpu_total_s")),
            OntTxPowerDbm = AsDoubleOrNull(record.GetValueByKey("ont_tx_power_dbm")),
            OntTemperatureC = AsDoubleOrNull(record.GetValueByKey("ont_temperature_c")),
            GemTxBytes = AsLongOrNull(record.GetValueByKey("gem_tx_bytes")),
            UsBursts = AsLongOrNull(record.GetValueByKey("us_bursts")),
            UsDbru = AsLongOrNull(record.GetValueByKey("us_dbru")),
            O5Seconds = AsDoubleOrNull(record.GetValueByKey("o5_seconds")),
            NotO5Seconds = AsDoubleOrNull(record.GetValueByKey("not_o5_seconds")),
            O5Exits = AsLongOrNull(record.GetValueByKey("o5_exits")),
            LosEvents = AsLongOrNull(record.GetValueByKey("los_events")),
            LosSeconds = AsDoubleOrNull(record.GetValueByKey("los_seconds")),
            LofEvents = AsLongOrNull(record.GetValueByKey("lof_events")),
            LofSeconds = AsDoubleOrNull(record.GetValueByKey("lof_seconds")),
            OltDeactivations = AsLongOrNull(record.GetValueByKey("olt_deactivations")),
            BootCount = AsLongOrNull(record.GetValueByKey("boot_count")),
            LastResetReason = record.GetValueByKey("last_reset_reason") as string,
            GemRxDropped = AsLongOrNull(record.GetValueByKey("gem_rx_dropped")),
            AllocLost = AsLongOrNull(record.GetValueByKey("alloc_lost")),
            LanLinkStatus = AsLongOrNull(record.GetValueByKey("lan_link_status")),
            LanMode = AsLongOrNull(record.GetValueByKey("lan_mode")),
            LanRxFcsErrors = AsLongOrNull(record.GetValueByKey("lan_rx_fcs_err")),
            LanTxDropEvents = AsLongOrNull(record.GetValueByKey("lan_tx_drop_events")),
            LanBufferOverflow = AsLongOrNull(record.GetValueByKey("lan_buffer_overflow")),
            OltVendorId = record.GetValueByKey("olt_vendor_id") as string,
            RegistrationStatus = record.GetValueByKey("registration_status") as string,
            KeyExchangeStatus = record.GetValueByKey("key_exchange_status") as string,
            FirmwareVersion = record.GetValueByKey("firmware_version") as string,
            OltModel = record.GetValueByKey("olt_equipment_id") as string,
            OltVersion = record.GetValueByKey("olt_version") as string,
            AesActive = record.GetValueByKey("aes_active") as bool?,
            GemPortsEncrypted = AsLongOrNull(record.GetValueByKey("gem_ports_encrypted")),
            GemPorts = AsLongOrNull(record.GetValueByKey("gem_ports")),
        };
    }

    /// <summary>
    /// The PON field set, written identically onto the sfp and ont measurements so one query
    /// shape and one series builder serve an attached ONT and a standalone one alike.
    /// On the ont measurement pon_link_status, fec_errors and bip_errors are also set from
    /// WriteOntAsync's own parameters; both come from the same source values, so the repeat
    /// is a no-op rather than a conflict.
    /// </summary>
    private static PointData WritePonFields(PointData point, PonSupplementalStats stats)
    {
        if (!string.IsNullOrEmpty(stats.PonLinkStatus)) point = point.Field("pon_link_status", stats.PonLinkStatus);
        if (!string.IsNullOrEmpty(stats.PonLinkStatusPrev)) point = point.Field("pon_link_status_prev", stats.PonLinkStatusPrev);
        if (stats.PloamElapsedMs.HasValue) point = point.Field("ploam_elapsed_ms", stats.PloamElapsedMs.Value);
        if (stats.GtcDsState.HasValue) point = point.Field("gtc_ds_state", stats.GtcDsState.Value);
        if (stats.OnuId.HasValue) point = point.Field("onu_id", stats.OnuId.Value);
        if (stats.DsFecEnabled.HasValue) point = point.Field("ds_fec_enabled", stats.DsFecEnabled.Value);
        if (stats.UsFecEnabled.HasValue) point = point.Field("us_fec_enabled", stats.UsFecEnabled.Value);
        if (stats.OnuResponseTime.HasValue) point = point.Field("onu_response_time", stats.OnuResponseTime.Value);
        if (stats.GemPorts.HasValue) point = point.Field("gem_ports", stats.GemPorts.Value);
        if (stats.AesActive.HasValue) point = point.Field("aes_active", stats.AesActive.Value);
        if (stats.GemPortsEncrypted.HasValue) point = point.Field("gem_ports_encrypted", stats.GemPortsEncrypted.Value);
        if (stats.GponmgrEnc.HasValue) point = point.Field("gponmgr_enc", stats.GponmgrEnc.Value);
        if (stats.BipErrors.HasValue) point = point.Field("bip_errors", stats.BipErrors.Value);
        if (stats.FecErrors.HasValue) point = point.Field("fec_errors", stats.FecErrors.Value);
        if (stats.FecCorrectedWords.HasValue) point = point.Field("fec_corrected_words", stats.FecCorrectedWords.Value);
        if (stats.HecCorrected.HasValue) point = point.Field("hec_corrected", stats.HecCorrected.Value);
        if (stats.HecUncorrected.HasValue) point = point.Field("hec_uncorrected", stats.HecUncorrected.Value);
        if (stats.BwmapCorrected.HasValue) point = point.Field("bwmap_corrected", stats.BwmapCorrected.Value);
        if (stats.BwmapUncorrected.HasValue) point = point.Field("bwmap_uncorrected", stats.BwmapUncorrected.Value);
        if (stats.GemTxFrames.HasValue) point = point.Field("gem_tx_frames", stats.GemTxFrames.Value);
        if (stats.GemTxIdleFrames.HasValue) point = point.Field("gem_tx_idle_frames", stats.GemTxIdleFrames.Value);
        if (stats.GemRxFrames.HasValue) point = point.Field("gem_rx_frames", stats.GemRxFrames.Value);
        if (stats.GemRxIdleFrames.HasValue) point = point.Field("gem_rx_idle_frames", stats.GemRxIdleFrames.Value);
        if (stats.DsSuperframe.HasValue) point = point.Field("ds_superframe", stats.DsSuperframe.Value);
        if (stats.DsSuperframeSampled.HasValue) point = point.Field("ds_superframe_sampled", stats.DsSuperframeSampled.Value);
        if (stats.GemRxBytes.HasValue) point = point.Field("gem_rx_bytes", stats.GemRxBytes.Value);
        if (stats.OltLaunchPowerDbm.HasValue) point = point.Field("olt_launch_power_dbm", stats.OltLaunchPowerDbm.Value);
        if (stats.OdnClass.HasValue) point = point.Field("odn_class", stats.OdnClass.Value);
        if (stats.ReachExtender.HasValue) point = point.Field("reach_extender", stats.ReachExtender.Value);
        // Launch power less the ONT's own RX reading from the same poll. Stored rather than derived
        // at query time: the chart aggregates with fn: last, and the sfp series' rx_power_dbm can be
        // the host device's DDM read of the module instead of the ONT's own.
        if (PonSupplementalStats.PathLossDb(stats.OltLaunchPowerDbm, stats.RxPowerDbm) is double pathLoss)
            point = point.Field("path_loss_db", pathLoss);
        if (stats.BiasMa.HasValue) point = point.Field("ont_bias_ma", stats.BiasMa.Value);
        if (stats.BiasWarnHighMa.HasValue) point = point.Field("bias_warn_high_ma", stats.BiasWarnHighMa.Value);
        if (stats.TransceiverAlarmCount.HasValue) point = point.Field("transceiver_alarm_count", stats.TransceiverAlarmCount.Value);
        if (!string.IsNullOrEmpty(stats.TransceiverAlarms)) point = point.Field("transceiver_alarms", stats.TransceiverAlarms);
        if (stats.FecCorrectedBits.HasValue) point = point.Field("fec_corrected_bits", stats.FecCorrectedBits.Value);
        if (stats.OmciRxFrames.HasValue) point = point.Field("omci_rx_frames", stats.OmciRxFrames.Value);
        if (stats.MibDataSync.HasValue) point = point.Field("mib_data_sync", stats.MibDataSync.Value);
        if (stats.OmciUp.HasValue) point = point.Field("omci_up", stats.OmciUp.Value);
        if (stats.OmciServices.HasValue) point = point.Field("omci_services", stats.OmciServices.Value);
        if (stats.PloamRequestKey.HasValue) point = point.Field("ploam_request_key", stats.PloamRequestKey.Value);
        if (stats.PloamKeySwitch.HasValue) point = point.Field("ploam_key_switch", stats.PloamKeySwitch.Value);
        if (stats.PloamRangingTime.HasValue) point = point.Field("ploam_ranging_time", stats.PloamRangingTime.Value);
        if (stats.TrafficPirBytesPerSecond.HasValue) point = point.Field("td_pir_bytes_s", stats.TrafficPirBytesPerSecond.Value);
        if (stats.TrafficCirBytesPerSecond.HasValue) point = point.Field("td_cir_bytes_s", stats.TrafficCirBytesPerSecond.Value);
        if (stats.HostLinkUp.HasValue) point = point.Field("host_link_up", stats.HostLinkUp.Value);
        if (stats.EqdBits.HasValue) point = point.Field("eqd_bits", stats.EqdBits.Value);
        if (stats.PonIdAgeSeconds.HasValue) point = point.Field("pon_id_age_s", stats.PonIdAgeSeconds.Value);
        if (stats.CpuBusySeconds.HasValue) point = point.Field("cpu_busy_s", stats.CpuBusySeconds.Value);
        if (stats.CpuTotalSeconds.HasValue) point = point.Field("cpu_total_s", stats.CpuTotalSeconds.Value);
        // The ONT's own TX power and temperature beside its bias current, so the three a laser's
        // ageing is read from come from one poll. Only where the source reports a bias current.
        if (stats.BiasMa.HasValue && stats.TxPowerDbm.HasValue) point = point.Field("ont_tx_power_dbm", stats.TxPowerDbm.Value);
        // The ONT's own sensor, kept apart from the host device's DDM temperature_c on the sfp series:
        // the two can sit well over 10 C apart on one stick.
        if (stats.TemperatureC.HasValue) point = point.Field("ont_temperature_c", stats.TemperatureC.Value);
        if (stats.GemTxBytes.HasValue) point = point.Field("gem_tx_bytes", stats.GemTxBytes.Value);
        if (stats.UsBursts.HasValue) point = point.Field("us_bursts", stats.UsBursts.Value);
        if (stats.UsDbru.HasValue) point = point.Field("us_dbru", stats.UsDbru.Value);
        if (stats.O5Seconds.HasValue) point = point.Field("o5_seconds", stats.O5Seconds.Value);
        if (stats.NotO5Seconds.HasValue) point = point.Field("not_o5_seconds", stats.NotO5Seconds.Value);
        if (stats.O5Exits.HasValue) point = point.Field("o5_exits", stats.O5Exits.Value);
        if (stats.LosEvents.HasValue) point = point.Field("los_events", stats.LosEvents.Value);
        if (stats.LosSeconds.HasValue) point = point.Field("los_seconds", stats.LosSeconds.Value);
        if (stats.LofEvents.HasValue) point = point.Field("lof_events", stats.LofEvents.Value);
        if (stats.LofSeconds.HasValue) point = point.Field("lof_seconds", stats.LofSeconds.Value);
        if (stats.OltDeactivations.HasValue) point = point.Field("olt_deactivations", stats.OltDeactivations.Value);
        if (stats.BootCount.HasValue) point = point.Field("boot_count", stats.BootCount.Value);
        if (!string.IsNullOrEmpty(stats.LastResetReason)) point = point.Field("last_reset_reason", stats.LastResetReason);
        if (stats.GemRxDropped.HasValue) point = point.Field("gem_rx_dropped", stats.GemRxDropped.Value);
        if (stats.AllocTotal.HasValue) point = point.Field("alloc_total", stats.AllocTotal.Value);
        if (stats.AllocLost.HasValue) point = point.Field("alloc_lost", stats.AllocLost.Value);
        if (stats.GpePonIngressDiscard.HasValue) point = point.Field("gpe_pon_ingress_discard", stats.GpePonIngressDiscard.Value);
        if (stats.GpePonEgressDiscard.HasValue) point = point.Field("gpe_pon_egress_discard", stats.GpePonEgressDiscard.Value);
        if (stats.GpePonLearningDiscard.HasValue) point = point.Field("gpe_pon_learning_discard", stats.GpePonLearningDiscard.Value);
        if (stats.GpeLanIngressDiscard.HasValue) point = point.Field("gpe_lan_ingress_discard", stats.GpeLanIngressDiscard.Value);
        if (stats.GpeLanEgressDiscard.HasValue) point = point.Field("gpe_lan_egress_discard", stats.GpeLanEgressDiscard.Value);
        if (stats.GpeLanLearningDiscard.HasValue) point = point.Field("gpe_lan_learning_discard", stats.GpeLanLearningDiscard.Value);
        if (stats.LanLinkStatus.HasValue) point = point.Field("lan_link_status", stats.LanLinkStatus.Value);
        if (stats.LanMode.HasValue) point = point.Field("lan_mode", stats.LanMode.Value);
        if (stats.LanTxFrames.HasValue) point = point.Field("lan_tx_frames", stats.LanTxFrames.Value);
        if (stats.LanRxFrames.HasValue) point = point.Field("lan_rx_frames", stats.LanRxFrames.Value);
        if (stats.LanTxDropEvents.HasValue) point = point.Field("lan_tx_drop_events", stats.LanTxDropEvents.Value);
        if (stats.LanRxFcsErrors.HasValue) point = point.Field("lan_rx_fcs_err", stats.LanRxFcsErrors.Value);
        if (stats.LanBufferOverflow.HasValue) point = point.Field("lan_buffer_overflow", stats.LanBufferOverflow.Value);
        if (stats.SfpUptimeS.HasValue) point = point.Field("sfp_uptime_s", stats.SfpUptimeS.Value);
        // A field, not the ont measurement's olt_vendor tag: the sfp series key must not change.
        if (!string.IsNullOrEmpty(stats.OltVendorId)) point = point.Field("olt_vendor_id", stats.OltVendorId);
        if (!string.IsNullOrEmpty(stats.RegistrationStatus)) point = point.Field("registration_status", stats.RegistrationStatus);
        if (!string.IsNullOrEmpty(stats.KeyExchangeStatus)) point = point.Field("key_exchange_status", stats.KeyExchangeStatus);
        if (!string.IsNullOrEmpty(stats.FirmwareVersion)) point = point.Field("firmware_version", stats.FirmwareVersion);
        // Not "olt_model": the ont measurement already has a tag by that name, and a field may not share it.
        if (!string.IsNullOrEmpty(stats.OltModel)) point = point.Field("olt_equipment_id", stats.OltModel);
        if (!string.IsNullOrEmpty(stats.OltVersion)) point = point.Field("olt_version", stats.OltVersion);
        return point;
    }

    public Task WriteSfpPonAsync(
        string deviceMac,
        string portName,
        PonSupplementalStats stats,
        DateTime timestamp)
    {
        if (!IsConfigured) return Task.CompletedTask;
        var point = PointData.Measurement("sfp")
            .Tag("device_mac", NormalizeMac(deviceMac))
            .Tag("port_name", portName)
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);


        point = WritePonFields(point, stats);

        Enqueue(point, longterm: true);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Write cellular modem signal metrics for time-series charting.
    /// Tags identify the modem; fields capture all available signal/band/carrier
    /// data plus the serving cell identity.
    /// Written to the longterm bucket since cellular trends are useful over weeks/months.
    /// </summary>
    public Task WriteCellularAsync(
        string modemId,
        string modemName,
        string provider,
        string? networkMode,
        string? carrier,
        string? bandName,
        int? channel,
        int? bandwidthMhz,
        double? rsrp,
        double? rsrq,
        double? snr,
        double? rssi,
        int? signalQuality,
        int? signalBars,
        bool? isRoaming,
        DateTime timestamp,
        int? timingAdvanceUs = null,
        int? cellId = null,
        int? tac = null,
        int? neighborCount = null,
        bool? nsaAvailable = null,
        string? softwareVersion = null,
        string? hostVersion = null,
        string? moduleVendor = null,
        string? moduleModel = null)
    {
        if (!IsConfigured) return Task.CompletedTask;
        var point = PointData.Measurement("cellular")
            .Tag("modem_id", modemId)
            .Tag("modem_name", modemName)
            .Tag("provider", provider)
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);

        if (!string.IsNullOrEmpty(networkMode)) point = point.Tag("network_mode", networkMode);
        if (!string.IsNullOrEmpty(carrier)) point = point.Field("carrier", carrier);
        if (!string.IsNullOrEmpty(bandName)) point = point.Field("band", bandName);

        if (rsrp.HasValue) point = point.Field("rsrp", rsrp.Value);
        if (rsrq.HasValue) point = point.Field("rsrq", rsrq.Value);
        if (snr.HasValue) point = point.Field("snr", snr.Value);
        if (rssi.HasValue) point = point.Field("rssi", rssi.Value);
        if (signalQuality.HasValue) point = point.Field("signal_quality", signalQuality.Value);
        if (signalBars.HasValue) point = point.Field("signal_bars", signalBars.Value);
        if (channel.HasValue) point = point.Field("channel", channel.Value);
        if (bandwidthMhz.HasValue) point = point.Field("bandwidth_mhz", bandwidthMhz.Value);
        if (isRoaming.HasValue) point = point.Field("roaming", isRoaming.Value);

        // Cell identity as fields, never tags: a handover would otherwise open a new series.
        if (timingAdvanceUs.HasValue) point = point.Field("timing_advance", timingAdvanceUs.Value);
        if (cellId.HasValue) point = point.Field("cell_id", cellId.Value);
        if (tac.HasValue) point = point.Field("tac", tac.Value);
        if (neighborCount.HasValue) point = point.Field("neighbor_count", neighborCount.Value);

        // Whether the serving cell offers EN-DC. Charting it dates the moment the anchor
        // went bad, rather than leaving it to be noticed days later.
        if (nsaAvailable.HasValue) point = point.Field("nsa_available", nsaAvailable.Value);

        // Versions as fields, never tags: correlating performance against firmware is the
        // whole point, and a tag would fork every modem's series the day it upgrades.
        if (!string.IsNullOrEmpty(softwareVersion)) point = point.Field("software_version", softwareVersion);
        if (!string.IsNullOrEmpty(hostVersion)) point = point.Field("host_version", hostVersion);
        if (!string.IsNullOrEmpty(moduleVendor)) point = point.Field("module_vendor", moduleVendor);
        if (!string.IsNullOrEmpty(moduleModel)) point = point.Field("module_model", moduleModel);

        Enqueue(point, longterm: true);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Write cable modem aggregate metrics for time-series charting.
    /// Per-channel detail is NOT written; only averages and error deltas.
    /// </summary>
    public Task WriteCableModemAsync(
        string cmId,
        string cmName,
        double? dsPowerAvgDbmv,
        double? dsSnrAvgDb,
        double? usPowerAvgDbmv,
        int lockedDsChannels,
        int lockedUsChannels,
        long correctablesDelta,
        long uncorrectablesDelta,
        long correctablesTotal,
        long uncorrectablesTotal,
        int channelsWithUncorrectables,
        DateTime timestamp,
        long? ofdmCorrectablesDelta = null,
        long? ofdmUncorrectablesDelta = null)
    {
        if (!IsConfigured) return Task.CompletedTask;
        var point = PointData.Measurement("cable_modem")
            .Tag("cm_id", cmId)
            .Tag("cm_name", cmName)
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);

        if (dsPowerAvgDbmv.HasValue) point = point.Field("ds_power_avg_dbmv", dsPowerAvgDbmv.Value);
        if (dsSnrAvgDb.HasValue) point = point.Field("ds_snr_avg_db", dsSnrAvgDb.Value);
        if (usPowerAvgDbmv.HasValue) point = point.Field("us_power_avg_dbmv", usPowerAvgDbmv.Value);
        point = point.Field("locked_ds_channels", lockedDsChannels);
        point = point.Field("locked_us_channels", lockedUsChannels);
        point = point.Field("correctables_delta", correctablesDelta);
        point = point.Field("uncorrectables_delta", uncorrectablesDelta);
        point = point.Field("correctables_total", correctablesTotal);
        point = point.Field("uncorrectables_total", uncorrectablesTotal);
        point = point.Field("channels_with_uncorrectables", channelsWithUncorrectables);
        // The OFDM part of the two deltas above; the SC-QAM part is the total minus it.
        if (ofdmCorrectablesDelta.HasValue) point = point.Field("ofdm_correctables_delta", ofdmCorrectablesDelta.Value);
        if (ofdmUncorrectablesDelta.HasValue) point = point.Field("ofdm_uncorrectables_delta", ofdmUncorrectablesDelta.Value);

        Enqueue(point, longterm: true);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Write external ONT DDM metrics for time-series charting.
    /// Same physical measurements as SFP DDM but sourced from the ISP's device.
    /// </summary>
    public Task WriteOntAsync(
        string ontId,
        string ontName,
        double? rxPowerDbm,
        double? txPowerDbm,
        double? temperatureC,
        double? voltageV,
        double? biasMa,
        long? fecErrors,
        long? bipErrors,
        string? ponType,
        string? wavelength,
        string? ponLinkStatus,
        int? bwpSpeedMbps,
        int? sfpLinkSpeedMbps,
        DateTime timestamp,
        long? linkUptimeSeconds = null,
        string? oltVendor = null,
        string? oltModel = null,
        PonSupplementalStats? pon = null)
    {
        if (!IsConfigured) return Task.CompletedTask;
        var point = PointData.Measurement("ont")
            .Tag("ont_id", ontId)
            .Tag("ont_name", ontName)
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);

        if (!string.IsNullOrEmpty(ponType)) point = point.Tag("pon_type", ponType);
        if (!string.IsNullOrEmpty(wavelength)) point = point.Tag("wavelength", wavelength);
        if (!string.IsNullOrEmpty(oltVendor)) point = point.Tag("olt_vendor", oltVendor);
        if (!string.IsNullOrEmpty(oltModel)) point = point.Tag("olt_model", oltModel);

        if (rxPowerDbm.HasValue) point = point.Field("rx_power_dbm", rxPowerDbm.Value);
        if (txPowerDbm.HasValue) point = point.Field("tx_power_dbm", txPowerDbm.Value);
        if (temperatureC.HasValue) point = point.Field("temperature_c", temperatureC.Value);
        if (voltageV.HasValue) point = point.Field("voltage_v", voltageV.Value);
        if (biasMa.HasValue) point = point.Field("bias_ma", biasMa.Value);
        if (fecErrors.HasValue) point = point.Field("fec_errors", fecErrors.Value);
        if (bipErrors.HasValue) point = point.Field("bip_errors", bipErrors.Value);
        if (!string.IsNullOrEmpty(ponLinkStatus)) point = point.Field("pon_link_status", ponLinkStatus);
        if (bwpSpeedMbps.HasValue) point = point.Field("bwp_speed_mbps", bwpSpeedMbps.Value);
        if (sfpLinkSpeedMbps.HasValue) point = point.Field("sfp_link_speed_mbps", sfpLinkSpeedMbps.Value);
        if (linkUptimeSeconds.HasValue) point = point.Field("link_uptime_seconds", linkUptimeSeconds.Value);

        if (pon is not null) point = WritePonFields(point, pon);

        Enqueue(point, longterm: true);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Write Starlink terminal health metrics for time-series charting.
    /// Link latency/throughput are intentionally absent (the monitoring
    /// pipeline measures those); these are dish-only signals.
    /// </summary>
    public Task WriteStarlinkAsync(
        string starlinkId,
        string starlinkName,
        double? powerInW,
        double? powerInAvgW,
        double? powerInMaxW,
        double? pingDropRateAvg,
        double? pingDropRateMax,
        double? fractionObstructed,
        bool? currentlyObstructed,
        int? ethSpeedMbps,
        long? uptimeS,
        int? gpsSats,
        bool? gpsValid,
        double? tiltAngleDeg,
        double? alignmentOffsetDeg,
        double? attitudeUncertaintyDeg,
        int outageCountDelta,
        double outageSecondsDelta,
        int alertCount,
        string? alerts,
        bool? snrPersistentlyLow,
        string? softwareUpdateState,
        string? disablementCode,
        string? dlRestrictedReason,
        string? ulRestrictedReason,
        string? hardwareSelfTest,
        string? classOfService,
        string? mobilityClass,
        DateTime timestamp)
    {
        if (!IsConfigured) return Task.CompletedTask;
        var point = PointData.Measurement("starlink")
            .Tag("starlink_id", starlinkId)
            .Tag("starlink_name", starlinkName)
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);

        if (powerInW.HasValue) point = point.Field("power_in_w", powerInW.Value);
        if (powerInAvgW.HasValue) point = point.Field("power_in_avg_w", powerInAvgW.Value);
        if (powerInMaxW.HasValue) point = point.Field("power_in_max_w", powerInMaxW.Value);
        if (pingDropRateAvg.HasValue) point = point.Field("ping_drop_rate_avg", pingDropRateAvg.Value);
        if (pingDropRateMax.HasValue) point = point.Field("ping_drop_rate_max", pingDropRateMax.Value);
        if (fractionObstructed.HasValue) point = point.Field("fraction_obstructed", fractionObstructed.Value);
        if (currentlyObstructed.HasValue) point = point.Field("currently_obstructed", currentlyObstructed.Value);
        if (ethSpeedMbps.HasValue) point = point.Field("eth_speed_mbps", ethSpeedMbps.Value);
        if (uptimeS.HasValue) point = point.Field("uptime_s", uptimeS.Value);
        if (gpsSats.HasValue) point = point.Field("gps_sats", gpsSats.Value);
        if (gpsValid.HasValue) point = point.Field("gps_valid", gpsValid.Value);
        if (tiltAngleDeg.HasValue) point = point.Field("tilt_angle_deg", tiltAngleDeg.Value);
        if (alignmentOffsetDeg.HasValue) point = point.Field("alignment_offset_deg", alignmentOffsetDeg.Value);
        if (attitudeUncertaintyDeg.HasValue) point = point.Field("attitude_uncertainty_deg", attitudeUncertaintyDeg.Value);
        point = point.Field("outage_count_delta", outageCountDelta);
        point = point.Field("outage_seconds_delta", outageSecondsDelta);
        point = point.Field("alert_count", alertCount);
        if (!string.IsNullOrEmpty(alerts)) point = point.Field("alerts", alerts);
        if (snrPersistentlyLow.HasValue) point = point.Field("snr_persistently_low", snrPersistentlyLow.Value);
        if (!string.IsNullOrEmpty(softwareUpdateState)) point = point.Field("software_update_state", softwareUpdateState);
        if (!string.IsNullOrEmpty(disablementCode)) point = point.Field("disablement_code", disablementCode);
        if (!string.IsNullOrEmpty(dlRestrictedReason)) point = point.Field("dl_restricted_reason", dlRestrictedReason);
        if (!string.IsNullOrEmpty(ulRestrictedReason)) point = point.Field("ul_restricted_reason", ulRestrictedReason);
        if (!string.IsNullOrEmpty(hardwareSelfTest)) point = point.Field("hardware_self_test", hardwareSelfTest);
        if (!string.IsNullOrEmpty(classOfService)) point = point.Field("class_of_service", classOfService);
        if (!string.IsNullOrEmpty(mobilityClass)) point = point.Field("mobility_class", mobilityClass);

        Enqueue(point, longterm: true);
        return Task.CompletedTask;
    }

    public Task WriteEventAsync(
        string deviceMac,
        string eventType,
        string severity,
        string? detail,
        string? ifName,
        string? oldValue,
        string? newValue,
        DateTime timestamp)
    {
        if (!IsConfigured) return Task.CompletedTask;
        var point = PointData.Measurement("events")
            .Tag("device_mac", NormalizeMac(deviceMac))
            .Tag("event_type", eventType)
            .Tag("severity", severity)
            .Timestamp(timestamp.ToUniversalTime(), WritePrecision.Ns);

        // Events always have at least one field so InfluxDB accepts them.
        point = point.Field("detail", detail ?? string.Empty);
        if (!string.IsNullOrEmpty(ifName)) point = point.Field("if_name", ifName);
        if (!string.IsNullOrEmpty(oldValue)) point = point.Field("old_value", oldValue);
        if (!string.IsNullOrEmpty(newValue)) point = point.Field("new_value", newValue);

        Enqueue(point, longterm: true);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Records that a device health check ran its remedy. Long-term, like reboots: the mark on the
    /// chart is the whole point and a 30d view has to reach it.
    /// </summary>
    /// <param name="deviceMac">Device MAC.</param>
    /// <param name="deviceType">Device type, matching the <c>device_health</c> tag values.</param>
    /// <param name="checkName">Display name of the check.</param>
    /// <param name="fieldName">The check's field name, so the mark lands on its own chart.</param>
    /// <param name="remedy">Remedy that ran (RestartService, KillProcess, RebootDevice, CycleUpstreamPort).</param>
    /// <param name="severity">warning when it ran, critical when it failed to run.</param>
    /// <param name="detail">One sentence for the tooltip.</param>
    /// <param name="value">The reading that tripped the check.</param>
    /// <param name="at">When the remedy ran.</param>
    public Task WriteHealthCheckEventAsync(
        string deviceMac,
        string deviceType,
        string checkName,
        string fieldName,
        string remedy,
        string severity,
        string detail,
        double value,
        DateTime at)
    {
        if (!IsConfigured) return Task.CompletedTask;

        var point = PointData.Measurement("events")
            .Tag("device_mac", NormalizeMac(deviceMac))
            .Tag("event_type", HealthCheckEventType)
            .Tag("severity", severity)
            .Tag("device_type", deviceType.ToLowerInvariant())
            .Timestamp(at.ToUniversalTime(), WritePrecision.Ns)
            .Field("detail", detail)
            .Field("check_name", checkName)
            .Field("check_field", fieldName)
            .Field("remedy", remedy)
            .Field("value", value);

        Enqueue(point, longterm: true);
        return Task.CompletedTask;
    }

    /// <summary>A stored health check remedy record.</summary>
    public class HealthCheckEventPoint
    {
        public string DeviceMac { get; init; } = "";
        public string CheckName { get; init; } = "";
        public string CheckField { get; init; } = "";
        public string Remedy { get; init; } = "";
        public string Severity { get; init; } = "";
        public string? Detail { get; init; }
        public double? Value { get; init; }
        public DateTime At { get; init; }
    }

    /// <summary>Every health check remedy that ran in the window, across all devices.</summary>
    public async Task<IReadOnlyList<HealthCheckEventPoint>> QueryHealthCheckEventsAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket))
            return Array.Empty<HealthCheckEventPoint>();

        var flux = $@"
from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""events"")
  |> filter(fn: (r) => r.event_type == {FluxLiteral.Quote(HealthCheckEventType)})
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new List<HealthCheckEventPoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var deviceMac = record.GetValueByKey("device_mac") as string ?? "";
            if (deviceMac.Length == 0) continue;
            results.Add(new HealthCheckEventPoint
            {
                DeviceMac = deviceMac,
                CheckName = record.GetValueByKey("check_name") as string ?? "",
                CheckField = record.GetValueByKey("check_field") as string ?? "",
                Remedy = record.GetValueByKey("remedy") as string ?? "",
                Severity = record.GetValueByKey("severity") as string ?? "info",
                Detail = record.GetValueByKey("detail") as string,
                Value = AsDoubleOrNull(record.GetValueByKey("value")),
                At = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
            });
        }
        results.Sort((a, b) => a.At.CompareTo(b.At));
        return results;
    }

    /// <summary>Event type tag for health check remedy records on the <c>events</c> measurement.</summary>
    public const string HealthCheckEventType = "health_check";

    /// <summary>Event type tag for an access point radio entering TX thermal throttling.</summary>
    public const string RadioThermalThrottleEventType = "radio_thermal_throttle";

    /// <summary>
    /// Records that an access point radio started TX thermal throttling. Long-term, like reboots:
    /// the mark on Device Health has to reach a 30d view.
    /// </summary>
    /// <param name="deviceMac">Access point MAC.</param>
    /// <param name="deviceType">Device type, matching the <c>device_health</c> tag values.</param>
    /// <param name="radio">Interface name, e.g. "wifi1".</param>
    /// <param name="band">Band label ("5 GHz"), or null when unknown.</param>
    /// <param name="level">Throttle level at onset; 1 is the first.</param>
    /// <param name="tempC">Radio temperature at onset, when the radio reported one.</param>
    /// <param name="detail">One sentence for the tooltip.</param>
    /// <param name="at">When the throttling was seen.</param>
    public Task WriteRadioThrottleEventAsync(
        string deviceMac, string deviceType, string radio, string? band, int level, int? tempC,
        string detail, DateTime at)
    {
        if (!IsConfigured) return Task.CompletedTask;

        var point = PointData.Measurement("events")
            .Tag("device_mac", NormalizeMac(deviceMac))
            .Tag("event_type", RadioThermalThrottleEventType)
            .Tag("severity", "warning")
            .Tag("device_type", deviceType.ToLowerInvariant())
            .Timestamp(at.ToUniversalTime(), WritePrecision.Ns)
            .Field("detail", detail)
            .Field("radio", radio)
            .Field("level", level);
        if (!string.IsNullOrEmpty(band)) point = point.Field("band", band);
        if (tempC.HasValue) point = point.Field("temp_c", tempC.Value);

        Enqueue(point, longterm: true);
        return Task.CompletedTask;
    }

    /// <summary>A stored radio thermal throttle onset.</summary>
    public class RadioThrottleEventPoint
    {
        public string DeviceMac { get; init; } = "";
        public string Radio { get; init; } = "";
        public string? Band { get; init; }
        public int? Level { get; init; }
        public double? TempC { get; init; }
        public string? Detail { get; init; }
        public DateTime At { get; init; }
    }

    /// <summary>Every radio thermal throttle onset in the window, across all devices, oldest first.</summary>
    public async Task<IReadOnlyList<RadioThrottleEventPoint>> QueryRadioThrottleEventsAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket))
            return Array.Empty<RadioThrottleEventPoint>();

        var flux = $@"
from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""events"")
  |> filter(fn: (r) => r.event_type == {FluxLiteral.Quote(RadioThermalThrottleEventType)})
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new List<RadioThrottleEventPoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var deviceMac = record.GetValueByKey("device_mac") as string ?? "";
            if (deviceMac.Length == 0) continue;
            results.Add(new RadioThrottleEventPoint
            {
                DeviceMac = deviceMac,
                Radio = record.GetValueByKey("radio") as string ?? "",
                Band = record.GetValueByKey("band") as string,
                Level = AsIntOrNull(record.GetValueByKey("level")),
                TempC = AsDoubleOrNull(record.GetValueByKey("temp_c")),
                Detail = record.GetValueByKey("detail") as string,
                At = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
            });
        }
        results.Sort((a, b) => a.At.CompareTo(b.At));
        return results;
    }

    /// <summary>Event type tag for cable modem DOCSIS event log entries on the <c>events</c> measurement.</summary>
    public const string CableModemLogEventType = "cable_modem_log";

    /// <summary>
    /// Records one entry from a cable modem's own DOCSIS event log, at the time the modem logged it.
    /// Long-term, like reboots: the marks on Cable Modem Signal History have to reach a 30d view.
    /// Tagged with <c>cm_id</c> so the marks join the <c>cable_modem</c> series they annotate.
    /// </summary>
    /// <param name="cmId">Cable modem config id, matching the <c>cable_modem</c> cm_id tag.</param>
    /// <param name="cmName">Cable modem name, for tooltips.</param>
    /// <param name="level">Log level as the modem wrote it (Critical, Notice, ...).</param>
    /// <param name="kind">Recognised event kind (t3_timeout, ...), or null.</param>
    /// <param name="text">Event text without time and level.</param>
    /// <param name="raw">The full log line; the identity that tells entries apart.</param>
    /// <param name="at">When the modem logged it.</param>
    public Task WriteCableModemLogEventAsync(
        string cmId, string cmName, string level, string? kind, string text, string raw, DateTime at)
    {
        if (!IsConfigured) return Task.CompletedTask;

        var point = PointData.Measurement("events")
            .Tag("cm_id", cmId)
            .Tag("event_type", CableModemLogEventType)
            .Tag("severity", string.IsNullOrWhiteSpace(level) ? "info" : level.Trim().ToLowerInvariant())
            .Timestamp(at.ToUniversalTime(), WritePrecision.Ns)
            .Field("detail", text)
            .Field("raw", raw)
            .Field("cm_name", cmName);
        if (!string.IsNullOrEmpty(kind))
            point = point.Field("kind", kind);

        Enqueue(point, longterm: true);
        return Task.CompletedTask;
    }

    /// <summary>A stored cable modem DOCSIS event log entry.</summary>
    public class CableModemLogEventPoint
    {
        public string Level { get; init; } = "";
        public string? Kind { get; init; }
        public string Text { get; init; } = "";
        public string Raw { get; init; } = "";
        public DateTime At { get; init; }
    }

    /// <summary>One cable modem's DOCSIS event log entries in the window, oldest first.</summary>
    public async Task<IReadOnlyList<CableModemLogEventPoint>> QueryCableModemLogEventsAsync(
        string cmId, DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket))
            return Array.Empty<CableModemLogEventPoint>();

        var flux = $@"
from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""events"")
  |> filter(fn: (r) => r.event_type == {FluxLiteral.Quote(CableModemLogEventType)})
  |> filter(fn: (r) => r.cm_id == {FluxLiteral.Quote(cmId)})
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new List<CableModemLogEventPoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            results.Add(new CableModemLogEventPoint
            {
                Level = record.GetValueByKey("severity") as string ?? "",
                Kind = record.GetValueByKey("kind") as string,
                Text = record.GetValueByKey("detail") as string ?? "",
                Raw = record.GetValueByKey("raw") as string ?? "",
                At = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
            });
        }
        results.Sort((a, b) => a.At.CompareTo(b.At));
        return results;
    }

    /// <summary>
    /// Event type tag used for device reboot records on the <c>events</c> measurement.
    /// </summary>
    public const string DeviceRebootEventType = "device_reboot";

    /// <summary>
    /// Record why a device rebooted, timestamped at the instant the device came up so the
    /// record sits at the start of the current boot. Written to the long-term bucket because
    /// a reason has to outlive the device's uptime, which can run for months.
    /// </summary>
    /// <param name="deviceMac">Device MAC.</param>
    /// <param name="deviceType">Device type, matching the <c>device_health</c> tag values.</param>
    /// <param name="category">Machine-readable classification (see RebootCategory).</param>
    /// <param name="summary">Short user-facing reason.</param>
    /// <param name="detail">Evidence behind the call.</param>
    /// <param name="source">Which evidence source produced it.</param>
    /// <param name="bootedAt">When the current boot started.</param>
    /// <param name="firmwareVersion">
    /// Firmware the device reported on this boot. Persisted so the next reboot can be compared
    /// against it even if the server restarted in between, which is what lets an upgrade be
    /// recognised from the UniFi device data alone.
    /// </param>
    public virtual Task WriteDeviceRebootAsync(
        string deviceMac,
        string deviceType,
        string category,
        string summary,
        string? detail,
        string source,
        DateTime bootedAt,
        string? firmwareVersion = null,
        int classifierVersion = 0)
    {
        if (!IsConfigured) return Task.CompletedTask;

        var point = PointData.Measurement("events")
            .Tag("device_mac", NormalizeMac(deviceMac))
            .Tag("event_type", DeviceRebootEventType)
            .Tag("severity", "info")
            .Tag("device_type", deviceType.ToLowerInvariant())
            .Timestamp(bootedAt.ToUniversalTime(), WritePrecision.Ns)
            .Field("detail", detail ?? string.Empty)
            .Field("reason_category", category)
            .Field("reason_summary", summary)
            .Field("reason_source", source);

        if (!string.IsNullOrWhiteSpace(firmwareVersion))
            point = point.Field("firmware_version", firmwareVersion);
        if (classifierVersion > 0)
            point = point.Field("classifier_version", classifierVersion);

        Enqueue(point, longterm: true);
        return Task.CompletedTask;
    }

    /// <summary>
    /// A persisted device reboot record.
    /// </summary>
    public class DeviceRebootPoint
    {
        /// <summary>Device MAC (normalized).</summary>
        public string DeviceMac { get; init; } = "";
        /// <summary>Machine-readable classification.</summary>
        public string Category { get; init; } = "";
        /// <summary>Short user-facing reason.</summary>
        public string Summary { get; init; } = "";
        /// <summary>Evidence behind the call.</summary>
        public string? Detail { get; init; }
        /// <summary>Which evidence source produced it.</summary>
        public string Source { get; init; } = "";
        /// <summary>When the boot this record describes started.</summary>
        public DateTime BootedAt { get; init; }
        /// <summary>Firmware the device reported on that boot, when it was recorded.</summary>
        public string? FirmwareVersion { get; init; }
        /// <summary>Version of the rules that produced this reason; 0 for records written before versioning.</summary>
        public int ClassifierVersion { get; init; }
    }

    /// <summary>
    /// Latest reboot record per device, used to warm the in-memory cache after a restart and
    /// to decide which devices still need probing for their current boot.
    /// </summary>
    /// <param name="lookback">How far back to look. Devices up longer than this need a re-probe.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<DeviceRebootPoint>> QueryLatestDeviceRebootsAsync(
        TimeSpan lookback,
        CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket))
            return Array.Empty<DeviceRebootPoint>();

        var flux = $@"
from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: -{(int)Math.Max(1, lookback.TotalHours)}h)
  |> filter(fn: (r) => r._measurement == ""events"")
  |> filter(fn: (r) => r.event_type == {FluxLiteral.Quote(DeviceRebootEventType)})
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> group(columns: [""device_mac""])
  |> sort(columns: [""_time""])
  |> last(column: ""_time"")
";
        var results = new List<DeviceRebootPoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var deviceMac = record.GetValueByKey("device_mac") as string ?? "";
            if (deviceMac.Length == 0) continue;

            results.Add(new DeviceRebootPoint
            {
                DeviceMac = deviceMac,
                Category = record.GetValueByKey("reason_category") as string ?? "",
                Summary = record.GetValueByKey("reason_summary") as string ?? "",
                Detail = record.GetValueByKey("detail") as string,
                Source = record.GetValueByKey("reason_source") as string ?? "",
                FirmwareVersion = record.GetValueByKey("firmware_version") as string,
                ClassifierVersion = (int)(AsDoubleOrNull(record.GetValueByKey("classifier_version")) ?? 0),
                BootedAt = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
            });
        }
        // Order on assembly: the Flux result is NOT globally ordered. pivot emits a separate table
        // whenever a row's field set differs, and those tables arrive after the main one - so an
        // interval where a device reported some fields but not others comes back at the END.
        results.Sort((a, b) => a.BootedAt.CompareTo(b.BootedAt));

        return results;
    }

    /// <summary>
    /// Every reboot record whose boot instant falls inside a window, for all devices.
    ///
    /// The sibling <see cref="QueryLatestDeviceRebootsAsync"/> collapses to one row per device
    /// because it only cares about the boot each device is running now. Charting wants the
    /// opposite: every boot in the window, so a device that restarted three times shows three
    /// marks. Absolute range bounds rather than a lookback, since the chart window can be a
    /// historic one that does not end at now.
    /// </summary>
    /// <param name="from">Window start.</param>
    /// <param name="to">Window end.</param>
    /// <param name="ct">Cancellation token.</param>
    public virtual async Task<IReadOnlyList<DeviceRebootPoint>> QueryDeviceRebootsInRangeAsync(
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket))
            return Array.Empty<DeviceRebootPoint>();

        var flux = $@"
from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""events"")
  |> filter(fn: (r) => r.event_type == {FluxLiteral.Quote(DeviceRebootEventType)})
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new List<DeviceRebootPoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var deviceMac = record.GetValueByKey("device_mac") as string ?? "";
            if (deviceMac.Length == 0) continue;

            results.Add(new DeviceRebootPoint
            {
                DeviceMac = deviceMac,
                Category = record.GetValueByKey("reason_category") as string ?? "",
                Summary = record.GetValueByKey("reason_summary") as string ?? "",
                Detail = record.GetValueByKey("detail") as string,
                Source = record.GetValueByKey("reason_source") as string ?? "",
                FirmwareVersion = record.GetValueByKey("firmware_version") as string,
                ClassifierVersion = (int)(AsDoubleOrNull(record.GetValueByKey("classifier_version")) ?? 0),
                BootedAt = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
            });
        }
        // Same pivot caveat as the sibling query: the Flux result is not globally ordered.
        results.Sort((a, b) => a.BootedAt.CompareTo(b.BootedAt));

        return results;
    }

    // ---- Read API (Flux queries) ----

    /// <summary>
    /// Total throughput per device per window - every interface and both directions summed - for
    /// any number of devices in ONE query. The caller gets what it would have got by summing
    /// <see cref="QueryInterfaceRatesAsync"/> rows itself, without a round trip per device and
    /// without carrying every interface's row across the wire.
    /// </summary>
    /// <remarks>
    /// The summing is two aggregateWindow passes, not one: the first takes each interface's mean
    /// over the window, the second adds those means together. Do not collapse it to a single
    /// pass - summing raw samples is a different number whenever interfaces report at different
    /// rates, and grouping on _time instead builds one Flux table per bucket, which measured 8x
    /// slower than this. Filtering by interface has to stay a plain tag regex for the same reason:
    /// anything Influx cannot push down - a map(), or a conditional over two tags - is evaluated
    /// row by row and costs two orders of magnitude more than the whole query.
    ///
    /// <paramref name="from"/> and <paramref name="to"/> must be aligned to
    /// <paramref name="aggregateWindow"/> or the two passes disagree on where windows begin and
    /// the totals land in neighboring buckets.
    /// </remarks>
    /// <param name="deviceMacs">Devices to total. An empty list returns nothing.</param>
    /// <param name="from">Window start (UTC), aligned to <paramref name="aggregateWindow"/>.</param>
    /// <param name="to">Window end (UTC), aligned to <paramref name="aggregateWindow"/>.</param>
    /// <param name="aggregateWindow">Bucket size.</param>
    /// <param name="wiredOnly">
    /// Restrict to copper and SFP interfaces, by the raw port name where there is one and the
    /// interface name otherwise - if_name carries the user's alias once a port has been renamed.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<DeviceRateTotalPoint>> QueryDeviceRateTotalsAsync(
        IReadOnlyCollection<string> deviceMacs,
        DateTime from,
        DateTime to,
        TimeSpan aggregateWindow,
        bool wiredOnly = false,
        CancellationToken ct = default)
    {
        if (!IsConfigured || deviceMacs.Count == 0 || to <= from) return Array.Empty<DeviceRateTotalPoint>();

        var macs = string.Join(" or ", deviceMacs
            .Select(NormalizeMac)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(m => $@"r.device_mac == {FluxLiteral.Quote(m)}"));

        // A plain disjunction of tag regexes, NEVER the if/else that expresses port_id-then-if_name
        // precedence exactly - the conditional runs per row (82 s vs 0.26 s; see remarks). The two
        // disagree only where a non-eth/sfp port has been renamed to eth*/sfp*, which no site has done.
        const string wiredPrefix = @"/^(?i:eth|sfp)/";
        var interfaceFilter = wiredOnly
            ? $@"  |> filter(fn: (r) => r.port_id =~ {wiredPrefix} or r.if_name =~ {wiredPrefix})
"
            : "";

        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => {macs})
  |> filter(fn: (r) => r._field == ""rate_in_bps"" or r._field == ""rate_out_bps"")
{interfaceFilter}  |> aggregateWindow(every: {ToFluxDuration(aggregateWindow)}, fn: mean, createEmpty: false)
  |> group(columns: [""device_mac""])
  |> aggregateWindow(every: {ToFluxDuration(aggregateWindow)}, fn: sum, createEmpty: false, timeSrc: ""_start"")
";

        var results = new List<DeviceRateTotalPoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var mac = record.GetValueByKey("device_mac") as string;
            if (string.IsNullOrEmpty(mac)) continue;
            results.Add(new DeviceRateTotalPoint
            {
                DeviceMac = mac,
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                Bps = AsDoubleOrNull(record.GetValueByKey("_value")) ?? 0,
            });
        }

        results.Sort((a, b) => a.Time.CompareTo(b.Time));
        return results;
    }

    /// <summary>
    /// A gateway's interfaces that count toward its fabric sum: plain ethN, and on a gateway with its own Wi-Fi each
    /// SSID's and mesh link's own interface. Never the radio itself (wifi0 counts beacons and retries), a VLAN
    /// sub-interface, a bridge, or an MLO, SQM, or per-child mesh device: each repeats traffic counted here.
    /// </summary>
    public const string GatewayFabricInterfaces = @"^(eth\d+|(wifi\d+ap|vwireap|ath|ra[ix]?)\d+)$";

    /// <summary>
    /// One device's fabric throughput: its ports' ingress and egress, each summed across ports, one point per window.
    /// The same sum the live fabric load reads (LanFabricAggregator.IncludeInFabricSum): every port on a switch,
    /// and <see cref="GatewayFabricInterfaces"/> on a gateway.
    /// </summary>
    /// <remarks>
    /// Two aggregateWindow passes, as <see cref="QueryDeviceRateTotalsAsync"/> does and for its reasons: each port's
    /// mean per window, then those means summed per field. Never group on _time instead (one Flux table per bucket),
    /// and keep the gateway's port filter a plain tag regex disjunction, which storage pushes down.
    /// </remarks>
    /// <param name="gateway">Applies the gateway rule, <see cref="GatewayFabricInterfaces"/>.</param>
    public Task<IReadOnlyList<WanRatePoint>> QueryDeviceFabricThroughputAsync(
        string deviceMac, bool gateway, DateTime from, DateTime to, TimeSpan? aggregateWindow = null, CancellationToken ct = default)
    {
        const string pattern = "/" + GatewayFabricInterfaces + "/";
        var portFilter = gateway
            ? $@"  |> filter(fn: (r) => r.port_id =~ {pattern} or r.if_name =~ {pattern})
"
            : "";
        return QueryCombinedRatesAsync(deviceMac, portFilter, "sum", from, to, aggregateWindow, ct);
    }

    /// <summary>
    /// One port's throughput, one point per window: DownloadBps is what the port receives, UploadBps what it sends.
    /// <paramref name="ifNames"/> are the names of one port, never several ports.
    /// </summary>
    public Task<IReadOnlyList<WanRatePoint>> QueryPortThroughputAsync(
        string deviceMac, IReadOnlyList<string> ifNames, DateTime from, DateTime to, TimeSpan? aggregateWindow = null, CancellationToken ct = default)
    {
        if (ifNames.Count == 0) return Task.FromResult<IReadOnlyList<WanRatePoint>>(Array.Empty<WanRatePoint>());
        var names = string.Join(" or ", ifNames.Select(n => $"r.if_name == {FluxLiteral.Quote(n)} or r.port_id == {FluxLiteral.Quote(n)}"));
        // Mean, never sum: a port renamed inside a window has a series under each name, and a sum would count it twice.
        return QueryCombinedRatesAsync(deviceMac, $"  |> filter(fn: (r) => {names})\n", "mean", from, to, aggregateWindow, ct);
    }

    /// <summary>
    /// A mesh child's backhaul throughput, one point per window: DownloadBps is what it receives from its parent,
    /// UploadBps what it sends. Summed, since an MLO backhaul has one interface per link.
    /// </summary>
    public Task<IReadOnlyList<WanRatePoint>> QueryMeshUplinkThroughputAsync(
        string deviceMac, DateTime from, DateTime to, TimeSpan? aggregateWindow = null, CancellationToken ct = default) =>
        QueryCombinedRatesAsync(deviceMac, "  |> filter(fn: (r) => r.if_name =~ /^vwiresta\\d+$/)\n", "sum", from, to, aggregateWindow, ct);

    /// <summary>One device's interface rates per window, the interfaces <paramref name="portFilter"/> keeps combined by <paramref name="combine"/>.</summary>
    private async Task<IReadOnlyList<WanRatePoint>> QueryCombinedRatesAsync(
        string deviceMac, string portFilter, string combine, DateTime from, DateTime to, TimeSpan? aggregateWindow, CancellationToken ct)
    {
        if (!IsConfigured || to <= from) return Array.Empty<WanRatePoint>();
        var window = aggregateWindow ?? PickAggregateWindow(to - from);
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(NormalizeMac(deviceMac))})
  |> filter(fn: (r) => r._field == ""rate_in_bps"" or r._field == ""rate_out_bps"")
{portFilter}  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false)
  |> group(columns: [""_field""])
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: {combine}, createEmpty: false, timeSrc: ""_start"")
";
        var byTime = new SortedDictionary<DateTime, (double? In, double? Out)>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var at = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow);
            var v = AsDoubleOrNull(record.GetValue());
            byTime.TryGetValue(at, out var cur);
            byTime[at] = record.GetField() == "rate_in_bps" ? (v, cur.Out) : (cur.In, v);
        }
        // Ingress is what the ports receive and egress what they send, the fabric badge's directions.
        return byTime.Select(kv => new WanRatePoint { Time = kv.Key, DownloadBps = kv.Value.In, UploadBps = kv.Value.Out }).ToList();
    }
    /// <summary>
    /// Per-port time-series of computed rates for one device. Used by the diagnostic
    /// view to plot ingress/egress per ifName over a chosen window. Returns rows
    /// ordered by time.
    /// </summary>
    public async Task<IReadOnlyList<InterfaceRatePoint>> QueryInterfaceRatesAsync(
        string deviceMac,
        DateTime from,
        DateTime to,
        TimeSpan? aggregateWindow = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<InterfaceRatePoint>();
        var window = aggregateWindow ?? PickAggregateWindow(to - from);
        var mac = NormalizeMac(deviceMac);
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => r._field == ""rate_in_bps"" or r._field == ""rate_out_bps"")
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false)
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new List<InterfaceRatePoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            results.Add(new InterfaceRatePoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                IfName = record.GetValueByKey("if_name") as string ?? "?",
                PortId = record.GetValueByKey("port_id") as string,
                RateInBps = AsDoubleOrNull(record.GetValueByKey("rate_in_bps")),
                RateOutBps = AsDoubleOrNull(record.GetValueByKey("rate_out_bps"))
            });
        }
        // Order on assembly: the Flux result is NOT globally ordered. pivot emits a separate table
        // whenever a row's field set differs, and those tables arrive after the main one - so an
        // interval where a device reported some fields but not others comes back at the END.
        results.Sort((a, b) => a.Time.CompareTo(b.Time));

        return results;
    }

    /// <summary>
    /// Every link-state sample per interface of one device over a window. Kept apart from the
    /// rate query: a sample with unchanged counters carries no rate but does carry the state, and
    /// a port that just went down is exactly such a sample.
    /// </summary>
    public async Task<IReadOnlyList<InterfaceLinkStatePoint>> QueryInterfaceLinkStateRawAsync(
        string deviceMac,
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<InterfaceLinkStatePoint>();
        var mac = NormalizeMac(deviceMac);
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => r._field == ""oper_status"")
";
        var results = new List<InterfaceLinkStatePoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (AsIntOrNull(record.GetValueByKey("_value")) is not { } oper) continue;
            results.Add(new InterfaceLinkStatePoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                IfName = record.GetValueByKey("if_name") as string ?? "?",
                PortId = record.GetValueByKey("port_id") as string,
                OperStatus = oper,
            });
        }
        return results;
    }

    /// <summary>
    /// The console link speed sample nearest <paramref name="at"/> for one interface, when one lies
    /// within a console poll or so of it. Further away it may describe a different negotiation.
    /// </summary>
    private static int? NearestLinkSpeed(
        Dictionary<string, List<(DateTime Time, int Mbps)>> linkSpeeds, string ifName, DateTime at)
    {
        if (!linkSpeeds.TryGetValue(ifName, out var samples) || samples.Count == 0) return null;
        var nearest = samples.MinBy(s => (s.Time - at).Duration());
        return (nearest.Time - at).Duration() <= TimeSpan.FromSeconds(90) ? nearest.Mbps : null;
    }

    /// <summary>
    /// The fastest console-reported link speed one port reached over a window, or null when none
    /// was recorded. Negotiated speed cannot read higher than the link really reached, so the
    /// maximum is what the port is capable of with its current partner.
    /// </summary>
    internal static string MaxLinkSpeedFlux(string? _bucket, string deviceMac, string ifName, DateTime from, DateTime to) =>
        $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(NormalizeMac(deviceMac))})
  |> filter(fn: (r) => r.if_name == {FluxLiteral.Quote(ifName)})
  |> filter(fn: (r) => r._field == {FluxLiteral.Quote(InfluxFieldNames.LinkSpeedMbps)})
  |> max()
";

    public async Task<int?> QueryMaxLinkSpeedAsync(
        string deviceMac,
        string ifName,
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return null;
        var flux = MaxLinkSpeedFlux(_bucket, deviceMac, ifName, from, to);
        int? max = null;
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (AsIntOrNull(record.GetValueByKey("_value")) is { } v && v > (max ?? 0)) max = v;
        }
        return max;
    }

    internal static string LinkSpeedWindowsFlux(string? _bucket, string deviceMac, string ifName, DateTime from, DateTime to, TimeSpan window) =>
        $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(NormalizeMac(deviceMac))})
  |> filter(fn: (r) => r.if_name == {FluxLiteral.Quote(ifName)})
  |> filter(fn: (r) => r._field == {FluxLiteral.Quote(InfluxFieldNames.LinkSpeedMbps)})
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: min, createEmpty: false)
";

    /// <summary>
    /// One port's console-reported link speed over a window, as the slowest speed in each
    /// <paramref name="window"/>. A window holding any downshift reads as the downshifted speed.
    /// Windows with no snapshot are absent.
    /// </summary>
    public async Task<IReadOnlyList<(DateTime Time, int MinMbps)>> QueryLinkSpeedWindowsAsync(
        string deviceMac,
        string ifName,
        DateTime from,
        DateTime to,
        TimeSpan window,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<(DateTime, int)>();
        var flux = LinkSpeedWindowsFlux(_bucket, deviceMac, ifName, from, to, window);
        var results = new List<(DateTime Time, int MinMbps)>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (AsIntOrNull(record.GetValueByKey("_value")) is not { } v) continue;
            results.Add((ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow), v));
        }
        results.Sort((a, b) => a.Time.CompareTo(b.Time));
        return results;
    }

    /// <summary>
    /// One port's console-reported link speed samples, oldest first. For a short range around one
    /// event; longer ranges use <see cref="QueryLinkSpeedWindowsAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<(DateTime Time, int Mbps)>> QueryLinkSpeedSamplesAsync(
        string deviceMac,
        string ifName,
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<(DateTime, int)>();
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(NormalizeMac(deviceMac))})
  |> filter(fn: (r) => r.if_name == {FluxLiteral.Quote(ifName)})
  |> filter(fn: (r) => r._field == {FluxLiteral.Quote(InfluxFieldNames.LinkSpeedMbps)})
";
        var results = new List<(DateTime Time, int Mbps)>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (AsIntOrNull(record.GetValueByKey("_value")) is not { } v || record.GetTimeInDateTime() is not { } time) continue;
            results.Add((ToUtc(time), v));
        }
        results.Sort((a, b) => a.Time.CompareTo(b.Time));
        return results;
    }

    /// <summary>
    /// When the SFP module in one port last booted, as of each uptime reading in a short range. Readings
    /// after one boot repeat it to within a few seconds. Empty where the module's uptime is not recorded.
    /// </summary>
    /// <param name="deviceMac">Device holding the module.</param>
    /// <param name="portName">The port's name on the <c>sfp</c> measurement.</param>
    /// <param name="from">Range start.</param>
    /// <param name="to">Range end.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<DateTime>> QuerySfpBootTimesAsync(
        string deviceMac,
        string portName,
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket)) return Array.Empty<DateTime>();
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""sfp"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(NormalizeMac(deviceMac))})
  |> filter(fn: (r) => r.port_name == {FluxLiteral.Quote(portName)})
  |> filter(fn: (r) => r._field == ""sfp_uptime_s"")
";
        var boots = new List<DateTime>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (AsLongOrNull(record.GetValueByKey("_value")) is not { } uptime
                || record.GetTimeInDateTime() is not { } time) continue;
            // A longer uptime is a boot before this range.
            if (uptime >= 0 && uptime <= (to - from).TotalSeconds) boots.Add(ToUtc(time).AddSeconds(-uptime));
        }
        return boots;
    }

    internal static string InterfaceRatesRawFlux(string? _bucket, string mac, DateTime from, DateTime to) =>
        $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => r._field == ""rate_in_bps"" or r._field == ""rate_out_bps"" or r._field == ""speed_bps"" or r._field == {FluxLiteral.Quote(InfluxFieldNames.LinkSpeedMbps)})
";

    internal static string InterfacesWithTrafficFlux(string? _bucket, string mac, DateTime from, DateTime to) =>
        $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => r._field == ""rate_in_bps"" or r._field == ""rate_out_bps"")
  |> max()
";

    /// <summary>
    /// Interface names of one device that carried traffic (a rate above zero) between <paramref name="from"/> and
    /// <paramref name="to"/>. max() runs per series and is pushed down, so the result is one row per series.
    /// Returns null when unconfigured or the query fails, so a caller can tell "no history" from "unknown".
    /// </summary>
    public async Task<IReadOnlySet<string>?> QueryInterfacesWithTrafficAsync(
        string deviceMac, DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured) return null;
        var flux = InterfacesWithTrafficFlux(_bucket, NormalizeMac(deviceMac), from, to);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await foreach (var record in QueryFluxAsync(flux, ct))
            {
                if (record.GetValueByKey("if_name") is string ifName
                    && AsDoubleOrNull(record.GetValueByKey("_value")) is > 0)
                    names.Add(ifName);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Interface traffic history query failed for {Mac}", deviceMac);
            return null;
        }
        return names;
    }

    /// <summary>
    /// Raw interface rate query for a single device - no aggregateWindow, no pivot.
    /// Returns raw rate_in_bps and rate_out_bps points paired in C#. Much cheaper
    /// than the aggregated variant for short-range playback where data is already
    /// at native 5s cadence.
    /// </summary>
    public async Task<IReadOnlyList<InterfaceRatePoint>> QueryInterfaceRatesRawAsync(
        string deviceMac,
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<InterfaceRatePoint>();
        var mac = NormalizeMac(deviceMac);
        var flux = InterfaceRatesRawFlux(_bucket, mac, from, to);
        var rateIn = new Dictionary<(string ifName, long ticks), double>();
        var rateOut = new Dictionary<(string ifName, long ticks), double>();
        var speeds = new Dictionary<(string ifName, long ticks), long>();
        var times = new Dictionary<(string ifName, long ticks), DateTime>();
        var portIds = new Dictionary<(string ifName, long ticks), string?>();
        var linkSpeeds = new Dictionary<string, List<(DateTime Time, int Mbps)>>(StringComparer.OrdinalIgnoreCase);

        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var ifName = record.GetValueByKey("if_name") as string ?? "?";
            var time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow);
            var field = record.GetValueByKey("_field") as string;
            var value = AsDoubleOrNull(record.GetValueByKey("_value"));
            if (value == null) continue;

            var key = (ifName, time.Ticks);
            // Speed only annotates a rate sample. A sample with speed and no rate must not become
            // a point, or a nearest-point reader would take it as a zero rate.
            if (field == "speed_bps") { speeds[key] = (long)value.Value; continue; }
            // Console link speed lands on its own timestamps, so it is matched to rate samples by
            // nearness below rather than by key.
            if (field == InfluxFieldNames.LinkSpeedMbps)
            {
                if (!linkSpeeds.TryGetValue(ifName, out var list)) linkSpeeds[ifName] = list = new();
                list.Add((time, (int)value.Value));
                continue;
            }
            times[key] = time;
            portIds[key] = record.GetValueByKey("port_id") as string;
            if (field == "rate_in_bps") rateIn[key] = value.Value;
            else if (field == "rate_out_bps") rateOut[key] = value.Value;
        }

        var results = new List<InterfaceRatePoint>(times.Count);
        foreach (var (key, time) in times)
        {
            results.Add(new InterfaceRatePoint
            {
                Time = time,
                IfName = key.ifName,
                // Carried like the aggregated variant does. Callers resolve a port by
                // either name, and dropping it here silently cost them the stable one.
                PortId = portIds.TryGetValue(key, out var pid) ? pid : null,
                RateInBps = rateIn.TryGetValue(key, out var ri) ? ri : null,
                RateOutBps = rateOut.TryGetValue(key, out var ro) ? ro : null,
                SpeedBps = speeds.TryGetValue(key, out var sp) ? sp : null,
                LinkSpeedMbps = NearestLinkSpeed(linkSpeeds, key.ifName, time),
            });
        }
        // Order on assembly: the Flux result is NOT globally ordered. pivot emits a separate table
        // whenever a row's field set differs, and those tables arrive after the main one - so an
        // interval where a device reported some fields but not others comes back at the END.
        results.Sort((a, b) => a.Time.CompareTo(b.Time));

        return results;
    }

    /// <summary>
    /// Earliest interface_counters point in the primary bucket - the effective floor for
    /// historic playback. first() runs per series (pushed down, cheap), then min picks the
    /// oldest across series. Returns null when unconfigured or no data exists yet.
    /// </summary>
    public async Task<DateTime?> QueryEarliestInterfaceDataAsync(CancellationToken ct = default)
    {
        if (!IsConfigured) return null;
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: -90d)
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r._field == ""rate_in_bps"")
  |> first()
  |> group()
  |> min(column: ""_time"")
";
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var time = record.GetTimeInDateTime();
            if (time != null) return ToUtc(time.Value);
        }
        return null;
    }

    /// <summary>
    /// Batch variant: fetches interface rates for a set of devices in one query.
    /// Returns results grouped by device MAC for caller-side partitioning.
    /// </summary>
    public async Task<Dictionary<string, List<InterfaceRatePoint>>> QueryBatchInterfaceRatesAsync(
        IEnumerable<string> deviceMacs,
        DateTime from,
        DateTime to,
        TimeSpan? aggregateWindow = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return new Dictionary<string, List<InterfaceRatePoint>>(StringComparer.OrdinalIgnoreCase);
        var macs = deviceMacs.Select(NormalizeMac).Distinct().ToList();
        if (macs.Count == 0) return new Dictionary<string, List<InterfaceRatePoint>>(StringComparer.OrdinalIgnoreCase);

        var window = aggregateWindow ?? PickAggregateWindow(to - from);
        var macFilter = string.Join(" or ", macs.Select(m => $@"r.device_mac == {FluxLiteral.Quote(m)}"));
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => {macFilter})
  |> filter(fn: (r) => r._field == ""rate_in_bps"" or r._field == ""rate_out_bps"")
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false)
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new Dictionary<string, List<InterfaceRatePoint>>(StringComparer.OrdinalIgnoreCase);
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var mac = record.GetValueByKey("device_mac") as string ?? "";
            var point = new InterfaceRatePoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                IfName = record.GetValueByKey("if_name") as string ?? "?",
                RateInBps = AsDoubleOrNull(record.GetValueByKey("rate_in_bps")),
                RateOutBps = AsDoubleOrNull(record.GetValueByKey("rate_out_bps"))
            };
            if (!results.TryGetValue(mac, out var list))
            {
                list = new List<InterfaceRatePoint>();
                results[mac] = list;
            }
            list.Add(point);
        }
        // Order on assembly: the Flux result is NOT globally ordered. pivot emits a separate table
        // whenever a row's field set differs, and those tables arrive after the main one - so an
        // interval where a device reported some fields but not others comes back at the END.
        foreach (var series in results.Values)
            series.Sort((a, b) => a.Time.CompareTo(b.Time));

        return results;
    }

    /// <summary>
    /// Point-in-time snapshot of every interface_counters field for one or more
    /// devices. Returns the most recent point per (device, interface) within a
    /// short window around <paramref name="at"/> (or the latest available when
    /// <paramref name="at"/> is null). Used by the Live View port stats table,
    /// which reads the value at the current map scrubber position.
    /// </summary>
    /// <param name="deviceMacs">Devices to include; null or empty returns all polled devices.</param>
    /// <param name="at">Historic playback instant, or null for the latest sample.</param>
    public async Task<IReadOnlyList<PortStatsPoint>> QueryPortStatsAsync(
        IReadOnlyList<string>? deviceMacs,
        DateTime? at,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<PortStatsPoint>();

        string rangeClause;
        var lastClause = "\n  |> last()";
        if (at.HasValue)
        {
            // Same fetch window as the historic snapshot used elsewhere on the Live
            // tab. No last() here: last() would take the newest sample in the window
            // (up to 30 s AFTER the scrub instant), putting the table ahead of the
            // map and stat cards, which pick the sample NEAREST the instant. Fetch
            // every sample and let the coalescing below pick the nearest one.
            var center = at.Value.ToUniversalTime();
            rangeClause = $"range(start: {ToFluxInstant(center.AddSeconds(-90))}, stop: {ToFluxInstant(center.AddSeconds(30))})";
            lastClause = "";
        }
        else
        {
            // Wide enough to catch the newest sample on the slowest SNMP tier;
            // last() collapses it to the single most recent point per interface.
            rangeClause = "range(start: -120s)";
        }

        var macFilter = "";
        if (deviceMacs != null && deviceMacs.Count > 0)
        {
            var macs = deviceMacs.Select(NormalizeMac).Distinct().ToList();
            macFilter = "\n  |> filter(fn: (r) => " +
                string.Join(" or ", macs.Select(m => $@"r.device_mac == {FluxLiteral.Quote(m)}")) + ")";
        }

        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> {rangeClause}
  |> filter(fn: (r) => r._measurement == ""interface_counters""){macFilter}{lastClause}
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var raw = new List<PortStatsPoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            raw.Add(new PortStatsPoint
            {
                DeviceMac = record.GetValueByKey("device_mac") as string ?? "",
                IfName = record.GetValueByKey("if_name") as string ?? "",
                PortId = record.GetValueByKey("port_id") as string ?? "",
                OperStatus = AsIntOrNull(record.GetValueByKey("oper_status")),
                SpeedBps = AsLongOrNull(record.GetValueByKey("speed_bps")),
                RateInBps = AsDoubleOrNull(record.GetValueByKey("rate_in_bps")),
                RateOutBps = AsDoubleOrNull(record.GetValueByKey("rate_out_bps")),
                BytesIn = AsLongOrNull(record.GetValueByKey("bytes_in")),
                BytesOut = AsLongOrNull(record.GetValueByKey("bytes_out")),
                UcastPktsIn = AsLongOrNull(record.GetValueByKey("ucast_pkts_in")),
                UcastPktsOut = AsLongOrNull(record.GetValueByKey("ucast_pkts_out")),
                McastPktsIn = AsLongOrNull(record.GetValueByKey("mcast_pkts_in")),
                McastPktsOut = AsLongOrNull(record.GetValueByKey("mcast_pkts_out")),
                BcastPktsIn = AsLongOrNull(record.GetValueByKey("bcast_pkts_in")),
                BcastPktsOut = AsLongOrNull(record.GetValueByKey("bcast_pkts_out")),
                ErrorsIn = AsLongOrNull(record.GetValueByKey("errors_in")),
                ErrorsOut = AsLongOrNull(record.GetValueByKey("errors_out")),
                DiscardsIn = AsLongOrNull(record.GetValueByKey("discards_in")),
                DiscardsOut = AsLongOrNull(record.GetValueByKey("discards_out")),
                LinkSpeedMbps = AsIntOrNull(record.GetValueByKey(InfluxFieldNames.LinkSpeedMbps)),
                ConsoleLinkUp = record.GetValueByKey(InfluxFieldNames.LinkUp) as bool?,
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
            });
        }

        return CoalescePortStats(raw, at);
    }

    /// <summary>
    /// One row per (device, interface) from the samples around <paramref name="at"/>, or the latest when null. A historic
    /// read adds a <see cref="PortStatsPoint.ConsoleOnly"/> row for each port the console had as down.
    /// </summary>
    internal static IReadOnlyList<PortStatsPoint> CoalescePortStats(List<PortStatsPoint> raw, DateTime? at)
    {
        // The console's port snapshots land on their own timestamps and carry none of these counters, at most a link
        // speed. Keep them out of the coalescing below so they never decide a row's time, or make a row with no status,
        // which reads as up. The best link speed goes on the row afterwards.
        var snapshots = raw.Where(IsConsoleSnapshot).ToList();
        var linkSpeeds = snapshots.Where(p => p.LinkSpeedMbps.HasValue).ToList();
        raw = raw.Where(p => !IsConsoleSnapshot(p)).ToList();

        // Different fields can land on different timestamps - rate_in/out are only
        // written when a rate is computable, so a fresh point may carry oper_status
        // and packet counters while the rates sit on an earlier point. pivot-by-time
        // then splits one interface into several partial rows. Collapse to a single
        // row per (device, interface), coalescing each field from the best sample
        // that carries it: nearest to the scrub instant in historic mode (keeping
        // the table in lockstep with the map, which picks nearest), most recent
        // otherwise.
        var atUtc = at?.ToUniversalTime();
        // SNMP counters at zero since the device started are never stored, so a port unused since then has no SNMP
        // history: the console's word that it was down is all there is.
        var consoleDown = atUtc is not { } instant ? [] : snapshots
            .Where(p => p.ConsoleLinkUp.HasValue)
            .GroupBy(p => (p.DeviceMac, p.IfName), TupleMacIfComparer)
            .Select(g => g.MinBy(p => Math.Abs((p.Time - instant).Ticks))!)
            .Where(p => p.ConsoleLinkUp == false)
            .Select(p => p with { OperStatus = 2, LinkSpeedMbps = null, ConsoleOnly = true });
        return raw
            .GroupBy(p => (p.DeviceMac, p.IfName), TupleMacIfComparer)
            .Select(g =>
            {
                var ordered = atUtc.HasValue
                    ? g.OrderBy(p => Math.Abs((p.Time - atUtc.Value).Ticks)).ToList()
                    : g.OrderByDescending(p => p.Time).ToList();
                long? FirstLong(Func<PortStatsPoint, long?> sel) => ordered.Select(sel).FirstOrDefault(v => v.HasValue);
                double? FirstDouble(Func<PortStatsPoint, double?> sel) => ordered.Select(sel).FirstOrDefault(v => v.HasValue);
                return new PortStatsPoint
                {
                    DeviceMac = g.Key.DeviceMac,
                    IfName = g.Key.IfName,
                    PortId = ordered.Select(p => p.PortId).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "",
                    OperStatus = ordered.Select(p => p.OperStatus).FirstOrDefault(v => v.HasValue),
                    SpeedBps = FirstLong(p => p.SpeedBps),
                    RateInBps = FirstDouble(p => p.RateInBps),
                    RateOutBps = FirstDouble(p => p.RateOutBps),
                    BytesIn = FirstLong(p => p.BytesIn),
                    BytesOut = FirstLong(p => p.BytesOut),
                    UcastPktsIn = FirstLong(p => p.UcastPktsIn),
                    UcastPktsOut = FirstLong(p => p.UcastPktsOut),
                    McastPktsIn = FirstLong(p => p.McastPktsIn),
                    McastPktsOut = FirstLong(p => p.McastPktsOut),
                    BcastPktsIn = FirstLong(p => p.BcastPktsIn),
                    BcastPktsOut = FirstLong(p => p.BcastPktsOut),
                    ErrorsIn = FirstLong(p => p.ErrorsIn),
                    ErrorsOut = FirstLong(p => p.ErrorsOut),
                    DiscardsIn = FirstLong(p => p.DiscardsIn),
                    DiscardsOut = FirstLong(p => p.DiscardsOut),
                    LinkSpeedMbps = ordered.Select(p => p.LinkSpeedMbps)
                        .Concat(BestLinkSpeed(g.Key.DeviceMac, g.Key.IfName))
                        .FirstOrDefault(v => v.HasValue),
                    Time = ordered[0].Time,
                };
            })
            .Concat(consoleDown)
            .ToList();

        IEnumerable<int?> BestLinkSpeed(string mac, string ifName)
        {
            var points = linkSpeeds.Where(p => TupleMacIfComparer.Equals((p.DeviceMac, p.IfName), (mac, ifName)));
            var ordered = atUtc.HasValue
                ? points.OrderBy(p => Math.Abs((p.Time - atUtc.Value).Ticks))
                : points.OrderByDescending(p => p.Time);
            return ordered.Select(p => p.LinkSpeedMbps).Take(1);
        }
    }

    private static bool IsConsoleSnapshot(PortStatsPoint p) =>
        p.OperStatus == null && p.SpeedBps == null
        && p.BytesIn == null && p.BytesOut == null && p.RateInBps == null && p.RateOutBps == null;

    private static readonly IEqualityComparer<(string DeviceMac, string IfName)> TupleMacIfComparer =
        new MacIfTupleComparer();

    private sealed class MacIfTupleComparer : IEqualityComparer<(string DeviceMac, string IfName)>
    {
        public bool Equals((string DeviceMac, string IfName) x, (string DeviceMac, string IfName) y) =>
            string.Equals(x.DeviceMac, y.DeviceMac, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.IfName, y.IfName, StringComparison.Ordinal);

        public int GetHashCode((string DeviceMac, string IfName) obj) =>
            HashCode.Combine(obj.DeviceMac.ToLowerInvariant(), obj.IfName);
    }

    /// <summary>
    /// Gateway WAN throughput from the SNMP interface counters, for the interface(s) named.
    ///
    /// CONTRACT: passing more than one interface SUMS them into a single combined series
    /// (grouped per (_time, _field)). That is correct for exactly ONE caller class - site-total
    /// traffic that is never compared to a plan: the all-WAN usage fingerprint, which asks "was
    /// the user doing anything on any WAN", and the Device Stats WAN Throughput chart - and
    /// wrong for every load/utilization computation, because a summed multi-WAN series divided
    /// by one WAN's plan speeds silently understates or overstates load (and ISP Health's
    /// packet-loss ceiling scales with load QUADRATICALLY, so the damage compounds). Per-WAN
    /// load callers must resolve the one counter interface of the WAN they are pairing with
    /// plan speeds and pass exactly that. Callers that intend the sum must say so via
    /// <paramref name="sumAcrossInterfaces"/>; a multi-interface call without it asserts in
    /// debug builds and logs a warning in release (behavior is unchanged so an existing
    /// caller cannot break, but the mispairing is named at the choke point).
    /// </summary>
    public async Task<IReadOnlyList<WanRatePoint>> QueryGatewayWanRatesAsync(
        string deviceMac,
        IReadOnlyList<string> wanIfNames,
        DateTime from,
        DateTime to,
        TimeSpan? aggregateWindow = null,
        int sampleIntervalSeconds = 5,
        bool sumAcrossInterfaces = false,
        CancellationToken ct = default)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured || wanIfNames.Count == 0) return Array.Empty<WanRatePoint>();
        if (wanIfNames.Count > 1 && !sumAcrossInterfaces)
        {
            System.Diagnostics.Debug.Assert(false,
                "QueryGatewayWanRatesAsync sums multiple interfaces into one series; that is only " +
                "valid for the all-WAN usage fingerprint. Pass sumAcrossInterfaces: true if the sum " +
                "is intended, or resolve the single counter interface of the WAN being measured.");
            _logger.LogWarning(
                "QueryGatewayWanRatesAsync called with {Count} interfaces without sumAcrossInterfaces; " +
                "the result is a summed multi-interface series ({IfNames})",
                wanIfNames.Count, string.Join(",", wanIfNames));
        }
        var window = aggregateWindow ?? PickAggregateWindow(to - from, sampleIntervalSeconds);
        var mac = NormalizeMac(deviceMac);
        var ifFilter = string.Join(" or ", wanIfNames.Select(n =>
            $@"r.if_name == {FluxLiteral.Quote(n)}"));
        // Summing across interfaces groups by (_time, _field), which on a long window at a fine
        // aggregate means one server-side group per sample - measured at 6657ms against 490ms without,
        // for 148k samples over 30 days. With a single WAN there is nothing to sum: the stage returns
        // its one input value unchanged, so skipping it is identical output, not an approximation.
        // Several interfaces still take the summing path, where it earns its cost.
        var multiWanSum = wanIfNames.Count > 1
            ? @"
  |> group(columns: [""_time"", ""_field""])
  |> sum()
  |> group()"
            : string.Empty;
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => {ifFilter})
  |> filter(fn: (r) => r._field == ""rate_in_bps"" or r._field == ""rate_out_bps"")
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false){multiWanSum}
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> sort(columns: [""_time""])
";
        // Raw CSV rather than the client's FluxRecord model, same as the latency-detail reads: ISP
        // Health holds this series fine-grained however long the window is, so a month reads six
        // figures of rows and the per-record boxing costs multiples of the query itself. Parsed
        // line-by-line as the response streams in - never materialized as one large string.
        var parser = new WanRatesCsvParser();
        await QueryRawLinesAsync(flux, parser.ProcessLine, ct);
        var results = parser.Finish();
        // Order on assembly: the Flux result is NOT globally ordered. pivot emits a separate table
        // whenever a row's field set differs, and those tables arrive after the main one - so an
        // interval where a device reported some fields but not others comes back at the END.
        results.Sort((a, b) => a.Time.CompareTo(b.Time));

        return results;
    }

    public record WanRatePoint
    {
        public required DateTime Time { get; init; }
        public double? DownloadBps { get; init; }
        public double? UploadBps { get; init; }
    }

    // Flux literals must carry a decimal point or they parse as int and clash with the float
    // fields in the same map. Sourced from TemperatureScale so the two paths can't drift.
    private static readonly string FluxMillidegreeThreshold =
        TemperatureScale.PlausibleMaxCelsius.ToString("F1", CultureInfo.InvariantCulture);
    private static readonly string FluxMillidegreeDivisor =
        TemperatureScale.MillidegreesPerDegree.ToString("F1", CultureInfo.InvariantCulture);

    /// <summary>
    /// Per-device CPU/memory/temperature trace. Temperature is normalized per point before the
    /// mean: a window straddling the millidegree fix would otherwise average the two scales.
    /// </summary>
    public async Task<IReadOnlyList<DeviceHealthPoint>> QueryDeviceHealthAsync(
        string deviceMac,
        DateTime from,
        DateTime to,
        TimeSpan? aggregateWindow = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<DeviceHealthPoint>();
        var window = aggregateWindow ?? PickAggregateWindow(to - from);
        var mac = NormalizeMac(deviceMac);
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""device_health"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => r._field == ""cpu_percent"" or r._field == ""memory_used_percent"" or r._field == ""temperature_c"" or r._field == ""uptime_seconds"" or r._field == ""fan_speed_rpm"" or r._field == ""client_count"")
  |> map(fn: (r) => ({{ r with _value: if r._field == ""temperature_c"" and float(v: r._value) > {FluxMillidegreeThreshold} then float(v: r._value) / {FluxMillidegreeDivisor} else float(v: r._value) }}))
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false)
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new List<DeviceHealthPoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            results.Add(new DeviceHealthPoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                CpuPercent = AsDoubleOrNull(record.GetValueByKey("cpu_percent")),
                MemoryUsedPercent = AsDoubleOrNull(record.GetValueByKey("memory_used_percent")),
                TemperatureC = AsDoubleOrNull(record.GetValueByKey("temperature_c")),
                UptimeSeconds = (long?)AsDoubleOrNull(record.GetValueByKey("uptime_seconds")),
                FanSpeedRpm = (int?)AsDoubleOrNull(record.GetValueByKey("fan_speed_rpm")),
                ClientCount = AsDoubleOrNull(record.GetValueByKey(ClientCountField))
            });
        }
        results.Sort((a, b) => a.Time.CompareTo(b.Time));
        // Order on assembly: the Flux result is NOT globally ordered. pivot emits a separate table
        // whenever a row's field set differs, and those tables arrive after the main one - so an
        // interval where a device reported some fields but not others comes back at the END.
        results.Sort((a, b) => a.Time.CompareTo(b.Time));

        return results;
    }

    /// <summary>
    /// One device's CPU, one mean per window. A single field with no map stage, so the window
    /// aggregate pushes down to storage over long ranges (<see cref="QueryDeviceHealthAsync"/> does not).
    /// </summary>
    public async Task<IReadOnlyList<(DateTime Time, double Value)>> QueryDeviceCpuAsync(
        string deviceMac, DateTime from, DateTime to, TimeSpan window, CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<(DateTime, double)>();
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""device_health"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(NormalizeMac(deviceMac))})
  |> filter(fn: (r) => r._field == ""cpu_percent"")
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false)
";
        var results = new List<(DateTime, double)>();
        await foreach (var record in QueryFluxAsync(flux, ct))
            if (AsDoubleOrNull(record.GetValue()) is { } v)
                results.Add((ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow), v));
        results.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return results;
    }

    /// <summary>One ISP or Transit target's mean RTT and loss in one window.</summary>
    public sealed record TargetLatencyMean(DateTime Time, string TargetId, string TargetType, double? RttAvgMs, double? LossPercent);

    /// <summary>
    /// Per-target RTT and loss means across the ISP and Transit targets, one row per target per
    /// window. Never group before the window aggregate here: that defeats storage pushdown and pulls
    /// every raw point into Flux memory. Callers combine targets themselves.
    /// </summary>
    /// <param name="includeInternetService">Also read internet-service targets (the loss pool's anycast DNS), for a
    /// caller that falls back to them when the site has no ISP or transit hop.</param>
    public async Task<IReadOnlyList<TargetLatencyMean>> QueryIspTransitLatencyByTargetAsync(
        DateTime from, DateTime to, IReadOnlyList<string>? targetIds, TimeSpan window, CancellationToken ct = default,
        LatencyWanScope? wanScope = null, bool includeInternetService = false)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured) return Array.Empty<TargetLatencyMean>();
        var idFilter = targetIds is { Count: > 0 }
            ? $"\n  |> filter(fn: (r) => {string.Join(" or ", targetIds.Select(id => $@"r.target_id == {FluxLiteral.Quote(id)}"))})"
            : "";
        var internetService = includeInternetService ? @" or r.target_type == ""internetservice""" : "";
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""latency"")
  |> filter(fn: (r) => r.target_type == ""accessisp"" or r.target_type == ""transit""{internetService}){idFilter}{BuildWanScopeFilter(wanScope)}
  |> filter(fn: (r) => r._field == ""rtt_avg_ms"" or r._field == ""loss_percent"")
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false)
";
        var rows = new Dictionary<(DateTime, string), (string Type, double? Rtt, double? Loss)>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (record.GetValueByKey("target_id") is not string id) continue;
            var key = (ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow), id);
            var row = rows.TryGetValue(key, out var r) ? r : (record.GetValueByKey("target_type") as string ?? "", null, null);
            var value = AsDoubleOrNull(record.GetValue());
            rows[key] = record.GetField() == "rtt_avg_ms" ? row with { Rtt = value } : row with { Loss = value };
        }
        return rows.Select(kv => new TargetLatencyMean(kv.Key.Item1, kv.Key.Item2, kv.Value.Type, kv.Value.Rtt, kv.Value.Loss))
            .OrderBy(p => p.Time).ToList();
    }

    /// <summary>
    /// Distinct Wi-Fi clients per window and band ("2.4ghz", "5ghz", "6ghz"). Up to two days reads
    /// the raw client_mac field (one field, no pivot); longer ranges count per day from the daily
    /// rollup, where client_mac is a tag and the count pushes down, plus raw days for whatever the
    /// rollup has not reached yet. A client that moved band inside a window counts on both.
    /// </summary>
    public async Task<IReadOnlyList<(DateTime Time, string Band, int Clients)>> QueryWifiClientCountsAsync(
        DateTime from, DateTime to, TimeSpan window, CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<(DateTime, string, int)>();
        if (to - from <= TimeSpan.FromDays(2) || string.IsNullOrEmpty(_longtermBucket))
            return await RawWifiClientCountsAsync(from, to, window, ct);

        var day = TimeSpan.FromDays(1);
        var perDay = new Dictionary<(DateTime Day, string Band), HashSet<string>>();
        // Rollup rows are stamped at UTC midnight: start at the first day's midnight so the partial
        // first day is read (its point sits before `from`, where a chart clamps it to the edge).
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(DateTime.SpecifyKind(from.ToUniversalTime().Date, DateTimeKind.Utc))}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client_daily"" and r._field == ""samples"")
  |> aggregateWindow(every: 1d, fn: count, createEmpty: false, timeSrc: ""_start"")
";
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (record.GetValueByKey("client_mac") is not string mac || (AsDoubleOrNull(record.GetValue()) ?? 0) <= 0) continue;
            var key = (ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow).Date, record.GetValueByKey("band") as string ?? "");
            if (!perDay.TryGetValue(key, out var macs)) perDay[key] = macs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            macs.Add(mac);
        }
        var result = perDay.Select(kv => (DateTime.SpecifyKind(kv.Key.Day, DateTimeKind.Utc), kv.Key.Band, kv.Value.Count)).ToList();
        var rolledThrough = perDay.Count == 0 ? from : DateTime.SpecifyKind(perDay.Keys.Max(k => k.Day), DateTimeKind.Utc) + day;
        if (rolledThrough < to)
            result.AddRange(await RawWifiClientCountsAsync(rolledThrough, to, day, ct));
        result.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return result;
    }

    /// <summary>
    /// Mean Wi-Fi TX PHY rate (AP to client) per window and band, weighted by sample: per-series
    /// sum and count push down, and the bands are combined here.
    /// </summary>
    public async Task<IReadOnlyList<(DateTime Time, string Band, double Kbps)>> QueryWifiPhyByBandAsync(
        DateTime from, DateTime to, TimeSpan window, CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<(DateTime, string, double)>();
        string Flux(string fn) => $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"" and r._field == ""tx_rate_kbps"")
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: {fn}, createEmpty: false)
";
        async Task<Dictionary<(DateTime, string), double>> Read(string fn)
        {
            var totals = new Dictionary<(DateTime, string), double>();
            await foreach (var record in QueryFluxAsync(Flux(fn), ct))
            {
                var key = (ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow), record.GetValueByKey("band") as string ?? "");
                totals[key] = totals.GetValueOrDefault(key) + (AsDoubleOrNull(record.GetValue()) ?? 0);
            }
            return totals;
        }
        var sums = Read("sum");
        var counts = Read("count");
        await Task.WhenAll(sums, counts);
        return counts.Result.Where(kv => kv.Value > 0 && sums.Result.ContainsKey(kv.Key))
            .Select(kv => (kv.Key.Item1, kv.Key.Item2, sums.Result[kv.Key] / kv.Value))
            .OrderBy(p => p.Item1).ToList();
    }

    // ---- Site Health reads (hourly, pushdown shapes; window stamped at its start) ----

    /// <summary>
    /// Per-target RTT and loss means per window, stamped at the window's start. Filters by target id when
    /// given, else by target type (e.g. "fabric"). No group before the aggregate, so it pushes down.
    /// </summary>
    public async Task<IReadOnlyList<TargetLatencyMean>> QueryTargetLatencyMeansAsync(
        DateTime from, DateTime to, IReadOnlyList<string>? targetIds, string? targetType, TimeSpan window,
        LatencyWanScope? wanScope = null, CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<TargetLatencyMean>();
        var selector = targetIds is { Count: > 0 }
            ? $"\n  |> filter(fn: (r) => {string.Join(" or ", targetIds.Select(id => $@"r.target_id == {FluxLiteral.Quote(id)}"))})"
            : targetType != null ? $@"
  |> filter(fn: (r) => r.target_type == {FluxLiteral.Quote(targetType)})" : null;
        if (selector == null) return Array.Empty<TargetLatencyMean>();
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""latency""){selector}{BuildWanScopeFilter(wanScope)}
  |> filter(fn: (r) => r._field == ""rtt_avg_ms"" or r._field == ""loss_percent"")
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false, timeSrc: ""_start"")
";
        var rows = new Dictionary<(DateTime, string), (string Type, double? Rtt, double? Loss)>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (record.GetValueByKey("target_id") is not string id) continue;
            var key = (ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow), id);
            var row = rows.TryGetValue(key, out var r) ? r : (record.GetValueByKey("target_type") as string ?? "", null, null);
            var value = AsDoubleOrNull(record.GetValue());
            rows[key] = record.GetField() == "rtt_avg_ms" ? row with { Rtt = value } : row with { Loss = value };
        }
        return rows.Select(kv => new TargetLatencyMean(kv.Key.Item1, kv.Key.Item2, kv.Value.Type, kv.Value.Rtt, kv.Value.Loss))
            .OrderBy(p => p.Time).ToList();
    }

    /// <summary>One AP radio's satisfaction sample counts in one hour.</summary>
    public sealed record SatisfactionCounts(DateTime Hour, string DeviceMac, string Band, int Total, int Below80, int Below60);

    /// <summary>
    /// Wi-Fi satisfaction sample counts per hour and AP radio: all samples, under 80, and under 60.
    /// Three counts, each a pushdown (31 ms for 7 days on the test site).
    /// </summary>
    public async Task<IReadOnlyList<SatisfactionCounts>> QuerySatisfactionCountsAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<SatisfactionCounts>();
        async Task<Dictionary<(DateTime, string, string), int>> Count(string cond)
        {
            var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"" and r._field == ""satisfaction""){cond}
  |> aggregateWindow(every: 1h, fn: count, createEmpty: false, timeSrc: ""_start"")
";
            var counts = new Dictionary<(DateTime, string, string), int>();
            await foreach (var record in QueryFluxAsync(flux, ct))
            {
                var key = (ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow), record.GetValueByKey("device_mac") as string ?? "", record.GetValueByKey("band") as string ?? "");
                counts[key] = counts.GetValueOrDefault(key) + (int)(AsDoubleOrNull(record.GetValue()) ?? 0);
            }
            return counts;
        }
        var total = Count("");
        var below80 = Count("\n  |> filter(fn: (r) => r._value < 80)");
        var below60 = Count("\n  |> filter(fn: (r) => r._value < 60)");
        await Task.WhenAll(total, below80, below60);
        return total.Result.Select(kv => new SatisfactionCounts(kv.Key.Item1, kv.Key.Item2, kv.Key.Item3, kv.Value,
                below80.Result.GetValueOrDefault(kv.Key), below60.Result.GetValueOrDefault(kv.Key)))
            .OrderBy(c => c.Hour).ToList();
    }

    /// <summary>
    /// Distinct clients per hour per device from wifi_client (per AP) or wired_client (per switch).
    /// Raw distinct, not a pushdown: callers read at most a day at a time.
    /// </summary>
    public async Task<IReadOnlyList<(DateTime Hour, string DeviceMac, int Clients)>> QueryDistinctClientsByDeviceAsync(
        string measurement, DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured || measurement is not ("wifi_client" or "wired_client")) return Array.Empty<(DateTime, string, int)>();
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == {FluxLiteral.Quote(measurement)} and r._field == ""client_mac"")
  |> group(columns: [""device_mac""])
  |> window(every: 1h)
  |> distinct()
  |> count()
";
        var results = new List<(DateTime, string, int)>();
        await foreach (var record in QueryFluxAsync(flux, ct))
            if (record.GetStart() is { } start && record.GetValueByKey("device_mac") is string mac)
                results.Add((start.ToDateTimeUtc(), mac, (int)(AsDoubleOrNull(record.GetValue()) ?? 0)));
        return results;
    }

    /// <summary>
    /// Per interface per hour: the rise in input errors and in unicast packets received. Each port is
    /// its own series, so max minus min per window is the counter's rise (a reset reads as no rise).
    /// Two pushdown aggregates.
    /// </summary>
    public async Task<IReadOnlyList<(DateTime Hour, string DeviceMac, string IfName, double Errors, double Packets)>> QueryPortErrorRisesAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<(DateTime, string, string, double, double)>();
        async Task<Dictionary<(DateTime, string, string, string), double>> Agg(string fn)
        {
            var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"" and (r._field == ""errors_in"" or r._field == ""ucast_pkts_in""))
  |> aggregateWindow(every: 1h, fn: {fn}, createEmpty: false, timeSrc: ""_start"")
";
            var values = new Dictionary<(DateTime, string, string, string), double>();
            await foreach (var record in QueryFluxAsync(flux, ct))
            {
                var key = (ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow), record.GetValueByKey("device_mac") as string ?? "",
                    (record.GetValueByKey("if_name") as string ?? "") + "|" + (record.GetValueByKey("port_id") as string ?? ""), record.GetField() ?? "");
                if (AsDoubleOrNull(record.GetValue()) is { } v) values[key] = v;
            }
            return values;
        }
        var max = Agg("max");
        var min = Agg("min");
        await Task.WhenAll(max, min);
        return max.Result
            .Select(kv => (kv.Key, Rise: Math.Max(0, kv.Value - min.Result.GetValueOrDefault(kv.Key, kv.Value))))
            .GroupBy(x => (x.Key.Item1, x.Key.Item2, x.Key.Item3))
            .Select(g => (g.Key.Item1, g.Key.Item2, g.Key.Item3.Split('|')[0],
                g.Where(x => x.Key.Item4 == "errors_in").Sum(x => x.Rise),
                g.Where(x => x.Key.Item4 == "ucast_pkts_in").Sum(x => x.Rise)))
            .ToList();
    }

    // Not a pushdown shape (distinct needs the raw values), so callers keep it to two days or less.
    private async Task<List<(DateTime, string, int)>> RawWifiClientCountsAsync(DateTime from, DateTime to, TimeSpan window, CancellationToken ct)
    {
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"")
  |> filter(fn: (r) => r._field == ""client_mac"")
  |> group(columns: [""band""])
  |> window(every: {ToFluxDuration(window)})
  |> distinct()
  |> count()
";
        var results = new List<(DateTime, string, int)>();
        await foreach (var record in QueryFluxAsync(flux, ct))
            if (record.GetStart() is { } start)
                results.Add((start.ToDateTimeUtc(), record.GetValueByKey("band") as string ?? "", (int)(AsDoubleOrNull(record.GetValue()) ?? 0)));
        return results;
    }

    /// <summary>
    /// Query custom OID field values from device_health for a specific device.
    /// Returns a time series per field name.
    /// </summary>
    public async Task<Dictionary<string, List<(DateTime Time, double Value)>>> QueryCustomOidFieldsAsync(
        string deviceMac,
        IReadOnlyList<string> fieldNames,
        DateTime from,
        DateTime to,
        TimeSpan? aggregateWindow = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured || fieldNames.Count == 0)
            return new Dictionary<string, List<(DateTime, double)>>();

        var window = aggregateWindow ?? PickAggregateWindow(to - from);
        var mac = NormalizeMac(deviceMac);
        var fieldFilter = string.Join(" or ", fieldNames.Select(f => $"r._field == {FluxLiteral.Quote(f)}"));
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""device_health"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => {fieldFilter})
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false)
";
        var result = new Dictionary<string, List<(DateTime, double)>>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var field = record.GetValueByKey("_field")?.ToString();
            var value = AsDoubleOrNull(record.GetValueByKey("_value"));
            if (field == null || value == null) continue;
            if (!result.TryGetValue(field, out var list))
            {
                list = new List<(DateTime, double)>();
                result[field] = list;
            }
            list.Add((ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow), value.Value));
        }
        foreach (var list in result.Values) list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return result;
    }

    /// <summary>Raw device health query - no aggregation, pairs fields in C#.</summary>
    public async Task<IReadOnlyList<DeviceHealthPoint>> QueryDeviceHealthRawAsync(
        string deviceMac, DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<DeviceHealthPoint>();
        var mac = NormalizeMac(deviceMac);
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""device_health"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => r._field == ""cpu_percent"" or r._field == ""memory_used_percent"" or r._field == ""temperature_c"" or r._field == ""uptime_seconds"" or r._field == ""fan_speed_rpm"")
";
        var cpu = new Dictionary<long, double>();
        var mem = new Dictionary<long, double>();
        var temp = new Dictionary<long, double>();
        var uptime = new Dictionary<long, double>();
        var fan = new Dictionary<long, double>();
        var times = new Dictionary<long, DateTime>();

        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow);
            var field = record.GetValueByKey("_field") as string;
            var value = AsDoubleOrNull(record.GetValueByKey("_value"));
            if (value == null) continue;
            var key = time.Ticks;
            times[key] = time;
            if (field == "cpu_percent") cpu[key] = value.Value;
            else if (field == "memory_used_percent") mem[key] = value.Value;
            else if (field == "temperature_c") temp[key] = value.Value;
            else if (field == "uptime_seconds") uptime[key] = value.Value;
            else if (field == InfluxFieldNames.FanSpeedRpm) fan[key] = value.Value;
        }

        return times.Select(kv => new DeviceHealthPoint
        {
            Time = kv.Value,
            CpuPercent = cpu.TryGetValue(kv.Key, out var c) ? c : null,
            MemoryUsedPercent = mem.TryGetValue(kv.Key, out var m) ? m : null,
            TemperatureC = temp.TryGetValue(kv.Key, out var t) ? TemperatureScale.NormalizeCelsius(t) : null,
            UptimeSeconds = uptime.TryGetValue(kv.Key, out var u) ? (long?)u : null,
            FanSpeedRpm = fan.TryGetValue(kv.Key, out var f) ? (int?)f : null,
        }).OrderBy(p => p.Time).ToList();
    }

    /// <summary>Raw latency query by target type - no aggregation, pairs fields in C#.</summary>
    public async Task<IReadOnlyList<LatencyPoint>> QueryLatencyByTargetTypeRawAsync(
        MonitoringTargetType targetType, DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured) return Array.Empty<LatencyPoint>();
        var typeTag = targetType.ToString().ToLowerInvariant();
        var typeFilter = targetType == MonitoringTargetType.InternetService
            ? @"r.target_type == ""internetservice"" or r.target_type == ""wan"""
            : $@"r.target_type == {FluxLiteral.Quote(typeTag)}";
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""latency"")
  |> filter(fn: (r) => {typeFilter})
  |> filter(fn: (r) => r._field == ""rtt_avg_ms"" or r._field == ""loss_percent"")
";
        var rtt = new Dictionary<(string targetId, long ticks), double>();
        var loss = new Dictionary<(string targetId, long ticks), double>();
        var times = new Dictionary<(string targetId, long ticks), DateTime>();

        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var targetId = record.GetValueByKey("target_id") as string;
            if (string.IsNullOrEmpty(targetId)) continue;
            var time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow);
            var field = record.GetValueByKey("_field") as string;
            var value = AsDoubleOrNull(record.GetValueByKey("_value"));
            if (value == null) continue;
            var key = (targetId, time.Ticks);
            times[key] = time;
            if (field == "rtt_avg_ms") rtt[key] = value.Value;
            else if (field == "loss_percent") loss[key] = value.Value;
        }

        return times.Select(kv => new LatencyPoint
        {
            Time = kv.Value,
            RttAvgMs = rtt.TryGetValue(kv.Key, out var r) ? r : null,
            LossPercent = loss.TryGetValue(kv.Key, out var l) ? l : null,
        }).OrderBy(p => p.Time).ToList();
    }

    /// <summary>Time-series of RTT and loss for multiple monitoring targets, keyed by target_id.</summary>
    /// <param name="wanScope">Which WAN's points count; null reads every WAN, as it always did.</param>
    public async Task<Dictionary<string, List<LatencyPoint>>> QueryLatencyByTargetTypeAsync(
        MonitoringTargetType targetType,
        DateTime from,
        DateTime to,
        TimeSpan? aggregateWindow = null,
        LatencyWanScope? wanScope = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured) return new Dictionary<string, List<LatencyPoint>>();
        var window = aggregateWindow ?? PickAggregateWindow(to - from);
        var typeTag = targetType.ToString().ToLowerInvariant();
        // InternetService replaced Wan — old data has target_type=wan, new has internetservice.
        var typeFilter = targetType == MonitoringTargetType.InternetService
            ? @"r.target_type == ""internetservice"" or r.target_type == ""wan"""
            : $@"r.target_type == {FluxLiteral.Quote(typeTag)}";

        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""latency"")
  |> filter(fn: (r) => {typeFilter}){BuildWanScopeFilter(wanScope)}
  |> filter(fn: (r) => r._field == ""rtt_avg_ms"" or r._field == ""loss_percent"")
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false)
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new Dictionary<string, List<LatencyPoint>>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var targetId = record.GetValueByKey("target_id") as string;
            if (string.IsNullOrEmpty(targetId)) continue;
            if (!results.TryGetValue(targetId, out var list))
            {
                list = new List<LatencyPoint>();
                results[targetId] = list;
            }
            list.Add(new LatencyPoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                RttAvgMs = AsDoubleOrNull(record.GetValueByKey("rtt_avg_ms")),
                LossPercent = AsDoubleOrNull(record.GetValueByKey("loss_percent"))
            });
        }
        // InternetService queries include legacy target_type=wan data; InfluxDB returns
        // each tag series separately so merged lists may not be in chronological order.
        foreach (var list in results.Values)
            list.Sort((a, b) => a.Time.CompareTo(b.Time));
        return results;
    }

    /// <summary>
    /// Which WAN's latency series a group-level (target_type) read should return, expressed
    /// against the Influx <c>wan</c> tag. The tag is ABSENT on every point the primary path
    /// writes (single-WAN installs never emit it - additive-only schema), and carries
    /// <c>WanContext.InfluxWanTag</c> (the UniFi wan key, e.g. "wan2") on points probed
    /// through a WAN context. Null scope = no wan filter, today's behavior for every
    /// non-ISP-Health caller.
    /// </summary>
    /// <param name="IncludeUntagged">Include points with NO wan tag (the primary path's points).</param>
    /// <param name="WanTags">Tag values to include (a scoped WAN's key, plus any context display
    /// names that tagged its points before the stable-key tagging landed).</param>
    public sealed record LatencyWanScope(bool IncludeUntagged, IReadOnlyList<string> WanTags)
    {
        /// <summary>Scope for the primary WAN: untagged points, plus any contexts bound to it.</summary>
        public static LatencyWanScope Primary(IReadOnlyList<string>? primaryContextTags = null) =>
            new(true, primaryContextTags ?? Array.Empty<string>());

        /// <summary>Scope for a non-primary WAN: only points tagged with its wan-key/context tags.</summary>
        public static LatencyWanScope ForWan(IReadOnlyList<string> wanTags) => new(false, wanTags);
    }

    /// <summary>
    /// The Flux filter stage for a <see cref="LatencyWanScope"/>, or "" for no filter.
    ///
    /// Filter shape is deliberate - keep it a plain predicate the storage engine can push down:
    /// - Primary with no contexts: <c>not exists r.wan</c>. Tag ABSENCE, not empty-string - a
    ///   series that never wrote the tag has no "wan" column at all, so <c>r.wan == ""</c> would
    ///   match nothing (the comparison against the missing column is null and the row is dropped).
    /// - Non-primary: plain <c>r.wan == "..."</c> equality chain (indexed tag equality; series
    ///   without the tag simply never match). No regex, no client-side post-filtering.
    /// - Primary with contexts bound to the primary WAN (rare): the OR of both shapes, so a
    ///   primary probed both untagged (server default route) and through a primary context keeps
    ///   all its points.
    /// Do not "simplify" the absence check into an equality against "" - it changes matches, and
    /// the mixed OR shape is only emitted when primary-WAN contexts actually exist.
    /// </summary>
    internal static string BuildWanScopeFilter(LatencyWanScope? scope)
    {
        if (scope == null) return string.Empty;
        var clauses = new List<string>();
        if (scope.IncludeUntagged) clauses.Add("not exists r.wan");
        clauses.AddRange(scope.WanTags
            .Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.Ordinal)
            .Select(t => $@"r.wan == {FluxLiteral.Quote(t)}"));
        if (clauses.Count == 0)
            // A tags-only scope with no usable tag values can match nothing; emit an
            // always-false predicate rather than silently returning every WAN's data.
            return "\n  |> filter(fn: (r) => exists r.wan and not exists r.wan)";
        return $"\n  |> filter(fn: (r) => {string.Join(" or ", clauses)})";
    }

    /// <summary>
    /// Like QueryLatencyByTargetTypeAsync but also pivots max RTT and jitter, which the
    /// ISP Health scorer and congestion/step detectors need. Kept separate so existing
    /// chart callers keep the leaner LatencyPoint shape. <paramref name="wanScope"/>
    /// restricts the read to one WAN's series via the <c>wan</c> tag (see
    /// <see cref="LatencyWanScope"/>); null keeps today's unscoped read.
    /// </summary>
    public async Task<Dictionary<string, List<LatencySeriesPoint>>> QueryLatencyDetailByTargetTypeAsync(
        MonitoringTargetType targetType,
        DateTime from,
        DateTime to,
        TimeSpan? aggregateWindow = null,
        LatencyWanScope? wanScope = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured) return new Dictionary<string, List<LatencySeriesPoint>>();
        var window = aggregateWindow ?? PickAggregateWindow(to - from);
        var typeTag = targetType.ToString().ToLowerInvariant();
        var typeFilter = targetType == MonitoringTargetType.InternetService
            ? @"r.target_type == ""internetservice"" or r.target_type == ""wan"""
            : $@"r.target_type == {FluxLiteral.Quote(typeTag)}";

        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""latency"")
  |> filter(fn: (r) => {typeFilter}){BuildWanScopeFilter(wanScope)}
  |> filter(fn: (r) => r._field == ""rtt_avg_ms"" or r._field == ""rtt_max_ms"" or r._field == ""jitter_ms"" or r._field == ""loss_percent"")
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false)
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        // Per-query timing: the aggregate figure said the reads cost ~6.7s in-process while the same
        // queries run in ~1s from a shell on the same box, and neither the parser nor the CPU accounts
        // for the gap. Split it per query so one slow read cannot hide behind the others.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var parser = new LatencyDetailCsvParser();
        await QueryRawLinesAsync(flux, parser.ProcessLine, ct);
        var result = parser.Finish();
        _logger.LogDebug("Influx latency-detail read: {Type} in {Ms}ms, {Targets} target(s), {Points} point(s), window {Window}",
            targetType, sw.ElapsedMilliseconds, result.Count, result.Sum(kv => kv.Value.Count), ToFluxDuration(window));
        return result;
    }

    /// <summary>
    /// Per-window rtt/jitter/loss detail for a single target by its id - used to pull just the LAN
    /// gateway's loss for outage scoping without loading every fabric device's series.
    /// </summary>
    public async Task<List<LatencySeriesPoint>> QueryLatencyDetailByTargetIdAsync(
        string targetId,
        DateTime from,
        DateTime to,
        TimeSpan? aggregateWindow = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured) return new List<LatencySeriesPoint>();
        var window = aggregateWindow ?? PickAggregateWindow(to - from);
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""latency"")
  |> filter(fn: (r) => r.target_id == {FluxLiteral.Quote(targetId)})
  |> filter(fn: (r) => r._field == ""rtt_avg_ms"" or r._field == ""rtt_max_ms"" or r._field == ""jitter_ms"" or r._field == ""loss_percent"")
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false)
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var idParser = new LatencyDetailCsvParser();
        await QueryRawLinesAsync(flux, idParser.ProcessLine, ct);
        var byTarget = idParser.Finish();
        // Single target filter, but flatten defensively in case the pivot emits more than one key.
        var list = byTarget.Values.SelectMany(x => x).ToList();
        list.Sort((a, b) => a.Time.CompareTo(b.Time));
        return list;
    }

    public record LatencySeriesPoint
    {
        public required DateTime Time { get; init; }
        public double? RttAvgMs { get; init; }
        public double? RttMaxMs { get; init; }
        public double? JitterMs { get; init; }
        public double? LossPercent { get; init; }
    }

    /// <summary>Time-series of RTT and loss for a single monitoring target.</summary>
    public async Task<IReadOnlyList<LatencyPoint>> QueryLatencyAsync(
        string targetId,
        DateTime from,
        DateTime to,
        TimeSpan? aggregateWindow = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<LatencyPoint>();
        var window = aggregateWindow ?? PickAggregateWindow(to - from);
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""latency"")
  |> filter(fn: (r) => r.target_id == {FluxLiteral.Quote(targetId)})
  |> filter(fn: (r) => r._field == ""rtt_avg_ms"" or r._field == ""loss_percent"")
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false)
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new List<LatencyPoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            results.Add(new LatencyPoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                RttAvgMs = AsDoubleOrNull(record.GetValueByKey("rtt_avg_ms")),
                LossPercent = AsDoubleOrNull(record.GetValueByKey("loss_percent"))
            });
        }
        // Order on assembly: the Flux result is NOT globally ordered. pivot emits a separate table
        // whenever a row's field set differs, and those tables arrive after the main one - so an
        // interval where a device reported some fields but not others comes back at the END.
        results.Sort((a, b) => a.Time.CompareTo(b.Time));

        return results;
    }

    /// <summary>Per-SFP DDM time-series for a set of (device_mac, port_name) pairs.</summary>
    public async Task<Dictionary<string, List<SfpPoint>>> QuerySfpByModulesAsync(
        IReadOnlyList<(string DeviceMac, string PortName)> modules,
        DateTime from,
        DateTime to,
        TimeSpan? aggregateWindow = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured || modules.Count == 0) return new Dictionary<string, List<SfpPoint>>();
        // TimeSpan.Zero requests RAW (un-aggregated) points. ISP Health needs this so DDM read
        // artifacts (a single glitchy sample where RX dives and temperature jumps) stay isolated for
        // rejection - mean aggregation would smear a glitch into a bucket that defeats the filter.
        var raw = aggregateWindow == TimeSpan.Zero;
        var window = (aggregateWindow is null or { Ticks: 0 }) ? PickAggregateWindow(to - from) : aggregateWindow.Value;

        var macFilter = string.Join(" or ", modules.Select(m =>
            $@"(r.device_mac == {FluxLiteral.Quote(NormalizeMac(m.DeviceMac))} and r.port_name == {FluxLiteral.Quote(m.PortName)})"));

        var aggregateLine = raw ? "" : $@"  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false)
";
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""sfp"")
  |> filter(fn: (r) => {macFilter})
  |> filter(fn: (r) => r._field == ""rx_power_dbm"" or r._field == ""tx_power_dbm"" or r._field == ""temperature_c"" or r._field == ""voltage_v"")
{aggregateLine}  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new Dictionary<string, List<SfpPoint>>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var mac = record.GetValueByKey("device_mac") as string ?? "";
            var port = record.GetValueByKey("port_name") as string ?? "";
            var key = $"{mac}:{port}";
            if (!results.TryGetValue(key, out var list))
            {
                list = new List<SfpPoint>();
                results[key] = list;
            }
            list.Add(new SfpPoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                RxPowerDbm = AsDoubleOrNull(record.GetValueByKey("rx_power_dbm")),
                TxPowerDbm = AsDoubleOrNull(record.GetValueByKey("tx_power_dbm")),
                TemperatureC = AsDoubleOrNull(record.GetValueByKey("temperature_c")),
                VoltageV = AsDoubleOrNull(record.GetValueByKey("voltage_v"))
            });
        }

        // Order by time, because the Flux result is NOT globally ordered. pivot emits a separate
        // table whenever the row's field set differs, and those tables arrive after the main one - so
        // an interval where the module reported temperature and voltage but no optical power (an ONT
        // during an outage does exactly this) comes back at the END. The chart then drew forward to
        // now and jumped back to the outage, and only on temperature, since the trailing rows carry
        // no rx/tx to plot. QuerySfpPonByModulesAsync is already safe because BuildPonSeries orders
        // its own output.
        foreach (var list in results.Values)
            list.Sort((a, b) => a.Time.CompareTo(b.Time));

        return results;
    }

    /// <summary>One point of PON-layer stats, on the sfp measurement for an ONT attached to a module
    /// and on the ont measurement for a standalone one. Same fields either way, so one series builder serves both.
    /// Counters are cumulative; callers derive per-interval deltas.</summary>
    public class PonSeriesPoint
    {
        public DateTime Time { get; set; }
        public string? PonLinkStatus { get; set; }
        public string? PonLinkStatusPrev { get; set; }
        public long? OnuId { get; set; }
        public long? DsFecEnabled { get; set; }
        public long? UsFecEnabled { get; set; }
        public long? OnuResponseTime { get; set; }
        public long? SfpUptimeS { get; set; }
        public long? PloamElapsedMs { get; set; }
        public long? BipErrors { get; set; }
        public long? FecErrors { get; set; }
        public long? FecCorrectedWords { get; set; }
        public long? HecUncorrected { get; set; }
        public long? GemTxFrames { get; set; }
        public long? GemTxIdleFrames { get; set; }
        public long? GemRxFrames { get; set; }
        public long? GemRxIdleFrames { get; set; }
        public long? DsSuperframe { get; set; }
        public long? DsSuperframeSampled { get; set; }
        public long? GemRxBytes { get; set; }
        public double? OltLaunchPowerDbm { get; set; }
        public long? OdnClass { get; set; }
        public long? ReachExtender { get; set; }
        public double? PathLossDb { get; set; }
        public long? AllocTotal { get; set; }
        public double? BiasMa { get; set; }
        public double? BiasWarnHighMa { get; set; }
        public long? TransceiverAlarmCount { get; set; }
        public string? TransceiverAlarms { get; set; }
        public long? FecCorrectedBits { get; set; }
        public long? OmciRxFrames { get; set; }
        public long? MibDataSync { get; set; }
        public long? OmciUp { get; set; }
        public long? OmciServices { get; set; }
        public long? PloamRequestKey { get; set; }
        public long? PloamKeySwitch { get; set; }
        public long? PloamRangingTime { get; set; }
        public long? TrafficPirBytesPerSecond { get; set; }
        public long? TrafficCirBytesPerSecond { get; set; }
        public long? HostLinkUp { get; set; }
        public long? EqdBits { get; set; }
        public double? PonIdAgeSeconds { get; set; }
        public double? CpuBusySeconds { get; set; }
        public double? CpuTotalSeconds { get; set; }
        public double? OntTxPowerDbm { get; set; }
        public double? OntTemperatureC { get; set; }
        public long? GemTxBytes { get; set; }
        public long? UsBursts { get; set; }
        public long? UsDbru { get; set; }
        public double? O5Seconds { get; set; }
        public double? NotO5Seconds { get; set; }
        public long? O5Exits { get; set; }
        public long? LosEvents { get; set; }
        public double? LosSeconds { get; set; }
        public long? LofEvents { get; set; }
        public double? LofSeconds { get; set; }
        public long? OltDeactivations { get; set; }
        public long? BootCount { get; set; }
        public string? LastResetReason { get; set; }
        public long? GemRxDropped { get; set; }
        public long? AllocLost { get; set; }
        public long? HecCorrected { get; set; }
        public long? BwmapCorrected { get; set; }
        public long? BwmapUncorrected { get; set; }
        public long? LanLinkStatus { get; set; }
        public long? LanMode { get; set; }
        public long? LanRxFcsErrors { get; set; }
        public long? LanTxDropEvents { get; set; }
        public long? LanBufferOverflow { get; set; }
        public string? OltVendorId { get; set; }
        public string? RegistrationStatus { get; set; }
        public string? KeyExchangeStatus { get; set; }
        public string? FirmwareVersion { get; set; }
        public string? OltModel { get; set; }
        public string? OltVersion { get; set; }
        public bool? AesActive { get; set; }
        public long? GemPortsEncrypted { get; set; }
        /// <summary>GEM ports provisioned, the OMCI port included.</summary>
        public long? GemPorts { get; set; }
    }

    /// <summary>
    /// Supplemental PON-layer time-series for a set of (device_mac, port_name) pairs.
    /// Only modules with an attached ONT config have these fields; others return no rows.
    /// Aggregates with fn: last (counters are cumulative - mean would distort deltas).
    /// <paramref name="loadFieldsOnly"/> reads only what the PON load map needs.
    /// </summary>
    public async Task<Dictionary<string, List<PonSeriesPoint>>> QuerySfpPonByModulesAsync(
        IReadOnlyList<(string DeviceMac, string PortName)> modules,
        DateTime from,
        DateTime to,
        TimeSpan? aggregateWindow = null,
        CancellationToken ct = default,
        bool loadFieldsOnly = false)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured || modules.Count == 0) return new Dictionary<string, List<PonSeriesPoint>>();
        // TimeSpan.Zero requests RAW points, one per poll, as QueryOntAsync does.
        var raw = aggregateWindow == TimeSpan.Zero;
        var window = (aggregateWindow is null or { Ticks: 0 }) ? PickAggregateWindow(to - from) : aggregateWindow.Value;

        var macFilter = string.Join(" or ", modules.Select(m =>
            $@"(r.device_mac == {FluxLiteral.Quote(NormalizeMac(m.DeviceMac))} and r.port_name == {FluxLiteral.Quote(m.PortName)})"));

        var fieldFilter = loadFieldsOnly ? PonLoadFieldFilter : PonFieldFilter;
        var aggregateLine = raw ? "" : $@"  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: last, createEmpty: false)
";

        var flux = $@"
from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""sfp"")
  |> filter(fn: (r) => {macFilter})
  |> filter(fn: (r) => {fieldFilter})
{aggregateLine}  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new Dictionary<string, List<PonSeriesPoint>>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var mac = record.GetValueByKey("device_mac") as string ?? "";
            var port = record.GetValueByKey("port_name") as string ?? "";
            var key = $"{mac}:{port}";
            if (!results.TryGetValue(key, out var list))
            {
                list = new List<PonSeriesPoint>();
                results[key] = list;
            }
            var pon = ReadPonPoint(record, ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow));
            if (pon is not null) list.Add(pon);
        }
        // Order on assembly: the Flux result is NOT globally ordered. pivot emits a separate table
        // whenever a row's field set differs, and those tables arrive after the main one - so an
        // interval where a device reported some fields but not others comes back at the END.
        foreach (var series in results.Values)
            series.Sort((a, b) => a.Time.CompareTo(b.Time));

        return results;
    }

    /// <summary>
    /// One numeric field of one longterm device, as a mean per window: the Dashboard's access-network
    /// sparklines. Every matching series is merged, so a modem that writes the field under both
    /// network modes, or a module seen under two device types, still draws one line. Merged after the
    /// window aggregate, in C#: grouping first defeats storage pushdown.
    /// </summary>
    /// <param name="tags">Exact tag matches that pick the device, e.g. ("cm_id", "3").</param>
    /// <param name="excludeTags">Tag values to leave out, e.g. ("network_mode", "LTE") for a modem's NR leg.</param>
    public async Task<List<(DateTime Time, double Value)>> QueryFieldSeriesAsync(
        string measurement,
        IReadOnlyList<(string Tag, string Value)> tags,
        string field,
        DateTime from,
        DateTime to,
        TimeSpan window,
        IReadOnlyList<(string Tag, string Value)>? excludeTags = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured || tags.Count == 0) return new List<(DateTime, double)>();

        // device_mac is written normalized, so a caller's dashed or uppercase MAC is matched the same way.
        var tagFilter = string.Join(" and ", tags.Select(t =>
            $@"r.{SanitizeFluxIdentifier(t.Tag)} == {FluxLiteral.Quote(t.Tag == "device_mac" ? NormalizeMac(t.Value) : t.Value)}"));
        foreach (var t in excludeTags ?? [])
            tagFilter += $@" and r.{SanitizeFluxIdentifier(t.Tag)} != {FluxLiteral.Quote(t.Value)}";
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == {FluxLiteral.Quote(measurement)} and r._field == {FluxLiteral.Quote(field)})
  |> filter(fn: (r) => {tagFilter})
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false)
";
        var rows = new List<(DateTime Time, double Value)>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (AsDoubleOrNull(record.GetValue()) is double v && double.IsFinite(v)
                && record.GetTimeInDateTime() is DateTime t)
                rows.Add((ToUtc(t), v));
        }
        return MergeSeries(rows);
    }

    /// <summary>Window means of several series of one reading, merged into one: the mean per window, in time order.</summary>
    private static List<(DateTime Time, double Value)> MergeSeries(IEnumerable<(DateTime Time, double Value)> rows) =>
        rows.GroupBy(r => r.Time).Select(g => (g.Key, g.Average(r => r.Value))).OrderBy(r => r.Item1).ToList();

    /// <summary>
    /// Latency fields for a set of targets as per-target window means, one query for every Live View
    /// latency tile (Gateway, ISP, Transit; RTT and loss). Each target's vantages and WANs are merged
    /// after the window aggregate (grouping first defeats storage pushdown); combining targets the way
    /// a tile does is the caller's. Fast bucket, windows stamped at their start.
    /// </summary>
    public async Task<Dictionary<(string TargetId, string Field), List<(DateTime Time, double Value)>>> QueryTargetFieldSeriesAsync(
        IReadOnlyList<string> targetIds,
        IReadOnlyList<string> fields,
        DateTime from,
        DateTime to,
        TimeSpan window,
        CancellationToken ct = default)
    {
        var results = new Dictionary<(string TargetId, string Field), List<(DateTime Time, double Value)>>();
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured || targetIds.Count == 0 || fields.Count == 0) return results;

        var idFilter = string.Join(" or ", targetIds.Distinct(StringComparer.Ordinal)
            .Select(id => $@"r.target_id == {FluxLiteral.Quote(id)}"));
        var fieldFilter = string.Join(" or ", fields.Select(f => $@"r._field == {FluxLiteral.Quote(f)}"));
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""latency"" and ({fieldFilter}))
  |> filter(fn: (r) => {idFilter})
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false, timeSrc: ""_start"")
";
        var raw = new Dictionary<(string TargetId, string Field), List<(DateTime Time, double Value)>>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (AsDoubleOrNull(record.GetValue()) is not double v || !double.IsFinite(v)
                || record.GetTimeInDateTime() is not DateTime t) continue;
            var key = (record.GetValueByKey("target_id") as string ?? "", record.GetField() ?? "");
            if (!raw.TryGetValue(key, out var list)) raw[key] = list = new();
            list.Add((ToUtc(t), v));
        }
        foreach (var (key, list) in raw) results[key] = MergeSeries(list);
        return results;
    }

    /// <summary>
    /// Several device_health fields of one device as window means, one query for Live View's
    /// gateway CPU, memory, and temperature tiles. A device seen under two device types is merged
    /// after the window aggregate. Fast bucket.
    /// </summary>
    public async Task<Dictionary<string, List<(DateTime Time, double Value)>>> QueryDeviceHealthFieldSeriesAsync(
        string deviceMac,
        IReadOnlyList<string> fields,
        DateTime from,
        DateTime to,
        TimeSpan window,
        CancellationToken ct = default)
    {
        var results = new Dictionary<string, List<(DateTime Time, double Value)>>();
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured || string.IsNullOrEmpty(deviceMac) || fields.Count == 0) return results;

        var fieldFilter = string.Join(" or ", fields.Select(f => $@"r._field == {FluxLiteral.Quote(f)}"));
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""device_health"" and ({fieldFilter}))
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(NormalizeMac(deviceMac))})
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: mean, createEmpty: false)
";
        var raw = new Dictionary<string, List<(DateTime Time, double Value)>>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (AsDoubleOrNull(record.GetValue()) is not double v || !double.IsFinite(v)
                || record.GetTimeInDateTime() is not DateTime t) continue;
            var field = record.GetField() ?? "";
            if (!raw.TryGetValue(field, out var list)) raw[field] = list = new();
            list.Add((ToUtc(t), v));
        }
        foreach (var (field, list) in raw) results[field] = MergeSeries(list);
        return results;
    }
    /// <summary>A tag name for a Flux record member: letters, digits, and underscores only.</summary>
    private static string SanitizeFluxIdentifier(string name) =>
        new(name.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').ToArray());

    /// <summary>
    /// Query cellular modem signal metrics over time. Groups by modem_id + network_mode
    /// so LTE and NR5G are separate series (important for NSA dual-connectivity).
    /// Reads from the longterm bucket.
    /// </summary>
    public async Task<Dictionary<string, List<CellularPoint>>> QueryCellularAsync(
        DateTime from,
        DateTime to,
        string? modemId = null,
        TimeSpan? aggregateWindow = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured) return new Dictionary<string, List<CellularPoint>>();
        var window = aggregateWindow ?? PickAggregateWindow(to - from);

        var modemFilter = !string.IsNullOrEmpty(modemId)
            ? $@"|> filter(fn: (r) => r.modem_id == {FluxLiteral.Quote(modemId)})"
            : "";

        var flux = $@"
from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""cellular"")
  {modemFilter}
  |> filter(fn: (r) => r._field == ""rsrp"" or r._field == ""rsrq"" or r._field == ""snr"" or r._field == ""rssi"" or r._field == ""signal_quality"" or r._field == ""band"" or r._field == ""carrier"" or r._field == ""bandwidth_mhz"" or r._field == ""cell_id"" or r._field == ""roaming"" or r._field == ""software_version"" or r._field == ""host_version"" or r._field == ""module_vendor"" or r._field == ""module_model"")
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: last, createEmpty: false)
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new Dictionary<string, List<CellularPoint>>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var modemKey = record.GetValueByKey("modem_id") as string ?? "";
            var mode = record.GetValueByKey("network_mode") as string;
            var key = string.IsNullOrEmpty(mode) ? modemKey : $"{modemKey}:{mode}";

            if (!results.TryGetValue(key, out var list))
            {
                list = new List<CellularPoint>();
                results[key] = list;
            }
            list.Add(new CellularPoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                Rsrp = AsDoubleOrNull(record.GetValueByKey("rsrp")),
                Rsrq = AsDoubleOrNull(record.GetValueByKey("rsrq")),
                Snr = AsDoubleOrNull(record.GetValueByKey("snr")),
                Rssi = AsDoubleOrNull(record.GetValueByKey("rssi")),
                SignalQuality = AsIntOrNull(record.GetValueByKey("signal_quality")),
                NetworkMode = mode,
                Band = record.GetValueByKey("band") as string,
                Carrier = record.GetValueByKey("carrier") as string,
                BandwidthMhz = AsIntOrNull(record.GetValueByKey("bandwidth_mhz")),
                CellId = AsLongOrNull(record.GetValueByKey("cell_id")),
                IsRoaming = record.GetValueByKey("roaming") as bool?,
                SoftwareVersion = record.GetValueByKey("software_version") as string,
                HostVersion = record.GetValueByKey("host_version") as string,
                ModuleVendor = record.GetValueByKey("module_vendor") as string,
                ModuleModel = record.GetValueByKey("module_model") as string,
            });
        }
        // Order on assembly: the Flux result is NOT globally ordered. pivot emits a separate table
        // whenever a row's field set differs, and those tables arrive after the main one - so an
        // interval where a device reported some fields but not others comes back at the END.
        foreach (var series in results.Values)
            series.Sort((a, b) => a.Time.CompareTo(b.Time));

        return results;
    }

    /// <summary>
    /// Query cable modem aggregate metrics over a time range.
    /// Returns dict keyed by cm_id.
    /// </summary>
    public async Task<Dictionary<string, List<CmPoint>>> QueryCableModemAsync(
        DateTime from,
        DateTime to,
        string? cmId = null,
        TimeSpan? aggregateWindow = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured) return new Dictionary<string, List<CmPoint>>();
        var window = aggregateWindow ?? PickAggregateWindow(to - from);

        var cmFilter = !string.IsNullOrEmpty(cmId)
            ? $@"|> filter(fn: (r) => r.cm_id == {FluxLiteral.Quote(cmId)})"
            : "";

        var winDur = ToFluxDuration(window);
        var flux = $@"
gauges = from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""cable_modem"")
  {cmFilter}
  |> filter(fn: (r) => r._field == ""ds_power_avg_dbmv"" or r._field == ""ds_snr_avg_db"" or r._field == ""us_power_avg_dbmv"" or r._field == ""locked_ds_channels"" or r._field == ""locked_us_channels"")
  |> aggregateWindow(every: {winDur}, fn: last, createEmpty: false)

deltas = from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""cable_modem"")
  {cmFilter}
  |> filter(fn: (r) => r._field == ""correctables_delta"" or r._field == ""uncorrectables_delta"" or r._field == ""ofdm_correctables_delta"" or r._field == ""ofdm_uncorrectables_delta"")
  |> aggregateWindow(every: {winDur}, fn: sum, createEmpty: false)

union(tables: [gauges, deltas])
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new Dictionary<string, List<CmPoint>>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var key = record.GetValueByKey("cm_id") as string ?? "unknown";
            if (!results.TryGetValue(key, out var list))
            {
                list = new List<CmPoint>();
                results[key] = list;
            }
            list.Add(new CmPoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                DsPowerAvgDbmv = AsDoubleOrNull(record.GetValueByKey("ds_power_avg_dbmv")),
                DsSnrAvgDb = AsDoubleOrNull(record.GetValueByKey("ds_snr_avg_db")),
                UsPowerAvgDbmv = AsDoubleOrNull(record.GetValueByKey("us_power_avg_dbmv")),
                LockedDsChannels = AsIntOrNull(record.GetValueByKey("locked_ds_channels")),
                LockedUsChannels = AsIntOrNull(record.GetValueByKey("locked_us_channels")),
                CorrDelta = AsLongOrNull(record.GetValueByKey("correctables_delta")),
                UncorrDelta = AsLongOrNull(record.GetValueByKey("uncorrectables_delta")),
                OfdmCorrDelta = AsLongOrNull(record.GetValueByKey("ofdm_correctables_delta")),
                OfdmUncorrDelta = AsLongOrNull(record.GetValueByKey("ofdm_uncorrectables_delta")),
            });
        }
        // Order on assembly: the Flux result is NOT globally ordered. pivot emits a separate table
        // whenever a row's field set differs, and those tables arrive after the main one - so an
        // interval where a device reported some fields but not others comes back at the END.
        foreach (var series in results.Values)
            series.Sort((a, b) => a.Time.CompareTo(b.Time));

        return results;
    }

    /// <summary>
    /// Query Starlink terminal metrics over a time range.
    /// Returns dict keyed by starlink_id.
    /// </summary>
    public async Task<Dictionary<string, List<StarlinkPoint>>> QueryStarlinkAsync(
        DateTime from,
        DateTime to,
        string? starlinkId = null,
        TimeSpan? aggregateWindow = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured) return new Dictionary<string, List<StarlinkPoint>>();
        var window = aggregateWindow ?? PickAggregateWindow(to - from);

        var idFilter = !string.IsNullOrEmpty(starlinkId)
            ? $@"|> filter(fn: (r) => r.starlink_id == {FluxLiteral.Quote(starlinkId)})"
            : "";

        var winDur = ToFluxDuration(window);
        var flux = $@"
gauges = from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""starlink"")
  {idFilter}
  |> filter(fn: (r) => r._field == ""power_in_avg_w"" or r._field == ""ping_drop_rate_avg"" or r._field == ""fraction_obstructed"" or r._field == ""eth_speed_mbps"" or r._field == ""uptime_s"" or r._field == ""gps_sats"" or r._field == ""alignment_offset_deg"" or r._field == ""alert_count"")
  |> aggregateWindow(every: {winDur}, fn: last, createEmpty: false)

peaks = from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""starlink"")
  {idFilter}
  |> filter(fn: (r) => r._field == ""power_in_max_w"" or r._field == ""ping_drop_rate_max"")
  |> aggregateWindow(every: {winDur}, fn: max, createEmpty: false)

deltas = from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""starlink"")
  {idFilter}
  |> filter(fn: (r) => r._field == ""outage_count_delta"" or r._field == ""outage_seconds_delta"")
  |> aggregateWindow(every: {winDur}, fn: sum, createEmpty: false)

union(tables: [gauges, peaks, deltas])
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new Dictionary<string, List<StarlinkPoint>>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var key = record.GetValueByKey("starlink_id") as string ?? "unknown";
            if (!results.TryGetValue(key, out var list))
            {
                list = new List<StarlinkPoint>();
                results[key] = list;
            }
            list.Add(new StarlinkPoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                PowerInAvgW = AsDoubleOrNull(record.GetValueByKey("power_in_avg_w")),
                PowerInMaxW = AsDoubleOrNull(record.GetValueByKey("power_in_max_w")),
                PingDropRateAvg = AsDoubleOrNull(record.GetValueByKey("ping_drop_rate_avg")),
                PingDropRateMax = AsDoubleOrNull(record.GetValueByKey("ping_drop_rate_max")),
                FractionObstructed = AsDoubleOrNull(record.GetValueByKey("fraction_obstructed")),
                EthSpeedMbps = AsIntOrNull(record.GetValueByKey("eth_speed_mbps")),
                UptimeS = AsLongOrNull(record.GetValueByKey("uptime_s")),
                GpsSats = AsIntOrNull(record.GetValueByKey("gps_sats")),
                AlignmentOffsetDeg = AsDoubleOrNull(record.GetValueByKey("alignment_offset_deg")),
                OutageCountDelta = AsLongOrNull(record.GetValueByKey("outage_count_delta")),
                OutageSecondsDelta = AsDoubleOrNull(record.GetValueByKey("outage_seconds_delta")),
                AlertCount = AsIntOrNull(record.GetValueByKey("alert_count")),
            });
        }
        // Order on assembly: the Flux result is NOT globally ordered. pivot emits a separate table
        // whenever a row's field set differs, and those tables arrive after the main one - so an
        // interval where a device reported some fields but not others comes back at the END.
        foreach (var series in results.Values)
            series.Sort((a, b) => a.Time.CompareTo(b.Time));

        return results;
    }

    /// <summary>
    /// Query external ONT metrics over a time range.
    /// Returns dict keyed by ont_id. <paramref name="ponLoadOnly"/> reads only the PON fields the
    /// PON load map needs, and no DDM fields.
    /// </summary>
    public async Task<Dictionary<string, List<OntPoint>>> QueryOntAsync(
        DateTime from,
        DateTime to,
        string? ontId = null,
        TimeSpan? aggregateWindow = null,
        bool includePon = false,
        CancellationToken ct = default,
        bool ponLoadOnly = false)
    {
        if (ponLoadOnly) includePon = true;
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured) return new Dictionary<string, List<OntPoint>>();
        // TimeSpan.Zero requests RAW points so ISP Health gets per-poll FEC/BIP deltas comparable to
        // the alert spike threshold (aggregation would conflate several polls into one bucket).
        var raw = aggregateWindow == TimeSpan.Zero;
        var window = (aggregateWindow is null or { Ticks: 0 }) ? PickAggregateWindow(to - from) : aggregateWindow.Value;

        var ontFilter = !string.IsNullOrEmpty(ontId)
            ? $@"|> filter(fn: (r) => r.ont_id == {FluxLiteral.Quote(ontId)})"
            : "";

        var aggregateLine = raw ? "" : $@"  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: last, createEmpty: false)
";
        // The PON set is opt-in: ISP Health queries this raw and per-poll, and has no use for
        // 20-odd extra fields it would have to pull and parse on every evaluation.
        var ontFieldFilter = string.Join(" or ", new[]
        {
            "rx_power_dbm", "tx_power_dbm", "temperature_c", "voltage_v", "bias_ma",
            "fec_errors", "bip_errors", "pon_link_status", "link_uptime_seconds",
        }.Select(f => $@"r._field == {FluxLiteral.Quote(f)}")) + (includePon ? $" or {PonFieldFilter}" : "");
        if (ponLoadOnly) ontFieldFilter = PonLoadFieldFilter;
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""ont"")
  {ontFilter}
  |> filter(fn: (r) => {ontFieldFilter})
{aggregateLine}  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
";
        var results = new Dictionary<string, List<OntPoint>>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var key = record.GetValueByKey("ont_id") as string ?? "unknown";
            if (!results.TryGetValue(key, out var list))
            {
                list = new List<OntPoint>();
                results[key] = list;
            }
            list.Add(new OntPoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                RxPowerDbm = AsDoubleOrNull(record.GetValueByKey("rx_power_dbm")),
                TxPowerDbm = AsDoubleOrNull(record.GetValueByKey("tx_power_dbm")),
                TemperatureC = AsDoubleOrNull(record.GetValueByKey("temperature_c")),
                VoltageV = AsDoubleOrNull(record.GetValueByKey("voltage_v")),
                BiasMa = AsDoubleOrNull(record.GetValueByKey("bias_ma")),
                FecErrors = AsLongOrNull(record.GetValueByKey("fec_errors")),
                BipErrors = AsLongOrNull(record.GetValueByKey("bip_errors")),
                PonLinkStatus = record.GetValueByKey("pon_link_status") as string,
                LinkUptimeSeconds = AsLongOrNull(record.GetValueByKey("link_uptime_seconds")),
                PonType = record.GetValueByKey("pon_type") as string,
                OltVendor = record.GetValueByKey("olt_vendor") as string,
                OltModel = record.GetValueByKey("olt_model") as string,
                Pon = includePon
                    ? ReadPonPoint(record, ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow))
                    : null,
            });
        }
        // Order on assembly: the Flux result is NOT globally ordered. pivot emits a separate table
        // whenever a row's field set differs, and those tables arrive after the main one - so an
        // interval where a device reported some fields but not others comes back at the END.
        foreach (var series in results.Values)
            series.Sort((a, b) => a.Time.CompareTo(b.Time));

        return results;
    }

    /// <summary>
    /// Historical WiFi client snapshots for timeline mode on the 3D map. Filter by
    /// AP MAC (tag), optionally by band (tag) and by client MAC (field). Returns
    /// rows ordered by time.
    /// </summary>
    /// <summary>
    /// Client PHY-rate telemetry aggregated for the channel recommender: one row per AP, band,
    /// channel, signal band and day.
    /// </summary>
    public record ClientChannelRatePoint
    {
        public string? ApMac { get; init; }
        public string? Band { get; init; }
        public int Channel { get; init; }
        public int WidthMhz { get; init; }
        public int SignalBandDbm { get; init; }
        public DateTime Day { get; init; }
        public int WindowCount { get; init; }
        public double MeanTxRateMbps { get; init; }

        /// <summary>
        /// Mean rate per spatial stream per 20 MHz, set only when EVERY window in the bucket carried
        /// the client's stream count (the AP Agent path writes it; the console's does not).
        /// </summary>
        public double? NormalizedTxRateMbps { get; init; }
    }

    /// <summary>
    /// Throughput (bps, either direction) above which a window counts as carrying real traffic.
    /// Idle clients are the large majority of samples and their PHY rate decays toward the floor,
    /// so including them measures how busy the place was rather than what the channel can carry -
    /// on one radio it reversed which channel looked better.
    /// </summary>
    public const double ClientActiveThroughputBps = 50_000;

    /// <summary>Signal bucket width (dB) for matching like-for-like clients across channels.</summary>
    private const int SignalBandStepDb = 5;

    /// <summary>Aggregation window. See the pushdown notes on the query below before changing it.</summary>
    private const string ClientRateWindowEvery = "15m";

    /// <summary>
    /// Per-channel client PHY rates for the channel recommender. Returns an empty list when
    /// InfluxDB is not configured or the query fails, which the recommender treats as "no opinion".
    ///
    /// Two things in this Flux are load-bearing for performance, both measured on ~4.1M points per
    /// field over 90 days (the naive raw-pivot form of this query took 33s):
    ///
    /// 1. Each branch repeats its own full from/range/filter chain. Hoisting the common prefix into
    ///    a shared variable makes Flux materialize that node and read the entire measurement into
    ///    memory before windowing - it never finishes inside 45s. Do not "tidy up" the duplication.
    /// 2. toFloat() comes AFTER aggregateWindow on the channel branch. Ahead of it, the window
    ///    aggregate stops being pushed down into storage: 0.5s becomes 11.8s.
    ///
    /// The channel branch uses last(), never mean() - averaging ch 1 and ch 11 would yield ch 6,
    /// a real channel that was never in use.
    /// </summary>
    public async Task<IReadOnlyList<ClientChannelRatePoint>> QueryClientChannelRatesAsync(
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<ClientChannelRatePoint>();

        var flux = $@"import ""date""
import ""math""

means = from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"")
  |> filter(fn: (r) => r._field == ""tx_rate_kbps"" or r._field == ""tx_throughput_bps"" or r._field == ""rx_throughput_bps"" or r._field == ""signal_dbm"" or r._field == ""nss"")
  |> aggregateWindow(every: {ClientRateWindowEvery}, fn: mean, createEmpty: false)

chan = from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"")
  |> filter(fn: (r) => r._field == ""channel"" or r._field == ""channel_width"")
  |> aggregateWindow(every: {ClientRateWindowEvery}, fn: last, createEmpty: false)
  |> toFloat()

union(tables: [means, chan])
  |> pivot(rowKey: [""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.tx_rate_kbps and exists r.channel and exists r.channel_width and exists r.signal_dbm)
  |> filter(fn: (r) => (exists r.tx_throughput_bps and r.tx_throughput_bps > {ClientActiveThroughputBps}) or (exists r.rx_throughput_bps and r.rx_throughput_bps > {ClientActiveThroughputBps}))
  |> map(fn: (r) => ({{
      device_mac: r.device_mac,
      band: r.band,
      day: string(v: date.truncate(t: r._time, unit: 1d)),
      channel: int(v: r.channel),
      width: int(v: r.channel_width),
      signal_band: {SignalBandStepDb} * int(v: math.floor(x: r.signal_dbm / {SignalBandStepDb}.0)),
      tx_rate_mbps: r.tx_rate_kbps / 1000.0,
      normalized: if exists r.nss and r.nss >= 0.5 then 1 else 0,
      norm_rate_mbps: if exists r.nss and r.nss >= 0.5 then (r.tx_rate_kbps / 1000.0) / (math.round(x: r.nss) * (r.channel_width / 20.0)) else 0.0
  }}))
  |> group(columns: [""device_mac"", ""band"", ""channel"", ""width"", ""signal_band"", ""day""])
  |> reduce(fn: (r, accumulator) => ({{n: accumulator.n + 1, sum: accumulator.sum + r.tx_rate_mbps, norm_n: accumulator.norm_n + r.normalized, norm_sum: accumulator.norm_sum + r.norm_rate_mbps}}), identity: {{n: 0, sum: 0.0, norm_n: 0, norm_sum: 0.0}})
  |> map(fn: (r) => ({{device_mac: r.device_mac, band: r.band, channel: r.channel, width: r.width, signal_band: r.signal_band, day: r.day, n: r.n, mean_tx_rate_mbps: r.sum / float(v: r.n), norm_n: r.norm_n, mean_norm_rate_mbps: if r.norm_n > 0 then r.norm_sum / float(v: r.norm_n) else 0.0}}))
  |> group()";

        var results = new List<ClientChannelRatePoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var windows = (int)(AsDoubleOrNull(record.GetValueByKey("n")) ?? 0);
            if (windows <= 0) continue;
            DateTime.TryParse(record.GetValueByKey("day") as string, null,
                System.Globalization.DateTimeStyles.AdjustToUniversal, out var day);
            var normalizedWindows = (int)(AsDoubleOrNull(record.GetValueByKey("norm_n")) ?? 0);
            results.Add(new ClientChannelRatePoint
            {
                ApMac = record.GetValueByKey("device_mac") as string,
                Band = record.GetValueByKey("band") as string,
                Channel = (int)(AsDoubleOrNull(record.GetValueByKey("channel")) ?? 0),
                WidthMhz = (int)(AsDoubleOrNull(record.GetValueByKey("width")) ?? 0),
                SignalBandDbm = (int)(AsDoubleOrNull(record.GetValueByKey("signal_band")) ?? 0),
                Day = day,
                WindowCount = windows,
                MeanTxRateMbps = AsDoubleOrNull(record.GetValueByKey("mean_tx_rate_mbps")) ?? 0,
                NormalizedTxRateMbps = normalizedWindows == windows
                    ? AsDoubleOrNull(record.GetValueByKey("mean_norm_rate_mbps"))
                    : null,
            });
        }
        return results;
    }

    public record ClientThroughputPoint
    {
        public DateTime Time { get; init; }
        public string? ClientMac { get; init; }
        public double? TxThroughputBps { get; init; }
        public double? RxThroughputBps { get; init; }
        /// <summary>Connection stats - populated for wifi_client only; null for wired_client.</summary>
        public int? SignalDbm { get; init; }
        public long? TxRateKbps { get; init; }
        public long? RxRateKbps { get; init; }
        /// <summary>Raw band tag ("2.4ghz"/"5ghz"/"6ghz"); caller normalizes for display.</summary>
        public string? Band { get; init; }
        /// <summary>
        /// Device the client was attached to at this instant (device_mac tag): the AP for
        /// wifi_client, the switch for wired_client. Named for its original wireless use.
        /// </summary>
        public string? ApMac { get; init; }

        /// <summary>Switch port the client was on (port tag); wired_client only.</summary>
        public int? Port { get; init; }

        /// <summary>Client name as recorded at this instant; wired_client only.</summary>
        public string? ClientName { get; init; }
    }

    public async Task<IReadOnlyList<ClientThroughputPoint>> QueryAllClientThroughputAsync(
        string measurement,
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<ClientThroughputPoint>();
        // signal_dbm / tx_rate_kbps / rx_rate_kbps only exist on wifi_client, and client_name
        // only on wired_client; harmless to request either way (no rows match, columns come back
        // absent -> null). band, device_mac and port are tags and survive the pivot as columns.
        // A port-tagged wired row with no rate is kept: the console's per-client counters move
        // every few minutes, so a quiet wired client's only regular row is that one, and it is
        // what says the client was on the port at the instant.
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == {FluxLiteral.Quote(measurement)})
  |> filter(fn: (r) => r._field == ""tx_throughput_bps"" or r._field == ""rx_throughput_bps"" or r._field == ""client_mac"" or r._field == ""signal_dbm"" or r._field == ""tx_rate_kbps"" or r._field == ""rx_rate_kbps"" or r._field == ""client_name"" or r._field =~ /^backhaul_/)
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => (exists r.tx_throughput_bps and r.tx_throughput_bps > 0.0) or (exists r.rx_throughput_bps and r.rx_throughput_bps > 0.0) or exists r.signal_dbm or (exists r.port and exists r.client_mac) or exists r.backhaul_child_mac)";

        var results = new List<ClientThroughputPoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            results.Add(new ClientThroughputPoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                // A mesh backhaul point reads as its child's row: the maps key it by MAC and route it to the device node.
                ClientMac = record.GetValueByKey("client_mac") as string ?? record.GetValueByKey(InfluxFieldNames.BackhaulChildMac) as string,
                TxThroughputBps = AsDoubleOrNull(record.GetValueByKey("tx_throughput_bps")),
                RxThroughputBps = AsDoubleOrNull(record.GetValueByKey("rx_throughput_bps")),
                SignalDbm = (int?)(AsDoubleOrNull(record.GetValueByKey("signal_dbm")) ?? AsDoubleOrNull(record.GetValueByKey(InfluxFieldNames.BackhaulSignalDbm))),
                TxRateKbps = (long?)(AsDoubleOrNull(record.GetValueByKey("tx_rate_kbps")) ?? AsDoubleOrNull(record.GetValueByKey(InfluxFieldNames.BackhaulTxRateKbps))),
                RxRateKbps = (long?)(AsDoubleOrNull(record.GetValueByKey("rx_rate_kbps")) ?? AsDoubleOrNull(record.GetValueByKey(InfluxFieldNames.BackhaulRxRateKbps))),
                Band = record.GetValueByKey("band") as string,
                ApMac = record.GetValueByKey("device_mac") as string,
                Port = (int?)AsDoubleOrNull(record.GetValueByKey("port")),
                ClientName = record.GetValueByKey("client_name") as string,
            });
        }
        // Order on assembly: the Flux result is NOT globally ordered. pivot emits a separate table
        // whenever a row's field set differs, and those tables arrive after the main one - so an
        // interval where a device reported some fields but not others comes back at the END.
        results.Sort((a, b) => a.Time.CompareTo(b.Time));

        return results;
    }

    /// <summary>Bytes moved in one bucket, stated toward and away from the client.</summary>
    public record ByteUsagePoint(DateTime Time, long ToClientBytes, long FromClientBytes);

    // A port's counters can come from SNMP or, while SNMP is not reading the switch, from the
    // console's port_table, each in its own series. A delta spanning longer than this is one
    // series resuming across the other's stretch, and counting it would count that stretch
    // twice. Under SNMP's five-minute exclusion window, and the fallback's own hand-over gap.
    private const int HandoverGapSeconds = 240;

    // A rollup ranges a little before its hour so the hour's first delta has a prior point,
    // then keeps only the deltas that land inside the hour.
    private static readonly TimeSpan RollupLeadIn = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Stamped on every rollup point as <c>rollup_v</c>. Raised when the rollup's arithmetic
    /// changes, so <see cref="QueryLastUsageRollupHourAsync"/> can tell hours built the old way
    /// from hours built the new way and the rollup service re-rolls the old ones in place.
    /// 2: per-source differencing for wireless counters and zero-read rejection for ports.
    /// 3: the sample after a 32-bit read is dropped by the hc_counters flip, not by a speed cap.
    /// 4: Wi-Fi counters zero negative deltas instead of skipping them, so a roam-back counts.
    /// 5: Wi-Fi rows tag client_mac; before it, clients sharing a radio overwrote one another's hour.
    /// The port fall-detection rework deliberately shipped without a bump: re-rolling every
    /// site's history was not worth the load for LAN-only undercounts.
    /// </summary>
    public const int RollupVersion = 5;

    // A rollup row a reader may count: built at the current version. An hour rolled the old way
    // reads as empty until the rollup service rebuilds it (newest first, within minutes for a day),
    // which beats reading it inflated - and its tags can differ from the rebuilt row's, so an
    // overwrite alone would not retire it.
    private static readonly string RollupRowCurrent = $"exists r.rollup_v and r.rollup_v >= {RollupVersion}";

    // A wireless client's counters arrive from two pollers with two different counter bases: the
    // console's stat/sta and, where there is one, the AP Agent's station dump. Differencing them
    // in one series counts every switch between the two as traffic. tx_retries is written by the
    // AP Agent alone, so it tells the sources apart after the pivot; each source is differenced on
    // its own, and the reader takes the agent's figure wherever the agent wrote one.
    private const string WifiCounterSourceFields = @"or r._field == ""tx_retries""";
    private const string WifiCounterSourceColumn =
        @"|> map(fn: (r) => ({r with src: if exists r.tx_retries then ""agent"" else ""console""}))";

    // Wi-Fi byte counters reset on every association (a roam zeroes them on the new AP, and a
    // roam-back zeroes them again while the old AP's series sat at billions). nonNegative: true
    // skips the reset AND waits for the counter to climb past the old high-water mark, silently
    // dropping all traffic in between. Zeroing negatives instead counts every positive delta
    // including the ones after a roam-back.
    private const string WifiDeltaZeroNeg =
        @"|> map(fn: (r) => ({r with tx_bytes: if r.tx_bytes < 0 then 0 else r.tx_bytes, rx_bytes: if r.rx_bytes < 0 then 0 else r.rx_bytes}))";

    // A port's counter can read zero for one sample (an SNMP glitch the rate calculator already
    // withholds a rate for). Differenced, the drop is discarded and the recovery counts the whole
    // counter as traffic, so zero readings are left out before differencing.
    private const string PortCounterSamples = @"exists r.bytes_in and exists r.bytes_out and r.bytes_in > 0 and r.bytes_out > 0";

    // A port counter only falls on an artifact (stray 32-bit read, reset, stale re-read), never on
    // traffic - so fallen samples are removed before differencing and the delta across them is real.
    // Never cap deltas by magnitude instead: real deltas past 2^32 exist (11.7 GB/poll measured).
    private const string PortDropCounterFalls = @"|> duplicate(column: ""bytes_in"", as: ""fall_in"")
  |> duplicate(column: ""bytes_out"", as: ""fall_out"")
  |> difference(columns: [""fall_in"", ""fall_out""], keepFirst: true)
  |> filter(fn: (r) => not (exists r.fall_in and (r.fall_in < 0 or r.fall_out < 0)))";

    /// <summary>
    /// A wireless client's bytes per bucket from its own cumulative counters: tx_bytes is what the
    /// access point sent it, rx_bytes what it sent. The counters restart on every association, and
    /// a roam moves the series to another access point, so the points are merged across series and
    /// a drop counts as a fresh counter rather than a negative delta.
    /// </summary>
    public async Task<IReadOnlyList<ByteUsagePoint>> QueryWifiClientByteUsageAsync(
        string clientMac,
        DateTime from,
        DateTime to,
        TimeSpan bucket,
        CancellationToken ct = default)
    {
        if (!IsConfigured || IsEmptyRange(from, to)) return Array.Empty<ByteUsagePoint>();
        var mac = NormalizeMac(clientMac);
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"")
  |> filter(fn: (r) => r._field == ""client_mac"" or r._field == ""tx_bytes"" or r._field == ""rx_bytes"" {WifiCounterSourceFields})
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => r.client_mac == {FluxLiteral.Quote(mac)} and exists r.tx_bytes and exists r.rx_bytes)
  {WifiCounterSourceColumn}
  |> group(columns: [""src""])
  |> sort(columns: [""_time""])
  |> difference(columns: [""tx_bytes"", ""rx_bytes""])
  {WifiDeltaZeroNeg}
  |> truncateTimeColumn(unit: {ToFluxDuration(bucket)})
  |> group(columns: [""_time"", ""src""])
  |> reduce(fn: (r, accumulator) => ({{to: accumulator.to + r.tx_bytes, from: accumulator.from + r.rx_bytes}}), identity: {{to: 0, from: 0}})
  |> group()
  |> sort(columns: [""_time""])";
        return await ReadByteUsageAsync(flux, ct);
    }

    /// <summary>
    /// A switch port's bytes per bucket: bytes_out is what the port sent the client, bytes_in what
    /// the client sent. These are the port's counters, so anything else behind the same port is
    /// counted too. Several interface names for one port are summed per bucket.
    /// </summary>
    public async Task<IReadOnlyList<ByteUsagePoint>> QueryPortByteUsageAsync(
        string deviceMac,
        IReadOnlyCollection<string> ifNames,
        DateTime from,
        DateTime to,
        TimeSpan bucket,
        CancellationToken ct = default)
    {
        if (!IsConfigured || IsEmptyRange(from, to) || ifNames.Count == 0) return Array.Empty<ByteUsagePoint>();
        var mac = NormalizeMac(deviceMac);
        var ifFilter = string.Join(" or ", ifNames.Select(n => $@"r.if_name == {FluxLiteral.Quote(n)}"));
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => {ifFilter})
  |> filter(fn: (r) => r._field == ""bytes_in"" or r._field == ""bytes_out"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => {PortCounterSamples})
  |> group(columns: [""if_name"", ""port_id"", ""direction""])
  |> sort(columns: [""_time""])
  {PortDropCounterFalls}
  |> difference(nonNegative: true, columns: [""bytes_in"", ""bytes_out""], keepFirst: true)
  |> elapsed(unit: 1s)
  |> filter(fn: (r) => r.elapsed <= {HandoverGapSeconds})
  |> fill(column: ""bytes_in"", value: 0)
  |> fill(column: ""bytes_out"", value: 0)
  |> truncateTimeColumn(unit: {ToFluxDuration(bucket)})
  |> group(columns: [""_time""])
  |> reduce(fn: (r, accumulator) => ({{to: accumulator.to + r.bytes_out, from: accumulator.from + r.bytes_in}}), identity: {{to: 0, from: 0}})
  |> group()
  |> sort(columns: [""_time""])";
        return await ReadByteUsageAsync(flux, ct);
    }

    /// <summary>
    /// Reads per-bucket totals. Wireless rows arrive once per counter source (<c>src</c>); a bucket
    /// the AP Agent covered takes the agent's figure alone, since the console's stray samples land
    /// in the same minutes and would count the WAN part twice. Buckets it did not cover keep the
    /// console's. Port rows carry no source and pass through.
    /// </summary>
    private async Task<IReadOnlyList<ByteUsagePoint>> ReadByteUsageAsync(string flux, CancellationToken ct)
    {
        var buckets = new Dictionary<DateTime, (long AgentTo, long AgentFrom, long OtherTo, long OtherFrom, bool Agent)>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var time = record.GetTimeInDateTime();
            if (time == null) continue;
            var t = ToUtc(time.Value);
            var to = (long)(AsDoubleOrNull(record.GetValueByKey("to")) ?? 0);
            var from = (long)(AsDoubleOrNull(record.GetValueByKey("from")) ?? 0);
            var agent = record.GetValueByKey("src") as string == "agent";
            buckets.TryGetValue(t, out var b);
            buckets[t] = agent
                ? (b.AgentTo + to, b.AgentFrom + from, b.OtherTo, b.OtherFrom, true)
                : (b.AgentTo, b.AgentFrom, b.OtherTo + to, b.OtherFrom + from, b.Agent);
        }
        return buckets
            .Select(kv => kv.Value.Agent
                ? new ByteUsagePoint(kv.Key, kv.Value.AgentTo, kv.Value.AgentFrom)
                : new ByteUsagePoint(kv.Key, kv.Value.OtherTo, kv.Value.OtherFrom))
            .OrderBy(p => p.Time)
            .ToList();
    }

    // ---- Hourly per-client usage rollup (longterm bucket) ----
    //
    // client_mac is a field, so reading one client's bytes over a long range scans every client's
    // points in it. The rollup runs the delta once per hour for every client and writes one point
    // per client per hour to the longterm bucket, as added fields on the existing measurements:
    // wifi_client carries tx_bytes_1h / rx_bytes_1h (same frame as tx_bytes: AP to client),
    // interface_counters carries bytes_in_1h / bytes_out_1h. Written at the hour start, so a re-run
    // overwrites rather than double counts. A Wi-Fi row tags client_mac (a field in the raw rows):
    // every client on one radio shares that timestamp, so without the tag they are one point.

    /// <summary>Rolls one hour of every wireless client's counters into the longterm bucket.</summary>
    public async Task<int> RollupWifiClientUsageHourAsync(RollupUnit unit, CancellationToken ct = default)
    {
        ThrowIfCannotRoll();
        var hourStart = unit.Start;
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(hourStart - RollupLeadIn)}, stop: {ToFluxInstant(hourStart.AddHours(1))})
  |> filter(fn: (r) => r._measurement == ""wifi_client"")
  |> filter(fn: (r) => r._field == ""client_mac"" or r._field == ""tx_bytes"" or r._field == ""rx_bytes"" {WifiCounterSourceFields})
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.client_mac and exists r.tx_bytes and exists r.rx_bytes)
  {WifiCounterSourceColumn}
  |> group(columns: [""client_mac"", ""src""])
  |> sort(columns: [""_time""])
  |> difference(columns: [""tx_bytes"", ""rx_bytes""])
  {WifiDeltaZeroNeg}
  |> filter(fn: (r) => r._time >= {ToFluxInstant(hourStart)})
  |> reduce(fn: (r, accumulator) => ({{to: accumulator.to + r.tx_bytes, from: accumulator.from + r.rx_bytes, device_mac: r.device_mac, band: r.band}}), identity: {{to: 0, from: 0, device_mac: """", band: """"}})
  |> group()";
        var written = 0;
        foreach (var (mac, total) in await ReadClientTotalsBySourceAsync(flux, ct, refusalThrows: true))
        {
            if (total.ToClientBytes == 0 && total.FromClientBytes == 0) continue;
            var point = PointData.Measurement("wifi_client")
                .Tag("device_mac", total.DeviceMac ?? "")
                .Tag("band", total.Band ?? "")
                .Tag("client_mac", mac)
                .Field("tx_bytes_1h", total.ToClientBytes)
                .Field("rx_bytes_1h", total.FromClientBytes)
                .Field("rollup_v", (long)RollupVersion)
                .Timestamp(hourStart.ToUniversalTime(), WritePrecision.Ns);
            Enqueue(point, longterm: true);
            written++;
        }
        return written;
    }

    private sealed record SourcedClientTotal(string ClientMac, long ToClientBytes, long FromClientBytes, string? DeviceMac, string? Band);

    /// <summary>
    /// Per-client totals from rows that arrive once per counter source. A client the AP Agent
    /// wrote for takes the agent's total alone - the console's stray samples overlap it and would
    /// count the WAN part twice; a client only the console wrote for keeps the console's.
    /// </summary>
    private async Task<Dictionary<string, SourcedClientTotal>> ReadClientTotalsBySourceAsync(string flux, CancellationToken ct, bool refusalThrows = false)
    {
        var agent = new Dictionary<string, SourcedClientTotal>(StringComparer.OrdinalIgnoreCase);
        var console = new Dictionary<string, SourcedClientTotal>(StringComparer.OrdinalIgnoreCase);
        await foreach (var record in QueryFluxAsync(flux, ct, refusalThrows))
        {
            var mac = NormalizeMac(record.GetValueByKey("client_mac") as string ?? "");
            if (mac.Length == 0) continue;
            var row = new SourcedClientTotal(mac,
                (long)(AsDoubleOrNull(record.GetValueByKey("to")) ?? 0),
                (long)(AsDoubleOrNull(record.GetValueByKey("from")) ?? 0),
                record.GetValueByKey("device_mac") as string,
                record.GetValueByKey("band") as string);
            var into = record.GetValueByKey("src") as string == "agent" ? agent : console;
            into[mac] = into.TryGetValue(mac, out var prior)
                ? row with { ToClientBytes = prior.ToClientBytes + row.ToClientBytes, FromClientBytes = prior.FromClientBytes + row.FromClientBytes }
                : row;
        }
        foreach (var (mac, row) in console) agent.TryAdd(mac, row);
        return agent;
    }

    /// <summary>Rolls one hour of every switch port's counters into the longterm bucket.</summary>
    public async Task<int> RollupPortUsageHourAsync(RollupUnit unit, CancellationToken ct = default)
    {
        ThrowIfCannotRoll();
        var hourStart = unit.Start;
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(hourStart - RollupLeadIn)}, stop: {ToFluxInstant(hourStart.AddHours(1))})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r._field == ""bytes_in"" or r._field == ""bytes_out"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => {PortCounterSamples})
  |> group(columns: [""device_mac"", ""if_name"", ""port_id"", ""direction""])
  |> sort(columns: [""_time""])
  {PortDropCounterFalls}
  |> difference(nonNegative: true, columns: [""bytes_in"", ""bytes_out""], keepFirst: true)
  |> elapsed(unit: 1s)
  |> filter(fn: (r) => r.elapsed <= {HandoverGapSeconds} and r._time >= {ToFluxInstant(hourStart)})
  |> fill(column: ""bytes_in"", value: 0)
  |> fill(column: ""bytes_out"", value: 0)
  |> reduce(fn: (r, accumulator) => ({{in_: accumulator.in_ + r.bytes_in, out: accumulator.out + r.bytes_out}}), identity: {{in_: 0, out: 0}})
  |> group()";
        var written = 0;
        await foreach (var record in QueryFluxAsync(flux, ct, refusalThrows: true))
        {
            var deviceMac = record.GetValueByKey("device_mac") as string;
            var ifName = record.GetValueByKey("if_name") as string;
            if (string.IsNullOrEmpty(deviceMac) || string.IsNullOrEmpty(ifName)) continue;
            var bytesIn = (long)(AsDoubleOrNull(record.GetValueByKey("in_")) ?? 0);
            var bytesOut = (long)(AsDoubleOrNull(record.GetValueByKey("out")) ?? 0);
            if (bytesIn == 0 && bytesOut == 0) continue;
            var point = PointData.Measurement("interface_counters")
                .Tag("device_mac", deviceMac)
                .Tag("if_name", ifName)
                .Tag("port_id", record.GetValueByKey("port_id") as string ?? "")
                .Tag("direction", record.GetValueByKey("direction") as string ?? "")
                .Field("bytes_in_1h", bytesIn)
                .Field("bytes_out_1h", bytesOut)
                .Field("rollup_v", (long)RollupVersion)
                .Timestamp(hourStart.ToUniversalTime(), WritePrecision.Ns);
            Enqueue(point, longterm: true);
            written++;
        }
        return written;
    }

    /// <summary>
    /// The start of the newest hour the rollup has written, or null when it never has. With
    /// <paramref name="minVersion"/>, only hours built at that <see cref="RollupVersion"/> or later
    /// count, so hours rolled the old way read as not rolled and get rebuilt.
    /// </summary>
    public async Task<DateTime?> QueryLastUsageRollupHourAsync(int minVersion = 0, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket)) return null;
        var flux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: -400d)
  |> filter(fn: (r) => r._measurement == ""wifi_client"" or r._measurement == ""interface_counters"")
  {RollupHourFilter(minVersion)}
  |> keep(columns: [""_time""])
  |> group()
  |> max(column: ""_time"")";
        await foreach (var record in QueryFluxAsync(flux, ct, refusalThrows: true))
        {
            var t = record.GetTimeInDateTime();
            if (t != null) return ToUtc(t.Value);
        }
        return null;
    }

    private static string RollupHourFilter(int minVersion) => minVersion > 0
        ? $@"|> filter(fn: (r) => r._field == ""rollup_v"" and r._value >= {minVersion})"
        : @"|> filter(fn: (r) => r._field == ""tx_bytes_1h"" or r._field == ""bytes_out_1h"")";

    /// <summary>Start of the earliest hour with a usage rollup point (at <paramref name="minVersion"/> or later), or null when none has been written.</summary>
    public async Task<DateTime?> QueryFirstUsageRollupHourAsync(int minVersion = 0, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket)) return null;
        var flux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: -400d)
  |> filter(fn: (r) => r._measurement == ""wifi_client"" or r._measurement == ""interface_counters"")
  {RollupHourFilter(minVersion)}
  |> keep(columns: [""_time""])
  |> group()
  |> min(column: ""_time"")";
        await foreach (var record in QueryFluxAsync(flux, ct, refusalThrows: true))
        {
            var t = record.GetTimeInDateTime();
            if (t != null) return ToUtc(t.Value);
        }
        return null;
    }

    /// <summary>
    /// Whether the current-version rollup reaches back to <paramref name="at"/>: a row within the
    /// hour after it. The rollup fills contiguously newest first, so this answers what
    /// <see cref="QueryFirstUsageRollupHourAsync"/> would without scanning its whole history.
    /// </summary>
    public async Task<bool> UsageRollupReachesAsync(DateTime at, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket)) return false;
        var flux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(at)}, stop: {ToFluxInstant(at.AddHours(1).AddSeconds(1))})
  |> filter(fn: (r) => r._measurement == ""wifi_client"" or r._measurement == ""interface_counters"")
  {RollupHourFilter(RollupVersion)}
  |> keep(columns: [""_time""])
  |> group()
  |> limit(n: 1)";
        await foreach (var _ in QueryFluxAsync(flux, ct))
            return true;
        return false;
    }

    /// <summary>A wireless client's rolled-up bytes per hour from the longterm bucket.</summary>
    public async Task<IReadOnlyList<ByteUsagePoint>> QueryWifiClientUsageRollupAsync(
        string clientMac, DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket)) return Array.Empty<ByteUsagePoint>();
        var mac = NormalizeMac(clientMac);
        var flux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"" and r.client_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => r._field == ""tx_bytes_1h"" or r._field == ""rx_bytes_1h"" or r._field == ""rollup_v"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.tx_bytes_1h and {RollupRowCurrent})
  |> group(columns: [""_time""])
  |> reduce(fn: (r, accumulator) => ({{to: accumulator.to + r.tx_bytes_1h, from: accumulator.from + r.rx_bytes_1h}}), identity: {{to: 0, from: 0}})
  |> group()
  |> sort(columns: [""_time""])";
        return await ReadByteUsageAsync(flux, ct);
    }

    /// <summary>A switch port's rolled-up bytes per hour from the longterm bucket, interfaces summed.</summary>
    public async Task<IReadOnlyList<ByteUsagePoint>> QueryPortUsageRollupAsync(
        string deviceMac, IReadOnlyCollection<string> ifNames, DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket) || ifNames.Count == 0) return Array.Empty<ByteUsagePoint>();
        var mac = NormalizeMac(deviceMac);
        var ifFilter = string.Join(" or ", ifNames.Select(n => $@"r.if_name == {FluxLiteral.Quote(n)}"));
        var flux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => {ifFilter})
  |> filter(fn: (r) => r._field == ""bytes_in_1h"" or r._field == ""bytes_out_1h"" or r._field == ""rollup_v"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.bytes_in_1h and exists r.bytes_out_1h and {RollupRowCurrent})
  |> group(columns: [""_time""])
  |> reduce(fn: (r, accumulator) => ({{to: accumulator.to + r.bytes_out_1h, from: accumulator.from + r.bytes_in_1h}}), identity: {{to: 0, from: 0}})
  |> group()
  |> sort(columns: [""_time""])";
        return await ReadByteUsageAsync(flux, ct);
    }

    // ---- Site-wide usage reads (Bandwidth Hogs) ----
    // The per-client queries above scan the whole measurement anyway (client_mac is a field, so
    // nothing prunes by client), so answering for every client at once costs the same scan.

    /// <summary>One client's bytes over a window, stated toward and away from the client.</summary>
    public sealed record ClientByteTotal(string ClientMac, long ToClientBytes, long FromClientBytes);

    /// <summary>One switch interface's bytes over a window: bytes_out toward the client, bytes_in from it.</summary>
    public sealed record PortByteTotal(string DeviceMac, string IfName, long ToClientBytes, long FromClientBytes);

    /// <summary>
    /// Rolled-up totals with the newest hour the rollup had written (where to top up from) and the
    /// oldest (whether the window's start is covered at all - a rebuild in progress rolls newest
    /// first, and totals over its uncovered early hours are silently low, not empty).
    /// </summary>
    public sealed record UsageRollup<T>(IReadOnlyList<T> Totals, DateTime? LastHour, DateTime? FirstHour);

    /// <summary>A client seen on a switch port over a window, and how many points said so.</summary>
    public sealed record WiredPortOccupant(string DeviceMac, int Port, string ClientMac, int Samples, string? ClientIp, string? ClientName);

    /// <summary>Every wireless client's bytes over a window from the live counters, merged across
    /// access points the way <see cref="QueryWifiClientByteUsageAsync"/> does for one client.</summary>
    public async Task<IReadOnlyList<ClientByteTotal>> QueryAllWifiClientByteUsageAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured || IsEmptyRange(from, to)) return Array.Empty<ClientByteTotal>();
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"")
  |> filter(fn: (r) => r._field == ""client_mac"" or r._field == ""tx_bytes"" or r._field == ""rx_bytes"" {WifiCounterSourceFields})
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.client_mac and exists r.tx_bytes and exists r.rx_bytes)
  {WifiCounterSourceColumn}
  |> group(columns: [""client_mac"", ""src""])
  |> sort(columns: [""_time""])
  |> difference(columns: [""tx_bytes"", ""rx_bytes""])
  {WifiDeltaZeroNeg}
  |> reduce(fn: (r, accumulator) => ({{to: accumulator.to + r.tx_bytes, from: accumulator.from + r.rx_bytes}}), identity: {{to: 0, from: 0}})
  |> group()";
        return (await ReadClientTotalsBySourceAsync(flux, ct)).Values
            .Select(t => new ClientByteTotal(t.ClientMac, t.ToClientBytes, t.FromClientBytes))
            .ToList();
    }

    /// <summary>Every wireless client's rolled-up bytes from the longterm bucket.</summary>
    public async Task<UsageRollup<ClientByteTotal>> QueryAllWifiClientUsageRollupAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket))
            return new UsageRollup<ClientByteTotal>(Array.Empty<ClientByteTotal>(), null, null);
        var flux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"")
  |> filter(fn: (r) => r._field == ""client_mac"" or r._field == ""tx_bytes_1h"" or r._field == ""rx_bytes_1h"" or r._field == ""rollup_v"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.client_mac and exists r.tx_bytes_1h and exists r.rx_bytes_1h and {RollupRowCurrent})
  |> group(columns: [""client_mac""])
  |> reduce(fn: (r, accumulator) => ({{to: accumulator.to + r.tx_bytes_1h, from: accumulator.from + r.rx_bytes_1h}}), identity: {{to: 0, from: 0}})
  |> group()";
        var totals = await ReadClientTotalsAsync(flux, ct);
        var (first, last) = totals.Count == 0 ? (null, null) : await RollupHourSpanAsync("wifi_client", "tx_bytes_1h", from, to, ct);
        return new UsageRollup<ClientByteTotal>(totals, last, first);
    }

    /// <summary>Every switch interface's bytes over a window from the live counters, one row per
    /// interface. Sub-interfaces come back too; a caller deciding what a port carried drops them.</summary>
    public async Task<IReadOnlyList<PortByteTotal>> QueryAllPortByteUsageAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured || IsEmptyRange(from, to)) return Array.Empty<PortByteTotal>();
        // Per-field, no pivot: this is the one query that reads EVERY interface's samples, and
        // pivoting millions of raw rows to pair the two fields doubled its cost. The guards work
        // per field, which also recovers one-directional flows the paired both-nonzero guard
        // silently dropped (WOL ports, AP sub-interfaces). Stray guard: same fall detection as
        // PortDropCounterFalls (a delta cap ate real multi-gig deltas; a rate ceiling passed a
        // real 32-bit recovery on a gigabit port).
        // One sample a minute per interface before differencing: a site polling ports every two
        // seconds hands this half a million points per field for a two-hour top-up, and a total
        // over a window needs only the endpoints. Costs the opening minute of each interface
        // (the bytes before its first kept sample), a few tenths of a percent on a day.
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r._field == ""bytes_in"" or r._field == ""bytes_out"")
  |> aggregateWindow(every: 1m, fn: last, createEmpty: false)
  |> filter(fn: (r) => r._value > 0)
  |> duplicate(column: ""_value"", as: ""fall"")
  |> difference(columns: [""fall""], keepFirst: true)
  |> filter(fn: (r) => not (exists r.fall and r.fall < 0))
  |> difference(nonNegative: true)
  |> elapsed(unit: 1s)
  |> filter(fn: (r) => r.elapsed <= {HandoverGapSeconds})
  |> group(columns: [""device_mac"", ""if_name"", ""_field""])
  |> sum()
  |> group()
  |> pivot(rowKey:[""device_mac"", ""if_name""], columnKey: [""_field""], valueColumn: ""_value"")";
        return await ReadPortTotalsAsync(flux, "bytes_out", "bytes_in", ct);
    }

    /// <summary>Every switch interface's rolled-up bytes from the longterm bucket.</summary>
    public async Task<UsageRollup<PortByteTotal>> QueryAllPortUsageRollupAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket))
            return new UsageRollup<PortByteTotal>(Array.Empty<PortByteTotal>(), null, null);
        var flux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r._field == ""bytes_in_1h"" or r._field == ""bytes_out_1h"" or r._field == ""rollup_v"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.bytes_in_1h and exists r.bytes_out_1h and {RollupRowCurrent})
  |> group(columns: [""device_mac"", ""if_name""])
  |> reduce(fn: (r, accumulator) => ({{in_: accumulator.in_ + r.bytes_in_1h, out: accumulator.out + r.bytes_out_1h}}), identity: {{in_: 0, out: 0}})
  |> group()";
        var totals = await ReadPortTotalsAsync(flux, "out", "in_", ct);
        var (first, last) = totals.Count == 0 ? (null, null) : await RollupHourSpanAsync("interface_counters", "bytes_out_1h", from, to, ct);
        return new UsageRollup<PortByteTotal>(totals, last, first);
    }

    /// <summary>
    /// Who sat on which switch port over a window, from port-tagged <c>wired_client</c> points, with
    /// a sample count per client so a caller can tell the port's regular from a passer-by. Ports
    /// that saw several clients are all returned; deciding what that means is the caller's.
    /// </summary>
    public async Task<IReadOnlyList<WiredPortOccupant>> QueryWiredPortOccupantsAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<WiredPortOccupant>();
        // A long window scans weeks of 30-second samples just to learn who sat where. Fifteen-
        // minute presence blocks answer the same question at a fraction of the read, and keep
        // the sample counts proportional for the regular-vs-passer-by call.
        var decimate = to - from > TimeSpan.FromHours(6)
            ? "\n  |> aggregateWindow(every: 15m, fn: last, createEmpty: false)"
            : "";
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wired_client"")
  |> filter(fn: (r) => exists r.port)
  |> filter(fn: (r) => r._field == ""client_mac"" or r._field == ""client_ip"" or r._field == ""client_name""){decimate}
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.client_mac)";
        var counts = new Dictionary<(string Device, int Port, string Client), (int Samples, string? Ip, string? Name)>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var device = NormalizeMac(record.GetValueByKey("device_mac") as string ?? "");
            var client = NormalizeMac(record.GetValueByKey("client_mac") as string ?? "");
            if (device.Length == 0 || client.Length == 0) continue;
            if (!int.TryParse(record.GetValueByKey("port") as string, out var port) || port <= 0) continue;
            var key = (device, port, client);
            counts.TryGetValue(key, out var seen);
            counts[key] = (seen.Samples + 1,
                record.GetValueByKey("client_ip") as string ?? seen.Ip,
                record.GetValueByKey("client_name") as string ?? seen.Name);
        }
        return counts.Select(kv => new WiredPortOccupant(kv.Key.Device, kv.Key.Port, kv.Key.Client, kv.Value.Samples, kv.Value.Ip, kv.Value.Name)).ToList();
    }

    /// <summary>A wired client's newest port-tagged sighting: the console's own placement at that time.</summary>
    public sealed record WiredPortSighting(string DeviceMac, int Port, string ClientMac, DateTime LastSeen, string? ClientIp, string? ClientName);

    /// <summary>
    /// The newest sighting of every (switch, port, client) triple over a window, from the
    /// port-tagged <c>wired_client</c> points. Decimated to fifteen-minute blocks past six hours,
    /// the same read the occupant query makes: "when was this client last placed here" needs no
    /// better than that.
    /// </summary>
    public async Task<IReadOnlyList<WiredPortSighting>> QueryWiredPortSightingsAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<WiredPortSighting>();
        var decimate = to - from > TimeSpan.FromHours(6)
            ? "\n  |> aggregateWindow(every: 15m, fn: last, createEmpty: false)"
            : "";
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wired_client"")
  |> filter(fn: (r) => exists r.port)
  |> filter(fn: (r) => r._field == ""client_mac"" or r._field == ""client_ip"" or r._field == ""client_name""){decimate}
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.client_mac)
  |> group(columns: [""device_mac"", ""port"", ""client_mac""])
  |> last(column: ""_time"")
  |> group()";
        var result = new List<WiredPortSighting>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var device = NormalizeMac(record.GetValueByKey("device_mac") as string ?? "");
            var client = NormalizeMac(record.GetValueByKey("client_mac") as string ?? "");
            if (device.Length == 0 || client.Length == 0) continue;
            if (!int.TryParse(record.GetValueByKey("port") as string, out var port) || port <= 0) continue;
            var time = record.GetTimeInDateTime();
            if (time == null) continue;
            result.Add(new WiredPortSighting(device, port, client, ToUtc(time.Value),
                record.GetValueByKey("client_ip") as string,
                record.GetValueByKey("client_name") as string));
        }
        return result;
    }

    /// <summary>
    /// The switch port one wired client held most over a window, from its port-tagged
    /// <c>wired_client</c> points, or null when it has none. The client is a field, so this reads
    /// the window's points; callers keep the window to days, not weeks.
    /// </summary>
    public async Task<(string DeviceMac, int Port)?> QueryWiredClientPortAsync(
        string clientMac, DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured) return null;
        var mac = NormalizeMac(clientMac);
        if (mac.Length == 0) return null;
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wired_client"")
  |> filter(fn: (r) => exists r.port)
  |> filter(fn: (r) => r._field == ""client_mac"" and r._value == {FluxLiteral.Quote(mac)})
  |> group(columns: [""device_mac"", ""port""])
  |> count()";
        (string Device, int Port, long Samples)? best = null;
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var device = NormalizeMac(record.GetValueByKey("device_mac") as string ?? "");
            if (device.Length == 0) continue;
            if (!int.TryParse(record.GetValueByKey("port") as string, out var port) || port <= 0) continue;
            var samples = AsDoubleOrNull(record.GetValueByKey("_value")) is { } n ? (long)n : 0;
            if (best == null || samples > best.Value.Samples)
                best = (device, port, samples);
        }
        return best is { } b ? (b.Device, b.Port) : null;
    }

    private async Task<IReadOnlyList<ClientByteTotal>> ReadClientTotalsAsync(string flux, CancellationToken ct)
    {
        var results = new List<ClientByteTotal>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var mac = NormalizeMac(record.GetValueByKey("client_mac") as string ?? "");
            if (mac.Length == 0) continue;
            results.Add(new ClientByteTotal(mac,
                (long)(AsDoubleOrNull(record.GetValueByKey("to")) ?? 0),
                (long)(AsDoubleOrNull(record.GetValueByKey("from")) ?? 0)));
        }
        return results;
    }

    /// <summary>Sums the reduce rows per interface: the live query keeps port_id and direction in its
    /// group key, so one interface can arrive as several rows.</summary>
    private async Task<IReadOnlyList<PortByteTotal>> ReadPortTotalsAsync(string flux, string toColumn, string fromColumn, CancellationToken ct)
    {
        var totals = new Dictionary<(string, string), (long To, long From)>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var device = NormalizeMac(record.GetValueByKey("device_mac") as string ?? "");
            var ifName = record.GetValueByKey("if_name") as string ?? "";
            if (device.Length == 0 || ifName.Length == 0) continue;
            var key = (device, ifName);
            totals.TryGetValue(key, out var sum);
            totals[key] = (sum.To + (long)(AsDoubleOrNull(record.GetValueByKey(toColumn)) ?? 0),
                sum.From + (long)(AsDoubleOrNull(record.GetValueByKey(fromColumn)) ?? 0));
        }
        return totals.Select(kv => new PortByteTotal(kv.Key.Item1, kv.Key.Item2, kv.Value.To, kv.Value.From)).ToList();
    }

    /// <summary>The newest hour a rollup field carries in the window, or null when it carries none.</summary>
    private async Task<DateTime?> LatestRollupHourAsync(string measurement, string field, DateTime from, DateTime to, CancellationToken ct)
    {
        var (_, last) = await RollupHourSpanAsync(measurement, field, from, to, ct);
        return last;
    }

    /// <summary>The oldest and newest hours a rollup field carries in the window; nulls when none.</summary>
    private async Task<(DateTime? First, DateTime? Last)> RollupHourSpanAsync(string measurement, string field, DateTime from, DateTime to, CancellationToken ct)
    {
        var flux = $@"span = from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == {FluxLiteral.Quote(measurement)} and r._field == ""rollup_v"" and r._value >= {RollupVersion})
  |> keep(columns: [""_time"", ""_value""])
  |> group()
  |> sort(columns: [""_time""])
span |> first() |> yield(name: ""first"")
span |> last() |> yield(name: ""last"")";
        DateTime? first = null, last = null;
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var t = record.GetTimeInDateTime();
            if (t == null) continue;
            var utc = ToUtc(t.Value);
            if (record.GetValueByKey("result") as string == "first") first = utc;
            else last = utc;
        }
        return (first, last);
    }

    public async Task<IReadOnlyList<ClientThroughputPoint>> QueryClientThroughputAsync(
        string measurement,
        string clientMac,
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<ClientThroughputPoint>();
        var mac = NormalizeMac(clientMac);
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == {FluxLiteral.Quote(measurement)})
  |> filter(fn: (r) => r._field == ""tx_throughput_bps"" or r._field == ""rx_throughput_bps"" or r._field == ""client_mac"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => r.client_mac == {FluxLiteral.Quote(mac)})";

        var results = new List<ClientThroughputPoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            results.Add(new ClientThroughputPoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                TxThroughputBps = AsDoubleOrNull(record.GetValueByKey("tx_throughput_bps")),
                RxThroughputBps = AsDoubleOrNull(record.GetValueByKey("rx_throughput_bps")),
            });
        }
        // Order on assembly: the Flux result is NOT globally ordered. pivot emits a separate table
        // whenever a row's field set differs, and those tables arrive after the main one - so an
        // interval where a device reported some fields but not others comes back at the END.
        results.Sort((a, b) => a.Time.CompareTo(b.Time));

        return results;
    }

    /// <summary>One window of a client's throughput, toward (tx) and from (rx) the client: the mean of
    /// its samples and the highest one. Raw, not smoothed: a smoothed peak flattens the short
    /// downloads and speed tests the peak exists to show.</summary>
    public sealed record ThroughputWindowPoint(DateTime Time, double TxMeanBps, double RxMeanBps, double TxPeakBps, double RxPeakBps);

    /// <summary>
    /// One client's throughput per window from <c>wifi_client</c> or <c>wired_client</c>, mean and peak.
    /// client_mac is a field, so the pivot that pairs a reading with its client must run before any
    /// aggregation. A first read of the client_mac field alone finds the series (AP and band, or
    /// switch) the client was on, and the pivot runs over those only: several times faster than
    /// pivoting the whole measurement on a busy site. A point with no rate is an idle client: zero.
    /// </summary>
    public async Task<IReadOnlyList<ThroughputWindowPoint>> QueryClientThroughputWindowsAsync(
        string measurement, string clientMac, DateTime from, DateTime to, TimeSpan window, CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<ThroughputWindowPoint>();
        var mac = NormalizeMac(clientMac);
        var range = $"range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})";
        var seriesFlux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> {range}
  |> filter(fn: (r) => r._measurement == {FluxLiteral.Quote(measurement)} and r._field == ""client_mac"")
  |> filter(fn: (r) => r._value == {FluxLiteral.Quote(mac)})
  |> first()
  |> keep(columns: [""device_mac"", ""band""])";
        var series = new HashSet<string>();
        await foreach (var record in QueryFluxAsync(seriesFlux, ct))
        {
            if (record.GetValueByKey("device_mac") is not string device || device.Length == 0) continue;
            series.Add(record.GetValueByKey("band") is string band && band.Length > 0
                ? $@"(r.device_mac == {FluxLiteral.Quote(device)} and r.band == {FluxLiteral.Quote(band)})"
                : $@"r.device_mac == {FluxLiteral.Quote(device)}");
        }
        if (series.Count == 0) return Array.Empty<ThroughputWindowPoint>();

        // Not experimental.unpivot: user InfluxDB versions vary. Flux shares the pivoted base
        // between the four branches, so this costs about one pass.
        var every = ToFluxDuration(window);
        var flux = $@"base = from(bucket: {FluxLiteral.Quote(_bucket)})
  |> {range}
  |> filter(fn: (r) => r._measurement == {FluxLiteral.Quote(measurement)})
  |> filter(fn: (r) => {string.Join(" or ", series)})
  |> filter(fn: (r) => r._field == ""tx_throughput_bps"" or r._field == ""rx_throughput_bps"" or r._field == ""client_mac"")
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => r.client_mac == {FluxLiteral.Quote(mac)})
  |> group()
tx = base |> map(fn: (r) => ({{_time: r._time, _value: if exists r.tx_throughput_bps then float(v: r.tx_throughput_bps) else 0.0}}))
rx = base |> map(fn: (r) => ({{_time: r._time, _value: if exists r.rx_throughput_bps then float(v: r.rx_throughput_bps) else 0.0}}))
union(tables: [
  tx |> aggregateWindow(every: {every}, fn: mean, createEmpty: false, timeSrc: ""_start"") |> set(key: ""s"", value: ""tx_mean""),
  tx |> aggregateWindow(every: {every}, fn: max, createEmpty: false, timeSrc: ""_start"") |> set(key: ""s"", value: ""tx_max""),
  rx |> aggregateWindow(every: {every}, fn: mean, createEmpty: false, timeSrc: ""_start"") |> set(key: ""s"", value: ""rx_mean""),
  rx |> aggregateWindow(every: {every}, fn: max, createEmpty: false, timeSrc: ""_start"") |> set(key: ""s"", value: ""rx_max"")])";
        return await ReadThroughputWindowsAsync(flux, ct);
    }

    /// <summary>
    /// A switch port's rates per window, mean and peak, stated toward (out) and from (in) the client.
    /// Aggregated straight off the tag filter, so storage does the windowing. The port's interface
    /// names and its SNMP and console series are alternative sources for one link, so where two
    /// cover the same window the larger reading stands rather than their sum.
    ///
    /// Each window is capped at the link's speed (its highest speed_bps there). A rate is a counter
    /// delta over the poll interval, and a switch that refreshes its counters slower than the poll
    /// stores single samples well past line rate. Wi-Fi rates need no cap: none exceeds its PHY.
    ///
    /// A switch's counters can refresh once a minute, so a window can hold reads of the port and no
    /// rate. It takes the next rate, which averages the time since the counters last changed.
    /// </summary>
    public async Task<IReadOnlyList<ThroughputWindowPoint>> QueryInterfaceRateWindowsAsync(
        string deviceMac, IReadOnlyCollection<string> ifNames, DateTime from, DateTime to, TimeSpan window, CancellationToken ct = default)
    {
        if (!IsConfigured || ifNames.Count == 0) return Array.Empty<ThroughputWindowPoint>();
        var mac = NormalizeMac(deviceMac);
        var ifFilter = string.Join(" or ", ifNames.Select(n => $@"r.if_name == {FluxLiteral.Quote(n)}"));
        var every = ToFluxDuration(window);
        var port = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"" and r.device_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => {ifFilter})";
        var flux = $@"base = {port}
  |> filter(fn: (r) => r._field == ""rate_out_bps"" or r._field == ""rate_in_bps"")
speed = {port}
  |> filter(fn: (r) => r._field == ""speed_bps"")
union(tables: [
  base |> aggregateWindow(every: {every}, fn: mean, createEmpty: false, timeSrc: ""_start"") |> map(fn: (r) => ({{r with s: if r._field == ""rate_out_bps"" then ""tx_mean"" else ""rx_mean""}})),
  base |> aggregateWindow(every: {every}, fn: max, createEmpty: false, timeSrc: ""_start"") |> map(fn: (r) => ({{r with s: if r._field == ""rate_out_bps"" then ""tx_max"" else ""rx_max""}})),
  speed |> aggregateWindow(every: {every}, fn: max, createEmpty: false, timeSrc: ""_start"") |> map(fn: (r) => ({{r with s: ""cap"", _value: float(v: r._value)}}))])";
        return await ReadThroughputWindowsAsync(flux, ct, window);
    }

    /// <summary>Assembles rows tagged <c>s</c> = tx_mean / tx_max / rx_mean / rx_max into one point
    /// per window. Several rows for one window and statistic (alternative series) keep the largest.
    /// A <c>cap</c> row (link speed) bounds the window's figures; a window without one is uncapped.
    /// With <paramref name="fillWindow"/>, see <see cref="AssembleThroughputWindows"/>.</summary>
    private async Task<IReadOnlyList<ThroughputWindowPoint>> ReadThroughputWindowsAsync(
        string flux, CancellationToken ct, TimeSpan? fillWindow = null)
    {
        var byTime = new Dictionary<DateTime, double[]>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var time = record.GetTimeInDateTime();
            var value = AsDoubleOrNull(record.GetValueByKey("_value"));
            if (time == null || value == null) continue;
            var slot = (record.GetValueByKey("s") as string) switch
            {
                "tx_mean" => 0,
                "rx_mean" => 1,
                "tx_max" => 2,
                "rx_max" => 3,
                "cap" => 4,
                _ => -1
            };
            if (slot < 0) continue;
            var t = ToUtc(time.Value);
            // [5] marks a window that has a rate at all.
            if (!byTime.TryGetValue(t, out var v)) byTime[t] = v = new double[6];
            v[slot] = Math.Max(v[slot], value.Value);
            if (slot < 4) v[5] = 1;
        }
        return AssembleThroughputWindows(byTime, fillWindow);
    }

    /// <summary>The longest a rate reaches back over windows that read the port and found its counters
    /// unchanged. Past it the port was down or idle, and the windows stay empty.</summary>
    private static readonly TimeSpan MaxRateReach = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Windows of [tx_mean, rx_mean, tx_max, rx_max, link speed, has a rate] to points in time order.
    /// With <paramref name="fillWindow"/>, a window with link speed but no rate takes the next rate, up
    /// to <see cref="MaxRateReach"/> back. Never across a window with no reads: nothing was recorded there.
    /// </summary>
    internal static IReadOnlyList<ThroughputWindowPoint> AssembleThroughputWindows(
        Dictionary<DateTime, double[]> byTime, TimeSpan? fillWindow)
    {
        if (fillWindow is { } window)
        {
            DateTime? following = null, ratedAt = null;
            foreach (var t in byTime.Keys.OrderByDescending(k => k).ToList())
            {
                var v = byTime[t];
                if (v[5] > 0) ratedAt = t;
                else if (ratedAt is { } r && following - t == window && r - t <= MaxRateReach)
                {
                    Array.Copy(byTime[r], v, 4);
                    v[5] = 1;
                }
                else ratedAt = null;
                following = t;
            }
        }
        double Cap(double[] v, int i) => v[4] > 0 ? Math.Min(v[i], v[4]) : v[i];
        return byTime.Where(kv => kv.Value[5] > 0)
            .OrderBy(kv => kv.Key)
            .Select(kv => new ThroughputWindowPoint(kv.Key, Cap(kv.Value, 0), Cap(kv.Value, 1), Cap(kv.Value, 2), Cap(kv.Value, 3)))
            .ToList();
    }

    public async Task<IReadOnlyList<WifiClientHistoryPoint>> QueryWifiClientHistoryAsync(
        string apMac,
        string? band,
        string? clientMac,
        DateTime from,
        DateTime to,
        TimeSpan? aggregateWindow = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<WifiClientHistoryPoint>();
        var window = aggregateWindow ?? PickAggregateWindow(to - from);
        var ap = NormalizeMac(apMac);

        var fluxBuilder = new System.Text.StringBuilder();
        fluxBuilder.AppendLine($@"from(bucket: {FluxLiteral.Quote(_bucket)})");
        fluxBuilder.AppendLine($@"  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})");
        fluxBuilder.AppendLine($@"  |> filter(fn: (r) => r._measurement == ""wifi_client"")");
        fluxBuilder.AppendLine($@"  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(ap)})");
        if (!string.IsNullOrEmpty(band))
            fluxBuilder.AppendLine($@"  |> filter(fn: (r) => r.band == {FluxLiteral.Quote(band.ToLowerInvariant())})");
        // The fields we want pivoted into one row per timestamp.
        fluxBuilder.AppendLine(@"  |> filter(fn: (r) => r._field == ""signal_dbm"" or r._field == ""tx_throughput_bps"" or r._field == ""rx_throughput_bps"" or r._field == ""tx_rate_kbps"" or r._field == ""rx_rate_kbps"" or r._field == ""client_mac"")");
        fluxBuilder.AppendLine($@"  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: last, createEmpty: false)");
        fluxBuilder.AppendLine(@"  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")");
        // client_mac is a field (cardinality control), so post-filter after pivot.
        if (!string.IsNullOrEmpty(clientMac))
        {
            var c = NormalizeMac(clientMac);
            fluxBuilder.AppendLine($@"  |> filter(fn: (r) => r.client_mac == {FluxLiteral.Quote(c)})");
        }

        var results = new List<WifiClientHistoryPoint>();
        await foreach (var record in QueryFluxAsync(fluxBuilder.ToString(), ct))
        {
            results.Add(new WifiClientHistoryPoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                Band = record.GetValueByKey("band") as string ?? string.Empty,
                ClientMac = record.GetValueByKey("client_mac") as string,
                SignalDbm = AsDoubleOrNull(record.GetValueByKey("signal_dbm")),
                TxThroughputBps = AsDoubleOrNull(record.GetValueByKey("tx_throughput_bps")),
                RxThroughputBps = AsDoubleOrNull(record.GetValueByKey("rx_throughput_bps")),
                TxRateKbps = (long?)AsDoubleOrNull(record.GetValueByKey("tx_rate_kbps")),
                RxRateKbps = (long?)AsDoubleOrNull(record.GetValueByKey("rx_rate_kbps"))
            });
        }
        return results;
    }

    /// <summary>
    /// One wifi_client row, pivoted. The agent-only fields are carried so the caller can tell which
    /// source wrote the row: the console's stat/sta reports none of them.
    ///
    /// The counter fields are CUMULATIVE as stored, unlike the console report's per-bucket deltas,
    /// so they are a source marker here rather than something to chart directly.
    /// </summary>
    public record WifiClientSamplePoint
    {
        public required DateTime Time { get; init; }
        /// <summary>Access point the client was on (device_mac tag).</summary>
        public string? ApMac { get; init; }
        /// <summary>Raw band tag ("2.4ghz"/"5ghz"/"6ghz").</summary>
        public string? Band { get; init; }
        public string? ClientMac { get; init; }

        /// <summary>Seconds since this access point last heard from the client. Absent on older points.</summary>
        public long? IdleSeconds { get; init; }

        public double? SignalDbm { get; init; }
        public double? NoiseDbm { get; init; }
        /// <summary>Signal-to-noise ratio in dB, which is what the access point calls RSSI.</summary>
        public int? Rssi { get; init; }
        public long? TxRateKbps { get; init; }
        public long? RxRateKbps { get; init; }
        /// <summary>Measured access point to client throughput, where the point carried one.</summary>
        public double? TxThroughputBps { get; init; }
        /// <summary>Measured client to access point throughput, where the point carried one.</summary>
        public double? RxThroughputBps { get; init; }
        public int? Channel { get; init; }
        public int? ChannelWidth { get; init; }
        public int? Satisfaction { get; init; }
        /// <summary>Why satisfaction is below 100, as UniFi's bitmask. Absent on older points.</summary>
        public int? SatisfactionReason { get; init; }
        /// <summary>The AP's per-reason scores, comma-joined; only while one is below 100.</summary>
        public string? SatisfactionSubscores { get; init; }
        public int? Nss { get; init; }
        public int? Ccq { get; init; }
        public long? TxRetries { get; init; }
        public long? TxAttempts { get; init; }
        public double? LatencyAvgMs { get; init; }
    }

    private const string WifiClientSampleFields = @"r._field == ""client_mac"" or r._field == ""signal_dbm"" or r._field == ""noise_dbm"" or r._field == ""rssi"" or r._field == ""tx_rate_kbps"" or r._field == ""rx_rate_kbps"" or r._field == ""tx_throughput_bps"" or r._field == ""rx_throughput_bps"" or r._field == ""channel"" or r._field == ""channel_width"" or r._field == ""satisfaction"" or r._field == ""satisfaction_reason"" or r._field == ""satisfaction_subscores"" or r._field == ""nss"" or r._field == ""ccq"" or r._field == ""tx_retries"" or r._field == ""tx_attempts"" or r._field == ""latency_avg_ms"" or r._field == ""idle_seconds""";

    /// <summary>
    /// Raw wifi_client rows, for one client or for every client on the site. Rows come back unreduced:
    /// which row is newest, and which source wrote it, are both the caller's judgment.
    ///
    /// For live state and other short ranges only. A client's history over hours goes through
    /// <see cref="QueryWifiClientPresenceAsync"/> and <see cref="QueryWifiClientSlicesAsync"/>, which
    /// read only the radios that held it. Leave <paramref name="clientMac"/> null for the whole site.
    /// </summary>
    public async Task<IReadOnlyList<WifiClientSamplePoint>> QueryWifiClientSamplesAsync(
        string? clientMac,
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<WifiClientSamplePoint>();

        // client_mac is a field rather than a tag (cardinality control), so the pivot is what makes
        // a row readable at all, and filtering on a client can only happen after it.
        var builder = new System.Text.StringBuilder();
        builder.AppendLine($@"from(bucket: {FluxLiteral.Quote(_bucket)})");
        builder.AppendLine($@"  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})");
        builder.AppendLine(@"  |> filter(fn: (r) => r._measurement == ""wifi_client"")");
        builder.AppendLine($@"  |> filter(fn: (r) => {WifiClientSampleFields})");
        builder.AppendLine(@"  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")");
        builder.AppendLine(@"  |> filter(fn: (r) => exists r.client_mac)");
        if (!string.IsNullOrEmpty(clientMac))
            builder.AppendLine($@"  |> filter(fn: (r) => r.client_mac == {FluxLiteral.Quote(NormalizeMac(clientMac))})");

        return await ReadWifiClientSamplesAsync(builder.ToString(), ct);
    }

    /// <summary>How many rows one radio wrote for a client in one window.</summary>
    /// <param name="WindowStart">Start of the window, or of the range where that is later.</param>
    /// <param name="ApMac">Access point (device_mac tag).</param>
    /// <param name="Band">Raw band tag ("2.4ghz"/"5ghz"/"6ghz").</param>
    /// <param name="Rows">Rows written in the window.</param>
    public sealed record WifiClientPresence(DateTime WindowStart, string ApMac, string Band, long Rows);

    /// <summary>
    /// Which radios held a client, and when. Matching the value of the one client_mac field runs inside
    /// storage; do not add a field to the filter. It still scans the whole range, so a long one goes
    /// through <see cref="QueryWifiClientPresenceInSlicesAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<WifiClientPresence>> QueryWifiClientPresenceAsync(
        string clientMac,
        DateTime from,
        DateTime to,
        TimeSpan window,
        CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(clientMac)) return Array.Empty<WifiClientPresence>();

        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"" and r._field == ""client_mac"" and r._value == {FluxLiteral.Quote(NormalizeMac(clientMac))})
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: count, createEmpty: false, timeSrc: ""_start"")";
        return await ReadWifiClientPresenceAsync(flux, r => r.GetTimeInDateTime(), ct);
    }

    /// <summary>
    /// Which radios held a client inside a few time slices. Its cost follows the number of slices, not the
    /// length of the range, so it beats the whole scan once the slices are about an hour apart.
    /// </summary>
    public async Task<IReadOnlyList<WifiClientPresence>> QueryWifiClientPresenceInSlicesAsync(
        string clientMac,
        IReadOnlyCollection<(DateTime From, DateTime To)> slices,
        CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(clientMac) || slices.Count == 0)
            return Array.Empty<WifiClientPresence>();

        // The range and filter repeat per slice on purpose: a shared stream would read the whole span.
        var reads = slices.Select(s => $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(s.From)}, stop: {ToFluxInstant(s.To)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"" and r._field == ""client_mac"" and r._value == {FluxLiteral.Quote(NormalizeMac(clientMac))})
  |> count()").ToList();

        var flux = reads.Count == 1 ? reads[0] : $"union(tables: [\n{string.Join(",\n", reads)}\n])";
        return await ReadWifiClientPresenceAsync(flux, r => r.GetStart()?.ToDateTimeUtc(), ct);
    }

    private async Task<IReadOnlyList<WifiClientPresence>> ReadWifiClientPresenceAsync(
        string flux, Func<InfluxDB.Client.Core.Flux.Domain.FluxRecord, DateTime?> timeOf, CancellationToken ct)
    {
        var results = new List<WifiClientPresence>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (timeOf(record) is not { } at) continue;
            if (record.GetValueByKey("device_mac") is not string ap || ap.Length == 0) continue;
            if (record.GetValueByKey("band") is not string band || band.Length == 0) continue;
            var rows = (long)(AsDoubleOrNull(record.GetValue()) ?? 0);
            if (rows > 0) results.Add(new WifiClientPresence(ToUtc(at), ap, band, rows));
        }
        return results;
    }

    /// <summary>
    /// One client's raw rows inside a few time slices, read only from the radios that held it.
    ///
    /// Never window this with aggregateWindow ahead of the pivot: every client on a radio shares one
    /// series, so last() per window keeps whichever client wrote last and drops the rest.
    /// </summary>
    public async Task<IReadOnlyList<WifiClientSamplePoint>> QueryWifiClientSlicesAsync(
        string clientMac,
        IReadOnlyCollection<(string ApMac, string Band)> radios,
        IReadOnlyCollection<(DateTime From, DateTime To)> slices,
        CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(clientMac) || radios.Count == 0 || slices.Count == 0)
            return Array.Empty<WifiClientSamplePoint>();

        var onRadio = string.Join(" or ", radios.Select(r =>
            $@"(r.device_mac == {FluxLiteral.Quote(NormalizeMac(r.ApMac))} and r.band == {FluxLiteral.Quote(r.Band.ToLowerInvariant())})"));

        // The range and filters repeat per slice on purpose: a shared stream would read the whole span.
        var reads = slices.Select(s => $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(s.From)}, stop: {ToFluxInstant(s.To)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"")
  |> filter(fn: (r) => {onRadio})
  |> filter(fn: (r) => {WifiClientSampleFields})
  |> pivot(rowKey:[""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => r.client_mac == {FluxLiteral.Quote(NormalizeMac(clientMac))})").ToList();

        var flux = reads.Count == 1 ? reads[0] : $"union(tables: [\n{string.Join(",\n", reads)}\n])";
        return await ReadWifiClientSamplesAsync(flux, ct);
    }

    /// <summary>One client's running TX retry and attempt counters on one radio, as the AP Agent read them.</summary>
    public sealed record ClientRetryPoint(DateTime Time, string ApMac, string Band, string ClientMac, long Retries, long Attempts);

    /// <summary>
    /// Every client's running retry counters on the given radios (AP MAC and raw band tag). For a short range
    /// on a few radios: every client on a radio shares one series, so each of its samples is read.
    /// </summary>
    public async Task<IReadOnlyList<ClientRetryPoint>> QueryRadioClientRetriesAsync(
        IReadOnlyCollection<(string ApMac, string Band)> radios, DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured || radios.Count == 0) return Array.Empty<ClientRetryPoint>();
        var onRadio = string.Join(" or ", radios.Select(r =>
            $@"(r.device_mac == {FluxLiteral.Quote(NormalizeMac(r.ApMac))} and r.band == {FluxLiteral.Quote(r.Band.ToLowerInvariant())})"));
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"")
  |> filter(fn: (r) => {onRadio})
  |> filter(fn: (r) => r._field == ""client_mac"" or r._field == ""tx_retries"" or r._field == ""tx_attempts"")
  |> pivot(rowKey: [""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.client_mac and exists r.tx_retries and exists r.tx_attempts)";
        var results = new List<ClientRetryPoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (record.GetTimeInDateTime() is not { } at) continue;
            if (record.GetValueByKey("device_mac") is not string ap || record.GetValueByKey("band") is not string band) continue;
            if (record.GetValueByKey("client_mac") is not string client || client.Length == 0) continue;
            if (AsDoubleOrNull(record.GetValueByKey("tx_retries")) is not { } retries) continue;
            if (AsDoubleOrNull(record.GetValueByKey("tx_attempts")) is not { } attempts) continue;
            results.Add(new ClientRetryPoint(ToUtc(at), NormalizeMac(ap), band, NormalizeMac(client), (long)retries, (long)attempts));
        }
        return results;
    }

    /// <summary>A port's negotiated link speed from <paramref name="At"/> on, until the next one.</summary>
    public sealed record LinkSpeedStep(DateTime At, int Mbps);

    /// <summary>
    /// One port's negotiated link speed over a range as steps: the first reading, then only the readings that
    /// differ from the one before, so a week comes back as a handful of rows at their exact times. A switch
    /// port is its console series (<c>pt:N</c>); a gateway's speeds are stored under its interface names.
    /// </summary>
    public async Task<IReadOnlyList<LinkSpeedStep>> QueryPortLinkSpeedStepsAsync(
        string deviceMac, int port, IReadOnlyCollection<string> ifNames, DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (!IsConfigured) return Array.Empty<LinkSpeedStep>();
        var onPort = string.Join(" or ", ifNames.Select(n => $"r.port_id == {FluxLiteral.Quote(n)}").Prepend($"r.port_id == {FluxLiteral.Quote($"pt:{port}")}"));
        var source = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"" and r.device_mac == {FluxLiteral.Quote(NormalizeMac(deviceMac))} and ({onPort}) and r._field == {FluxLiteral.Quote(InfluxFieldNames.LinkSpeedMbps)})";

        async Task<List<(string Series, DateTime At, int Value)>> Read(string flux)
        {
            var rows = new List<(string, DateTime, int)>();
            await foreach (var record in QueryFluxAsync(flux, ct))
                if (record.GetTimeInDateTime() is { } at && AsIntOrNull(record.GetValue()) is { } v)
                    rows.Add(($"{record.GetValueByKey("if_name")}|{record.GetValueByKey("port_id")}", ToUtc(at), v));
            return rows;
        }

        var firsts = Read($"{source}\n  |> first()");
        var changes = Read($"{source}\n  |> difference()\n  |> filter(fn: (r) => r._value != 0)");
        await Task.WhenAll(firsts, changes);
        return LinkSpeedSteps(firsts.Result, changes.Result);
    }

    /// <summary>
    /// The steps behind each series' first reading and its rises: a rise is the change from one reading to
    /// the next, so a series adds up from its first. A port with two series is one line, without repeats.
    /// </summary>
    internal static IReadOnlyList<LinkSpeedStep> LinkSpeedSteps(
        IEnumerable<(string Series, DateTime At, int Value)> firsts, IReadOnlyCollection<(string Series, DateTime At, int Value)> changes)
    {
        var readings = new List<LinkSpeedStep>();
        foreach (var (series, at, first) in firsts)
        {
            var mbps = first;
            readings.Add(new LinkSpeedStep(at, mbps));
            foreach (var change in changes.Where(c => c.Series == series).OrderBy(c => c.At))
                readings.Add(new LinkSpeedStep(change.At, mbps += change.Value));
        }

        var steps = new List<LinkSpeedStep>();
        foreach (var reading in readings.Where(r => r.Mbps > 0).OrderBy(r => r.At))
            if (steps.Count == 0 || steps[^1].Mbps != reading.Mbps) steps.Add(reading);
        return steps;
    }

    /// <summary>A switch port a wired client was seen on, in the window starting at <paramref name="WindowStart"/>.</summary>
    public sealed record WiredClientPlacement(DateTime WindowStart, string SwitchMac, int Port, long Rows);

    /// <summary>
    /// Which switch ports held a wired client, and when. Matching the value of the one client_mac field runs
    /// inside storage; do not add a field to the filter.
    /// </summary>
    public async Task<IReadOnlyList<WiredClientPlacement>> QueryWiredClientPlacementsAsync(
        string clientMac, DateTime from, DateTime to, TimeSpan window, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(clientMac)) return Array.Empty<WiredClientPlacement>();
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wired_client"" and r._field == ""client_mac"" and r._value == {FluxLiteral.Quote(NormalizeMac(clientMac))})
  |> aggregateWindow(every: {ToFluxDuration(window)}, fn: count, createEmpty: false, timeSrc: ""_start"")";
        var results = new List<WiredClientPlacement>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (record.GetTimeInDateTime() is not { } at || record.GetValueByKey("device_mac") is not string mac) continue;
            if (!int.TryParse(record.GetValueByKey("port") as string, out var port)) continue;
            results.Add(new WiredClientPlacement(ToUtc(at), NormalizeMac(mac), port, (long)(AsDoubleOrNull(record.GetValue()) ?? 0)));
        }
        return results;
    }

    private async Task<IReadOnlyList<WifiClientSamplePoint>> ReadWifiClientSamplesAsync(string flux, CancellationToken ct)
    {
        var results = new List<WifiClientSamplePoint>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            results.Add(new WifiClientSamplePoint
            {
                Time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow),
                ApMac = record.GetValueByKey("device_mac") as string,
                Band = record.GetValueByKey("band") as string,
                ClientMac = record.GetValueByKey("client_mac") as string,
                IdleSeconds = (long?)AsDoubleOrNull(record.GetValueByKey("idle_seconds")),
                SignalDbm = AsDoubleOrNull(record.GetValueByKey("signal_dbm")),
                NoiseDbm = AsDoubleOrNull(record.GetValueByKey("noise_dbm")),
                Rssi = (int?)AsDoubleOrNull(record.GetValueByKey("rssi")),
                TxRateKbps = (long?)AsDoubleOrNull(record.GetValueByKey("tx_rate_kbps")),
                RxRateKbps = (long?)AsDoubleOrNull(record.GetValueByKey("rx_rate_kbps")),
                Channel = (int?)AsDoubleOrNull(record.GetValueByKey("channel")),
                ChannelWidth = (int?)AsDoubleOrNull(record.GetValueByKey("channel_width")),
                Satisfaction = (int?)AsDoubleOrNull(record.GetValueByKey("satisfaction")),
                SatisfactionReason = (int?)AsDoubleOrNull(record.GetValueByKey("satisfaction_reason")),
                SatisfactionSubscores = record.GetValueByKey("satisfaction_subscores") as string,
                Nss = (int?)AsDoubleOrNull(record.GetValueByKey("nss")),
                Ccq = (int?)AsDoubleOrNull(record.GetValueByKey("ccq")),
                TxRetries = (long?)AsDoubleOrNull(record.GetValueByKey("tx_retries")),
                TxAttempts = (long?)AsDoubleOrNull(record.GetValueByKey("tx_attempts")),
                LatencyAvgMs = AsDoubleOrNull(record.GetValueByKey("latency_avg_ms")),
            });
        }
        // Order on assembly: pivot emits a separate table whenever a row's field set differs, and
        // those tables arrive after the main one, so the Flux result is not globally ordered.
        results.Sort((a, b) => a.Time.CompareTo(b.Time));
        return results;
    }

    /// <summary>
    /// Which bands each client has been seen on over the range, as raw band tags keyed by client
    /// MAC. A client that has associated on a band demonstrably supports it, which is the only
    /// client capability evidence wifi_client carries.
    ///
    /// distinct() on the single client_mac field is what keeps this cheap over a long range; do not
    /// widen the field filter, which would turn it into a full pivot over the measurement.
    /// </summary>
    // ---- Per-client daily rollup (wifi_client_daily) ----
    // wifi_client tags only device_mac and band, so client_mac is a field and any aggregation
    // ahead of the pivot pairs one client's MAC with another's reading. That is unfixable in the
    // query: most client_mac points come from the throughput writer, which carries no width, so
    // the two fields' "last" in a window are different clients. This measurement is the answer -
    // client_mac, band, device_mac and channel are real tags, written once per day, so readers get
    // a cheap tagged max instead of a pivot over every raw point.
    // AP Agent rows only (nss is agent-only): the console's per-client width is the radio's, not
    // the client's, and requiring the agent's fields also keeps the pivoted schema homogeneous.

    /// <summary>1: width, nss, PHY maxima and signal range per client, band, AP and channel.</summary>
    public const int WifiClientDailyRollupVersion = 1;

    /// <summary>
    /// Rolls one UTC day of wifi_client agent rows into the longterm bucket. The pivot runs before
    /// any aggregation, which is what makes a row's client and its readings the same client.
    /// </summary>
    public async Task<int> RollupWifiClientDayAsync(RollupUnit unit, CancellationToken ct = default)
    {
        ThrowIfCannotRoll();
        var dayStart = unit.Start;
        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(dayStart)}, stop: {ToFluxInstant(dayStart.AddDays(1))})
  |> filter(fn: (r) => r._measurement == ""wifi_client"")
  |> filter(fn: (r) => r._field == ""client_mac"" or r._field == ""channel_width"" or r._field == ""nss"" or r._field == ""channel"" or r._field == ""signal_dbm"" or r._field == ""tx_rate_kbps"" or r._field == ""rx_rate_kbps"")
  |> pivot(rowKey: [""_time""], columnKey: [""_field""], valueColumn: ""_value"")
  |> filter(fn: (r) => exists r.client_mac and exists r.nss and exists r.channel_width and exists r.channel and exists r.signal_dbm and exists r.tx_rate_kbps and exists r.rx_rate_kbps)
  |> group(columns: [""client_mac"", ""band"", ""device_mac"", ""channel""])
  |> reduce(
       fn: (r, accumulator) => ({{
         width: if r.channel_width > accumulator.width then r.channel_width else accumulator.width,
         nss: if r.nss > accumulator.nss then r.nss else accumulator.nss,
         tx: if r.tx_rate_kbps > accumulator.tx then r.tx_rate_kbps else accumulator.tx,
         rx: if r.rx_rate_kbps > accumulator.rx then r.rx_rate_kbps else accumulator.rx,
         sigmax: if accumulator.n == 0 or r.signal_dbm > accumulator.sigmax then r.signal_dbm else accumulator.sigmax,
         sigmin: if accumulator.n == 0 or r.signal_dbm < accumulator.sigmin then r.signal_dbm else accumulator.sigmin,
         n: accumulator.n + 1
       }}),
       identity: {{width: 0, nss: 0, tx: 0, rx: 0, sigmax: 0.0, sigmin: 0.0, n: 0}}
     )
  |> group()";
        var written = 0;
        await foreach (var record in QueryFluxAsync(flux, ct, refusalThrows: true))
        {
            if (record.GetValueByKey("client_mac") is not string mac || mac.Length == 0) continue;
            if (record.GetValueByKey("band") is not string band || band.Length == 0) continue;
            var samples = (long)(AsDoubleOrNull(record.GetValueByKey("n")) ?? 0);
            if (samples <= 0) continue;

            var point = PointData.Measurement("wifi_client_daily")
                .Tag("client_mac", mac)
                .Tag("band", band)
                .Field("width_max", (long)(AsDoubleOrNull(record.GetValueByKey("width")) ?? 0))
                .Field("nss_max", (long)(AsDoubleOrNull(record.GetValueByKey("nss")) ?? 0))
                .Field("tx_rate_max_kbps", (long)(AsDoubleOrNull(record.GetValueByKey("tx")) ?? 0))
                .Field("rx_rate_max_kbps", (long)(AsDoubleOrNull(record.GetValueByKey("rx")) ?? 0))
                .Field("signal_max_dbm", AsDoubleOrNull(record.GetValueByKey("sigmax")) ?? 0)
                .Field("signal_min_dbm", AsDoubleOrNull(record.GetValueByKey("sigmin")) ?? 0)
                .Field("samples", samples)
                .Field("rollup_v", (long)WifiClientDailyRollupVersion)
                .Timestamp(dayStart.ToUniversalTime(), WritePrecision.Ns);

            if (record.GetValueByKey("device_mac") is string ap && ap.Length > 0) point = point.Tag("device_mac", ap);
            if (AsDoubleOrNull(record.GetValueByKey("channel")) is { } ch && ch > 0)
                point = point.Tag("channel", ((int)ch).ToString(System.Globalization.CultureInfo.InvariantCulture));

            Enqueue(point, longterm: true);
            written++;
        }
        return written;
    }

    /// <summary>The newest UTC day the per-client rollup has written at the current version, or null.</summary>
    public Task<DateTime?> QueryLastWifiClientDailyRollupDayAsync(CancellationToken ct = default) =>
        WifiClientDailyRollupEdgeAsync("max", ct);

    /// <summary>The oldest such day, or null.</summary>
    public Task<DateTime?> QueryFirstWifiClientDailyRollupDayAsync(CancellationToken ct = default) =>
        WifiClientDailyRollupEdgeAsync("min", ct);

    private async Task<DateTime?> WifiClientDailyRollupEdgeAsync(string edge, CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket)) return null;
        var flux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: -400d)
  |> filter(fn: (r) => r._measurement == ""wifi_client_daily"" and r._field == ""rollup_v"" and r._value >= {WifiClientDailyRollupVersion})
  |> keep(columns: [""_time""])
  |> group()
  |> {edge}(column: ""_time"")";
        await foreach (var record in QueryFluxAsync(flux, ct, refusalThrows: true))
        {
            var t = record.GetTimeInDateTime();
            if (t != null) return ToUtc(t.Value);
        }
        return null;
    }

    /// <summary>
    /// The widest channel each client negotiated per band over the range, read from the daily
    /// rollup: client_mac is a tag there, so this is a tagged max rather than a pivot over raw
    /// points. Keyed by client MAC, then band tag ("2.4ghz" / "5ghz" / "6ghz"). Empty when
    /// InfluxDB is not configured or the rollup has not written yet, which keeps a caller's
    /// width judgment silent rather than made from nothing.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>>> QueryNegotiatedWidthsAsync(
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket)) return result;

        var flux = $@"from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client_daily"" and r._field == ""width_max"")
  |> group(columns: [""client_mac"", ""band""])
  |> max()
  |> group()";

        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (record.GetValueByKey("client_mac") is not string mac || mac.Length == 0) continue;
            if (record.GetValueByKey("band") is not string band || band.Length == 0) continue;
            var width = (int)(AsDoubleOrNull(record.GetValue()) ?? 0);
            if (width <= 0) continue;

            if (!result.TryGetValue(mac, out var byBand))
            {
                byBand = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                result[mac] = byBand;
            }
            ((Dictionary<string, int>)byBand)[band] = Math.Max(width, byBand.TryGetValue(band, out var w) ? w : 0);
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyCollection<string>>> QueryWifiClientBandsAsync(
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        var bands = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.OrdinalIgnoreCase);
        if (!IsConfigured) return bands;

        var flux = $@"from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""wifi_client"")
  |> filter(fn: (r) => r._field == ""client_mac"")
  |> group(columns: [""band""])
  |> distinct(column: ""_value"")";

        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            if (record.GetValueByKey("_value") is not string mac || mac.Length == 0) continue;
            if (record.GetValueByKey("band") is not string band || band.Length == 0) continue;

            if (!bands.TryGetValue(mac, out var seen))
            {
                seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bands[mac] = seen;
            }
            ((HashSet<string>)seen).Add(band);
        }
        return bands;
    }

    /// <summary>
    /// Runs a query. A refused one (401, 404) reads as no data, which suits a chart. A rollup passes
    /// <paramref name="refusalThrows"/>: "no data" there marks the hour as rolled for good. A 400 still reads as no
    /// data: the same query fails the same way each time, so throwing would stop the rollup at that hour.
    /// </summary>
    private async IAsyncEnumerable<InfluxDB.Client.Core.Flux.Domain.FluxRecord> QueryFluxAsync(
        string flux,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default,
        bool refusalThrows = false)
    {
        if (_client == null || string.IsNullOrEmpty(_org)) yield break;
        if (HeldMissingBucket(flux) is { } missing)
        {
            if (!refusalThrows) yield break;
            throw InfluxDB.Client.Core.Exceptions.HttpException.Create("",
                (IEnumerable<RestSharp.HeaderParameter>?)null, $"could not find bucket \"{missing}\"", System.Net.HttpStatusCode.NotFound);
        }

        List<InfluxDB.Client.Core.Flux.Domain.FluxTable> tables;
        try
        {
            var queryApi = _client.GetQueryApi();
            tables = await queryApi.QueryAsync(flux, _org, ct);
        }
        catch (Exception ex) when (
            ex is InfluxDB.Client.Core.Exceptions.NotFoundException
            or InfluxDB.Client.Core.Exceptions.BadRequestException
            or InfluxDB.Client.Core.Exceptions.UnauthorizedException)
        {
            await LogQueryFailureAsync(ex);
            if (refusalThrows && ex is not InfluxDB.Client.Core.Exceptions.BadRequestException) throw;
            yield break;
        }

        foreach (var table in tables)
            foreach (var record in table.Records)
                yield return record;
    }

    /// <summary>A rollup that cannot read or write must fail: returning 0 would mark its unit as rolled.</summary>
    private void ThrowIfCannotRoll()
    {
        if (!IsConfigured || string.IsNullOrEmpty(_longtermBucket))
            throw new InvalidOperationException("InfluxDB is not configured for rollups.");
    }

    /// <summary>
    /// Bucket size for a range: about 150 points, floored so a short range cannot ask for buckets
    /// finer than the data actually has.
    ///
    /// The floor defaults to 5 s, which was the sample interval when this was written. A caller
    /// that knows its site's real interval passes it instead - otherwise a site polling faster has
    /// the extra resolution averaged straight back out, and one polling slower gets buckets with
    /// nothing in them.
    /// </summary>
    private static TimeSpan PickAggregateWindow(TimeSpan range, int floorSeconds = 5)
    {
        const int targetPoints = 150;
        var floor = Math.Max(1, floorSeconds);
        var windowSeconds = Math.Max(floor, (int)(range.TotalSeconds / targetPoints));
        return TimeSpan.FromSeconds(windowSeconds);
    }

    /// <summary>
    /// The window the device health charts aggregate on: never over 5 minutes up to a day, where the usual point budget
    /// would add a point only every 10 minutes. Never finer on a day: 2 minutes drew as noise, and slowly with many devices.
    /// </summary>
    public static TimeSpan DeviceChartWindow(TimeSpan range)
    {
        var budget = PickAggregateWindow(range);
        var most = TimeSpan.FromMinutes(5);
        return range <= TimeSpan.FromHours(25) && budget > most ? most : budget;
    }

    /// <summary>The window <see cref="QuerySfpByModulesAsync"/> aggregates on for a range, for a caller
    /// that filters raw points and must re-aggregate onto the same buckets.</summary>
    public static TimeSpan SfpChartWindow(TimeSpan range) => PickAggregateWindow(range);

    /// <summary>
    /// A range bound as Flux wants it. Callers pass UTC: an Unspecified DateTime is read as LOCAL
    /// here, so a timestamp straight out of SQLite has to be stamped by its caller first.
    /// </summary>
    private static string ToFluxInstant(DateTime t) =>
        t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");

    /// <summary>
    /// Whether <see cref="ToFluxInstant"/> leaves nothing between the two. Flux rejects an empty range, and
    /// a top-up from the last whole hour is one for the first second after it.
    /// </summary>
    private static bool IsEmptyRange(DateTime from, DateTime to) =>
        string.CompareOrdinal(ToFluxInstant(from), ToFluxInstant(to)) >= 0;

    /// <summary>
    /// The window as a Flux duration, exactly. Rendering it in whole units truncated anything that was
    /// not a round number of them - a computed 103.97s asked Influx for "1m", so the query ran at 60s
    /// and returned 1.7x the points the caller had sized for, and 90s likewise became "1m". Every
    /// aggregateWindow in this file goes through here, so the drift was silent and app-wide. Seconds
    /// are a valid Flux duration at any magnitude, so emitting them keeps the requested window and the
    /// executed window the same thing.
    /// </summary>
    private static string ToFluxDuration(TimeSpan window) =>
        $"{Math.Max(1, (long)Math.Round(window.TotalSeconds))}s";

    private static string SanitizeFluxString(string value) =>
        value.Replace("\"", "").Replace("\\", "").Replace(")", "").Replace("|>", "").Replace("${", "");

    /// <summary>
    /// Kept as a local name for the many read paths that call it; the rule itself is shared. It used
    /// to relabel a Local timestamp as UTC rather than converting it, which was only ever safe
    /// because every caller passes a value that came back from Influx already UTC.
    /// </summary>
    private static DateTime ToUtc(DateTime t) => NetworkOptimizer.Core.Helpers.DateTimeUtilities.AsUtc(t);

    private static double? AsDoubleOrNull(object? v) => v switch
    {
        null => null,
        double d => d,
        float f => f,
        int i => (double)i,
        long l => (double)l,
        decimal m => (double)m,
        _ => double.TryParse(v.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed : null
    };

    /// <summary>
    /// Runs a Flux query over a directly-streamed HTTP response and feeds each raw annotated-CSV
    /// line to <paramref name="onLine"/> as it comes off the wire. Used for the high-volume
    /// latency-detail and WAN-rate reads, where the InfluxDB client is the dominant cost rather
    /// than the server: its FluxRecord model boxes every value into a per-record dictionary, its
    /// string-returning QueryRawAsync accumulates every line and joins them into one tens-of-MB
    /// large-object-heap string, and either way its transport (RestSharp with the default
    /// ResponseContentRead) buffers the ENTIRE response body in memory before the first line is
    /// handed over - so a month-long read paid the payload several times over in allocations and
    /// could not start parsing until the last byte arrived. This path sends the same query and
    /// annotated-CSV dialect (<see cref="BuildRawQueryBody"/>) with ResponseHeadersRead and parses
    /// incrementally, so the only per-row allocations left are the result points themselves.
    /// Query failures are mapped through the client's own <c>HttpException.Create</c>, keeping the
    /// exception types (and this method's not-found/bad-request/unauthorized handling) identical
    /// to the buffered path it replaces; same error handling as QueryFluxAsync.
    /// </summary>
    private async Task QueryRawLinesAsync(string flux, CsvLineSink onLine, CancellationToken ct)
    {
        if (_rawQueryHttp == null || string.IsNullOrEmpty(_org)) return;
        if (HeldMissingBucket(flux) != null) return;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                "api/v2/query?org=" + Uri.EscapeDataString(_org));
            request.Content = new StringContent(BuildRawQueryBody(flux),
                System.Text.Encoding.UTF8, "application/json");
            using var response = await _rawQueryHttp
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw InfluxDB.Client.Core.Exceptions.HttpException.Create(errorBody,
                    (IEnumerable<RestSharp.HeaderParameter>?)null, response.ReasonPhrase, response.StatusCode);
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await FeedStreamLinesAsync(stream, onLine, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (
            ex is InfluxDB.Client.Core.Exceptions.NotFoundException
            or InfluxDB.Client.Core.Exceptions.BadRequestException
            or InfluxDB.Client.Core.Exceptions.UnauthorizedException)
        {
            await LogQueryFailureAsync(ex).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Warns and stores the failure for Settings > Monitoring the first time within the interval;
    /// a repeat logs at Debug and skips the database write, since the stored state already says so.
    /// A missing bucket with Monitoring off is expected, so it never warns.
    /// </summary>
    private async Task LogQueryFailureAsync(Exception ex)
    {
        var bucket = MissingBucketMessage.Match(ex.Message) is { Success: true } match ? match.Groups[1].Value : null;
        if (bucket != null) _missingBuckets[bucket] = DateTime.UtcNow + MissingBucketHold;

        // The setting is read before the slot is taken: a miss while Monitoring is off must not
        // use up the hour's one warning.
        if ((bucket != null && !await IsMonitoringOnAsync().ConfigureAwait(false)) || !ShouldLogFailure(ex.Message))
        {
            _logger.LogDebug("InfluxDB query failed ({Error})", ex.Message);
            return;
        }
        _logger.LogWarning("InfluxDB query failed ({Error}) — check Settings > Monitoring", ex.Message);
        _ = PersistHealthAsync(false, ex.Message, CancellationToken.None);
    }

    /// <summary>The bucket this query reads, when the server recently said it does not exist.</summary>
    private string? HeldMissingBucket(string flux)
    {
        foreach (var (bucket, until) in _missingBuckets)
            if (DateTime.UtcNow < until && flux.Contains($"from(bucket: {FluxLiteral.Quote(bucket)})", StringComparison.Ordinal))
                return bucket;
        return null;
    }

    /// <summary>Whether this site collects. An unreadable setting counts as on, so a real fault still warns.</summary>
    private async Task<bool> IsMonitoringOnAsync()
    {
        try
        {
            await using var db = await CreateSettingsContextAsync(CancellationToken.None).ConfigureAwait(false);
            return await db.MonitoringSettings.AsNoTracking().AnyAsync(s => s.Enabled).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read whether Monitoring is on");
            return true;
        }
    }

    /// <summary>
    /// JSON body for the raw /api/v2/query POST: the same Flux text and the same annotated-CSV
    /// dialect (group/datatype/default annotations, header row, comma delimiter, '#' comments,
    /// default RFC3339 timestamps) the InfluxDB client sent for these reads, so the response
    /// format - and therefore the parsed result - is unchanged.
    /// </summary>
    private static string BuildRawQueryBody(string flux) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            query = flux,
            type = "flux",
            dialect = new
            {
                header = true,
                delimiter = ",",
                annotations = new[] { "group", "datatype", "default" },
                commentPrefix = "#"
            }
        });

    /// <summary>
    /// Reads a UTF-8 CSV response stream and feeds each line to <paramref name="sink"/> with no
    /// per-line string allocation, splitting on LF exactly as <see cref="FeedCsvLines"/> splits the
    /// buffered string (the parsers strip the trailing CR of InfluxDB's CRLF terminators), so the
    /// streamed and string entry points deliver an identical line sequence.
    /// </summary>
    private static async Task FeedStreamLinesAsync(Stream stream, CsvLineSink sink, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        var pool = System.Buffers.ArrayPool<char>.Shared;
        var buf = pool.Rent(64 * 1024);
        try
        {
            var len = 0;
            while (true)
            {
                if (len == buf.Length)
                {
                    // A single line larger than the buffer (never expected for this data): grow.
                    var bigger = pool.Rent(buf.Length * 2);
                    Array.Copy(buf, bigger, len);
                    pool.Return(buf);
                    buf = bigger;
                }
                var read = await reader.ReadAsync(buf.AsMemory(len, buf.Length - len), ct).ConfigureAwait(false);
                if (read == 0) break;
                len += read;

                var start = 0;
                while (true)
                {
                    var nl = buf.AsSpan(start, len - start).IndexOf('\n');
                    if (nl < 0) break;
                    sink(buf.AsSpan(start, nl));
                    start += nl + 1;
                }
                if (start > 0)
                {
                    Array.Copy(buf, start, buf, 0, len - start);
                    len -= start;
                }
            }
            if (len > 0) sink(buf.AsSpan(0, len));
        }
        finally
        {
            pool.Return(buf);
        }
    }

    private delegate void CsvLineSink(ReadOnlySpan<char> line);

    /// <summary>
    /// Splits an in-memory CSV string into lines (LF or CRLF; the parsers strip a trailing CR
    /// themselves) and feeds them to <paramref name="sink"/> - the string-input counterpart of
    /// <see cref="QueryRawLinesAsync"/>, so the string-based parse entry points and the streamed
    /// query path run the exact same per-line logic.
    /// </summary>
    private static void FeedCsvLines(string csv, CsvLineSink sink)
    {
        var span = csv.AsSpan();
        int pos = 0;
        while (pos < span.Length)
        {
            var nl = span.Slice(pos).IndexOf('\n');
            var line = nl < 0 ? span.Slice(pos) : span.Slice(pos, nl);
            pos = nl < 0 ? span.Length : pos + nl + 1;
            sink(line);
        }
    }

    /// <summary>
    /// Parses the annotated-CSV result of the WAN rate pivot query (columns _time, rate_in_bps,
    /// rate_out_bps) into points, on the same span-based basis as <see cref="ParseLatencyDetailCsv"/>
    /// and for the same reason: ISP Health holds the rate series at a fine interval however long the
    /// window is - it is the only signal that can tell sustained load from a spike - so a month-long
    /// window reads six figures of rows here, and the client's FluxRecord model costs more per record
    /// than the query costs in total.
    /// </summary>
    internal static List<WanRatePoint> ParseWanRatesCsv(string csv)
    {
        var parser = new WanRatesCsvParser();
        if (!string.IsNullOrEmpty(csv)) FeedCsvLines(csv, parser.ProcessLine);
        return parser.Finish();
    }

    /// <summary>
    /// Incremental line-by-line form of <see cref="ParseWanRatesCsv"/>, fed straight from
    /// <see cref="QueryRawLinesAsync"/> so a month-long rate read is parsed as it streams in
    /// instead of being materialized as one large string first. The per-line logic is the
    /// string parser's, verbatim; <see cref="ParseWanRatesCsv"/> delegates here so the two
    /// entry points can never drift.
    /// </summary>
    internal sealed class WanRatesCsvParser
    {
        private readonly List<WanRatePoint> _result = new();
        private int _iTime = -1, _iIn = -1, _iOut = -1;
        private bool _expectHeader = true;

        public void ProcessLine(ReadOnlySpan<char> line)
        {
            if (line.Length > 0 && line[line.Length - 1] == '\r') line = line.Slice(0, line.Length - 1);
            if (line.IsEmpty) return;
            if (line[0] == '#') { _expectHeader = true; return; }

            if (_expectHeader)
            {
                // Re-read on every header: pivot emits a fresh table whenever the field set differs,
                // so a run where one direction went missing has its own column order.
                _iTime = _iIn = _iOut = -1;
                int col = 0, p = 0;
                while (true)
                {
                    var comma = line.Slice(p).IndexOf(',');
                    var cell = comma < 0 ? line.Slice(p) : line.Slice(p, comma);
                    if (cell.SequenceEqual("_time")) _iTime = col;
                    else if (cell.SequenceEqual("rate_in_bps")) _iIn = col;
                    else if (cell.SequenceEqual("rate_out_bps")) _iOut = col;
                    col++;
                    if (comma < 0) break;
                    p += comma + 1;
                }
                _expectHeader = false;
                return;
            }

            if (_iTime < 0) return;

            ReadOnlySpan<char> tTime = default, tIn = default, tOut = default;
            int c = 0, q = 0;
            while (true)
            {
                var comma = line.Slice(q).IndexOf(',');
                var cell = comma < 0 ? line.Slice(q) : line.Slice(q, comma);
                if (c == _iTime) tTime = cell;
                else if (c == _iIn) tIn = cell;
                else if (c == _iOut) tOut = cell;
                c++;
                if (comma < 0) break;
                q += comma + 1;
            }

            if (tTime.IsEmpty) return;
            if (!DateTime.TryParse(tTime, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var time))
                return;

            // rate_in_bps on a WAN interface = bytes received from the ISP = download.
            _result.Add(new WanRatePoint
            {
                Time = DateTime.SpecifyKind(time.ToUniversalTime(), DateTimeKind.Utc),
                DownloadBps = ParseDoubleOrNull(tIn),
                UploadBps = ParseDoubleOrNull(tOut)
            });
        }

        /// <summary>Returns the accumulated points in arrival order (callers sort, as before).</summary>
        public List<WanRatePoint> Finish() => _result;
    }

    /// <summary>
    /// Parses the annotated-CSV result of a latency-detail pivot query (columns target_id, _time,
    /// rtt_avg_ms, rtt_max_ms, jitter_ms, loss_percent) directly into per-target point lists. Span-
    /// based: the only allocations are the per-target list, the distinct target_id keys, and the
    /// points themselves - no FluxRecord, no boxing, no intermediate copy. Annotation rows (#...) are
    /// skipped and the column header is re-read whenever Flux emits one (default annotated dialect),
    /// so column order is never assumed. Tag/field values in this measurement never contain commas,
    /// so a plain comma split is safe.
    /// </summary>
    internal static Dictionary<string, List<LatencySeriesPoint>> ParseLatencyDetailCsv(string csv)
    {
        var parser = new LatencyDetailCsvParser();
        if (!string.IsNullOrEmpty(csv)) FeedCsvLines(csv, parser.ProcessLine);
        return parser.Finish();
    }

    /// <summary>
    /// Incremental line-by-line form of <see cref="ParseLatencyDetailCsv"/>, fed straight from
    /// <see cref="QueryRawLinesAsync"/> so a month-long latency read is parsed as it streams in
    /// instead of being materialized as one large string first. The per-line logic is the string
    /// parser's, verbatim; <see cref="ParseLatencyDetailCsv"/> delegates here so the two entry
    /// points can never drift.
    /// </summary>
    internal sealed class LatencyDetailCsvParser
    {
        private readonly Dictionary<string, List<LatencySeriesPoint>> _result = new();
        private int _iTime = -1, _iTarget = -1, _iRtt = -1, _iRttMax = -1, _iJitter = -1, _iLoss = -1;
        private bool _expectHeader = true; // first non-# line is a header (annotated dialect re-arms this after each #-block)
        private string? _lastKey;
        private List<LatencySeriesPoint>? _lastList;

        public void ProcessLine(ReadOnlySpan<char> line)
        {
            if (line.Length > 0 && line[line.Length - 1] == '\r') line = line.Slice(0, line.Length - 1);
            if (line.IsEmpty) return;
            if (line[0] == '#') { _expectHeader = true; return; }

            if (_expectHeader)
            {
                _iTime = _iTarget = _iRtt = _iRttMax = _iJitter = _iLoss = -1;
                int col = 0, p = 0;
                while (true)
                {
                    var comma = line.Slice(p).IndexOf(',');
                    var cell = comma < 0 ? line.Slice(p) : line.Slice(p, comma);
                    if (cell.SequenceEqual("_time")) _iTime = col;
                    else if (cell.SequenceEqual("target_id")) _iTarget = col;
                    else if (cell.SequenceEqual("rtt_avg_ms")) _iRtt = col;
                    else if (cell.SequenceEqual("rtt_max_ms")) _iRttMax = col;
                    else if (cell.SequenceEqual("jitter_ms")) _iJitter = col;
                    else if (cell.SequenceEqual("loss_percent")) _iLoss = col;
                    col++;
                    if (comma < 0) break;
                    p += comma + 1;
                }
                _expectHeader = false;
                return;
            }

            if (_iTime < 0 || _iTarget < 0) return;

            ReadOnlySpan<char> tTime = default, tTarget = default, tRtt = default, tRttMax = default, tJitter = default, tLoss = default;
            int c = 0, q = 0;
            while (true)
            {
                var comma = line.Slice(q).IndexOf(',');
                var cell = comma < 0 ? line.Slice(q) : line.Slice(q, comma);
                if (c == _iTime) tTime = cell;
                else if (c == _iTarget) tTarget = cell;
                else if (c == _iRtt) tRtt = cell;
                else if (c == _iRttMax) tRttMax = cell;
                else if (c == _iJitter) tJitter = cell;
                else if (c == _iLoss) tLoss = cell;
                c++;
                if (comma < 0) break;
                q += comma + 1;
            }

            if (tTarget.IsEmpty || tTime.IsEmpty) return;
            if (!DateTime.TryParse(tTime, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var time))
                return;

            // Rows are grouped by target, so reuse the key/list across a run rather than re-allocating.
            List<LatencySeriesPoint>? list;
            if (_lastKey != null && tTarget.SequenceEqual(_lastKey))
            {
                list = _lastList;
            }
            else
            {
                var key = tTarget.ToString();
                if (!_result.TryGetValue(key, out list)) { list = new List<LatencySeriesPoint>(); _result[key] = list; }
                _lastKey = key;
                _lastList = list;
            }

            list!.Add(new LatencySeriesPoint
            {
                Time = ToUtc(time),
                RttAvgMs = ParseDoubleOrNull(tRtt),
                RttMaxMs = ParseDoubleOrNull(tRttMax),
                JitterMs = ParseDoubleOrNull(tJitter),
                LossPercent = ParseDoubleOrNull(tLoss)
            });
        }

        /// <summary>Sorts each target's points by time and returns the accumulated result.</summary>
        public Dictionary<string, List<LatencySeriesPoint>> Finish()
        {
            foreach (var list in _result.Values)
                list.Sort((a, b) => a.Time.CompareTo(b.Time));
            return _result;
        }
    }

    private static double? ParseDoubleOrNull(ReadOnlySpan<char> s) =>
        s.IsEmpty ? null
        : double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v
        : null;

    private static int? AsIntOrNull(object? v) => v switch
    {
        null => null,
        int i => i,
        long l => (int)l,
        double d => (int)d,
        _ => int.TryParse(v.ToString(), out var parsed) ? parsed : null
    };

    private static long? AsLongOrNull(object? v) => v switch
    {
        null => null,
        long l => l,
        int i => i,
        double d => (long)d,
        _ => long.TryParse(v.ToString(), out var parsed) ? parsed : null
    };

    /// <summary>
    /// Find the most recent packet loss event across ISP, Transit, and Internet targets
    /// (checked in that priority order). Returns the timestamp and target type of the
    /// first match with loss > 1%.
    /// </summary>
    public async Task<RecentLossEvent?> FindRecentLossEventAsync(
        DateTime? before = null, DateTime? after = null,
        IReadOnlyCollection<string>? enabledTargetIds = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured) return null;

        var rangeStart = after ?? DateTime.UtcNow.AddDays(-30);
        var rangeStop = before ?? DateTime.UtcNow;

        var targetFilter = "";
        if (enabledTargetIds != null && enabledTargetIds.Count > 0)
        {
            var conditions = string.Join(" or ", enabledTargetIds.Select(id => $"r.target_id == {FluxLiteral.Quote(id)}"));
            targetFilter = $"\n  |> filter(fn: (r) => {conditions})";
        }

        // Pull every qualifying loss minute in the window time-ascending, then coalesce into
        // events in memory. The caller bounds the window to just before/after the current event
        // (via before/after), so the boundary event we want is fully inside the range.
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(rangeStart)}, stop: {ToFluxInstant(rangeStop)})
  |> filter(fn: (r) => r._measurement == ""latency"")
  |> filter(fn: (r) => r.target_type == ""accessisp"" or r.target_type == ""transit"" or r.target_type == ""internetservice"" or r.target_type == ""wan""){targetFilter}
  |> filter(fn: (r) => r._field == ""loss_percent"")
  |> aggregateWindow(every: 1m, fn: mean, createEmpty: false)
  |> filter(fn: (r) => r._value > 1.0)
  |> group()
  |> sort(columns: [""_time""], desc: false)
";
        var minutes = new List<LossMinute>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow);
            var targetId = record.GetValueByKey("target_id") as string;
            var targetType = record.GetValueByKey("target_type") as string ?? "internetservice";
            var loss = AsDoubleOrNull(record.GetValueByKey("_value")) ?? 0;
            minutes.Add(new LossMinute(time, loss, targetId, targetType));
        }
        return SelectBoundaryEvent(minutes, pickEarliest: after.HasValue);
    }

    /// <summary>
    /// Like FindRecentLossEventAsync but only loss minutes that coincided with the
    /// WAN being loaded (either direction at or above its loaded-threshold rate).
    /// Loss under load is the SQM/bufferbloat signal; idle loss points at the
    /// physical layer instead.
    /// </summary>
    public async Task<RecentLossEvent?> FindRecentLoadedLossEventAsync(
        string gatewayMac,
        IReadOnlyList<string> wanIfNames,
        double loadedDownBpsThreshold,
        double loadedUpBpsThreshold,
        DateTime? before = null, DateTime? after = null,
        IReadOnlyCollection<string>? enabledTargetIds = null,
        CancellationToken ct = default)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured || wanIfNames.Count == 0) return null;

        var rangeStart = after ?? DateTime.UtcNow.AddDays(-30);
        var rangeStop = before ?? DateTime.UtcNow;

        var targetFilter = "";
        if (enabledTargetIds != null && enabledTargetIds.Count > 0)
        {
            var conditions = string.Join(" or ", enabledTargetIds.Select(id => $"r.target_id == {FluxLiteral.Quote(id)}"));
            targetFilter = $"\n  |> filter(fn: (r) => {conditions})";
        }
        var mac = NormalizeMac(gatewayMac);
        var ifFilter = string.Join(" or ", wanIfNames.Select(n => $@"r.if_name == {FluxLiteral.Quote(n)}"));

        var flux = $@"
import ""join""
loss = from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(rangeStart)}, stop: {ToFluxInstant(rangeStop)})
  |> filter(fn: (r) => r._measurement == ""latency"")
  |> filter(fn: (r) => r.target_type == ""accessisp"" or r.target_type == ""transit"" or r.target_type == ""internetservice"" or r.target_type == ""wan""){targetFilter}
  |> filter(fn: (r) => r._field == ""loss_percent"")
  |> aggregateWindow(every: 1m, fn: mean, createEmpty: false)
  |> filter(fn: (r) => r._value > 1.0)
  |> group()
  |> keep(columns: [""_time"", ""_value"", ""target_id"", ""target_type""])

load = from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(rangeStart)}, stop: {ToFluxInstant(rangeStop)})
  |> filter(fn: (r) => r._measurement == ""interface_counters"")
  |> filter(fn: (r) => r.device_mac == {FluxLiteral.Quote(mac)})
  |> filter(fn: (r) => {ifFilter})
  |> filter(fn: (r) => r._field == ""rate_in_bps"" or r._field == ""rate_out_bps"")
  |> aggregateWindow(every: 1m, fn: max, createEmpty: false)
  |> filter(fn: (r) => (r._field == ""rate_in_bps"" and r._value >= {loadedDownBpsThreshold.ToString("0", System.Globalization.CultureInfo.InvariantCulture)}.0)
      or (r._field == ""rate_out_bps"" and r._value >= {loadedUpBpsThreshold.ToString("0", System.Globalization.CultureInfo.InvariantCulture)}.0))
  |> group()
  |> keep(columns: [""_time""])
  |> unique(column: ""_time"")

join.inner(left: loss, right: load, on: (l, r) => l._time == r._time, as: (l, r) => l)
  |> sort(columns: [""_time""], desc: false)
";
        var minutes = new List<LossMinute>();
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow);
            var targetId = record.GetValueByKey("target_id") as string;
            var targetType = record.GetValueByKey("target_type") as string ?? "internetservice";
            var loss = AsDoubleOrNull(record.GetValueByKey("_value")) ?? 0;
            minutes.Add(new LossMinute(time, loss, targetId, targetType));
        }
        return SelectBoundaryEvent(minutes, pickEarliest: after.HasValue);
    }

    /// <summary>
    /// Pooled per-sample mean loss_percent across an explicit set of targets over a window - the same
    /// per-sample mean ISP Health's loss factors compute. The caller passes the exact loss-pool target
    /// IDs (see <c>IspHealthService.GetLossPoolTargetIdsAsync</c>) so the Investigate highlight reads
    /// the very pool the score is graded on. The loss event finders report a single target's PEAK-loss
    /// minute to center the chart on the worst point; this is the pooled average over the coalesced
    /// event window instead. Null when the set is empty or no loss samples fall in the window.
    /// </summary>
    public async Task<double?> QueryMeanLossAcrossTargetsAsync(
        IReadOnlyCollection<string> targetIds,
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured || targetIds.Count == 0) return null;
        var idFilter = string.Join(" or ", targetIds.Select(id => $@"r.target_id == {FluxLiteral.Quote(id)}"));
        // group() collapses every target's per-sample loss into one table so mean() is the pooled
        // average across the whole set, not per target.
        var flux = $@"
from(bucket: {FluxLiteral.Quote(_bucket)})
  |> range(start: {ToFluxInstant(from)}, stop: {ToFluxInstant(to)})
  |> filter(fn: (r) => r._measurement == ""latency"")
  |> filter(fn: (r) => {idFilter})
  |> filter(fn: (r) => r._field == ""loss_percent"")
  |> group()
  |> mean()
";
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var v = AsDoubleOrNull(record.GetValueByKey("_value"));
            if (v != null) return v;
        }
        return null;
    }

    /// <summary>
    /// Find the most recent SFP anomaly: temperature above PON threshold (75 C) or
    /// RX power below PON threshold (-25 dBm). Scans the last 7 days.
    /// </summary>
    public async Task<RecentSfpAnomaly?> FindRecentSfpAnomalyAsync(CancellationToken ct = default)
    {
        if (!IsConfigured) await ReconfigureAsync(ct);
        if (!IsConfigured) return null;

        var lookback = DateTime.UtcNow.AddDays(-7);

        var flux = $@"
from(bucket: {FluxLiteral.Quote(_longtermBucket)})
  |> range(start: {ToFluxInstant(lookback)})
  |> filter(fn: (r) => r._measurement == ""sfp"")
  |> filter(fn: (r) => r._field == ""temp_c"" or r._field == ""rx_power_dbm"")
  |> filter(fn: (r) => (r._field == ""temp_c"" and r._value > 75.0) or (r._field == ""rx_power_dbm"" and r._value < -25.0))
  |> sort(columns: [""_time""], desc: true)
  |> limit(n: 1)
";
        await foreach (var record in QueryFluxAsync(flux, ct))
        {
            var time = ToUtc(record.GetTimeInDateTime() ?? DateTime.UtcNow);
            var field = record.GetValueByKey("_field") as string;
            var value = AsDoubleOrNull(record.GetValueByKey("_value"));
            var deviceMac = record.GetValueByKey("device_mac") as string;
            var portName = record.GetValueByKey("port_name") as string;
            return new RecentSfpAnomaly
            {
                Timestamp = time,
                Metric = field == "temp_c" ? "temperature" : "rx_power",
                Value = value ?? 0,
                DeviceMac = deviceMac,
                PortName = portName
            };
        }
        return null;
    }

    public record RecentLossEvent
    {
        /// <summary>The peak-loss minute of the coalesced event, used to center the chart.</summary>
        public required DateTime Timestamp { get; init; }
        public required string TargetType { get; init; }
        public string? TargetId { get; init; }
        public double LossPercent { get; init; }

        /// <summary>First and last loss minute of the coalesced event. Stepping back queries
        /// strictly before <see cref="EventStart"/>; stepping forward strictly after
        /// <see cref="EventEnd"/>, so a sustained loss burst is one stop, not many.</summary>
        public DateTime EventStart { get; init; }
        public DateTime EventEnd { get; init; }
    }

    /// <summary>One qualifying loss minute before coalescing into an event.</summary>
    private readonly record struct LossMinute(DateTime Time, double Loss, string? TargetId, string TargetType);

    /// <summary>Loss minutes more than this far apart start a new event. Set to one minute so
    /// only truly adjacent minutes coalesce; a single clean minute (load/loss dropping out, then
    /// resuming) splits the burst, keeping back-to-back transfer spikes as distinct events.</summary>
    private static readonly TimeSpan LossEventCoalesceGap = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Coalesce time-ascending loss minutes into events (gap &lt;= <see cref="LossEventCoalesceGap"/>)
    /// and return the boundary event represented by its peak-loss minute: the earliest event when
    /// stepping forward (<paramref name="pickEarliest"/>), else the latest. Stepping by event, not
    /// by minute, keeps a multi-minute burst from fragmenting into separate stops.
    /// </summary>
    private static RecentLossEvent? SelectBoundaryEvent(List<LossMinute> minutes, bool pickEarliest)
    {
        if (minutes.Count == 0) return null;

        var eventStart = minutes[0].Time;
        var eventEnd = minutes[0].Time;
        var peak = minutes[0];
        var events = new List<(DateTime Start, DateTime End, LossMinute Peak)>();
        for (var i = 1; i < minutes.Count; i++)
        {
            var m = minutes[i];
            if (m.Time - eventEnd > LossEventCoalesceGap)
            {
                events.Add((eventStart, eventEnd, peak));
                eventStart = m.Time;
                eventEnd = m.Time;
                peak = m;
            }
            else
            {
                eventEnd = m.Time;
                if (m.Loss > peak.Loss) peak = m;
            }
        }
        events.Add((eventStart, eventEnd, peak));

        var chosen = pickEarliest ? events[0] : events[^1];
        return new RecentLossEvent
        {
            Timestamp = chosen.Peak.Time,
            TargetType = chosen.Peak.TargetType,
            TargetId = chosen.Peak.TargetId,
            LossPercent = chosen.Peak.Loss,
            EventStart = chosen.Start,
            EventEnd = chosen.End,
        };
    }

    public record RecentSfpAnomaly
    {
        public required DateTime Timestamp { get; init; }
        public required string Metric { get; init; }
        public double Value { get; init; }
        public string? DeviceMac { get; init; }
        public string? PortName { get; init; }
    }

    public record InterfaceRatePoint
    {
        public required DateTime Time { get; init; }
        public required string IfName { get; init; }
        /// <summary>Raw ifName tag ("eth8", "0/1") - stable across user-assigned aliases.</summary>
        public string? PortId { get; init; }
        public double? RateInBps { get; init; }
        public double? RateOutBps { get; init; }
        /// <summary>Negotiated link speed at this sample. Set by the raw query only.</summary>
        public long? SpeedBps { get; init; }
        /// <summary>
        /// The console-reported link speed nearest this sample (gateways only). Set by the raw query
        /// only. Prefer it over <see cref="SpeedBps"/>, which reads the switch conduit on a gateway.
        /// </summary>
        public int? LinkSpeedMbps { get; init; }
    }

    /// <summary>One interface's link state at one sample: ifOperStatus, 1 for up.</summary>
    public record InterfaceLinkStatePoint
    {
        public required DateTime Time { get; init; }
        public required string IfName { get; init; }
        public string? PortId { get; init; }
        public required int OperStatus { get; init; }
    }

    /// <summary>One device's total throughput over one window, every interface and both directions.</summary>
    public record DeviceRateTotalPoint
    {
        /// <summary>Device MAC, as stored in the tag.</summary>
        public required string DeviceMac { get; init; }

        /// <summary>Window start (UTC).</summary>
        public required DateTime Time { get; init; }

        /// <summary>Summed rate over the window, in bits per second.</summary>
        public required double Bps { get; init; }
    }

    /// <summary>
    /// Full set of interface_counters fields for a single port at one instant.
    /// Packet-counter fields (ucast/mcast/bcast) are nullable so the table renders
    /// gracefully on data written before those fields were collected.
    /// </summary>
    public record PortStatsPoint
    {
        public required DateTime Time { get; init; }
        public required string DeviceMac { get; init; }
        public required string IfName { get; init; }
        public string PortId { get; init; } = "";
        public int? OperStatus { get; init; }
        public long? SpeedBps { get; init; }
        /// <summary>Console-reported negotiated speed (gateways only); null where none was recorded.</summary>
        public int? LinkSpeedMbps { get; init; }
        /// <summary>The console's own link state for the port; null on an SNMP sample.</summary>
        public bool? ConsoleLinkUp { get; init; }
        /// <summary>A down port known from the console alone, under the console's name for it (its SNMP row may exist too).</summary>
        public bool ConsoleOnly { get; init; }
        public double? RateInBps { get; init; }
        public double? RateOutBps { get; init; }
        public long? BytesIn { get; init; }
        public long? BytesOut { get; init; }
        public long? UcastPktsIn { get; init; }
        public long? UcastPktsOut { get; init; }
        public long? McastPktsIn { get; init; }
        public long? McastPktsOut { get; init; }
        public long? BcastPktsIn { get; init; }
        public long? BcastPktsOut { get; init; }
        public long? ErrorsIn { get; init; }
        public long? ErrorsOut { get; init; }
        public long? DiscardsIn { get; init; }
        public long? DiscardsOut { get; init; }
    }

    public record DeviceHealthPoint
    {
        public required DateTime Time { get; init; }
        public double? CpuPercent { get; init; }
        public double? MemoryUsedPercent { get; init; }
        public double? TemperatureC { get; init; }
        public long? UptimeSeconds { get; init; }
        public int? FanSpeedRpm { get; init; }
        /// <summary>Directly connected clients, the window's mean (fractional over a long window).</summary>
        public double? ClientCount { get; init; }
    }

    public record LatencyPoint
    {
        public required DateTime Time { get; init; }
        public double? RttAvgMs { get; init; }
        public double? LossPercent { get; init; }
    }

    public record SfpPoint
    {
        public required DateTime Time { get; init; }
        public double? RxPowerDbm { get; init; }
        public double? TxPowerDbm { get; init; }
        public double? TemperatureC { get; init; }
        public double? VoltageV { get; init; }
    }

    public record CellularPoint
    {
        public required DateTime Time { get; init; }
        public double? Rsrp { get; init; }
        public double? Rsrq { get; init; }
        public double? Snr { get; init; }
        public double? Rssi { get; init; }
        public int? SignalQuality { get; init; }
        public string? NetworkMode { get; init; }
        public string? Band { get; init; }
        public string? Carrier { get; init; }
        public int? BandwidthMhz { get; init; }
        public long? CellId { get; init; }
        public bool? IsRoaming { get; init; }
        public string? SoftwareVersion { get; init; }
        public string? HostVersion { get; init; }
        public string? ModuleVendor { get; init; }
        public string? ModuleModel { get; init; }
    }

    public record CmPoint
    {
        public required DateTime Time { get; init; }
        public double? DsPowerAvgDbmv { get; init; }
        public double? DsSnrAvgDb { get; init; }
        public double? UsPowerAvgDbmv { get; init; }
        public int? LockedDsChannels { get; init; }
        public int? LockedUsChannels { get; init; }
        public long? CorrDelta { get; init; }
        public long? UncorrDelta { get; init; }
        /// <summary>The OFDM part of <see cref="CorrDelta"/>; null on points written before it was recorded.</summary>
        public long? OfdmCorrDelta { get; init; }
        /// <summary>The OFDM part of <see cref="UncorrDelta"/>; null on points written before it was recorded.</summary>
        public long? OfdmUncorrDelta { get; init; }
    }

    public record StarlinkPoint
    {
        public required DateTime Time { get; init; }
        public double? PowerInAvgW { get; init; }
        public double? PowerInMaxW { get; init; }
        public double? PingDropRateAvg { get; init; }
        public double? PingDropRateMax { get; init; }
        public double? FractionObstructed { get; init; }
        public int? EthSpeedMbps { get; init; }
        public long? UptimeS { get; init; }
        public int? GpsSats { get; init; }
        public double? AlignmentOffsetDeg { get; init; }
        public long? OutageCountDelta { get; init; }
        public double? OutageSecondsDelta { get; init; }
        public int? AlertCount { get; init; }
    }

    public record OntPoint
    {
        public required DateTime Time { get; init; }
        public double? RxPowerDbm { get; init; }
        public double? TxPowerDbm { get; init; }
        public double? TemperatureC { get; init; }
        public double? VoltageV { get; init; }
        public double? BiasMa { get; init; }
        public long? FecErrors { get; init; }
        public long? BipErrors { get; init; }
        /// <summary>Raw PON link status influx value ("operation", "popup", ...); null when the
        /// source didn't report an O-state on that poll (DDM sticks, a stats-page hiccup).</summary>
        public string? PonLinkStatus { get; init; }

        /// <summary>Seconds the PON link has been up, where the provider reports it. Distinct from
        /// the module's own uptime: the link can come back without the ONT having rebooted.</summary>
        public long? LinkUptimeSeconds { get; init; }

        /// <summary>Tags rather than fields, so they ride along with every row.</summary>
        public string? PonType { get; init; }
        public string? OltVendor { get; init; }
        public string? OltModel { get; init; }

        /// <summary>The full PON set, for providers that serve it. Null unless asked for.</summary>
        public PonSeriesPoint? Pon { get; init; }
    }

    /// <summary>
    /// Single historical wifi_client sample. PHY rate fields are CAPACITY; throughput
    /// fields are MEASURED. See WifiClientLiveSnapshot for the same distinction in the
    /// live in-memory cache.
    /// </summary>
    public record WifiClientHistoryPoint
    {
        public required DateTime Time { get; init; }
        public required string Band { get; init; }
        public string? ClientMac { get; init; }
        public double? SignalDbm { get; init; }
        public double? TxThroughputBps { get; init; }
        public double? RxThroughputBps { get; init; }
        public long? TxRateKbps { get; init; }
        public long? RxRateKbps { get; init; }
    }

    // ---- Buffer + flush ----

    private void Enqueue(PointData point, bool longterm)
    {
        _writeBuffer.Enqueue(new BufferedPoint(point, longterm));
        if (_writeBuffer.Count >= _maxBufferSize)
        {
            _ = FlushAsync();
        }
    }

    public async Task FlushAsync()
    {
        if (!IsConfigured) return;
        if (!await _flushSemaphore.WaitAsync(0)) return;
        try
        {
            await FlushBufferedPointsBestEffortAsync();
        }
        finally
        {
            _flushSemaphore.Release();
        }
    }

    // Caller must hold _flushSemaphore; neither flush helper acquires it.
    private async Task FlushBufferedPointsBestEffortAsync(CancellationToken ct = default)
    {
        try
        {
            await FlushBufferedPointsAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (InfluxDB.Client.Core.Exceptions.HttpException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex)
        {
            if (ShouldLogFailure(ex.Message))
                _logger.LogError(ex, "Failed to flush monitoring points to InfluxDB — points dropped");
            else
                _logger.LogDebug("Failed to flush monitoring points to InfluxDB ({Error}) — points dropped", ex.Message);
        }
    }

    private async Task FlushBufferedPointsAsync(CancellationToken ct = default)
    {
        var primary = new List<PointData>();
        var longterm = new List<PointData>();
        while (_writeBuffer.TryDequeue(out var buffered))
        {
            if (buffered.Longterm) longterm.Add(buffered.Point);
            else primary.Add(buffered.Point);
        }

        if (primary.Count > 0 && _writeApi != null && !string.IsNullOrEmpty(_bucket))
            await _writeApi.WritePointsAsync(primary, _bucket, _org, ct);
        if (longterm.Count > 0 && _writeApi != null && !string.IsNullOrEmpty(_longtermBucket))
            await _writeApi.WritePointsAsync(longterm, _longtermBucket, _org, ct);

        if (primary.Count + longterm.Count > 0)
            _logger.LogDebug(
                "Flushed {Primary} points to {Bucket}, {Longterm} to {LongtermBucket}",
                primary.Count, _bucket, longterm.Count, _longtermBucket);
    }

    private async Task RunFlushLoopAsync(CancellationToken ct)
    {
        try
        {
            while (_flushTimer != null && await _flushTimer.WaitForNextTickAsync(ct))
            {
                if (!_writeBuffer.IsEmpty)
                    await FlushAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Monitoring flush loop crashed");
        }
    }

    /// <summary>
    /// No-op. Instances are owned by MonitoringInfluxRegistry but handed out
    /// through a scoped forwarding registration, so the DI container calls
    /// DisposeAsync whenever a request/circuit scope ends. Disposing here would
    /// tear down the shared client (its config/flush semaphores) out from under
    /// the collection agent, ISP Health, and chart reads - every subsequent call
    /// then throws ObjectDisposedException. Only the registry may tear it down,
    /// via DisposeOwnedAsync. Mirrors UniFiConnectionService.Dispose/DisposeOwned.
    /// </summary>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Real teardown, invoked only by the owning registry at app shutdown.</summary>
    public async ValueTask DisposeOwnedAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await _timerCts.CancelAsync(); } catch { }
        if (_flushTask != null)
        {
            try { await _flushTask; } catch { }
        }
        // Intentionally do NOT flush remaining buffered writes. The buffer contains
        // latency probes from the last ~5s that timed out during shutdown — flushing
        // them writes artificial 100% loss to InfluxDB.
        await DisposeClientAsync();
        _timerCts.Dispose();
        _backfillCancellation.Dispose();
        _flushSemaphore.Dispose();
        _configLock.Dispose();
        _speedTestMutationLock.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task DisposeClientAsync()
    {
        _flushTimer?.Dispose();
        _flushTimer = null;
        if (_flushTask != null)
        {
            try { await _flushTask; } catch { }
            _flushTask = null;
        }
        _client?.Dispose();
        _client = null;
        _initialized = false;
        _writeApi = null;
        _rawQueryHttp?.Dispose();
        _rawQueryHttp = null;
    }

    /// <summary>
    /// Lowercases and colon-separates a MAC, then drops every character a MAC cannot hold. Read
    /// paths interpolate the result straight into a Flux predicate, so the strip is what keeps a
    /// caller-supplied value from closing the filter and appending its own Flux - stripped, it can
    /// only ever match nothing. The two non-MAC client_mac tag values written here
    /// (<see cref="ClientWanCoverageMarker"/>, <see cref="ClientWanUnattributed"/>) bypass this by design.
    /// </summary>
    private static string NormalizeMac(string mac)
    {
        if (string.IsNullOrEmpty(mac)) return string.Empty;

        var kept = new char[mac.Length];
        var length = 0;
        foreach (var c in mac)
        {
            var lowered = c == '-' ? ':' : char.ToLowerInvariant(c);
            if (lowered is (>= '0' and <= '9') or (>= 'a' and <= 'f') or ':')
                kept[length++] = lowered;
        }

        return new string(kept, 0, length);
    }

    private static string? Truncate(string? s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max];

    private readonly record struct BufferedPoint(PointData Point, bool Longterm);
}

public record InfluxHealthResult(bool Reachable, string? Error);
