using NetworkOptimizer.Diagnostics.Models;

namespace NetworkOptimizer.Web.Services.Ssh;

/// <summary>
/// Reads, over SSH, whether the gateway's switch rules divert 802.11r key frames. Read-only.
/// Null whenever the gateway cannot be read, which leaves the check on wiring and model alone.
/// </summary>
public class GatewayFastRoamingProbeService
{
    private readonly IGatewaySshService _gatewaySsh;
    private readonly ILogger<GatewayFastRoamingProbeService> _logger;

    public GatewayFastRoamingProbeService(
        IGatewaySshService gatewaySsh, ILogger<GatewayFastRoamingProbeService> logger)
    {
        _gatewaySsh = gatewaySsh;
        _logger = logger;
    }

    /// <summary>Reads the rule table and the filters on the given switch-side interfaces.</summary>
    public async Task<FastRoamingGatewayState?> RunAsync(
        IReadOnlyList<string> interfaces, CancellationToken ct = default)
    {
        if (interfaces.Count == 0)
            return null;

        try
        {
            var settings = await _gatewaySsh.GetSettingsAsync();
            if (!settings.Enabled || string.IsNullOrEmpty(settings.Host) || !settings.HasCredentials)
                return null;

            if (await _gatewaySsh.IsAwaitingAgentTunnelAsync())
                return null;

            var (success, output) = await _gatewaySsh.RunCommandAsync(
                GatewayFastRoamingProbe.BuildCommand(interfaces), TimeSpan.FromSeconds(20), ct);
            var state = success ? GatewayFastRoamingProbe.Parse(output) : null;
            if (state == null)
                _logger.LogDebug("Fast Roaming probe could not read the gateway's switch rules: {Output}", output);
            return state;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Fast Roaming probe failed");
            return null;
        }
    }
}
