using NetworkOptimizer.Monitoring.Models;

namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>Codewords one cable modem counted since its previous poll, all downstream channels and the OFDM part.</summary>
public readonly record struct CmCounterDeltas(
    long Correctables, long Uncorrectables, long OfdmCorrectables, long OfdmUncorrectables);

/// <summary>
/// Per-channel codeword counter baselines for one cable modem, so a poll counts only the errors added
/// since the last one however the channel list changes. Never difference the modem-wide total: a channel
/// that drops out lowers it, and its whole lifetime counter read as new errors when it came back.
/// </summary>
public sealed class CmChannelCounters
{
    private readonly record struct Key(bool Ofdm, int ChannelId, long Frequency);
    private readonly record struct Counts(long Correctables, long Uncorrectables);

    /// <summary>Polls a missing channel's baseline is held for; one that returns after that counts from new.</summary>
    internal const int HoldPolls = 1000;

    private readonly Dictionary<Key, Counts> _baselines = new();
    private readonly Dictionary<Key, long> _lastSeenPoll = new();
    private readonly HashSet<Key> _zeroed = new();
    private long _poll;
    private long? _lastUptimeSeconds;

    /// <summary>
    /// Deltas for this poll, then the poll becomes the baseline. A channel seen for the first time adds
    /// nothing. A channel that is missing, or reads 0 on both counters below a non-zero baseline, has
    /// dropped out: its baseline holds until it returns, and if it returns below it, it reset and its new
    /// value counts. A counter that falls otherwise reset and counts from its new value. A modem restart
    /// (uptime went back, or every known channel with codewords fell) starts over.
    /// </summary>
    public CmCounterDeltas Advance(IReadOnlyList<DsChannel> channels, long? uptimeSeconds)
    {
        // Providers that give no usable channel id or frequency repeat a key; summing those rows keeps
        // them counted together, as the modem-wide total did.
        var current = channels
            .GroupBy(c => new Key(c.IsOfdm(), c.ChannelId, c.Frequency))
            .ToDictionary(g => g.Key, g => new Counts(g.Sum(c => c.Correctables), g.Sum(c => c.Uncorrectables)));

        if (IsRestart(current, uptimeSeconds))
        {
            _baselines.Clear();
            _lastSeenPoll.Clear();
            _zeroed.Clear();
        }
        if (uptimeSeconds.HasValue)
            _lastUptimeSeconds = uptimeSeconds;

        _poll++;
        foreach (var stale in _lastSeenPoll.Where(kv => _poll - kv.Value > HoldPolls).Select(kv => kv.Key).ToList())
        {
            _baselines.Remove(stale);
            _lastSeenPoll.Remove(stale);
            _zeroed.Remove(stale);
        }

        long corr = 0, uncorr = 0, ofdmCorr = 0, ofdmUncorr = 0;
        foreach (var (key, now) in current)
        {
            _lastSeenPoll[key] = _poll;
            if (!_baselines.TryGetValue(key, out var prev))
            {
                _baselines[key] = now;
                continue;
            }

            var droppedOut = now is { Correctables: 0, Uncorrectables: 0 }
                && (prev.Correctables > 0 || prev.Uncorrectables > 0);
            if (droppedOut)
            {
                _zeroed.Add(key);
                continue;
            }

            // Back from 0/0 below its baseline: the channel reset while away, so all it reads now is new.
            var resetWhileZeroed = _zeroed.Remove(key)
                && (now.Correctables < prev.Correctables || now.Uncorrectables < prev.Uncorrectables);
            var c = resetWhileZeroed ? now.Correctables : Math.Max(0, now.Correctables - prev.Correctables);
            var u = resetWhileZeroed ? now.Uncorrectables : Math.Max(0, now.Uncorrectables - prev.Uncorrectables);
            corr += c;
            uncorr += u;
            if (key.Ofdm)
            {
                ofdmCorr += c;
                ofdmUncorr += u;
            }
            _baselines[key] = now;
        }

        return new CmCounterDeltas(corr, uncorr, ofdmCorr, ofdmUncorr);
    }

    private bool IsRestart(Dictionary<Key, Counts> current, long? uptimeSeconds)
    {
        if (uptimeSeconds is long up && _lastUptimeSeconds is long last)
            return up < last;

        // No uptime: a restart zeroes every channel at once, while a dropout leaves the others counting.
        // A channel whose baseline is 0/0 cannot fall, so it says nothing either way.
        var known = current
            .Where(kv => _baselines.TryGetValue(kv.Key, out var b) && (b.Correctables > 0 || b.Uncorrectables > 0))
            .ToList();
        return known.Count > 0 && known.All(kv =>
        {
            var prev = _baselines[kv.Key];
            return kv.Value.Correctables < prev.Correctables || kv.Value.Uncorrectables < prev.Uncorrectables;
        });
    }
}
