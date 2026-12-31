using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi;

namespace NetworkOptimizer.Web.Services.ApAgent;

/// <summary>One access point that has an AP Agent this server may talk to.</summary>
/// <param name="Mac">The access point's MAC, lower-case colon form.</param>
/// <param name="Host">Address to reach it on, before tunnel routing.</param>
/// <param name="Token">Signing token, decrypted, or null when it would not decrypt.</param>
/// <param name="Name">The console's device name.</param>
/// <param name="Role">
/// What the device does on this network, never its hardware type: a Wi-Fi gateway in AP mode is an
/// access point here, as the device_type tag its other device_health writes carry says.
/// </param>
public sealed record ApAgentTarget(
    string Mac, string Host, string? Token, string? Name,
    NetworkOptimizer.Core.Enums.DeviceType Role = NetworkOptimizer.Core.Enums.DeviceType.AccessPoint)
{
    /// <summary>The target for a device from the console's list.</summary>
    internal static ApAgentTarget For(DiscoveredDevice device, string mac, string? token) =>
        new(mac, device.DisplayIpAddress, token, device.Name, device.Type);
}

/// <summary>
/// Which access points on a site have an AP Agent, cached per site.
///
/// Two callers need the same answer at very different rates: the 30 s telemetry collector and the
/// sub-second live poll behind Client Performance. One directory keeps them from drifting apart,
/// so an access point can never be enrolled for one path and absent from the other.
/// </summary>
public sealed class ApAgentTargetDirectory : ISiteScopedRegistry
{
    /// <summary>The console device list changes rarely; re-reading it every pass would not.</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    private readonly IServiceProvider _serviceProvider;
    private readonly ICredentialProtectionService _credentialProtection;
    private readonly ILogger<ApAgentTargetDirectory> _logger;
    private readonly ConcurrentDictionary<string, SiteCache> _sites = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates the directory.</summary>
    public ApAgentTargetDirectory(
        IServiceProvider serviceProvider,
        ICredentialProtectionService credentialProtection,
        ILogger<ApAgentTargetDirectory> logger)
    {
        _serviceProvider = serviceProvider;
        _credentialProtection = credentialProtection;
        _logger = logger;
    }

    /// <summary>Whether this site opted in to AP Agents at all. False means no agent request is made.</summary>
    public async Task<bool> IsSiteEnabledAsync(string siteSlug, CancellationToken ct = default)
    {
        var cache = _sites.GetOrAdd(siteSlug, _ => new SiteCache());
        if (DateTime.UtcNow - cache.EnabledAt < CacheTtl) return cache.Enabled;

        try
        {
            using var scope = CreateSiteScope(siteSlug);
            var db = scope.ServiceProvider.GetRequiredService<NetworkOptimizerDbContext>();
            var setting = await db.SystemSettings.FindAsync(
                new object[] { ApAgentDeploymentService.SiteEnabledSettingKey }, ct);
            cache.Enabled = bool.TryParse(setting?.Value, out var enabled) && enabled;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "AP Agent directory could not read the site setting (site {Site})", siteSlug);
            cache.Enabled = false;
        }

