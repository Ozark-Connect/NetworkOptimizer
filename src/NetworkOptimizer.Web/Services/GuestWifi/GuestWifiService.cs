using NetworkOptimizer.Audit;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services.ApAgent;
using NetworkOptimizer.Web.Services.ChangeControl;
using NetworkOptimizer.Web.Services.ClientIcons;
using NetworkOptimizer.Web.Services.Gates;

namespace NetworkOptimizer.Web.Services.GuestWifi;

/// <summary>The guest networks' sign-in details and the landing page's look. <paramref name="Style"/> is null without a landing page.</summary>
public sealed record GuestWifiDetails(IReadOnlyList<GuestNetworkDetails> Networks, LandingPageStyle? Style);

/// <summary>An unencrypted guest network's Security Audit finding. <paramref name="Url"/> opens it; null before an audit has found it.</summary>
public sealed record GuestWifiFinding(string NetworkId, string? Url);

/// <summary>
/// Guest Wi-Fi on the site in context. Every read is Viewer, the guest passwords included: handing them to guests is what
/// the page is for. It never returns the password of a network that is not a guest network.
/// </summary>
[MutatingService(SiteScoped = true)]
public interface IGuestWifiService
{
    /// <summary>The guest networks with their passwords, read from the console now. Null when it cannot be read.</summary>
    [RequireRole(Roles.Viewer)]
    Task<GuestWifiDetails?> GetDetailsAsync(CancellationToken ct = default);

    /// <summary>Guest activity since a time, read from the console first when that is due.</summary>
    [RequireRole(Roles.Viewer)]
    Task<GuestWifiActivity> GetActivityAsync(DateTime sinceUtc, CancellationToken ct = default);

    /// <summary>The unencrypted guest networks whose finding nobody acknowledged.</summary>
    [RequireRole(Roles.Viewer)]
    Task<IReadOnlyList<GuestWifiFinding>> GetFindingsAsync(IReadOnlyList<GuestNetworkDetails> networks, CancellationToken ct = default);

    /// <summary>The landing page's logo or background image. Null when it has none.</summary>
    [RequireRole(Roles.Viewer)]
    Task<(byte[] Bytes, string ContentType)?> GetLandingPageImageAsync(LandingPageImage image, CancellationToken ct = default);
}

