using NetworkOptimizer.Diagnostics.Models;
using NetworkOptimizer.Sqm.Models;
using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services.Ssh;

/// <summary>
/// Reads, over SSH, whether the gateway is actually shaping the WANs that have UniFi Smart Queues
/// turned on. UniFi Network regularly accepts the Smart Queues toggle without provisioning the
/// queues, and the only place that shows is the gateway's own traffic control - the controller
/// keeps reporting the feature as enabled.
///
/// Every command is a read, and everything is asked in one round trip. Anything that makes the
/// answer unavailable - SSH off, no credentials, an offline agent tunnel, a failed command -
/// returns no states at all rather than a guess, so a site we cannot see is never accused of a
/// misconfiguration.
/// </summary>
public class GatewayShaperProbeService
{
    private readonly ISqmService _sqmService;
    private readonly IGatewaySshService _gatewaySsh;
    private readonly ISpeedTestRepository _sqmConfigs;
    private readonly ISqmLearningRepository _sqmLearning;
    private readonly ILogger<GatewayShaperProbeService> _logger;

    public GatewayShaperProbeService(
        ISqmService sqmService,
        IGatewaySshService gatewaySsh,
        ISpeedTestRepository sqmConfigs,
        ISqmLearningRepository sqmLearning,
        ILogger<GatewayShaperProbeService> logger)
    {
        _sqmService = sqmService;
        _gatewaySsh = gatewaySsh;
        _sqmConfigs = sqmConfigs;
        _sqmLearning = sqmLearning;
        _logger = logger;
    }

    /// <summary>
    /// The shaper state of every WAN with Smart Queues enabled. Empty when there are none, or
    /// when the gateway cannot be read.
    /// </summary>
    public async Task<List<WanShaperState>> RunAsync(CancellationToken ct = default)
    {
        var empty = new List<WanShaperState>();

        try
        {
            var targets = await BuildTargetsAsync(ct);
            if (targets.Count == 0)
                return empty;

            var settings = await _gatewaySsh.GetSettingsAsync();
            if (!settings.Enabled || string.IsNullOrEmpty(settings.Host) || !settings.HasCredentials)
            {
                _logger.LogDebug("Skipping Smart Queues shaper probe: gateway SSH not available");
                return empty;
            }

            if (await _gatewaySsh.IsAwaitingAgentTunnelAsync())
            {
                _logger.LogDebug("Skipping Smart Queues shaper probe: waiting for the site's agent");
                return empty;
            }

            var interfaces = targets
                .SelectMany(t => new[] { t.Interface, t.IfbInterface })
                .ToList();

            var (success, output) = await _gatewaySsh.RunCommandAsync(
                GatewayShaperProbe.BuildCommand(interfaces), TimeSpan.FromSeconds(20), ct);

            if (!success)
            {
                _logger.LogDebug("Smart Queues shaper probe command failed: {Output}", output);
                return empty;
            }

            var states = GatewayShaperProbe.Parse(output, targets);
            _logger.LogDebug(
                "Smart Queues shaper probe read {Count} of {Target} WAN(s) with Smart Queues enabled",
                states.Count, targets.Count);
            return states;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Smart Queues shaper probe failed");
            return empty;
        }
    }

    /// <summary>
    /// The WANs worth reading: Smart Queues on, and interface names the controller gave us that
    /// are safe to put on a command line. Interface resolution is the controller's - "eth6" plain,
    /// "eth6.100" VLAN-tagged, "ppp0" for PPPoE - so this check looks at exactly the devices
    /// Adaptive SQM and Monitoring do.
    /// </summary>
    private async Task<List<ShaperProbeTarget>> BuildTargetsAsync(CancellationToken ct)
    {
        var wans = (await _sqmService.GetWanInterfacesFromControllerAsync()).Where(w => w.SmartqEnabled).ToList();
        var targets = new List<ShaperProbeTarget>();
        if (wans.Count == 0) return targets;

        // Enabled first: a disabled row left on the same interface must not hide the one in use.
        var configs = (await _sqmConfigs.GetAllSqmWanConfigsAsync(ct)).OrderByDescending(c => c.Enabled).ToList();
        var profiles = await _sqmLearning.GetAllProfilesAsync(ct);

        foreach (var wan in wans)
        {
            if (!GatewayShaperProbe.IsValidInterfaceName(wan.Interface) ||
                !GatewayShaperProbe.IsValidInterfaceName(wan.TcInterface))
            {
                _logger.LogDebug(
                    "Skipping WAN {Name} in shaper probe: unusable interface name '{Interface}'",
                    wan.Name, wan.Interface);
                continue;
            }

            // Adaptive SQM sets its own rates, which may sit far above UniFi's on purpose: its download is never
            // compared, and its upload is compared with the highest it may set. A 0 stays 0, UniFi's "do not shape".
            var (down, up) = (wan.SmartqDownRateMbps, wan.SmartqUpRateMbps);
            var config = configs.FirstOrDefault(c => IsOn(c.Interface, wan));
            var profile = profiles.FirstOrDefault(p => config != null ? p.WanNumber == config.WanNumber : IsOn(p.Interface, wan));
            // Learning lifts the shaper for each sample, with or without Adaptive SQM enabled on the WAN.
            var learning = profile is { LearningStartedAt: not null, LearningCompletedAt: null };
            if (config is { Enabled: true } || learning)
            {
                if (down != 0) down = null;
                if (up is > 0) up = HighestAdaptiveUploadMbps(up.Value, config, profile, learning);
            }

            targets.Add(new ShaperProbeTarget(wan.Name, wan.Interface, wan.TcInterface, down, up));
        }

        return targets;
    }

    private static bool IsOn(string iface, WanInterfaceInfo wan) =>
        string.Equals(iface, wan.Interface, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The highest upload rate Adaptive SQM may set on a WAN: nominal, a learned profile's measured peak, or the lift
    /// a learning sample has climbed to. Null when learning runs without a saved configuration to size it from.
    /// </summary>
    private static int? HighestAdaptiveUploadMbps(
        int unifiMbps, SqmWanConfiguration? config, SqmCongestionProfile? profile, bool learning)
    {
        if (config == null) return null;

        var highest = Math.Max(unifiMbps, config.NominalUploadMbps);
        if (config.UseLearnedProfile && profile is { HasProfile: true })
            highest = Math.Max(highest,
                LearnedCongestionProfile.ShapingCeiling(profile.PeakUploadMbps, (ConnectionType)config.ConnectionType));
        if (learning)
            highest = Math.Max(highest, profile?.LiftUploadMbps ?? 0);
        return highest;
    }
}
