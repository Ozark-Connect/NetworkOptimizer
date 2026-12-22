using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Storage.Services;

/// <summary>
/// One hour or day to roll up. Only a <see cref="RollupCursor"/> issues one, and every rollup on
/// <see cref="MonitoringInfluxClient"/> takes one, so no rollup can run without a cursor that survives a restart.
/// </summary>
public sealed class RollupUnit
{
    internal RollupUnit(DateTime start) => Start = start;

    /// <summary>The unit's start, UTC.</summary>
    public DateTime Start { get; }
}

/// <summary>
/// What a cursor remembers across restarts: the range rolled so far (<paramref name="Oldest"/> up to, not
/// including, <paramref name="Next"/>) and the outermost units in it that wrote points.
/// </summary>
public sealed record RollupCursorState(
    int Version, DateTime Next, DateTime Oldest, DateTime? FirstWritten, DateTime? LastWritten);

/// <summary>
/// The range one rollup has covered. It rolls forward to the last complete unit first, then backward to the
/// horizon. The store alone cannot say what was rolled: a unit with no data writes no points, so a cursor seeded
/// from stored points hands the same empty units back after every restart.
/// </summary>
public sealed class RollupCursor
{
    private readonly TimeSpan _step;
    private readonly TimeSpan _horizon;
    private readonly bool _backward;
    private DateTime _next;
    private DateTime _oldest;
    private DateTime? _firstWritten;
    private DateTime? _lastWritten;

    internal RollupCursor(string name, int version, TimeSpan step, TimeSpan horizon, bool backward)
    {
        Name = name;
        Version = version;
        _step = step;
        _horizon = horizon;
        _backward = backward;
    }

    /// <summary>Names the cursor's saved row.</summary>
    public string Name { get; }

    /// <summary>The rollup's arithmetic version: a bump discards the saved range, so everything is rolled again.</summary>
    public int Version { get; }

    /// <summary>Whether <see cref="Seed"/> has run.</summary>
    public bool Seeded { get; private set; }

    /// <summary>Earliest unit rolled.</summary>
    public DateTime Oldest => _oldest;

    /// <summary>Earliest unit not yet rolled going forward.</summary>
    public DateTime Next => _next;

    internal RollupCursorState? Saved { get; set; }

    /// <summary>The oldest unit the cursor reaches back to.</summary>
    public DateTime HorizonAt(DateTime lastComplete) => lastComplete - _horizon;

    /// <summary>
    /// Starts from the stored points, widened by the saved range when the store still holds what that range wrote.
    /// </summary>
    /// <param name="storeFirst">Oldest unit with points at this version, or null.</param>
    /// <param name="storeLast">Newest unit with points at this version, or null.</param>
    /// <param name="lastComplete">Newest unit that has ended.</param>
    /// <param name="coldStart">First unit to roll when nothing is known; null starts at the newest and works back.</param>
    public void Seed(DateTime? storeFirst, DateTime? storeLast, DateTime lastComplete, DateTime? coldStart = null)
    {
        var horizon = HorizonAt(lastComplete);
        _next = lastComplete + _step;
        _oldest = _next;
        if (storeFirst is { } first && storeLast is { } last)
        {
            _next = last + _step;
            _oldest = first;
            _firstWritten = first;
            _lastWritten = last;
        }
        else if (coldStart is { } start)
        {
            _next = _oldest = start;
        }

        if (Saved is { } saved && IsBackedByStore(saved, storeFirst, storeLast, lastComplete, horizon))
        {
            if (storeLast is null || saved.Next > _next) _next = saved.Next;
            if (storeFirst is null || saved.Oldest < _oldest) _oldest = saved.Oldest;
        }

        if (_next < horizon) _next = horizon;
        if (_oldest < horizon) _oldest = horizon;
        Seeded = true;
    }

    /// <summary>
    /// A reset or replaced bucket, and points dropped by a failed write, leave the saved range claiming points the
    /// store lacks. Then the store decides, and the missing units are rolled again.
    /// </summary>
    private bool IsBackedByStore(
        RollupCursorState saved, DateTime? storeFirst, DateTime? storeLast, DateTime lastComplete, DateTime horizon)
    {
        if (saved.Version != Version || saved.Oldest > saved.Next) return false;
        // Saved while the clock was ahead: trusting it would stop the rollup until that time comes.
        if (saved.Next > lastComplete + _step) return false;
        if (saved.LastWritten is { } last && last >= horizon && !(storeLast >= last)) return false;
        if (saved.FirstWritten is { } first && first >= horizon && !(storeFirst <= first)) return false;
        return true;
    }

    /// <summary>The next unit to roll, or null when the range is complete.</summary>
    public RollupUnit? NextUnit(DateTime lastComplete)
    {
        if (!Seeded) throw new InvalidOperationException($"Rollup cursor {Name} was not seeded.");
        if (_next <= lastComplete) return new RollupUnit(_next);
        if (_backward && _oldest - _step >= HorizonAt(lastComplete)) return new RollupUnit(_oldest - _step);
        return null;
    }

