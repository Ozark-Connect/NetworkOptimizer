namespace NetworkOptimizer.Monitoring.WanFlood;

/// <summary>
/// The combined rate of several kernel counters. Each one is compared only with its own last good read, so a
/// counter that goes missing for a read, or resets, never adds its lifetime total to the rate.
/// </summary>
public sealed class CounterRates
{
    // A provision can give a rule a new key; the old one is forgotten after this long unread.
    private static readonly TimeSpan ForgetAfter = TimeSpan.FromHours(1);

    private readonly Dictionary<string, (long Value, DateTime At)> _last = new();

    /// <summary>
    /// The counters' increase per second, summed. A counter read for the first time, or one that went down (a
    /// reset), adds nothing and starts from its new value. One that was missing is averaged over the time since
    /// its last good read. Reads that share a key are one counter.
    /// </summary>
    /// <param name="reads">The counters read this time. Leave out one that could not be read; never pass it as zero.</param>
    public double Update(DateTime now, IEnumerable<(string Key, long Value)> reads)
    {
        double rate = 0;
        foreach (var counter in reads.GroupBy(r => r.Key))
        {
            var value = counter.Sum(r => r.Value);
            if (_last.TryGetValue(counter.Key, out var last) && value >= last.Value)
                rate += (value - last.Value) / Math.Max(1, (now - last.At).TotalSeconds);
            _last[counter.Key] = (value, now);
        }
        foreach (var key in _last.Where(e => now - e.Value.At > ForgetAfter).Select(e => e.Key).ToList())
            _last.Remove(key);
        return rate;
    }
}
