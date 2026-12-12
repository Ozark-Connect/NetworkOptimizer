using NetworkOptimizer.Monitoring.Models;

namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// Downstream channels one cable modem has locked, for the channel loss alert. A locked channel that
/// leaves the table is not reported, not lost: some modems blank a locked channel's row for a poll or
/// three while its codeword counter keeps counting. Only a channel that reads not locked, or stays
/// missing past <see cref="HoldPolls"/>, stops counting as locked.
/// </summary>
public sealed class CmLockTracker
{
    private readonly record struct Key(bool Ofdm, int ChannelId, long Frequency);

    /// <summary>Consecutive polls a missing channel still counts as locked.</summary>
    internal const int HoldPolls = 3;

    private HashSet<Key> _locked = new();
    private readonly Dictionary<Key, int> _missingPolls = new();
    private int _lastCount;

    /// <summary>
    /// Locked downstream channels this poll: the rows reading Locked plus the locked channels held
    /// while missing, never more than the last poll counted: a channel that moves to a new frequency
    /// reads as a new key, and its old key must not add a slot. Without a distinct key per row (no
    /// usable channel id or frequency) channels cannot be followed, and the count is the Locked rows alone.
    /// </summary>
    public int Advance(IReadOnlyList<DsChannel> channels)
    {
        var keys = channels.Select(c => new Key(c.IsOfdm(), c.ChannelId, c.Frequency)).ToList();
        var lockedRows = channels.Count(IsLocked);
        if (keys.Distinct().Count() != keys.Count)
        {
            _locked.Clear();
            _missingPolls.Clear();
            return _lastCount = lockedRows;
        }

        var present = keys.ToHashSet();
        foreach (var key in _missingPolls.Keys.ToList())
        {
            if (present.Contains(key) || ++_missingPolls[key] > HoldPolls)
                _missingPolls.Remove(key);
        }
        foreach (var key in _locked)
        {
            if (!present.Contains(key) && !_missingPolls.ContainsKey(key))
                _missingPolls[key] = 1;
        }

        _locked = channels.Where(IsLocked).Select(c => new Key(c.IsOfdm(), c.ChannelId, c.Frequency)).ToHashSet();
        return _lastCount = Math.Max(lockedRows, Math.Min(lockedRows + _missingPolls.Count, _lastCount));
    }

    private static bool IsLocked(DsChannel c) => c.LockStatus.Equals("Locked", StringComparison.OrdinalIgnoreCase);
}
