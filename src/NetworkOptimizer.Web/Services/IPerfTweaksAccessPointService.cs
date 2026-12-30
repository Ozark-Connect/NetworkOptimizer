using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Web.Services.Gates;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Fan Control Tuning on a UX7 adopted as an Access Point. Separate from
/// <see cref="IPerfTweaksDeploymentService"/>, which works on the site's gateway through Gateway SSH.
/// </summary>
[MutatingService(SiteScoped = true)]
public interface IPerfTweaksAccessPointService
{
    /// <summary>The site's UX7s in Access Point mode, from UniFi Network. Dials nothing.</summary>
    [RequireRole(Roles.Viewer)]
    Task<IReadOnlyList<PerfTweaksAccessPoint>> GetAccessPointsAsync();

    /// <summary>Reads one Access Point's fan state over SSH.</summary>
    [RequireRole(Roles.Viewer)]
    Task<PerfTweaksAccessPointStatus> CheckStatusAsync(string mac);

    /// <summary>Deploys, or redeploys, Fan Control Tuning on one Access Point.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.PerfTweakApplied, TargetType = "perftweak")]
    Task<(bool success, string message)> DeployFanControlAsync(string mac, IProgress<string>? progress = null);

    /// <summary>Removes Fan Control Tuning from one Access Point and restores the stock fan settings.</summary>
    [RequireRole(Roles.Admin)]
    [AuditAction(AuditActions.PerfTweakRemoved, TargetType = "perftweak")]
    Task<(bool success, string message)> RemoveFanControlAsync(string mac);
}

/// <summary>A UX7 in Access Point mode.</summary>
public sealed record PerfTweaksAccessPoint(string Mac, string Name, bool Online);

/// <summary>What one Access Point's fan check read.</summary>
public sealed class PerfTweaksAccessPointStatus
{
    /// <summary>Why the check could not run, or null.</summary>
    public string? Error { get; init; }
    public string? FirmwareVersion { get; init; }
    public bool FirmwareSupported { get; init; }

    /// <summary>The fan reading as shown, deployed or not; null when the device reports none.</summary>
    public string? FanSpeed { get; init; }
    public string? CpuTemp { get; init; }
    public TweakDeploymentStatus Fan { get; init; } = new() { Id = "fan-control" };
}