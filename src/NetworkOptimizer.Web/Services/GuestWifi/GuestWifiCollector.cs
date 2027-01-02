using System.Net;
using NetworkOptimizer.Audit.Models;
using NetworkInfo = NetworkOptimizer.Audit.Models.NetworkInfo;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.ApAgent;

namespace NetworkOptimizer.Web.Services.GuestWifi;

/// <summary>
/// Copies one site's guest connection attempts and landing page sign-ins out of the console, which drops attempts after
/// about two days. A read that fails stores nothing and is made again next time: the overlap covers it.
/// </summary>
public class GuestWifiCollector : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    /// <summary>How far back the console keeps connection attempts.</summary>
    internal static readonly TimeSpan ConsoleHistory = TimeSpan.FromHours(48);

    /// <summary>Read again each time: an attempt in progress changes status under the same ID.</summary>
    private static readonly TimeSpan Overlap = TimeSpan.FromHours(1);

    /// <summary>An open page asks for fresh data; readers closer together than this share one read of the console.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan LongSignInReadEvery = TimeSpan.FromHours(6);
    private static readonly TimeSpan PruneEvery = TimeSpan.FromDays(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly UniFiConnectionService _connection;
    private readonly GuestWifiRepository _repository;
    private readonly ApAgentTelemetryRegistry _apTelemetry;
    private readonly ILogger<GuestWifiCollector> _logger;
    private readonly string _siteSlug;
    private readonly SemaphoreSlim _collecting = new(1, 1);

    private DateTime _collectedAt = DateTime.MinValue;
    private DateTime _longSignInReadAt = DateTime.MinValue;
    private DateTime _prunedAt = DateTime.MinValue;
    private IReadOnlyList<GuestNetwork>? _networks;

    public GuestWifiCollector(IServiceScopeFactory scopes, SiteConnectionRegistry connections, SiteDbContextFactory siteDb,
        ApAgentTelemetryRegistry apTelemetry, ILogger<GuestWifiCollector> logger, string siteSlug)
    {
        _scopes = scopes;
        _siteSlug = siteSlug;
        _connection = connections.GetFor(siteSlug);
        _repository = new GuestWifiRepository(siteDb, siteSlug);
        _apTelemetry = apTelemetry;
        _logger = logger;
    }

    /// <summary>This site's stored history.</summary>
    public GuestWifiRepository Repository => _repository;

    /// <summary>The console answered that it has no connection history API, so failed attempts cannot be known.</summary>
    public bool AttemptsUnavailable { get; private set; }

    /// <summary>Raised when the site's first guest Wi-Fi network appears or its last one goes.</summary>
    public event Action? PresenceChanged;

    /// <summary>The site's enabled guest Wi-Fi networks, as last read. Never asks the console.</summary>
    public async Task<IReadOnlyList<GuestNetwork>> GetNetworksAsync(CancellationToken ct = default) =>
        // Stored ones are not kept in memory: this run's first read of the console still has to compare with them.
        _networks ?? await _repository.GetNetworksAsync(ct) ?? (IReadOnlyList<GuestNetwork>)[];

    /// <summary>What each guest's security was, by what the access points have seen up to now.</summary>
    public GuestSecurity SecurityOf(IReadOnlyList<GuestNetwork> networks) =>
        new(networks, networks.Any(n => n.Security == null) ? _apTelemetry.GetFor(_siteSlug).OpenNetworkSightings() : []);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                await CollectIfDueAsync(stoppingToken);
                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Reads the console unless it was read a moment ago. Never throws for a console that is offline or refuses: the page
    /// shows the stored history either way. False when nothing could be read.
    /// </summary>
    public async Task<bool> CollectIfDueAsync(CancellationToken ct = default)
    {
        await _collecting.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow - _collectedAt < Fresh) return true;
            if (!_connection.IsConnected || _connection.Client is not { } client) return false;
            await CollectAsync(client, ct);
            _collectedAt = DateTime.UtcNow;
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning("Guest Wi-Fi: could not read the UniFi Console for site {Site}; trying again later ({Reason})", _siteSlug, ex.Message);
            return false;
        }
        finally { _collecting.Release(); }
    }

    private async Task CollectAsync(UniFiApiClient client, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var wlans = await client.GetWlansOrThrowAsync(ct);
        var guest = await GuestWlansAsync(wlans, ct);
        var access = guest.Any(w => w.IsGuest) ? await client.GetGuestAccessAsync(ct) : null;
        var networks = guest.Select(w => GuestNetworks.Describe(w, access)).ToList();
        await PublishAsync(networks, ct);
        if (guest.Count == 0) return;

        var security = SecurityOf(networks);
        await CollectConnectionsAsync(client, guest, security, now, ct);
        await CollectSignInsAsync(client, guest, security, now, ct);

        if (now - _prunedAt >= PruneEvery)
        {
            await _repository.PruneAsync(now, ct);
            _prunedAt = now;
        }
    }

    private async Task CollectConnectionsAsync(UniFiApiClient client, List<UniFiWlanConfig> guest, GuestSecurity security, DateTime now, CancellationToken ct)
    {
        var earliest = now - ConsoleHistory;
        var latest = await _repository.GetLatestConnectionAsync(ct) - Overlap;
        // The upper bound is ahead on purpose: a console clock a little fast would otherwise hide the newest attempts.
        List<UniFiWifiEvent> events;
        try
        {
            events = await client.GetWifiConnectionEventsAsync(guest.Select(w => w.Id).ToList(),
                latest > earliest ? latest.Value : earliest, now.AddMinutes(5), ct);
            AttemptsUnavailable = false;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            // Sign-ins are another API, which older consoles do have.
            if (!AttemptsUnavailable) _logger.LogInformation("Guest Wi-Fi: this UniFi Network version has no Wi-Fi connection history");
            AttemptsUnavailable = true;
            return;
        }
        var connections = events.Select(GuestWifiRepository.ToConnection).OfType<Storage.Models.GuestWifiConnection>().ToList();
        foreach (var c in connections) c.Security = security.Of(c.ClientMac, c.WlanId, c.At, c.Success);
        await _repository.SaveConnectionsAsync(connections, ct);
        if (await _repository.GetHistorySinceAsync(ct) == null) await _repository.SetHistorySinceAsync(earliest, ct);
    }

    private async Task CollectSignInsAsync(UniFiApiClient client, List<UniFiWlanConfig> guest, GuestSecurity security, DateTime now, CancellationToken ct)
    {
        // The long read keeps the data use and end of accesses that last for days; the short one, every time, finds new sign-ins.
        var longRead = now - _longSignInReadAt >= LongSignInReadEvery;
        var read = await client.GetGuestAuthorizationsAsync(longRead ? 30 * 24 : (int)ConsoleHistory.TotalHours, ct);
        var signIns = read.Select(GuestWifiRepository.ToSignIn).OfType<Storage.Models.GuestWifiSignIn>().ToList();
        if (signIns.Count > 0)
        {
            var portals = guest.Where(w => w.IsGuest).ToList();
            var joins = portals.Count > 1 ? await _repository.GetConnectionsAsync(signIns.Min(s => s.StartedAt).AddDays(-1), ct) : [];
            var online = portals.Count > 1 ? await client.GetClientsAsync(ct) : [];
            var resolver = new SignInNetworkResolver(portals, joins, online);
            await _repository.SaveSignInsAsync(signIns, resolver.NetworkOf, s => security.Of(s.ClientMac, s.WlanId, s.StartedAt), ct);
        }
        if (longRead) _longSignInReadAt = now;
    }

    private async Task<List<UniFiWlanConfig>> GuestWlansAsync(List<UniFiWlanConfig> wlans, CancellationToken ct)
    {
        // Only a network outside UniFi's own guest setting needs the purpose of the network it sits on.
        List<NetworkInfo>? networks = [];
        if (wlans.Any(w => w.Enabled && !w.IsGuest))
        {
            using var scope = _scopes.CreateScope();
            scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteSlug);
            networks = await scope.ServiceProvider.GetRequiredService<WiFiOptimizerService>().GetClassifiedNetworksAsync(ct)
                ?? throw new InvalidOperationException("the network list was not available");
        }
        return GuestNetworks.Select(wlans, networks).ToList();
    }

    private async Task PublishAsync(List<GuestNetwork> networks, CancellationToken ct)
    {
        var before = await GetNetworksAsync(ct);
        if (_networks == null || !before.SequenceEqual(networks)) await _repository.SetNetworksAsync(networks, ct);
        _networks = networks;
        if (before.Count > 0 != networks.Count > 0) PresenceChanged?.Invoke();
    }
}

