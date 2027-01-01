using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services.GuestWifi;

/// <summary>One site's stored guest connection attempts and landing page sign-ins.</summary>
public sealed class GuestWifiRepository(SiteDbContextFactory siteDb, string siteSlug)
{
    /// <summary>The site's guest networks, kept so the menu and the page are right before the console answers.</summary>
    internal const string NetworksKey = "guest_wifi.networks";

    /// <summary>The start of the stored history: two days before the first read, which is how far back the console goes.</summary>
    private const string SinceKey = "guest_wifi.history_since";

    /// <summary>Past the page's longest range, so a guest who came back months later still reads as returning.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(180);

    // Kept in memory: an open page reads it every minute, and it is a pass over the whole history.
    private ConcurrentDictionary<string, DateTime>? _first;
    private readonly SemaphoreSlim _firstGate = new(1, 1);

    private NetworkOptimizerDbContext Open() =>
        siteDb.CreateForSite(siteSlug, siteSlug == SiteManagementService.DefaultSiteSlug);

    /// <summary>The guest networks as last read. Null before the first read.</summary>
    public async Task<List<GuestNetwork>?> GetNetworksAsync(CancellationToken ct = default)
    {
        await using var db = Open();
        return await ReadNetworksAsync(db, ct);
    }

    /// <summary>As <see cref="GetNetworksAsync"/>, from a site database already open.</summary>
    internal static async Task<List<GuestNetwork>?> ReadNetworksAsync(NetworkOptimizerDbContext db, CancellationToken ct = default)
    {
        var value = await db.SystemSettings.AsNoTracking().Where(s => s.Key == NetworksKey).Select(s => s.Value).FirstOrDefaultAsync(ct);
        try { return string.IsNullOrEmpty(value) ? null : JsonSerializer.Deserialize<List<GuestNetwork>>(value); }
        catch (JsonException) { return null; }
    }

