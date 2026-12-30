using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services.Gates;
using NetworkOptimizer.Web.Services.Ssh;

namespace NetworkOptimizer.Web.Services;

/// <inheritdoc cref="IPerfTweaksAccessPointService"/>
public class PerfTweaksAccessPointService : IPerfTweaksAccessPointService
{
    internal const string BootUnit = "netopt-fan-control.service";
    private const string TweakId = "fan-control";
    private static readonly string ScriptPath =
        $"{PerfTweaksDeploymentService.OnBootDir}/{PerfTweaksDeploymentService.BootScriptFiles[TweakId]}";

    // A unit of its own, never udm-boot: that one starts with multi-user.target, which Access Point mode
    // (mesh-mode.target) conflicts with. Both targets are named, as UniFi's own ssh.service does.
    internal static readonly string BootUnitContent = $"""
        [Unit]
        Description=Network Optimizer Fan Control Tuning
        ConditionPathExists={ScriptPath}
        After=usdbd.service ufcd.service uhwd.service ustd-fan-switch.service

        [Service]
        Type=oneshot
        ExecStart={ScriptPath}
        RemainAfterExit=true

        [Install]
        WantedBy=mesh-mode.target multi-user.target

        """.Replace("\r\n", "\n");

    internal static readonly string StatusCommand =
        PerfTweaksDeploymentService.IdentityProbe +
        PerfTweaksDeploymentService.FanProbe +
        $"echo '---AP_BOOT_UNIT---'; systemctl is-enabled {BootUnit} 2>/dev/null || echo 'missing'";

    private readonly ILogger<PerfTweaksAccessPointService> _logger;
    private readonly SiteContextService _siteContext;
    private readonly Licensing.LicenseStateService _licenseState;
    private readonly IAuditContext _audit;
    private readonly Func<Task<List<DiscoveredDevice>>> _devices;
    private readonly Func<DeviceSshTarget, string, TimeSpan, Task<(bool success, string output)>> _run;

    public PerfTweaksAccessPointService(
        ILogger<PerfTweaksAccessPointService> logger,
        SiteContextService siteContext,
        Licensing.LicenseStateService licenseState,
        IAuditContext audit,
        SiteConnectionRegistry connections,
        DeviceSshRouterRegistry sshRouters)
        : this(logger, siteContext, licenseState, audit,
            () => connections.GetFor(siteContext.Slug).GetDiscoveredDevicesAsync(),
            (target, command, timeout) => sshRouters.GetFor(siteContext.Slug).RunAsync(target, command, timeout))
    {
    }

    internal PerfTweaksAccessPointService(
        ILogger<PerfTweaksAccessPointService> logger,
        SiteContextService siteContext,
        Licensing.LicenseStateService licenseState,
        IAuditContext audit,
        Func<Task<List<DiscoveredDevice>>> devices,
        Func<DeviceSshTarget, string, TimeSpan, Task<(bool success, string output)>> run)
    {
        _logger = logger;
        _siteContext = siteContext;
        _licenseState = licenseState;
        _audit = audit;
        _devices = devices;
        _run = run;
    }