/// <summary>
/// Which guest network a landing page sign-in was on. The console records none, so it is worked out: the only landing
/// page network, the one the device joined last before signing in, or the one it is on now.
/// </summary>
internal sealed class SignInNetworkResolver(
    IReadOnlyList<UniFiWlanConfig> portals, IReadOnlyList<Storage.Models.GuestWifiConnection> joins, IReadOnlyList<UniFiClientResponse> online)
{
    /// <summary>A sign-in is stamped by another clock than the join before it.</summary>
    private static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(2);

    private readonly ILookup<string, Storage.Models.GuestWifiConnection> _joins = joins
        .Where(j => j.Success && portals.Any(p => p.Id == j.WlanId)).ToLookup(j => j.ClientMac);

    public string? NetworkOf(Storage.Models.GuestWifiSignIn signIn)
    {
        if (portals.Count == 1) return portals[0].Id;
        var joined = _joins[signIn.ClientMac].Where(j => j.At <= signIn.StartedAt + ClockSlack).MaxBy(j => j.At);
        if (joined != null) return joined.WlanId;
        var ssid = online.FirstOrDefault(c => string.Equals(c.Mac, signIn.ClientMac, StringComparison.OrdinalIgnoreCase))?.Essid;
        return ssid == null ? null : portals.FirstOrDefault(p => p.Name == ssid)?.Id;
    }
}
