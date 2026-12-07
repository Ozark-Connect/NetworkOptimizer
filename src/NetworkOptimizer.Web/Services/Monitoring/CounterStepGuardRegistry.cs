using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;

namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// One <see cref="SiteCounterStepGuards"/> per site, shared by the server's own SNMP polling and the On-Site Agent
/// relay, so an interface keeps one offset whichever path writes it.
/// </summary>
public sealed class CounterStepGuardRegistry : ISiteScopedRegistry
{
    private readonly SiteDbContextFactory _siteDbFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ConcurrentDictionary<string, SiteCounterStepGuards> _sites = new(StringComparer.OrdinalIgnoreCase);

    public CounterStepGuardRegistry(SiteDbContextFactory siteDbFactory, ILoggerFactory loggerFactory)
    {
        _siteDbFactory = siteDbFactory;
        _loggerFactory = loggerFactory;
    }

    /// <summary>The site's guards, created on first use.</summary>
    public SiteCounterStepGuards GetFor(string slug) =>
        _sites.GetOrAdd(slug, s => new SiteCounterStepGuards(
            _ => Task.FromResult(_siteDbFactory.CreateForSite(s, s == SiteManagementService.DefaultSiteSlug)),
            _loggerFactory.CreateLogger<SiteCounterStepGuards>()));

    /// <inheritdoc />
    public Func<ValueTask>? EvictSite(string slug)
    {
        _sites.TryRemove(slug, out _);
        return null;
    }
}

/// <summary>
/// A site's <see cref="CounterStepGuard"/>s, keyed by device MAC and interface name. Offsets persist in the site's
/// SystemSettings, one row per interface, because the stored series carries them: lost on a restart, every
/// corrected series would step back. No guard is handed out until the saved offsets load, so a failed load leaves
/// the counters as they come.
/// </summary>
public sealed class SiteCounterStepGuards
{
    private readonly Func<CancellationToken, Task<NetworkOptimizerDbContext>> _openDb;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, CounterStepGuard> _guards = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _dirty = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private Dictionary<string, CounterStepGuard.Snapshot> _saved = new(StringComparer.Ordinal);
    private volatile bool _loaded;
    private int _savePending;

    public SiteCounterStepGuards(Func<CancellationToken, Task<NetworkOptimizerDbContext>> openDb, ILogger logger)
    {
        _openDb = openDb;
        _logger = logger;
    }

    /// <summary>Loads the saved offsets once. A failure is retried on the next call.</summary>
    public async Task EnsureLoadedAsync(CancellationToken ct)
    {
        if (_loaded) return;
        await _loadGate.WaitAsync(ct);
        try
        {
            if (_loaded) return;
            await using var db = await _openDb(ct);
            var rows = await db.SystemSettings.AsNoTracking()
                .Where(s => s.Key.StartsWith(SystemSettingKeys.CounterStepOffsetsPrefix))
                .ToListAsync(ct);
            var saved = new Dictionary<string, CounterStepGuard.Snapshot>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (string.IsNullOrEmpty(row.Value)) continue;
                try
                {
                    if (JsonSerializer.Deserialize<CounterStepGuard.Snapshot>(row.Value) is { } s)
                        saved[row.Key[SystemSettingKeys.CounterStepOffsetsPrefix.Length..]] = s;
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Ignoring an unreadable SNMP counter step offset row {Key}", row.Key);
                }
            }
            _saved = saved;
            _loaded = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not load SNMP counter step offsets; counters are stored as read until they load");
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>The guard for one interface, or null until the saved offsets have loaded.</summary>
    public CounterStepGuard? For(string deviceMac, string ifName)
    {
        if (!_loaded) return null;
        return _guards.GetOrAdd(Key(deviceMac, ifName), key =>
        {
            var guard = new CounterStepGuard();
            if (_saved.TryGetValue(key, out var snapshot)) guard.Seed(snapshot);
            return guard;
        });
    }

    /// <summary>
    /// The counters to store for one poll: <paramref name="raw"/> with any false step removed. Returned unchanged
    /// until the saved offsets load. <c>StepRemoved</c> means this poll's octets were held flat: the caller restarts
    /// its rate baseline here, so the next poll's rate covers one window, not two.
    /// </summary>
    public (CounterStepGuard.Reading Counters, bool StepRemoved) Correct(
        string deviceMac, string ifName, CounterStepGuard.Reading raw, DateTime at, long linkSpeedBps)
    {
        if (For(deviceMac, ifName) is not { } guard) return (raw, false);
        var result = guard.Apply(raw, at, linkSpeedBps);
        var stepRemoved = result.Outcome == CounterStepGuard.Outcome.StepRemoved;
        if (stepRemoved)
            _logger.LogInformation("Removed a false SNMP counter step on {Mac}/{IfName}", deviceMac, ifName);
        if (result.OffsetsChanged) Changed(deviceMac, ifName);
        return (result.Corrected, stepRemoved);
    }

    /// <summary>The rate calculator confirmed the interface's counters restarted: its offsets go.</summary>
    public void CountersReset(string deviceMac, string ifName)
    {
        if (For(deviceMac, ifName) is { } guard && guard.CountersReset()) Changed(deviceMac, ifName);
    }

    /// <summary>An interface's offsets changed: saves its row in the background.</summary>
    private void Changed(string deviceMac, string ifName)
    {
        _dirty[Key(deviceMac, ifName)] = 0;
        if (Interlocked.Exchange(ref _savePending, 1) == 1) return;
        _ = SaveAsync();
    }

    private async Task SaveAsync()
    {
        await _saveGate.WaitAsync();
        var keys = new List<string>();
        try
        {
            Interlocked.Exchange(ref _savePending, 0);
            foreach (var key in _dirty.Keys)
                if (_dirty.TryRemove(key, out _)) keys.Add(key);
            if (keys.Count == 0) return;

            await using var db = await _openDb(CancellationToken.None);
            foreach (var key in keys)
            {
                var snapshot = _guards.TryGetValue(key, out var guard) ? guard.Save() : null;
                var settingKey = SystemSettingKeys.CounterStepOffsetsPrefix + key;
                var setting = await db.SystemSettings.FindAsync(settingKey);
                if (snapshot == null)
                {
                    if (setting != null) db.SystemSettings.Remove(setting);
                    continue;
                }
                var json = JsonSerializer.Serialize(snapshot);
                if (setting == null)
                    db.SystemSettings.Add(new SystemSetting { Key = settingKey, Value = json });
                else
                {
                    setting.Value = json;
                    setting.UpdatedAt = DateTime.UtcNow;
                }
            }
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save SNMP counter step offsets; retrying in a minute");
            foreach (var key in keys) _dirty[key] = 0;
            _ = RetryAsync();
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async Task RetryAsync()
    {
        await Task.Delay(TimeSpan.FromMinutes(1));
        if (Interlocked.Exchange(ref _savePending, 1) == 0) await SaveAsync();
    }

    private static string Key(string deviceMac, string ifName) =>
        $"{deviceMac.Trim().Replace('-', ':').ToLowerInvariant()}/{ifName}";
}
