using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services.Gates;
using NetworkOptimizer.Web.Services.Ssh;

namespace NetworkOptimizer.Web.Services.DevicePage;

/// <summary>Whether the Processes toggle can run for a device, and if not, which Settings card sets it up.</summary>
/// <param name="SetupCard">The Settings - Connection card that holds its SSH: "Gateway SSH" or "Device SSH".</param>
/// <param name="SetupAnchor">That card's anchor id on Settings - Connection.</param>
public sealed record DeviceProcessAvailability(bool Available, string SetupCard, string SetupAnchor);

/// <summary>A gateway WAN whose shapers Live Processes shows.</summary>
/// <param name="Token">"WAN1".</param>
/// <param name="Label">"WAN1 - Example Fiber", or the token alone when the WAN has no name of its own.</param>
/// <param name="Interface">The data-path interface, which shapes upload.</param>
/// <param name="IfbInterface">Its ingress companion, which shapes download.</param>
/// <param name="Adaptive">Whether Adaptive SQM manages it.</param>
public sealed record DeviceShapedWan(string Token, string Label, string Interface, string IfbInterface, bool Adaptive);

/// <summary>
/// The live process monitor on the device page: what a UniFi device is running, read over SSH every two seconds.
/// Admin only: command lines can carry tokens and paths. It reads only, so it writes no audit entry.
/// </summary>
[MutatingService(SiteScoped = true)]
public interface IDeviceProcessMonitor
{
    /// <summary>Whether this site has the SSH the device needs, and the card that sets it up. Null for a model with no SSH.</summary>
    [RequireRole(Roles.Admin)]
    Task<DeviceProcessAvailability?> GetAvailabilityAsync(string deviceMac, CancellationToken cancellationToken = default);

