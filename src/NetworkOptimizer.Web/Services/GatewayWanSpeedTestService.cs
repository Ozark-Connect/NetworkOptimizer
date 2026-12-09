using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Alerts.Events;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services.Ssh;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Service for running WAN speed tests directly on the gateway via SSH.
/// Deploys the uwnspeedtest binary to the gateway and runs it on a specific WAN interface,
/// using UWN's distributed HTTP speed test network for accurate measurement.
/// This measures true WAN throughput without LAN traversal overhead.
/// One instance exists per site, owned by <see cref="SpeedTestServiceRegistry"/>:
/// the test runs on that site's gateway (its own SSH settings) and results land in
/// that site's database. This is how a remote site's WAN gets speed tested - the
/// binary runs on the site's gateway, so the measurement never traverses the
/// path back to this server.
/// </summary>
public class GatewayWanSpeedTestService : IGatewayWanSpeedTestService
{
    private const string RemoteBinaryPath = NetworkOptimizer.Sqm.ScriptGenerator.UwnSpeedtestPath;
    private const string StagedBinaryPath = RemoteBinaryPath + ".new";
    private const string LocalBinaryName = "uwnspeedtest-linux-arm64";

    private readonly ILogger<GatewayWanSpeedTestService> _logger;
    private readonly IGatewaySshService _gatewaySsh;
    private readonly SshClientService _sshClient;
    private readonly IDbContextFactory<NetworkOptimizerDbContext> _dbFactory;
    private readonly NetworkOptimizer.Storage.Services.SiteDbContextFactory _siteDbFactory;
    private readonly INetworkPathAnalyzer _pathAnalyzer;
    private readonly IAlertEventBus? _alertEventBus;
    private readonly MonitoringInfluxRegistry? _influxRegistry;
    private readonly IServiceProvider _serviceProvider;
    private readonly SpeedTestResultNotifier? _resultNotifier;
    private readonly string _siteSlug;
    private readonly bool _isDefault;

    // Observable test state (polled by UI components)
    private readonly object _lock = new();
    private bool _isRunning;
    private string _currentPhase = "";
    private int _currentPercent;
    private string? _currentStatus;
    private Iperf3Result? _lastCompletedResult;

    /// <summary>Whether a gateway WAN speed test is currently running.</summary>
    public bool IsRunning { get { lock (_lock) return _isRunning; } }

    /// <summary>Current test progress snapshot for UI polling.</summary>
    public (string Phase, int Percent, string? Status) CurrentProgress
    {
        get { lock (_lock) return (_currentPhase, _currentPercent, _currentStatus); }
    }

    /// <summary>Last completed result from the current session.</summary>
    public Iperf3Result? LastCompletedResult
    {
        get { lock (_lock) return _lastCompletedResult; }
    }

    // Task-returning on the gated interface: the gate interceptor only intercepts Task-returning
    // members asynchronously, so a gated property blocks its role lookup on the circuit. The
    // properties above stay for this class's own use.

    /// <inheritdoc cref="IGatewayWanSpeedTestService.IsRunningAsync" />
    public Task<bool> IsRunningAsync() => Task.FromResult(IsRunning);

    /// <inheritdoc cref="IGatewayWanSpeedTestService.GetCurrentProgressAsync" />
    public Task<(string Phase, int Percent, string? Status)> GetCurrentProgressAsync()
        => Task.FromResult(CurrentProgress);

    /// <inheritdoc cref="IGatewayWanSpeedTestService.GetLastCompletedResultAsync" />
    public Task<Iperf3Result?> GetLastCompletedResultAsync() => Task.FromResult(LastCompletedResult);

    /// <summary>Fired when background path analysis completes for a result.</summary>
    public event Action<int>? OnPathAnalysisComplete;

    public GatewayWanSpeedTestService(
        ILogger<GatewayWanSpeedTestService> logger,
        GatewaySshRegistry gatewaySshRegistry,
        SshClientService sshClient,
        IDbContextFactory<NetworkOptimizerDbContext> dbFactory,
        NetworkOptimizer.Storage.Services.SiteDbContextFactory siteDbFactory,
        INetworkPathAnalyzer pathAnalyzer,
        IServiceProvider serviceProvider,
        Licensing.LicenseStateService? licenseState = null,
        IAlertEventBus? alertEventBus = null,
        string siteSlug = SiteManagementService.DefaultSiteSlug,
        MonitoringInfluxRegistry? influxRegistry = null,
        SpeedTestResultNotifier? resultNotifier = null)
    {
        _resultNotifier = resultNotifier;
        _licenseState = licenseState;
        _logger = logger;
        _siteSlug = string.IsNullOrEmpty(siteSlug) ? SiteManagementService.DefaultSiteSlug : siteSlug;
        _isDefault = _siteSlug == SiteManagementService.DefaultSiteSlug;
        _gatewaySsh = gatewaySshRegistry.GetFor(_siteSlug);
        _sshClient = sshClient;
        _dbFactory = dbFactory;
        _siteDbFactory = siteDbFactory;
        _pathAnalyzer = pathAnalyzer;
        _alertEventBus = alertEventBus;
        _influxRegistry = influxRegistry;
        _serviceProvider = serviceProvider;
    }