        cache.EnabledAt = DateTime.UtcNow;
        return cache.Enabled;
    }

    /// <summary>
    /// Every enrolled, enabled, online access point on the site. Empty when the site opted out, so
    /// a caller that iterates this makes no requests at all on a site without AP Agents.
    /// </summary>
    /// <summary>
    /// Drops this site's cached view so the next read reflects a change that just happened. Called
    /// by anything that deploys, removes, or switches an access point, because a stale target list
    /// makes a deploy look like it did nothing for up to the cache lifetime.
    /// </summary>
    public void Invalidate(string siteSlug)
    {
        if (string.IsNullOrEmpty(siteSlug)) return;
        if (_sites.TryGetValue(siteSlug, out var cache))
        {
            cache.TargetsAt = DateTime.MinValue;
            cache.EnabledAt = DateTime.MinValue;
        }
    }

    /// <summary>
    /// Online access points at the site, agent-covered or not, from the last directory read.
    /// Absence across the agents only means absence when this many of them answered - anything
    /// less and the client may be on an access point no agent covers.
    /// </summary>
    public int CachedApCount(string siteSlug)
        => _sites.TryGetValue(siteSlug, out var cache) ? cache.ApCount : 0;

    /// <summary>
    /// Records whether an access point's agent can send a steer, from its latest health. Kept out
    /// of the target list's TTL: it only changes when the agent's probes do.
    /// </summary>
    public void RecordSteering(string siteSlug, string deviceMac, bool canSteer)
    {
        var cache = _sites.GetOrAdd(siteSlug, _ => new SiteCache());
        var mac = ApAgentWifiFieldMapper.NormalizeMac(deviceMac);
        if (canSteer) cache.NoSteering.TryRemove(mac, out _);
        else cache.NoSteering[mac] = 0;
    }

    /// <summary>Access points whose agent last reported it cannot send a steer, by normalized MAC.</summary>
    public IReadOnlyCollection<string> ApsWithoutSteering(string siteSlug)
        => _sites.TryGetValue(siteSlug, out var cache) ? cache.NoSteering.Keys.ToList() : Array.Empty<string>();

    /// <summary>
    /// Holds one access point out of the target list until the returned handle is disposed. Its
    /// agent is stopped and its token rewritten during a deploy, so every request in that window
    /// can only fail.
    /// </summary>
    public IDisposable HoldDuringDeploy(string siteSlug, string deviceMac)
    {
        var cache = _sites.GetOrAdd(siteSlug, _ => new SiteCache());
        cache.Deploying[deviceMac] = 0;
        return new DeployHold(cache.Deploying, deviceMac);
    }

    public async Task<IReadOnlyList<ApAgentTarget>> GetTargetsAsync(string siteSlug, CancellationToken ct = default)
    {
        var cache = _sites.GetOrAdd(siteSlug, _ => new SiteCache());
        if (DateTime.UtcNow - cache.TargetsAt < CacheTtl) return Visible(cache);

        try
        {
            var connection = _serviceProvider.GetRequiredService<SiteConnectionRegistry>().GetFor(siteSlug);
            var devices = await connection.GetDiscoveredDevicesAsync(ct);

            using var scope = CreateSiteScope(siteSlug);
            var db = scope.ServiceProvider.GetRequiredService<NetworkOptimizerDbContext>();
            var records = await db.ApAgentDeployments.AsNoTracking().ToListAsync(ct);
            var byMac = records.ToDictionary(r => r.DeviceMac, StringComparer.OrdinalIgnoreCase);

            var targets = new List<ApAgentTarget>();
            var apCount = 0;
            foreach (var device in devices)
            {
                if (!UniFiDiscovery.BroadcastsWifi(device)) continue;
                if (string.IsNullOrEmpty(device.DisplayIpAddress)) continue;
                if (device.State != 1) continue;
                apCount++;

                var mac = ApAgentWifiFieldMapper.NormalizeMac(device.Mac);
                if (!byMac.TryGetValue(mac, out var record) || !record.Enabled) continue;

                targets.Add(ApAgentTarget.For(device, mac, ResolveToken(record)));
            }

            cache.Targets = targets;
            cache.ApCount = apCount;
            cache.TargetsAt = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "AP Agent directory could not list access points (site {Site})", siteSlug);
        }

        return Visible(cache);
    }

    // Filtered on the way out rather than when the list is built: a deploy that starts mid-TTL must
    // take effect at once, and its access point must return without waiting for the cache to expire.
    private static IReadOnlyList<ApAgentTarget> Visible(SiteCache cache)
        => cache.Deploying.IsEmpty
            ? cache.Targets
            : cache.Targets.Where(t => !cache.Deploying.ContainsKey(t.Mac)).ToList();

    /// <summary>One access point's target, or null when it has no AP Agent this server may use.</summary>
    public async Task<ApAgentTarget?> FindAsync(string siteSlug, string? apMac, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apMac)) return null;
        var wanted = ApAgentWifiFieldMapper.NormalizeMac(apMac);
        var targets = await GetTargetsAsync(siteSlug, ct);
        return targets.FirstOrDefault(t => t.Mac == wanted);
    }

    /// <inheritdoc />
    public Func<ValueTask>? EvictSite(string slug)
    {
        _sites.TryRemove(slug, out _);
        return null;
    }

    /// <summary>A token that will not decrypt is left absent; the agent refuses the request and the console path keeps the access point.</summary>
    private string? ResolveToken(ApAgentDeployment record)
    {
        if (string.IsNullOrEmpty(record.Token)) return null;
        try
        {
            return _credentialProtection.Decrypt(record.Token);
        }
        catch
        {
            return null;
        }
    }

    private IServiceScope CreateSiteScope(string siteSlug)
    {
        var scope = _serviceProvider.CreateScope();
        scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(siteSlug);
        return scope;
    }

    private sealed class SiteCache
    {
        public bool Enabled;
        public DateTime EnabledAt = DateTime.MinValue;
        public IReadOnlyList<ApAgentTarget> Targets = Array.Empty<ApAgentTarget>();
        public int ApCount;
        public DateTime TargetsAt = DateTime.MinValue;
        public readonly ConcurrentDictionary<string, byte> Deploying = new(StringComparer.OrdinalIgnoreCase);
        public readonly ConcurrentDictionary<string, byte> NoSteering = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class DeployHold(ConcurrentDictionary<string, byte> set, string mac) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 1) return;
            set.TryRemove(mac, out _);
        }
    }
}
