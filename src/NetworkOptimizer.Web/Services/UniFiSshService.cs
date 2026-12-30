using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Ssh;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Service for managing shared SSH credentials and executing SSH commands on UniFi devices.
/// All UniFi network devices (APs, switches) share the same SSH credentials.
/// Uses SSH.NET via SshClientService for cross-platform support.
/// One instance exists per site, owned by <see cref="UniFiSshRegistry"/>: credentials
/// and device configurations come from that site's own database.
/// </summary>
public class UniFiSshService : IUniFiSshService
{
    private readonly ILogger<UniFiSshService> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly ICredentialProtectionService _credentialProtection;
    private readonly SshClientService _sshClient;
    private readonly string _siteSlug;

    // Cache the settings to avoid repeated DB queries
    private UniFiSshSettings? _cachedSettings;
    private DateTime _cacheTime = DateTime.MinValue;
    private readonly TimeSpan _cacheExpiry = TimeSpan.FromMinutes(5);

    public UniFiSshService(
        ILogger<UniFiSshService> logger,
        IServiceProvider serviceProvider,
        ICredentialProtectionService credentialProtection,
        SshClientService sshClient,
        string siteSlug = SiteManagementService.DefaultSiteSlug)
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
        _credentialProtection = credentialProtection;
        _sshClient = sshClient;
        _siteSlug = string.IsNullOrEmpty(siteSlug) ? SiteManagementService.DefaultSiteSlug : siteSlug;
    }

    /// <summary>
    /// Creates a DI scope pinned to this instance's site so scoped services
    /// (repositories, DbContext) hit this site's database.
    /// </summary>
    private IServiceScope CreateSiteScope()
    {
        var scope = _serviceProvider.CreateScope();
        scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteSlug);
        return scope;
    }

    /// <summary>
    /// Routes a device SSH connection through the site's agent tunnel when the
    /// site's devices are reached via agent.
    /// </summary>
    private async Task<SshConnectionInfo> MaybeRouteViaAgentAsync(SshConnectionInfo connection)
    {
        // Every connection this service builds passes through here, so it is also where the site's
        // stored key gets attached - additive to whatever password or key file is already set.
        using (var scope = CreateSiteScope())
        {
            await StoredSshKeyReader.AttachAsync(scope.ServiceProvider, connection);
        }

        var routing = _serviceProvider.GetService<SiteTunnelRouting>();
        if (routing == null) return connection;
        (connection.Host, connection.Port) = await routing.RouteAsync(_siteSlug, connection.Host, connection.Port);
        return connection;
    }

    /// <summary>
    /// Get the shared SSH settings (creates default if none exist)
    /// </summary>
    public async Task<UniFiSshSettings> GetSettingsAsync()
    {
        // Check cache first
        if (_cachedSettings != null && DateTime.UtcNow - _cacheTime < _cacheExpiry)
        {
            return _cachedSettings;
        }

        using var scope = CreateSiteScope();
        var repository = scope.ServiceProvider.GetRequiredService<IUniFiRepository>();

        var settings = await repository.GetUniFiSshSettingsAsync();

        if (settings == null)
        {
            // Create default settings
            settings = new UniFiSshSettings
            {
                Username = "",
                Port = 22,
                Enabled = true,  // Default to enabled for new installs
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            await repository.SaveUniFiSshSettingsAsync(settings);
        }

        // Set here so HasCredentials is correct for every caller, rather than each of the two dozen
        // places that check it having to learn about stored keys.
        settings.HasStoredKey = await StoredSshKeyReader.ExistsAsync(scope.ServiceProvider);

        _cachedSettings = settings;
        _cacheTime = DateTime.UtcNow;

        return settings;
    }

    /// <summary>
    /// Save SSH settings
    /// </summary>
    public async Task<UniFiSshSettings> SaveSettingsAsync(UniFiSshSettings settings)
    {
        using var scope = CreateSiteScope();
        var repository = scope.ServiceProvider.GetRequiredService<IUniFiRepository>();

        settings.UpdatedAt = DateTime.UtcNow;

        // Encrypt password if provided and not already encrypted
        if (!string.IsNullOrEmpty(settings.Password) && !_credentialProtection.IsEncrypted(settings.Password))
        {
            settings.Password = _credentialProtection.EncryptForSite(settings.Password, _siteSlug);
        }

        await repository.SaveUniFiSshSettingsAsync(settings);

        // The caller uses the object we hand back, so it needs the same stored-key flag a load sets -
        // otherwise HasCredentials reads false right after saving on a stored-key-only site.
        settings.HasStoredKey = await StoredSshKeyReader.ExistsAsync(scope.ServiceProvider);

        // Invalidate cache
        _cachedSettings = null;

        return settings;
    }

    /// <summary>
    /// Test SSH connection to a specific host using shared credentials
    /// </summary>
    /// <summary>
    /// Shown when this site's devices are reached through its on-site agent and that agent isn't
    /// online. Dialing the loopback tunnel proxy now gets a closed socket, which SSH.NET reports as
    /// a raw "no identification string" protocol error - true of the socket, useless to the reader.
    /// Mirrors the gateway's message.
    /// </summary>
    public const string AwaitingAgentMessage =
        "Waiting for the on-site agent to connect. This site's devices are reached through its agent, and will connect automatically once the agent is online.";

    private async Task<bool> IsAwaitingAgentAsync()
    {
        var routing = _serviceProvider.GetService<SiteTunnelRouting>();
        if (routing == null) return false;
        return await routing.IsViaAgentAsync(_siteSlug) && !routing.IsAgentOnline(_siteSlug);
    }

    public async Task<(bool success, string message)> TestConnectionAsync(string host)
    {
        var settings = await GetSettingsAsync();

        if (!settings.HasCredentials)
        {
            return (false, "SSH credentials not configured");
        }

        if (await IsAwaitingAgentAsync())
        {
            return (false, AwaitingAgentMessage);
        }

        try
        {
            // Use echo without quotes for cross-platform compatibility (Windows/Linux)
            var result = await RunCommandAsync(host, "echo Connection_OK", settings.Port);
            if (result.success && result.output.Contains("Connection_OK"))
            {
                // Update last tested
                settings.LastTestedAt = DateTime.UtcNow;
                settings.LastTestResult = "Success";
                await SaveSettingsAsync(settings);

                return (true, "SSH connection successful");
            }
            return (false, result.output);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SSH connection test failed for {Host}", host);
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Run an SSH command on a device using shared credentials
    /// </summary>
    public async Task<(bool success, string output)> RunCommandAsync(string host, string command, int? portOverride = null, CancellationToken cancellationToken = default)
    {
        return await RunCommandAsync(host, command, portOverride, null, null, null, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<(bool success, string output)> RunCommandAsync(string host, string command, int? portOverride, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        return await RunCommandCoreAsync(host, command, portOverride, null, null, null, timeout, cancellationToken);
    }

    /// <summary>
    /// Run an SSH command on a device with optional per-device credential overrides.
    /// If override values are null/empty, falls back to global settings.
    /// </summary>
    public async Task<(bool success, string output)> RunCommandAsync(
        string host,
        string command,
        int? portOverride,
        string? usernameOverride,
        string? passwordOverride,
        string? privateKeyPathOverride,
        CancellationToken cancellationToken = default)
    {
        return await RunCommandCoreAsync(host, command, portOverride, usernameOverride, passwordOverride, privateKeyPathOverride, null, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<(bool success, string output)> RunCommandAsync(
        string host,
        string command,
        string? usernameOverride,
        string? passwordOverride,
        string? privateKeyPathOverride,
        TimeSpan? timeout,
        CancellationToken cancellationToken = default)
    {
        return await RunCommandCoreAsync(host, command, null, usernameOverride, passwordOverride, privateKeyPathOverride, timeout, cancellationToken);
    }

    private async Task<(bool success, string output)> RunCommandCoreAsync(
        string host,
        string command,
        int? portOverride,
        string? usernameOverride,
        string? passwordOverride,
        string? privateKeyPathOverride,
        TimeSpan? timeout,
        CancellationToken cancellationToken,
        bool isDeviceSshLogin = false)
    {
        var (connection, error) = await ResolveConnectionAsync(host, portOverride, usernameOverride, passwordOverride, privateKeyPathOverride, isDeviceSshLogin);
        if (connection == null) return (false, error!);

        var result = await _sshClient.ExecuteCommandAsync(connection, command, timeout ?? TimeSpan.FromSeconds(30), cancellationToken);

        return (result.Success, result.Success ? result.Output : result.CombinedOutput);
    }

    /// <summary>
    /// The connection for a device: per-device credentials over the site's, routed through the site's agent tunnel
    /// when configured. Null with the reason when the site has no credentials or the tunnel is not up yet.
    /// </summary>
    private async Task<(SshConnectionInfo? connection, string? error)> ResolveConnectionAsync(
        string host,
        int? portOverride,
        string? usernameOverride,
        string? passwordOverride,
        string? privateKeyPathOverride,
        bool isDeviceSshLogin)
    {
        if (await IsAwaitingAgentAsync())
        {
            return (null, AwaitingAgentMessage);
        }

        var settings = await GetSettingsAsync();

        // Determine effective credentials (per-device overrides take precedence)
        var effectiveUsername = !string.IsNullOrEmpty(usernameOverride) ? usernameOverride : settings.Username;
        var effectivePassword = !string.IsNullOrEmpty(passwordOverride) ? passwordOverride : settings.Password;
        var effectivePrivateKeyPath = !string.IsNullOrEmpty(privateKeyPathOverride) ? privateKeyPathOverride : settings.PrivateKeyPath;

        // Check if we have any credentials at all. The site's stored key counts: without it here, a
        // site authenticating purely by stored key would be turned away before it ever connected.
        var hasCredentials = !string.IsNullOrEmpty(effectiveUsername) &&
            (!string.IsNullOrEmpty(effectivePassword)
                || !string.IsNullOrEmpty(effectivePrivateKeyPath)
                || settings.HasStoredKey);

        if (!hasCredentials)
        {
            return (null, "SSH credentials not configured");
        }

        var port = portOverride ?? settings.Port;

        // Decrypt password if using password auth
        string? decryptedPassword = null;
        if (!string.IsNullOrEmpty(effectivePassword))
        {
            decryptedPassword = _credentialProtection.Decrypt(effectivePassword);
        }

        // Build connection info, routed through the site's agent tunnel when configured
        var connection = await MaybeRouteViaAgentAsync(new SshConnectionInfo
        {
            Host = host,
            Port = port,
            Username = effectiveUsername,
            Password = decryptedPassword,
            PrivateKeyPath = effectivePrivateKeyPath,
            // Never for a device with a username of its own: it can be any host, and root was not asked for there.
            RootRetryKey = isDeviceSshLogin || string.IsNullOrEmpty(usernameOverride) ? $"{_siteSlug}/{host}" : null,
            Timeout = TimeSpan.FromSeconds(5)
        });
        return (connection, null);
    }

    /// <inheritdoc />
    public async Task<SshCommandResult> RunCommandStreamingAsync(
        string host,
        string command,
        Action<string> onOutput,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var device = (await GetDevicesAsync()).FirstOrDefault(d => string.Equals(d.Host, host, StringComparison.OrdinalIgnoreCase));
        var (connection, error) = await ResolveConnectionAsync(host, null, device?.SshUsername, device?.SshPassword,
            device?.SshPrivateKeyPath, device?.IsDeviceSshLogin ?? false);
        if (connection == null) return new SshCommandResult { Success = false, ExitCode = -1, Error = error! };
        return await _sshClient.ExecuteCommandStreamingAsync(connection, command, onOutput, timeout, cancellationToken);
    }

    /// <summary>
    /// Run an SSH command using device-specific credentials if configured, falling back to global settings.
    /// </summary>
    public async Task<(bool success, string output)> RunCommandWithDeviceAsync(DeviceSshConfiguration device, string command, CancellationToken cancellationToken = default)
    {
        return await RunCommandCoreAsync(
            device.Host,
            command,
            null,
            device.SshUsername,
            device.SshPassword,
            device.SshPrivateKeyPath,
            null,
            cancellationToken,
            device.IsDeviceSshLogin);
    }

    /// <summary>
    /// Test SSH connection to a device using device-specific credentials if configured
    /// </summary>
    public async Task<(bool success, string message)> TestConnectionAsync(DeviceSshConfiguration device)
    {
        try
        {
            var result = await RunCommandWithDeviceAsync(device, "echo Connection_OK");
            if (result.success && result.output.Contains("Connection_OK"))
            {
                return (true, "SSH connection successful");
            }
            return (false, result.output);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SSH connection test failed for device {Host}", device.Host);
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Check if a tool (like iperf3) is available on a device (using global credentials)
    /// </summary>
    public async Task<(bool available, string version)> CheckToolAvailableAsync(string host, string toolName)
    {
        try
        {
            // Run without piping (head -1 is Linux-only) - works on both Windows and Linux
            var result = await RunCommandAsync(host, $"{toolName} --version");
            _logger.LogDebug("CheckToolAvailable({Host}, {Tool}): success={Success}, output={Output}",
                host, toolName, result.success, result.output);
            // Check for tool name without version number (iperf3 outputs "iperf 3.x" not "iperf3")
            var checkName = toolName.Replace("3", "").Replace("2", ""); // "iperf3" -> "iperf"
            if (result.success && result.output.ToLower().Contains(checkName.ToLower()))
            {
                // Get just the first line of output
                var firstLine = result.output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                return (true, firstLine?.Trim() ?? result.output.Trim());
            }
            return (false, ToolCheckFailure(toolName, result.success, result.output));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CheckToolAvailable({Host}, {Tool}) exception", host, toolName);
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Check if a tool (like iperf3) is available on a device (using device-specific credentials if configured)
    /// </summary>
    public async Task<(bool available, string version)> CheckToolAvailableAsync(DeviceSshConfiguration device, string toolName)
    {
        try
        {
            var result = await RunCommandWithDeviceAsync(device, $"{toolName} --version");
            _logger.LogDebug("CheckToolAvailable({Host}, {Tool}) with device creds: success={Success}, output={Output}",
                device.Host, toolName, result.success, result.output);
            // Extract just the filename if a path was provided (e.g., /usr/local/bin/iperf3 -> iperf3)
            var baseName = Path.GetFileName(toolName);
            var checkName = baseName.Replace("3", "").Replace("2", "");
            if (result.success && result.output.ToLower().Contains(checkName.ToLower()))
            {
                var firstLine = result.output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                return (true, firstLine?.Trim() ?? result.output.Trim());
            }
            return (false, ToolCheckFailure(toolName, result.success, result.output));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CheckToolAvailable({Host}, {Tool}) with device creds exception", device.Host, toolName);
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Why the tool check came back negative. "Not found" is only true when the command actually
    /// ran: an SSH failure - refused, bad credentials, timeout - answers the same way otherwise,
    /// and reporting it as a missing binary sends people installing something already installed.
    /// </summary>
    /// <param name="toolName">Tool the check was for.</param>
    /// <param name="commandSucceeded">Whether the SSH command itself completed.</param>
    /// <param name="output">Command output, which carries the SSH error when it did not.</param>
    private static string ToolCheckFailure(string toolName, bool commandSucceeded, string output)
    {
        if (commandSucceeded) return $"{toolName} not found on device";
        var detail = output?.Trim();
        return string.IsNullOrEmpty(detail)
            ? $"Could not check for {toolName}: the SSH command failed with no output"
            : $"Could not check for {toolName} over SSH: {detail}";
    }

    #region Device Management

    /// <summary>
    /// Get all configured devices
    /// </summary>
    public async Task<List<DeviceSshConfiguration>> GetDevicesAsync()
    {
        using var scope = CreateSiteScope();
        var repository = scope.ServiceProvider.GetRequiredService<IUniFiRepository>();
        return await repository.GetDeviceSshConfigurationsAsync();
    }

    /// <summary>
    /// Save a device configuration
    /// </summary>
    public async Task<DeviceSshConfiguration> SaveDeviceAsync(DeviceSshConfiguration device)
    {
        using var scope = CreateSiteScope();
        var repository = scope.ServiceProvider.GetRequiredService<IUniFiRepository>();

        // Encrypt password if provided and not already encrypted
        if (!string.IsNullOrEmpty(device.SshPassword) && !_credentialProtection.IsEncrypted(device.SshPassword))
        {
            device.SshPassword = _credentialProtection.EncryptForSite(device.SshPassword, _siteSlug);
        }

        await repository.SaveDeviceSshConfigurationAsync(device);
        return device;
    }

    /// <summary>
    /// Delete a device configuration
    /// </summary>
    public async Task DeleteDeviceAsync(int id)
    {
        using var scope = CreateSiteScope();
        var repository = scope.ServiceProvider.GetRequiredService<IUniFiRepository>();
        await repository.DeleteDeviceSshConfigurationAsync(id);
    }

    #endregion
}