    /// <summary>Starts watching the device, joining a sampler already running for it. Dispose the result to stop.</summary>
    [RequireRole(Roles.Admin)]
    Task<DeviceProcessSubscription> OpenAsync(string deviceMac, DeviceProcessViewer viewer, CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class DeviceProcessMonitor : IDeviceProcessMonitor
{
    /// <summary>The script's own cap is 30 min; the channel timeout sits past it so the script, not SSH, ends a session.</summary>
    private static readonly TimeSpan SessionTimeout = TimeSpan.FromMinutes(35);

    private readonly SiteContextService _site;
    private readonly UniFiConnectionService _connection;
    private readonly GatewaySshRegistry _gatewaySsh;
    private readonly UniFiSshRegistry _deviceSsh;
    private readonly DeviceProcessSamplerHub _hub;
    private readonly ISqmService _sqm;
    private readonly ISpeedTestRepository _sqmConfigs;
    private readonly ILogger<DeviceProcessMonitor> _logger;

    /// <summary>How long the WAN list may hold up the session before it opens without shapers.</summary>
    private static readonly TimeSpan WanTimeout = TimeSpan.FromSeconds(5);

    public DeviceProcessMonitor(
        SiteContextService site,
        UniFiConnectionService connection,
        GatewaySshRegistry gatewaySsh,
        UniFiSshRegistry deviceSsh,
        DeviceProcessSamplerHub hub,
        ISqmService sqm,
        ISpeedTestRepository sqmConfigs,
        ILogger<DeviceProcessMonitor> logger)
    {
        _site = site;
        _connection = connection;
        _gatewaySsh = gatewaySsh;
        _deviceSsh = deviceSsh;
        _hub = hub;
        _sqm = sqm;
        _sqmConfigs = sqmConfigs;
        _logger = logger;
    }

    public async Task<DeviceProcessAvailability?> GetAvailabilityAsync(string deviceMac, CancellationToken cancellationToken = default)
    {
        var device = await FindAsync(deviceMac, cancellationToken);
        if (device?.Type == DeviceType.Gateway)
        {
            var s = await _gatewaySsh.GetFor(_site.Slug).GetSettingsAsync();
            return new(s.Enabled && s.HasCredentials && !string.IsNullOrEmpty(s.Host), "Gateway SSH", "gateway-ssh");
        }
        // Nothing to set up: these models run no SSH daemon, so the panel is not offered at all.
        if (device != null && !UniFi.UniFiProductDatabase.HasSsh(device.Model, device.Shortname)) return null;
        if (device == null || string.IsNullOrEmpty(device.IpAddress))
            return new(false, "Device SSH", "device-ssh");
        var svc = _deviceSsh.GetFor(_site.Slug);
        var settings = await svc.GetSettingsAsync();
        var own = (await svc.GetDevicesAsync()).FirstOrDefault(d => string.Equals(d.Host, device.IpAddress, StringComparison.OrdinalIgnoreCase));
        var available = settings.Enabled && (settings.HasCredentials || !string.IsNullOrEmpty(own?.SshUsername));
        return new(available, "Device SSH", "device-ssh");
    }

    public async Task<DeviceProcessSubscription> OpenAsync(string deviceMac, DeviceProcessViewer viewer, CancellationToken cancellationToken = default)
    {
        var device = await FindAsync(deviceMac, cancellationToken)
            ?? throw new InvalidOperationException("The device is not on this site's console.");
        var slug = _site.Slug;
        var mac = device.Mac.ToLowerInvariant();
        Func<string, Action<string>, CancellationToken, Task<(bool, string?)>> run;
        IReadOnlyList<DeviceShapedWan> wans = [];
        if (device.Type == DeviceType.Gateway)
        {
            wans = await WansAsync(cancellationToken);
            var ssh = _gatewaySsh.GetFor(slug);
            run = async (script, onOutput, ct) =>
            {
                var r = await ssh.RunCommandStreamingAsync(script, onOutput, SessionTimeout, ct);
                return (r.Success, r.Error);
            };
        }
        else
        {
            var ssh = _deviceSsh.GetFor(slug);
            var host = device.IpAddress;
            run = async (script, onOutput, ct) =>
            {
                var r = await ssh.RunCommandStreamingAsync(host, script, onOutput, SessionTimeout, ct);
                return (r.Success, r.Error);
            };
        }
        return _hub.Subscribe(slug, mac, viewer, run, wans);
    }

    /// <summary>
    /// The WANs with Smart Queues on. Best effort, so a console that does not answer costs the shapers and never the
    /// processes.
    /// </summary>
    private async Task<IReadOnlyList<DeviceShapedWan>> WansAsync(CancellationToken ct)
    {
        try
        {
            var found = await _sqm.GetWanInterfacesFromControllerAsync().WaitAsync(WanTimeout, ct);
            var adaptive = (await _sqmConfigs.GetAllSqmWanConfigsAsync(ct)).Where(c => c.Enabled).Select(c => c.Interface)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return ShapedWans(found, adaptive);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Live Processes opens without Smart Queues: the WAN list could not be read");
            return [];
        }
    }

    /// <summary>
    /// The WANs to read shapers for. Never by tc alone: UniFi puts an HTB at the port's link rate on a WAN with QoS and
    /// no Smart Queues, which limits nothing.
    /// </summary>
    internal static IReadOnlyList<DeviceShapedWan> ShapedWans(IEnumerable<WanInterfaceInfo> wans, IReadOnlySet<string> adaptive) => wans
        .Where(w => w.SmartqEnabled && GatewayShaperProbe.IsValidInterfaceName(w.Interface) && GatewayShaperProbe.IsValidInterfaceName(w.TcInterface))
        .OrderBy(w => w.WanIndex)
        .Select(w => new DeviceShapedWan($"WAN{w.WanIndex}",
            GatewayWanHelper.IsPlaceholderWanName(w.Name) ? $"WAN{w.WanIndex}" : $"WAN{w.WanIndex} - {w.Name}",
            w.Interface, w.TcInterface, adaptive.Contains(w.Interface)))
        .ToList();

    private async Task<NetworkOptimizer.UniFi.DiscoveredDevice?> FindAsync(string deviceMac, CancellationToken ct)
    {
        var key = Normalize(deviceMac);
        var devices = await _connection.GetDiscoveredDevicesAsync(ct);
        return devices.FirstOrDefault(d => Normalize(d.Mac) == key);
    }

    private static string Normalize(string mac) => mac.Replace(":", "").Replace("-", "").ToLowerInvariant();
}