    public async Task<IReadOnlyList<PerfTweaksAccessPoint>> GetAccessPointsAsync() =>
        (await _devices()).Where(IsUx7AccessPoint)
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => new PerfTweaksAccessPoint(d.Mac, d.Name, d.State == 1))
            .ToList();

    public async Task<PerfTweaksAccessPointStatus> CheckStatusAsync(string mac)
    {
        try
        {
            var device = await FindAsync(mac);
            return device == null ? new() { Error = NotFound } : await ReadAsync(device);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error checking fan control on Access Point {Mac}", mac);
            return new() { Error = ex.Message };
        }
    }

    public async Task<(bool success, string message)> DeployFanControlAsync(string mac, IProgress<string>? progress = null)
    {
        if (!_licenseState.IsSiteOperational(_siteContext.Slug))
        {
            _logger.LogWarning("Fan control deploy refused: site {Site} is license-restricted", _siteContext.Slug);
            return (false, Licensing.LicenseGuard.RestrictedMessage);
        }

        try
        {
            var device = await FindAsync(mac);
            if (device == null) return (false, NotFound);
            _audit.SetTarget(TweakId, device.Name);

            // Read again here: the page's status can be old, and the device can have been upgraded or replaced since.
            var status = await ReadAsync(device);
            if (status.Error != null) return (false, status.Error);
            if (!status.FirmwareSupported && !status.Fan.BootScriptDeployed) return (false, "Unsupported firmware");

            var script = PerfTweaksDeploymentService.ReadEmbeddedResource(PerfTweaksDeploymentService.BootScriptFiles[TweakId]);
            if (script == null) return (false, "Embedded resource not found");

            progress?.Report("Deploying the boot script...");
            var target = DeviceSshTarget.From(device);
            var deployed = await _run(target, DeployCommand(script), TimeSpan.FromSeconds(60));
            if (!deployed.success || !deployed.output.Contains("deployed"))
                return (false, $"Failed to deploy script: {deployed.output}");

            progress?.Report("Running the boot script...");
            var ran = await _run(target, $"{ScriptPath} 2>&1", TimeSpan.FromMinutes(5));
            return ran.success ? (true, "Deployed successfully") : (false, $"The boot script failed: {ran.output}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to deploy fan control on Access Point {Mac}", mac);
            return (false, ex.Message);
        }
    }

    public async Task<(bool success, string message)> RemoveFanControlAsync(string mac)
    {
        try
        {
            var device = await FindAsync(mac);
            if (device == null) return (false, NotFound);
            _audit.SetTarget(TweakId, device.Name);

            // The stock values written back are the UX7's own.
            var status = await ReadAsync(device);
            if (status.Error != null) return (false, status.Error);

            var (success, output) = await _run(DeviceSshTarget.From(device), RemoveCommand(), TimeSpan.FromMinutes(5));
            if (!success || !output.Contains("removed")) return (false, output);
            return (true, output.Contains("removed_needs_reboot")
                ? "Removed. Reboot the Access Point to restore stock fan settings."
                : "Removed");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove fan control from Access Point {Mac}", mac);
            return (false, ex.Message);
        }
    }

    private const string NotFound = "UniFi Network no longer lists this UX7 as an Access Point.";

    internal static string DeployCommand(string script) =>
        $"mkdir -p {PerfTweaksDeploymentService.OnBootDir} && " +
        $"echo '{GatewayFile.ToBase64(script)}' | base64 -d > {ScriptPath} && chmod +x {ScriptPath} && " +
        $"echo '{GatewayFile.ToBase64(BootUnitContent)}' | base64 -d > /etc/systemd/system/{BootUnit} && " +
        $"systemctl daemon-reload && systemctl enable {BootUnit} >/dev/null 2>&1 && echo 'deployed'";

    // Disabled, never stopped: the unit has already exited, and its stop would change nothing.
    internal static string RemoveCommand() =>
        $"systemctl disable {BootUnit} >/dev/null 2>&1; rm -f /etc/systemd/system/{BootUnit}; systemctl daemon-reload; " +
        PerfTweaksDeploymentService.Ux7FanRemoveCommand();

    internal static bool IsUx7AccessPoint(DiscoveredDevice device) =>
        device.IsActingAsAccessPoint && device.FriendlyModelName == "UX7";

    private async Task<DiscoveredDevice?> FindAsync(string mac) =>
        (await _devices()).FirstOrDefault(d => IsUx7AccessPoint(d) && string.Equals(d.Mac, mac, StringComparison.OrdinalIgnoreCase));

    private async Task<PerfTweaksAccessPointStatus> ReadAsync(DiscoveredDevice device)
    {
        var (success, output) = await _run(DeviceSshTarget.From(device), StatusCommand, TimeSpan.FromSeconds(25));
        return success ? ParseStatus(output, DateTime.UtcNow) : new() { Error = output };
    }

    internal static PerfTweaksAccessPointStatus ParseStatus(string output, DateTime nowUtc)
    {
        var parsed = new PerfTweaksStatus();
        PerfTweaksDeploymentService.ParseStatusOutput(output, parsed, nowUtc);
        // The device's own firmware decides, never UniFi Network's record of it.
        if (parsed.Gateway != PerfTweaksGateway.Ux7)
            return new() { Error = "This device's firmware is not a UX7's." };

        var sections = PerfTweaksDeploymentService.ParseDelimitedOutput(output);
        string Read(string key) => PerfTweaksDeploymentService.GetSection(sections, key).Trim();

        var fan = parsed.Tweaks[TweakId];
        if (fan.BootScriptDeployed && Read("AP_BOOT_UNIT") != "enabled")
            fan.IssueDescription = "The tweak won't start after a reboot. Redeploy it.";

        var rpm = Read("FAN_RPM");
        var pwm = Read("FAN_PWM");
        var fanSpeed = fan.HealthChecks.FirstOrDefault(h => h.Label == "Fan Speed")?.Value;
        // Shown in a row with no label, so the text names the fan.
        if (fanSpeed == PerfTweaksDeploymentService.FanStartingText) fanSpeed = "Fan starting, up to 2 minutes";
        return new()
        {
            FirmwareVersion = parsed.FirmwareVersion,
            FirmwareSupported = parsed.FirmwareSupported,
            FanSpeed = fanSpeed
                ?? (PerfTweaksDeploymentService.IsFanTurning(rpm, pwm) ? $"{rpm} RPM (PWM {pwm})" : pwm == "0" ? "Fan off" : null),
            CpuTemp = int.TryParse(Read("CPU_DIE_TEMP"), out var cpu) ? $"{cpu} C" : null,
            Fan = fan
        };
    }
}