    private readonly Licensing.LicenseStateService? _licenseState;

    /// <summary>Context for the database holding this instance's site data.</summary>
    private NetworkOptimizerDbContext CreateSiteDb()
    {
        if (!_isDefault)
            return _siteDbFactory.CreateForSite(_siteSlug, isDefault: false);
        return _dbFactory.CreateDbContext();
    }

    /// <summary>
    /// Check if the uwnspeedtest binary is deployed and up to date.
    /// Compares MD5 hash of remote binary against local to detect updates.
    /// </summary>
    public async Task<(bool Deployed, bool NeedsUpdate)> CheckBinaryStatusAsync()
    {
        try
        {
            var settings = await _gatewaySsh.GetSettingsAsync();
            if (string.IsNullOrEmpty(settings.Host) || !settings.HasCredentials || !settings.Enabled)
                return (false, false);

            var result = await _gatewaySsh.RunCommandAsync(
                $"{RemoteBinaryPath} -version", TimeSpan.FromSeconds(10));

            if (!result.success)
                return (false, false);

            // Compare MD5 hashes to detect updates (size comparison is unreliable)
            var localPath = Path.Combine(AppContext.BaseDirectory, "tools", LocalBinaryName);
            if (File.Exists(localPath))
            {
                var localHash = ComputeMd5(localPath);
                var hashResult = await _gatewaySsh.RunCommandAsync(
                    $"md5sum {RemoteBinaryPath} 2>/dev/null | cut -d' ' -f1",
                    TimeSpan.FromSeconds(10));

                if (hashResult.success)
                {
                    var remoteHash = hashResult.output.Trim();
                    if (!string.Equals(localHash, remoteHash, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogInformation("uwnspeedtest binary hash mismatch (local: {Local}, remote: {Remote}) - update needed",
                            localHash, remoteHash);
                        return (true, true);
                    }
                }
            }

            return (true, false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to check uwnspeedtest binary status on gateway");
            return (false, false);
        }
    }

    private static string ComputeMd5(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var hash = System.Security.Cryptography.MD5.HashData(stream);
        return Convert.ToHexStringLower(hash);
    }

    public async Task<(bool Success, bool Updated, string? Error)> EnsureBinaryAsync(CancellationToken ct = default)
    {
        var (deployed, needsUpdate) = await CheckBinaryStatusAsync();
        if (deployed && !needsUpdate)
            return (true, false, null);
        var (ok, error) = await DeployBinaryAsync(ct);
        return (ok, ok, error);
    }

    /// <summary>
    /// Deploy or update the uwnspeedtest binary to the gateway via SFTP.
    /// </summary>
    public async Task<(bool Success, string? Error)> DeployBinaryAsync(CancellationToken ct = default)
    {
        try
        {
            var localPath = Path.Combine(AppContext.BaseDirectory, "tools", LocalBinaryName);
            if (!File.Exists(localPath))
            {
                _logger.LogWarning("uwnspeedtest binary not found at {Path}", localPath);
                return (false, "Gateway speed test binary not found. It may not be included in this build.");
            }

            var settings = await _gatewaySsh.GetSettingsAsync();
            if (string.IsNullOrEmpty(settings.Host) || !settings.HasCredentials)
                return (false, "Gateway SSH not configured");
            if (!settings.Enabled)
                return (false, "Gateway SSH access is disabled");
            // An offline agent also makes GetConnectionInfoAsync return null; say so, not "not configured".
            if (await _gatewaySsh.IsAwaitingAgentTunnelAsync())
                return (false, GatewaySshService.AwaitingAgentMessage);

            // Connection info for the SFTP upload, with decrypted credentials and any
            // agent-tunnel routing applied by the site's gateway SSH service.
            var connection = await _gatewaySsh.GetConnectionInfoAsync();
            if (connection == null)
                return (false, "Gateway SSH not configured");

            // Upload beside the live binary and rename over it: Adaptive SQM's calibration runs it
            // from cron, and an in-place write could hand that run a partial file (or fail on a busy one).
            _logger.LogInformation("Deploying uwnspeedtest binary to gateway {Host}", settings.Host);
            await _sshClient.UploadBinaryAsync(connection, localPath, StagedBinaryPath, ct);

            var chmodResult = await _gatewaySsh.RunCommandAsync(
                $"chmod +x {StagedBinaryPath}", TimeSpan.FromSeconds(10), ct);

            if (!chmodResult.success)
            {
                _logger.LogWarning("Failed to chmod uwnspeedtest: {Output}", chmodResult.output);
                await _gatewaySsh.RunCommandAsync($"rm -f {StagedBinaryPath}", TimeSpan.FromSeconds(10), ct);
                return (false, $"Failed to set binary permissions: {chmodResult.output}");
            }

            var versionResult = await _gatewaySsh.RunCommandAsync(
                $"{StagedBinaryPath} -version && mv -f {StagedBinaryPath} {RemoteBinaryPath}", TimeSpan.FromSeconds(10), ct);

            if (versionResult.success)
            {
                _logger.LogInformation("uwnspeedtest binary deployed successfully: {Version}", versionResult.output.Trim());
                return (true, null);
            }

            await _gatewaySsh.RunCommandAsync($"rm -f {StagedBinaryPath}", TimeSpan.FromSeconds(10), ct);
            return (false, $"Binary deployed but version check failed: {versionResult.output}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to deploy uwnspeedtest binary to gateway");
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Run a gateway-direct WAN speed test on a specific interface,
    /// or run parallel tests on all WAN interfaces simultaneously when allInterfaces is provided.
    /// </summary>
    public async Task<Iperf3Result?> RunTestAsync(
        string interfaceName,
        string? wanNetworkGroup,
        string? wanName,
        Action<(string Phase, int Percent, string? Status)>? onProgress = null,
        IReadOnlyList<WanInterfaceInfo>? allInterfaces = null,
        bool maxMode = false,
        CancellationToken cancellationToken = default,
        GatewayWanTestOptions? options = null)
    {
        options ??= new GatewayWanTestOptions();
        if (_licenseState != null && !_licenseState.IsSiteOperational(_siteSlug))
        {
            _logger.LogWarning("Gateway WAN speed test refused: site {Site} is license-restricted", _siteSlug);
            lock (_lock) { _currentPhase = "Error"; _currentPercent = 0; _currentStatus = Licensing.LicenseGuard.RestrictedMessage; }
            onProgress?.Invoke(("Error", 0, Licensing.LicenseGuard.RestrictedMessage));
            return null;
        }

        lock (_lock)
        {
            if (_isRunning)
            {
                _logger.LogWarning("Gateway WAN speed test already in progress");
                return null;
            }
            _isRunning = true;
            // An ephemeral run (a learning sample) is not the page's run, so it leaves the last
            // shown result alone.
            if (!options.Ephemeral)
                _lastCompletedResult = null;
        }

        try
        {
            var isParallel = allInterfaces != null && allInterfaces.Count > 1;
            _logger.LogInformation("Starting gateway WAN speed test on {Interface}",
                isParallel ? $"{allInterfaces!.Count} WAN links in parallel"
                : string.IsNullOrEmpty(interfaceName) ? "default route" : $"interface {interfaceName}");

            void Report(string phase, int percent, string? status)
            {
                lock (_lock) { _currentPhase = phase; _currentPercent = percent; _currentStatus = status; }
                onProgress?.Invoke((phase, percent, status));
            }

            // Phase 1: Check/deploy binary (0-10%)
            Report("Preparing", 2, "Checking gateway binary...");
            var (deployed, needsUpdate) = await CheckBinaryStatusAsync();
            if (!deployed || needsUpdate)
            {
                var action = needsUpdate ? "Updating" : "Deploying";
                Report("Deploying", 5, $"{action} speed test binary on gateway...");
                var (deploySuccess, deployError) = await DeployBinaryAsync(cancellationToken);
                if (!deploySuccess)
                {
                    Report("Error", 0, deployError);
                    return await FailResultAsync(deployError, wanNetworkGroup, wanName, options);
                }
            }
            Report("Preparing", 8, "Binary ready");

            // Phase 2: Run test(s) via SSH (10-95%)
            if (isParallel)
            {
                return await RunParallelWanTests(allInterfaces!, maxMode, Report, cancellationToken);
            }

            return await RunSingleWanTest(interfaceName, wanNetworkGroup, wanName, maxMode, options, Report, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Gateway WAN speed test cancelled");
            lock (_lock) { _currentPhase = "Cancelled"; _currentPercent = 0; _currentStatus = "Test cancelled"; }
            onProgress?.Invoke(("Cancelled", 0, "Test cancelled"));
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gateway WAN speed test failed");
            lock (_lock) { _currentPhase = "Error"; _currentPercent = 0; _currentStatus = ex.Message; }
            onProgress?.Invoke(("Error", 0, ex.Message));
            return await FailResultAsync(ex.Message, wanNetworkGroup, wanName, options);
        }
        finally
        {
            lock (_lock) _isRunning = false;
        }
    }

    private async Task<Iperf3Result?> RunSingleWanTest(
        string interfaceName,
        string? wanNetworkGroup,
        string? wanName,
        bool maxMode,
        GatewayWanTestOptions options,
        Action<string, int, string?> report,
        CancellationToken cancellationToken)
    {
        var ifaceArg = "";
        if (!string.IsNullOrEmpty(interfaceName))
        {
            ValidateInterfaceName(interfaceName);
            ifaceArg = $" --interface {interfaceName}";
        }

        var (servers, streams) = maxMode ? (6, 24) : (4, 20);
        if (options.Streams is > 0)
            streams = Math.Clamp(options.Streams.Value, 1, 48);
        var duration = Math.Clamp(options.DurationSeconds, 2, 60);
        var binaryCommand = $"{RemoteBinaryPath}{ifaceArg} -streams {streams} -servers {servers} -duration {duration}";
        // An ephemeral sample (SQM learning) skips the idle loss phase: it only holds the shaper lift longer.
        if (options.Ephemeral)
            binaryCommand += " -loss-duration 0";

        // With a shaper lift the binary runs inside a wrapper that raises the WAN's HTB roots to
        // the probe rates first and restores them from an EXIT trap, all in the one SSH session.
        string command;
        if (options.ShaperLift is { } lift && !string.IsNullOrEmpty(interfaceName))
        {
            var wrapper = NetworkOptimizer.Sqm.SqmShaperLiftScript.Wrap(
                binaryCommand, interfaceName, lift.DownloadProbeMbps, lift.UploadProbeMbps, lift.RateProportionalDownloadBurst);
            command = NetworkOptimizer.Sqm.SqmShaperLiftScript.ToRemoteCommand(wrapper, interfaceName);
        }
        else
        {
            command = binaryCommand + " 2>/dev/null";
        }

        var sshTask = _gatewaySsh.RunCommandAsync(
            command, TimeSpan.FromSeconds(120), cancellationToken);

        await WanSpeedTestProgressAnimator.AnimateStepsAsync(sshTask, report, cancellationToken);

        var result = await sshTask;

        if (!result.success)
        {
            var error = $"Gateway speed test failed: {ExtractBinaryError(result.output)}";
            _logger.LogWarning("Gateway speed test failed: {Output}", result.output);
            report("Error", 0, error);
            return await FailResultAsync(error, wanNetworkGroup, wanName, options);
        }

        report("Parsing", 95, "Processing results...");
        var testResult = ParseResult(result.output, interfaceName, wanNetworkGroup, wanName, out var phases);

        if (testResult == null)
        {
            var error = "Failed to parse speed test output";
            report("Error", 0, error);
            return await FailResultAsync(error, wanNetworkGroup, wanName, options);
        }

        if (options.Ephemeral)
        {
            // The caller keeps its own record. Nothing is stored, alerted, or analyzed, and the
            // page's "last result" is left alone so a learning sample never shows up as a run.
            report("Complete", 100, $"Down: {testResult.DownloadMbps:F1} / Up: {testResult.UploadMbps:F1} Mbps");
            return testResult;
        }

        return await SaveAndCompleteResult(testResult, interfaceName, report, cancellationToken, phases);
    }

    /// <summary>
    /// The binary exits non-zero and prints its failure as JSON. Returns that JSON's error text, or
    /// the output unchanged when it is not the binary's JSON (an SSH or shell failure).
    /// </summary>
    internal static string ExtractBinaryError(string output)
    {
        try
        {
            var json = JsonSerializer.Deserialize<WanSpeedTestResult>(output, JsonOptions);
            if (!string.IsNullOrWhiteSpace(json?.Error))
                return json.Error;
        }
        catch (JsonException)
        {
        }
        return output.Trim();
    }

    /// <summary>A failed result: stored for a normal run, returned unstored for an ephemeral one.</summary>
    private async Task<Iperf3Result?> FailResultAsync(string? errorMessage, string? wanNetworkGroup, string? wanName, GatewayWanTestOptions options) =>
        options.Ephemeral
            ? BuildFailedResult(errorMessage, wanNetworkGroup, wanName)
            : await SaveFailedResultAsync(errorMessage, wanNetworkGroup, wanName);

    private async Task<Iperf3Result?> RunParallelWanTests(
        IReadOnlyList<WanInterfaceInfo> interfaces,
        bool maxMode,
        Action<string, int, string?> report,
        CancellationToken cancellationToken)
    {
        report("Testing", 12, $"Testing {interfaces.Count} WAN links in parallel...");

        // Validate all interface names up front
        foreach (var wan in interfaces)
            ValidateInterfaceName(wan.Interface);

        // Launch parallel SSH commands, one per WAN interface
        // Synchronized start: all binaries do setup independently, then begin throughput at the same time
        // Split connections proportionally based on WAN count and max mode
        // 25 s covers setup plus the idle packet loss phase; the binary trims that phase to fit.
        var startAt = DateTimeOffset.UtcNow.AddSeconds(25).ToUnixTimeSeconds();
        var (perWanServers, perWanStreams) = (interfaces.Count, maxMode) switch
        {
            (1, true) => (6, 24),
            (2, true) => (5, 20),
            (3, true) => (4, 16),
            ( <= 3, false) => (4, 20),
            (4, _) => (3, 12),
            (5, true) => (3, 12),
            (5, false) => (2, 8),
            (_, true) => (2, 8),   // 6+ WANs, max mode
            _ => (2, 4)            // 6+ WANs, normal mode
        };
        _logger.LogDebug("Parallel WAN test: startAt={StartAt} ({WANCount} WANs, {Servers} servers/{Streams} streams each)",
            startAt, interfaces.Count, perWanServers, perWanStreams);

        var sshTasks = interfaces.Select(wan =>
        {
            var cmd = $"{RemoteBinaryPath} --interface {wan.Interface} -servers {perWanServers} -streams {perWanStreams} -duration 8 -start-at {startAt} 2>/dev/null";
            _logger.LogDebug("WAN {Interface}: {Command}", wan.Interface, cmd);
            return _gatewaySsh.RunCommandAsync(cmd, TimeSpan.FromSeconds(120), cancellationToken);
        }).ToList();

        var allTask = Task.WhenAll(sshTasks);
        await WanSpeedTestProgressAnimator.AnimateStepsAsync(allTask, report, cancellationToken);

        var results = await allTask;

        // Parse each result
        var parsedResults = new List<(WanSpeedTestResult json, WanInterfaceInfo wan)>();
        for (var i = 0; i < results.Length; i++)
        {
            var wan = interfaces[i];
            if (!results[i].success)
            {
                _logger.LogWarning("WAN test on {Interface} failed: {Output}", wan.Interface, results[i].output);
                continue;
            }

            try
            {
                var json = JsonSerializer.Deserialize<WanSpeedTestResult>(results[i].output, JsonOptions);
                if (json?.Success == true)
                    parsedResults.Add((json, wan));
                else
                    _logger.LogWarning("WAN test on {Interface} reported failure: {Error}", wan.Interface, json?.Error);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed to parse result for {Interface}", wan.Interface);
            }
        }

        if (parsedResults.Count == 0)
        {
            report("Error", 0, "All WAN tests failed");
            var failGroups = interfaces
                .Select(w => w.NetworkGroup ?? "WAN")
                .Distinct().OrderBy(g => g);
            var failNames = interfaces
                .Select(w => !string.IsNullOrEmpty(w.Name) ? w.Name : w.NetworkGroup ?? "WAN")
                .Distinct().OrderBy(n => n);
            return await SaveFailedResultAsync("All WAN interface tests failed",
                string.Join("+", failGroups), string.Join(" + ", failNames));
        }

        report("Processing", 92, $"{parsedResults.Count}/{interfaces.Count} WANs completed");

        var testResult = AggregateParallelResults(parsedResults);

        _logger.LogInformation(
            "Gateway WAN speed test complete ({Count} WANs): Down {Download:F1} Mbps, Up {Upload:F1} Mbps",
            parsedResults.Count, testResult.DownloadMbps, testResult.UploadMbps);

        return await SaveAndCompleteResult(testResult, "all WANs", report, cancellationToken);
    }

    private Iperf3Result AggregateParallelResults(List<(WanSpeedTestResult json, WanInterfaceInfo wan)> results)
    {
        double totalDownBps = 0, totalUpBps = 0;
        long totalDownBytes = 0, totalUpBytes = 0;
        var bestLatency = double.MaxValue;
        double worstJitter = 0;
        int totalStreams = 0, maxDuration = 0;
        var dlLatencies = new List<double>();
        var dlJitters = new List<double>();
        var ulLatencies = new List<double>();
        var ulJitters = new List<double>();
        var serverColoCounts = new Dictionary<string, int>();
        var notesParts = new List<string>();
        string? primaryServerHost = null;

        foreach (var (json, wan) in results)
        {
            totalDownBps += json.Download?.Bps ?? 0;
            totalUpBps += json.Upload?.Bps ?? 0;
            totalDownBytes += json.Download?.Bytes ?? 0;
            totalUpBytes += json.Upload?.Bytes ?? 0;
            totalStreams += json.Streams;
            if (json.DurationSeconds > maxDuration)
                maxDuration = json.DurationSeconds;

            if (json.Latency != null)
            {
                if (json.Latency.UnloadedMs < bestLatency) bestLatency = json.Latency.UnloadedMs;
                if (json.Latency.JitterMs > worstJitter) worstJitter = json.Latency.JitterMs;
            }

            if (json.Download?.LoadedLatencyMs > 0) dlLatencies.Add(json.Download.LoadedLatencyMs);
            if (json.Download?.LoadedJitterMs > 0) dlJitters.Add(json.Download.LoadedJitterMs);
            if (json.Upload?.LoadedLatencyMs > 0) ulLatencies.Add(json.Upload.LoadedLatencyMs);
            if (json.Upload?.LoadedJitterMs > 0) ulJitters.Add(json.Upload.LoadedJitterMs);

            // Collect individual server cities for collapsed DeviceName
            var colo = json.Metadata?.Colo;
            if (!string.IsNullOrEmpty(colo))
            {
                // Colo format: "Dallas, TX (x2) | Chicago, IL" - split on " | "
                foreach (var part in colo.Split(" | ", StringSplitOptions.RemoveEmptyEntries))
                {
                    // Strip existing count suffix like " (x2)" to get base city
                    var city = System.Text.RegularExpressions.Regex.Replace(part.Trim(), @"\s*\(x?\d+\)$", "");
                    // Parse count if present, default to 1
                    var countMatch = System.Text.RegularExpressions.Regex.Match(part, @"\(x?(\d+)\)");
                    var count = countMatch.Success ? int.Parse(countMatch.Groups[1].Value) : 1;
                    serverColoCounts[city] = serverColoCounts.GetValueOrDefault(city) + count;
                }
            }

            // Build per-WAN breakdown for Notes
            var wanLabel = !string.IsNullOrEmpty(wan.Name) ? wan.Name : wan.Interface;
            var downMbps = (json.Download?.Bps ?? 0) / 1_000_000.0;
            var upMbps = (json.Upload?.Bps ?? 0) / 1_000_000.0;
            var parts = new List<string> { $"{wanLabel}: {downMbps:F0}/{upMbps:F0} Mbps" };
            if (json.Latency != null)
                parts.Add($"ping {json.Latency.UnloadedMs:F1} ms");
            if (json.Download?.LoadedLatencyMs > 0)
                parts.Add($"dl latency {json.Download.LoadedLatencyMs:F1} ms");
            if (json.Upload?.LoadedLatencyMs > 0)
                parts.Add($"ul latency {json.Upload.LoadedLatencyMs:F1} ms");
            parts.Add($"{json.Streams} streams");
            notesParts.Add(string.Join(", ", parts));

            primaryServerHost ??= json.Metadata?.ServerHost;
        }

        var deviceName = serverColoCounts.Count > 0
            ? string.Join(" | ", serverColoCounts.Select(kvp =>
                kvp.Value > 1 ? $"{kvp.Key} ({kvp.Value})" : kvp.Key))
            : "UWN";

        // Build combo from the interfaces that were actually tested
        var comboGroups = results
            .Select(r => r.wan.NetworkGroup ?? "WAN")
            .Distinct().OrderBy(g => g).ToList();
        var comboGroup = string.Join("+", comboGroups);
        var comboName = string.Join(" + ", results
            .Select(r => !string.IsNullOrEmpty(r.wan.Name) ? r.wan.Name : r.wan.NetworkGroup ?? "WAN")
            .Distinct().OrderBy(n => n));

        var aggregate = new Iperf3Result
        {
            Direction = SpeedTestDirection.UwnWanGateway,
            DeviceHost = primaryServerHost ?? "UWN Test",
            DeviceName = deviceName,
            Notes = string.Join("\n", notesParts),
            DeviceType = "WAN",
            DownloadBitsPerSecond = totalDownBps,
            UploadBitsPerSecond = totalUpBps,
            DownloadBytes = totalDownBytes,
            UploadBytes = totalUpBytes,
            PingMs = bestLatency == double.MaxValue ? 0 : bestLatency,
            JitterMs = worstJitter,
            DownloadLatencyMs = dlLatencies.Count > 0 ? dlLatencies.Average() : null,
            DownloadJitterMs = dlJitters.Count > 0 ? dlJitters.Average() : null,
            UploadLatencyMs = ulLatencies.Count > 0 ? ulLatencies.Average() : null,
            UploadJitterMs = ulJitters.Count > 0 ? ulJitters.Average() : null,
            WanNetworkGroup = comboGroup,
            WanName = comboName,
            ParallelStreams = totalStreams,
            DurationSeconds = maxDuration,
            TestTime = DateTime.UtcNow,
            Success = true,
        };
        WanLossMapper.Apply(aggregate, results.Select(r => r.json).ToList());
        return aggregate;
    }

    private async Task<Iperf3Result?> SaveAndCompleteResult(
        Iperf3Result testResult,
        string interfaceLabel,
        Action<string, int, string?> report,
        CancellationToken cancellationToken,
        WanTestPhases? phases = null)
    {
        report("Saving", 98, "Saving results...");
        await using var db = CreateSiteDb();
        db.Iperf3Results.Add(testResult);
        await db.SaveChangesAsync(cancellationToken);
        var resultId = testResult.Id;
        await SpeedTestInfluxExporter.ExportAsync(_influxRegistry, _siteSlug, testResult, _logger);

        _logger.LogInformation(
            "Gateway WAN speed test complete ({Interface}): Down {Download:F1} Mbps, Up {Upload:F1} Mbps, Latency {Latency:F1} ms",
            interfaceLabel, testResult.DownloadMbps, testResult.UploadMbps, testResult.PingMs);

        report("Complete", 100, $"Down: {testResult.DownloadMbps:F1} / Up: {testResult.UploadMbps:F1} Mbps");
        lock (_lock) _lastCompletedResult = testResult;

        // Publish alert event (same wan.speed_completed / wan.speed_degradation
        // events the server-side WAN tests emit). Degradation waits for the background load check.
        var resolvedWanGroup = testResult.WanNetworkGroup;
        if (testResult.Success)
        {
            Func<Task<NetworkOptimizerDbContext>> openDb = () => Task.FromResult(CreateSiteDb());
            var checks = WanTestBackgroundCheck.WillCheck(resolvedWanGroup, phases);
            await WanSpeedAlertPublisher.PublishAsync(_alertEventBus, testResult, openDb, _logger, checkDegradation: !checks);
            if (checks)
                WanTestBackgroundCheck.Schedule(
                    _serviceProvider.GetRequiredService<IServiceScopeFactory>(), _siteSlug, resultId, resolvedWanGroup, phases,
                    openDb, id => OnPathAnalysisComplete?.Invoke(id), _logger,
                    stored => stored == null ? Task.CompletedTask : WanSpeedAlertPublisher.PublishDegradationAsync(_alertEventBus, stored, openDb, _logger));
        }

        _ = Task.Run(async () => await AnalyzePathInBackgroundAsync(resultId, resolvedWanGroup), CancellationToken.None);

        if (testResult.Success)
            _resultNotifier?.NotifyResultSaved(_siteSlug, SpeedTestResultKind.Wan);

        return testResult;
    }

    private static void ValidateInterfaceName(string name)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^[a-zA-Z0-9._-]+$"))
            throw new ArgumentException($"Invalid interface name: {name}");
    }

    /// <summary>
    /// Get recent gateway WAN speed test results.
    /// </summary>
    public Task<List<Iperf3Result>> GetResultsAsync(int count = 50, int hours = 0) =>
        LoadResultsAsync(count, hours, withoutRawJson: false);

    /// <inheritdoc />
    public Task<List<Iperf3Result>> GetHistoryResultsAsync(int hours) =>
        LoadResultsAsync(count: 0, hours, withoutRawJson: true);

    // Include historical Cloudflare gateway results alongside new UWN results
    private static IQueryable<Iperf3Result> GatewayScope(NetworkOptimizerDbContext db) =>
        db.Iperf3Results.Where(r => r.Direction == SpeedTestDirection.UwnWanGateway
                                 || r.Direction == SpeedTestDirection.CloudflareWanGateway);

    /// <inheritdoc />
    public async Task<List<WanResultSource>> GetWanResultSourcesAsync()
    {
        await using var db = CreateSiteDb();
        return await GatewayScope(db).AsNoTracking()
            .Select(r => new WanResultSource(r.WanNetworkGroup, r.WanName, r.Success))
            .Distinct()
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<Iperf3Result?> GetLatestSuccessfulResultAsync()
    {
        await using var db = CreateSiteDb();
        return await NetworkOptimizer.Storage.Helpers.Iperf3ResultQueries.WithoutRawJson(
                NetworkOptimizer.Storage.Helpers.Iperf3ResultQueries.NewestFirst(
                    GatewayScope(db).AsNoTracking().Where(r => r.Success)), db)
            .FirstOrDefaultAsync();
    }

    private async Task<List<Iperf3Result>> LoadResultsAsync(int count, int hours, bool withoutRawJson)
    {
        await using var db = CreateSiteDb();
        var query = GatewayScope(db);

        if (hours > 0)
        {
            var cutoff = DateTime.UtcNow.AddHours(-hours);
            query = query.Where(r => r.TestTime >= cutoff);
        }

        query = query.OrderByDescending(r => r.TestTime);

        if (count > 0)
            query = query.Take(count);

        if (withoutRawJson)
            query = NetworkOptimizer.Storage.Helpers.Iperf3ResultQueries.WithoutRawJson(query, db);

        return await query.ToListAsync();
    }

    /// <summary>
    /// Delete a gateway WAN speed test result.
    /// </summary>
    public async Task<bool> DeleteResultAsync(int id)
    {
        await using var db = CreateSiteDb();
        var result = await db.Iperf3Results.FindAsync(id);
        if (result == null || (result.Direction != SpeedTestDirection.UwnWanGateway
                            && result.Direction != SpeedTestDirection.CloudflareWanGateway))
            return false;

        db.Iperf3Results.Remove(result);
        await db.SaveChangesAsync();
        _logger.LogInformation("Deleted gateway WAN speed test result {Id}", id);
        await SpeedTestInfluxExporter.SynchronizeMutationAsync(_influxRegistry, _siteSlug, result, _logger);
        return true;
    }

    /// <summary>
    /// Update notes for a gateway WAN speed test result.
    /// </summary>
    public async Task<bool> UpdateNotesAsync(int id, string? notes)
    {
        await using var db = CreateSiteDb();
        var result = await db.Iperf3Results.FindAsync(id);
        if (result == null || (result.Direction != SpeedTestDirection.UwnWanGateway
                            && result.Direction != SpeedTestDirection.CloudflareWanGateway))
            return false;

        result.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        await db.SaveChangesAsync();
        return true;
    }

    /// <summary>
    /// Reassign WAN interface for a result and re-run path analysis.
    /// </summary>
    public async Task<bool> UpdateWanAssignmentAsync(int id, string wanNetworkGroup, string? wanName)
    {
        await using var db = CreateSiteDb();
        var result = await db.Iperf3Results.FindAsync(id);
        if (result == null || (result.Direction != SpeedTestDirection.UwnWanGateway
                            && result.Direction != SpeedTestDirection.CloudflareWanGateway))
            return false;

        var original = (Iperf3Result)db.Entry(result).CurrentValues.Clone().ToObject();
        result.WanNetworkGroup = wanNetworkGroup;
        result.WanName = wanName;
        result.PathAnalysisJson = null;
        await db.SaveChangesAsync();

        _logger.LogInformation("Reassigned WAN for gateway result {Id} to {Group} ({Name})", id, wanNetworkGroup, wanName);
        await SpeedTestInfluxExporter.SynchronizeMutationAsync(_influxRegistry, _siteSlug, original, _logger);
        _ = Task.Run(async () => await AnalyzePathInBackgroundAsync(id, resolvedWanGroup: wanNetworkGroup), CancellationToken.None);

        return true;
    }

    private Iperf3Result? ParseResult(string jsonOutput, string interfaceName, string? wanNetworkGroup, string? wanName, out WanTestPhases? phases)
    {
        phases = null;
        try
        {
            var json = JsonSerializer.Deserialize<WanSpeedTestResult>(jsonOutput, JsonOptions);
            if (json == null) return null;

            if (!json.Success)
            {
                _logger.LogWarning("Gateway speed test reported failure: {Error}", json.Error);
                return new Iperf3Result
                {
                    Direction = SpeedTestDirection.UwnWanGateway,
                    DeviceHost = "UWN Test",
                    DeviceName = $"Gateway ({interfaceName})",
                    DeviceType = "WAN",
                    WanNetworkGroup = wanNetworkGroup,
                    WanName = wanName,
                    TestTime = DateTime.UtcNow,
                    Success = false,
                    ErrorMessage = json.Error ?? "Test failed"
                };
            }

            var serverInfo = json.Metadata?.Colo ?? "";
            var edgeInfo = !string.IsNullOrEmpty(serverInfo) ? serverInfo : "UWN";
            var serverHost = !string.IsNullOrEmpty(json.Metadata?.ServerHost) ? json.Metadata.ServerHost : "UWN Test";

            var result = new Iperf3Result
            {
                Direction = SpeedTestDirection.UwnWanGateway,
                DeviceHost = serverHost,
                DeviceName = edgeInfo,
                DeviceType = "WAN",
                DownloadBitsPerSecond = json.Download?.Bps ?? 0,
                UploadBitsPerSecond = json.Upload?.Bps ?? 0,
                DownloadBytes = json.Download?.Bytes ?? 0,
                UploadBytes = json.Upload?.Bytes ?? 0,
                PingMs = json.Latency?.UnloadedMs ?? 0,
                JitterMs = json.Latency?.JitterMs ?? 0,
                DownloadLatencyMs = json.Download?.LoadedLatencyMs > 0 ? json.Download.LoadedLatencyMs : null,
                DownloadJitterMs = json.Download?.LoadedJitterMs > 0 ? json.Download.LoadedJitterMs : null,
                UploadLatencyMs = json.Upload?.LoadedLatencyMs > 0 ? json.Upload.LoadedLatencyMs : null,
                UploadJitterMs = json.Upload?.LoadedJitterMs > 0 ? json.Upload.LoadedJitterMs : null,
                WanNetworkGroup = wanNetworkGroup,
                WanName = wanName,
                ParallelStreams = json.Streams,
                DurationSeconds = json.DurationSeconds,
                TestTime = DateTime.UtcNow,
                Success = true,
            };
            WanLossMapper.Apply(result, [json]);
            phases = WanTestPhases.From(json);
            return result;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse uwnspeedtest JSON output");
            return null;
        }
    }

    private static Iperf3Result BuildFailedResult(string? errorMessage, string? wanNetworkGroup, string? wanName) => new()
    {
        Direction = SpeedTestDirection.UwnWanGateway,
        DeviceHost = "UWN Test",
        DeviceName = "Gateway",
        DeviceType = "WAN",
        WanNetworkGroup = wanNetworkGroup,
        WanName = wanName,
        TestTime = DateTime.UtcNow,
        Success = false,
        ErrorMessage = errorMessage,
    };

    private async Task<Iperf3Result?> SaveFailedResultAsync(string? errorMessage, string? wanNetworkGroup, string? wanName)
    {
        try
        {
            var failedResult = BuildFailedResult(errorMessage, wanNetworkGroup, wanName);
            await using var context = CreateSiteDb();
            context.Iperf3Results.Add(failedResult);
            await context.SaveChangesAsync();
            await SpeedTestInfluxExporter.ExportAsync(_influxRegistry, _siteSlug, failedResult, _logger);
            return failedResult;
        }
        catch (Exception saveEx)
        {
            _logger.LogWarning(saveEx, "Failed to save error result");
            return null;
        }
    }

    private async Task AnalyzePathInBackgroundAsync(int resultId, string? resolvedWanGroup = null)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1));

            await using var db = CreateSiteDb();
            var result = await db.Iperf3Results.FindAsync(resultId);
            if (result == null) return;

            // Gateway direct path: Cloudflare → WAN → Gateway (no LAN hops)
            var path = await _pathAnalyzer.CalculateGatewayDirectPathAsync(
                resolvedWanGroup: resolvedWanGroup);

            var analysis = _pathAnalyzer.AnalyzeSpeedTest(
                path,
                result.DownloadMbps,
                result.UploadMbps,
                result.DownloadRetransmits,
                result.UploadRetransmits,
                result.DownloadBytes,
                result.UploadBytes);

            result.PathAnalysis = analysis;
            await db.SaveChangesAsync();

            _logger.LogDebug("Gateway WAN speed test path analysis complete for result {Id}", resultId);
            OnPathAnalysisComplete?.Invoke(resultId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to analyze path for gateway WAN speed test result {Id}", resultId);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter() }
    };

}