/// <inheritdoc cref="IGuestWifiService" />
public sealed class GuestWifiService(
    GuestWifiRegistry registry, SiteContextService site, UniFiConnectionService connection, WiFiOptimizerService wifi, AuditService audits,
    ApAgentTargetDirectory apAgents, ILogger<GuestWifiService> logger) : IGuestWifiService
{
    private GuestWifiCollector Collector => registry.GetFor(site.Slug);

    private UniFiApiClient? Client => connection.IsConnected ? connection.Client : null;

    /// <inheritdoc />
    public async Task<GuestWifiDetails?> GetDetailsAsync(CancellationToken ct = default)
    {
        if (Client is not { } client) return null;
        try
        {
            var wlans = await client.GetWlansWithPasswordsAsync(ct);
            var access = await client.GetGuestAccessAsync(ct);
            var networks = await wifi.GetClassifiedNetworksAsync(ct);
            if (networks == null) return null;
            var guest = GuestNetworks.Select(wlans, networks).Select(w => GuestNetworks.Details(w, access)).ToList();
            return new GuestWifiDetails(guest, access is { PortalEnabled: true } ? LandingPageStyle.From(access) : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The message only: these replies hold passwords.
            logger.LogWarning("Guest Wi-Fi: could not read the connection details ({Reason})", ex.Message);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<GuestWifiActivity> GetActivityAsync(DateTime sinceUtc, CancellationToken ct = default)
    {
        var collector = Collector;
        await collector.CollectIfDueAsync(ct);
        var networks = await collector.GetNetworksAsync(ct);
        if (networks.Count == 0) return GuestWifiActivity.Empty;

        var store = collector.Repository;
        return new GuestWifiActivity(networks,
            await store.GetConnectionsAsync(sinceUtc, ct), await store.GetSignInsAsync(sinceUtc, ct), await store.GetFirstConnectionsAsync(ct),
            await OnlineAsync(networks, ct), ApNames(), await store.GetHistorySinceAsync(ct), collector.AttemptsUnavailable,
            networks.Any(n => n.Security == null) && !await apAgents.IsSiteEnabledAsync(site.Slug, ct));
    }

    private Dictionary<string, string> ApNames() =>
        (connection.CachedDevices ?? []).Where(d => !string.IsNullOrEmpty(d.Mac) && !string.IsNullOrEmpty(d.Name))
            .DistinctBy(d => ClientIconMap.NormalizeMac(d.Mac)).ToDictionary(d => ClientIconMap.NormalizeMac(d.Mac), d => d.Name);

    private async Task<List<GuestOnline>?> OnlineAsync(IReadOnlyList<GuestNetwork> networks, CancellationToken ct)
    {
        if (Client is not { } client) return null;
        try
        {
            var clients = await client.GetOnlineClientsOrThrowAsync(ct);
            var bySsid = networks.DistinctBy(n => n.Name).ToDictionary(n => n.Name, n => n.Id);
            var aps = ApNames();
            var security = Collector.SecurityOf(networks);
            var now = DateTime.UtcNow;
            return clients.Where(c => !c.IsWired && !string.IsNullOrEmpty(c.Mac) && c.Essid != null && bySsid.ContainsKey(c.Essid))
                .Select(c => new GuestOnline(ClientIconMap.NormalizeMac(c.Mac),
                    ClientNames.Choose(c.DisplayName, c.Name, null, c.Hostname, isUniFiDevice: false) ?? c.Mac,
                    string.IsNullOrEmpty(c.Ip) ? null : c.Ip, bySsid[c.Essid!],
                    string.IsNullOrEmpty(c.ApMac) ? null : aps.GetValueOrDefault(ClientIconMap.NormalizeMac(c.ApMac)),
                    c.Authorized, c.TxBytes + c.RxBytes, c.Uptime > 0 ? now.AddSeconds(-c.Uptime) : null,
                    security.Of(ClientIconMap.NormalizeMac(c.Mac), bySsid[c.Essid!], now)))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Guest Wi-Fi: could not read the online clients ({Reason})", ex.Message);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GuestWifiFinding>> GetFindingsAsync(IReadOnlyList<GuestNetworkDetails> networks, CancellationToken ct = default)
    {
        // The network's security now decides, never the last audit: it may have run before the network was fixed, or opened.
        var open = networks.Where(n => !n.Encrypted).Select(n => n.Network.Id).ToList();
        if (open.Count == 0) return [];
        if (audits.LastAuditResult == null) await audits.LoadLastAuditFromDatabaseAsync();
        bool IsFor(AuditIssue i, string id) => i.Type == IssueTypes.GuestWifiNotEncrypted && (i.FixTarget ?? i.DismissalScope) == id;
        var active = await audits.GetActiveIssuesAsync();
        var acknowledged = await audits.GetDismissedIssuesAsync();
        return open.Where(id => !acknowledged.Any(i => IsFor(i, id)))
            .Select(id => new GuestWifiFinding(id, active.FirstOrDefault(i => IsFor(i, id)) is { } issue ? $"/audit?finding={AuditService.GetFindingId(issue)}" : null))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<(byte[] Bytes, string ContentType)?> GetLandingPageImageAsync(LandingPageImage image, CancellationToken ct = default)
    {
        if (Client is not { } client) return null;
        try
        {
            if (await client.GetGuestAccessAsync(ct) is not { PortalEnabled: true } access) return null;
            var style = LandingPageStyle.From(access);
            if ((image == LandingPageImage.Logo ? style.LogoFile : style.BackgroundFile) is not { } file) return null;
            return await client.GetPortalImageAsync(file, ct) is { } bytes && ImageType(bytes) is { } type ? (bytes, type) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Guest Wi-Fi: could not read the landing page {Image} ({Reason})", image, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// The type by the file's own first bytes, for the formats the landing page takes. Never the console's word for it, and
    /// never SVG: this is served from the app's own address, where an SVG can run script.
    /// </summary>
    internal static string? ImageType(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]) ? "image/png"
        : bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
        : bytes.StartsWith("GIF8"u8) ? "image/gif"
        : bytes.Length > 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8) ? "image/webp"
        : null;
}