    public async Task SetNetworksAsync(IReadOnlyList<GuestNetwork> networks, CancellationToken ct = default)
    {
        await using var db = Open();
        await SetAsync(db, NetworksKey, JsonSerializer.Serialize(networks), ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>When the stored history starts, UTC. Null before the first read.</summary>
    public async Task<DateTime?> GetHistorySinceAsync(CancellationToken ct = default)
    {
        await using var db = Open();
        var value = await db.SystemSettings.AsNoTracking().Where(s => s.Key == SinceKey).Select(s => s.Value).FirstOrDefaultAsync(ct);
        return DateTime.TryParse(value, null, System.Globalization.DateTimeStyles.RoundtripKind, out var since) ? since : null;
    }

    public async Task SetHistorySinceAsync(DateTime sinceUtc, CancellationToken ct = default)
    {
        await using var db = Open();
        await SetAsync(db, SinceKey, sinceUtc.ToString("o"), ct);
        await db.SaveChangesAsync(ct);
    }

    private static async Task SetAsync(NetworkOptimizerDbContext db, string key, string value, CancellationToken ct)
    {
        var setting = await db.SystemSettings.FindAsync([key], ct);
        if (setting == null) db.SystemSettings.Add(new SystemSetting { Key = key, Value = value });
        else (setting.Value, setting.UpdatedAt) = (value, DateTime.UtcNow);
    }

    public async Task<DateTime?> GetLatestConnectionAsync(CancellationToken ct = default)
    {
        await using var db = Open();
        return await db.GuestWifiConnections.AsNoTracking().MaxAsync(c => (DateTime?)c.At, ct);
    }

    /// <summary>
    /// Stores the attempts not stored yet. One the console reports again under its ID takes its latest status: a guest
    /// still retrying is one event whose status changes.
    /// </summary>
    public async Task SaveConnectionsAsync(IReadOnlyList<GuestWifiConnection> read, CancellationToken ct = default)
    {
        if (read.Count == 0) return;
        await using var db = Open();
        var from = read.Min(r => r.At);
        var to = read.Max(r => r.At);
        var stored = await db.GuestWifiConnections.Where(c => c.At >= from && c.At <= to).ToListAsync(ct);
        var byId = stored.ToDictionary(c => c.EventId);
        // One whose time the console moved is outside that range. Added again, its ID would fail the save on every read.
        foreach (var ids in read.Select(r => r.EventId).Where(id => !byId.ContainsKey(id)).Distinct().Chunk(500))
            foreach (var moved in await db.GuestWifiConnections.Where(c => ids.Contains(c.EventId)).ToListAsync(ct)) byId[moved.EventId] = moved;
        // An attempt still in progress comes under a temporary ID, and under another once the console has settled it.
        var bySameAttempt = stored.DistinctBy(AttemptOf).ToDictionary(AttemptOf);
        foreach (var row in read.DistinctBy(r => r.EventId).DistinctBy(AttemptOf))
        {
            if (!byId.TryGetValue(row.EventId, out var known) && !bySameAttempt.TryGetValue(AttemptOf(row), out known)) db.GuestWifiConnections.Add(row);
            else
            {
                known.At = row.At;
                (known.Status, known.Success, known.ClientName, known.ClientIp) =
                    (row.Status, row.Success, row.ClientName ?? known.ClientName, row.ClientIp ?? known.ClientIp);
                // The first answer stands: a later one can be about the device's next visit, or the network's new setting.
                known.Security ??= row.Security;
            }
        }
        await db.SaveChangesAsync(ct);
        await _firstGate.WaitAsync(ct);
        try
        {
            if (_first == null) return;
            foreach (var joined in read.Where(r => r.Success))
                _first.AddOrUpdate(joined.ClientMac, joined.At, (_, known) => joined.At < known ? joined.At : known);
        }
        finally { _firstGate.Release(); }
    }

    private static (string, string, DateTime) AttemptOf(GuestWifiConnection c) => (c.ClientMac, c.WlanId, c.At);

    /// <summary>
    /// Stores new sign-ins and updates the end and data of known ones. <paramref name="networkOf"/> names the guest
    /// network of a sign-in that has none yet, and <paramref name="securityOf"/> then its security.
    /// </summary>
    public async Task SaveSignInsAsync(IReadOnlyList<GuestWifiSignIn> read, Func<GuestWifiSignIn, string?> networkOf,
        Func<GuestWifiSignIn, string?>? securityOf = null, CancellationToken ct = default)
    {
        if (read.Count == 0) return;
        await using var db = Open();
        var from = read.Min(r => r.StartedAt);
        var stored = await db.GuestWifiSignIns.Where(s => s.StartedAt >= from).ToDictionaryAsync(s => s.SignInId, ct);
        foreach (var ids in read.Select(r => r.SignInId).Where(id => !stored.ContainsKey(id)).Distinct().Chunk(500))
            foreach (var moved in await db.GuestWifiSignIns.Where(s => ids.Contains(s.SignInId)).ToListAsync(ct)) stored[moved.SignInId] = moved;
        foreach (var row in read.DistinctBy(r => r.SignInId))
        {
            if (stored.TryGetValue(row.SignInId, out var known))
            {
                (known.StartedAt, known.EndsAt, known.Bytes, known.IsReturning) = (row.StartedAt, row.EndsAt, row.Bytes, row.IsReturning);
                known.ClientName = row.ClientName ?? known.ClientName;
                known.WlanId ??= networkOf(known);
                known.Security ??= securityOf?.Invoke(known);
            }
            else
            {
                row.WlanId = networkOf(row);
                row.Security = securityOf?.Invoke(row);
                db.GuestWifiSignIns.Add(row);
            }
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Attempts since a time, oldest first.</summary>
    public async Task<List<GuestWifiConnection>> GetConnectionsAsync(DateTime sinceUtc, CancellationToken ct = default)
    {
        await using var db = Open();
        return await db.GuestWifiConnections.AsNoTracking().Where(c => c.At >= sinceUtc).OrderBy(c => c.At).ToListAsync(ct);
    }

    /// <summary>Sign-ins whose access covers any part of the time since <paramref name="sinceUtc"/>, oldest first.</summary>
    public async Task<List<GuestWifiSignIn>> GetSignInsAsync(DateTime sinceUtc, CancellationToken ct = default)
    {
        await using var db = Open();
        return await db.GuestWifiSignIns.AsNoTracking()
            .Where(s => s.StartedAt >= sinceUtc || s.EndsAt == null || s.EndsAt >= sinceUtc)
            .OrderBy(s => s.StartedAt).ToListAsync(ct);
    }

    /// <summary>When each of these devices first connected to a guest network, as far back as the history goes.</summary>
    public async Task<IReadOnlyDictionary<string, DateTime>> GetFirstConnectionsAsync(CancellationToken ct = default)
    {
        await _firstGate.WaitAsync(ct);
        try
        {
            if (_first != null) return _first;
            await using var db = Open();
            return _first = new(await db.GuestWifiConnections.AsNoTracking().Where(c => c.Success)
                .GroupBy(c => c.ClientMac).Select(g => new { g.Key, First = g.Min(c => c.At) })
                .ToDictionaryAsync(g => g.Key, g => g.First, ct));
        }
        finally { _firstGate.Release(); }
    }

    public async Task PruneAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        await using var db = Open();
        var cutoff = nowUtc - Retention;
        await db.GuestWifiConnections.Where(c => c.At < cutoff).ExecuteDeleteAsync(ct);
        await db.GuestWifiSignIns.Where(s => s.StartedAt < cutoff && (s.EndsAt == null || s.EndsAt < cutoff)).ExecuteDeleteAsync(ct);
        _first = null;
    }

    /// <summary>A console event as a stored attempt. Null without the parts a row needs.</summary>
    public static GuestWifiConnection? ToConnection(UniFiWifiEvent e)
    {
        var mac = Mac(e.Client?.Mac);
        if (string.IsNullOrEmpty(e.Id) || e.Time <= 0 || mac == null || string.IsNullOrEmpty(e.Endpoint?.WlanId)) return null;
        var success = e.Type == UniFiWifiEvent.SuccessType;
        return new GuestWifiConnection
        {
            EventId = e.Id,
            At = DateTimeOffset.FromUnixTimeMilliseconds(e.Time).UtcDateTime,
            ClientMac = mac,
            ClientName = Text(e.Client!.Name) ?? Text(e.Client.Hostname),
            ClientIp = Text(e.Client.Ip),
            WlanId = e.Endpoint!.WlanId!,
            ApMac = Mac(e.Endpoint.DeviceMac),
            ApName = Text(e.Endpoint.DeviceName),
            Status = Text(e.Status) ?? (success ? "SUCCESS" : "UNKNOWN"),
            Success = success,
        };
    }

    /// <summary>A console sign-in as stored. Null without the parts a row needs.</summary>
    public static GuestWifiSignIn? ToSignIn(UniFiGuestAuthorization a)
    {
        var mac = Mac(a.Mac);
        if (string.IsNullOrEmpty(a.Id) || mac == null || a.Start is not > 0) return null;
        return new GuestWifiSignIn
        {
            SignInId = a.Id,
            ClientMac = mac,
            ClientName = Text(a.Name) ?? Text(a.Hostname),
            ApMac = Mac(a.ApMac),
            StartedAt = DateTimeOffset.FromUnixTimeSeconds(a.Start.Value).UtcDateTime,
            EndsAt = a.End is > 0 ? DateTimeOffset.FromUnixTimeSeconds(a.End.Value).UtcDateTime : null,
            Bytes = a.Bytes,
            IsReturning = a.IsReturning,
        };
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Mac(string? value) => Text(value) is { } mac ? ClientIcons.ClientIconMap.NormalizeMac(mac) : null;
}
