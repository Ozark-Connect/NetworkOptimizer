using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Web.Services.Gates;

namespace NetworkOptimizer.Web.Services.DevicePage;

/// <summary>Whether the Processes toggle can run for a device, and if not, which Settings card sets it up.</summary>
/// <param name="SetupCard">The Settings - Connection card that holds its SSH: "Gateway SSH" or "Device SSH".</param>
/// <param name="SetupAnchor">That card's anchor id on Settings - Connection.</param>
public sealed record DeviceProcessAvailability(bool Available, string SetupCard, string SetupAnchor);

/// <summary>
/// The live process monitor on the device page: what a UniFi device is running, read over SSH every two seconds.
/// Admin only: command lines can carry tokens and paths. It reads only, so it writes no audit entry.
/// </summary>
[MutatingService(SiteScoped = true)]
public interface IDeviceProcessMonitor
{
    /// <summary>Whether this site has the SSH the device needs, and the card that sets it up.</summary>
    [RequireRole(Roles.Admin)]
    Task<DeviceProcessAvailability> GetAvailabilityAsync(string deviceMac, CancellationToken cancellationToken = default);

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

    public DeviceProcessMonitor(
        SiteContextService site,
        UniFiConnectionService connection,
        GatewaySshRegistry gatewaySsh,
        UniFiSshRegistry deviceSsh,
        DeviceProcessSamplerHub hub)
    {
        _site = site;
        _connection = connection;
        _gatewaySsh = gatewaySsh;
        _deviceSsh = deviceSsh;
        _hub = hub;
    }

    public async Task<DeviceProcessAvailability> GetAvailabilityAsync(string deviceMac, CancellationToken cancellationToken = default)
    {
        var device = await FindAsync(deviceMac, cancellationToken);
        if (device?.Type == DeviceType.Gateway)
        {
            var s = await _gatewaySsh.GetFor(_site.Slug).GetSettingsAsync();
            return new(s.Enabled && s.HasCredentials && !string.IsNullOrEmpty(s.Host), "Gateway SSH", "gateway-ssh");
        }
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
        if (device.Type == DeviceType.Gateway)
        {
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
        return _hub.Subscribe(slug, mac, viewer, run);
    }

    private async Task<NetworkOptimizer.UniFi.DiscoveredDevice?> FindAsync(string deviceMac, CancellationToken ct)
    {
        var key = Normalize(deviceMac);
        var devices = await _connection.GetDiscoveredDevicesAsync(ct);
        return devices.FirstOrDefault(d => Normalize(d.Mac) == key);
    }

    private static string Normalize(string mac) => mac.Replace(":", "").Replace("-", "").ToLowerInvariant();
}