    /// <summary>Records a unit as rolled, with the points it wrote. A unit that failed is never completed.</summary>
    public void Complete(RollupUnit unit, int written)
    {
        if (unit.Start == _next) _next += _step;
        else if (unit.Start == _oldest - _step) _oldest = unit.Start;
        else throw new InvalidOperationException($"Rollup cursor {Name} did not issue {unit.Start:yyyy-MM-dd HH:mm} UTC.");

        if (written <= 0) return;
        if (_firstWritten is null || unit.Start < _firstWritten) _firstWritten = unit.Start;
        if (_lastWritten is null || unit.Start > _lastWritten) _lastWritten = unit.Start;
    }

    /// <summary>Goes back to a unit already passed, so points that arrived late are rolled in.</summary>
    public void RewindTo(DateTime unit, DateTime lastComplete)
    {
        var horizon = HorizonAt(lastComplete);
        if (unit < horizon) unit = horizon;
        if (unit < _next) _next = unit;
        if (_oldest > _next) _oldest = _next;
    }

    /// <summary>How many units are left, both ways.</summary>
    public int Remaining(DateTime lastComplete)
    {
        var ahead = _next <= lastComplete ? (int)((lastComplete - _next) / _step) + 1 : 0;
        var horizon = HorizonAt(lastComplete);
        var behind = _backward && _oldest > horizon ? (int)((_oldest - horizon) / _step) : 0;
        return ahead + behind;
    }

    internal RollupCursorState State => new(Version, _next, _oldest, _firstWritten, _lastWritten);
}

/// <summary>
/// A site's rollup cursors, kept in its SystemSettings. The only way to get a <see cref="RollupCursor"/>, so
/// every cursor is saved and a new rollup resumes after a restart without its own bookkeeping.
/// </summary>
public sealed class RollupCursorSet
{
    private readonly Func<CancellationToken, Task<NetworkOptimizerDbContext>> _openDb;
    private readonly ILogger _logger;
    private readonly List<RollupCursor> _cursors = [];
    private bool _loaded;

    public RollupCursorSet(Func<CancellationToken, Task<NetworkOptimizerDbContext>> openDb, ILogger logger)
    {
        _openDb = openDb;
        _logger = logger;
    }

    /// <summary>Adds a cursor. Call before the first <see cref="BeginPassAsync"/>.</summary>
    /// <param name="name">Unique name, part of the saved row's key.</param>
    /// <param name="version">The rollup's arithmetic version.</param>
    /// <param name="step">Unit length: an hour or a day.</param>
    /// <param name="horizon">How far back the rollup reaches.</param>
    /// <param name="backward">False for a rollup that only moves forward.</param>
    public RollupCursor Add(string name, int version, TimeSpan step, TimeSpan horizon, bool backward = true)
    {
        if (_loaded) throw new InvalidOperationException($"Rollup cursor {name} was added after the first pass.");
        if (_cursors.Any(c => c.Name == name)) throw new InvalidOperationException($"Rollup cursor {name} exists.");
        var cursor = new RollupCursor(name, version, step, horizon, backward);
        _cursors.Add(cursor);
        return cursor;
    }

    /// <summary>
    /// Call at the start of every pass. The first call loads the saved ranges; later ones save what the passes
    /// before this one rolled. Never save at the end of a pass: points are written in the background, and a stop
    /// before they land would leave units marked as rolled with no points.
    /// </summary>
    public async Task BeginPassAsync(CancellationToken ct)
    {
        try
        {
            if (_loaded) await SaveAsync(ct);
            else await LoadAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without it a restart repeats work, and nothing is lost: the rollup itself goes on.
            _logger.LogWarning(ex, "Could not {Action} the rollup cursors", _loaded ? "save" : "load");
        }
        _loaded = true;
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        await using var db = await _openDb(ct);
        foreach (var cursor in _cursors)
        {
            var key = Key(cursor);
            var value = await db.SystemSettings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct);
            if (string.IsNullOrEmpty(value)) continue;
            try
            {
                cursor.Saved = JsonSerializer.Deserialize<RollupCursorState>(value);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Ignoring an unreadable rollup cursor {Key}", key);
            }
        }
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        var changed = _cursors.Where(c => c.Seeded && c.State != c.Saved).Select(c => (Cursor: c, c.State)).ToList();
        if (changed.Count == 0) return;

        await using var db = await _openDb(ct);
        foreach (var (cursor, state) in changed)
        {
            var key = Key(cursor);
            var row = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
            if (row == null) db.SystemSettings.Add(row = new SystemSetting { Key = key });
            row.Value = JsonSerializer.Serialize(state);
            row.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        foreach (var (cursor, state) in changed) cursor.Saved = state;
    }

    private static string Key(RollupCursor cursor) => SystemSettingKeys.RollupCursorPrefix + cursor.Name;
}
