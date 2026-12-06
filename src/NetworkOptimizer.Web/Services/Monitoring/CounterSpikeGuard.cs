namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// Holds back one interface's SNMP reads that jump to <see cref="SpikeRatio"/> times a counter's last value, until the
/// next read shows whether the jump was real. Some radio SNMP agents answer a read or two with every counter about
/// doubled, then return to the real line; stored, that read is the counter's lifetime traffic as one poll and a false
/// counter reset after it. A real counter never falls back between its old value and the jump (a reset falls below
/// it), so a held read the next read falls back from is repaired; anything else is released exactly as read, one
/// poll late. A read still held when polling stops is never stored. See research/lan-health/counter-steps/README.md.
/// </summary>
/// <typeparam name="T">The caller's sample, carried with its counters so a released read keeps its other fields.</typeparam>
public sealed class CounterSpikeGuard<T>
{
    /// <summary>A counter at this multiple of its last released value or more holds the read.</summary>
    public const double SpikeRatio = 1.5;

    /// <summary>The most reads held at once; a longer spike is released as read.</summary>
    public const int MaxHeld = 3;

    /// <summary>One read the caller processes now, in order.</summary>
    public readonly record struct Released(T Sample, CounterStepGuard.Reading Counters, DateTime At, bool Repaired);

    private readonly object _gate = new();
    private readonly List<(T Sample, CounterStepGuard.Reading Counters, DateTime At)> _held = new();
    private CounterStepGuard.Reading? _line;
    private DateTime _lineAt;

    /// <summary>Takes one read and returns the reads to process now: none while it is held.</summary>
    public IReadOnlyList<Released> Offer(T sample, CounterStepGuard.Reading counters, DateTime at)
    {
        lock (_gate)
        {
            if (_line is not { } line || at <= _lineAt)
                return Release(sample, counters, at);

            if (_held.Count == 0)
            {
                if (!Spiked(line, counters)) return Release(sample, counters, at);
                _held.Add((sample, counters, at));
                return Array.Empty<Released>();
            }

            if (FallsBack(line, counters))
            {
                var output = new List<Released>(_held.Count + 1);
                foreach (var h in _held)
                    output.Add(new Released(h.Sample, Repair(line, counters, h.Counters, h.At, at), h.At, true));
                _held.Clear();
                output.AddRange(Release(sample, counters, at));
                return output;
            }

            if (_held.Count < MaxHeld && Spiked(line, counters) && at > _held[^1].At && !ClimbsOn(line, counters))
            {
                _held.Add((sample, counters, at));
                return Array.Empty<Released>();
            }

            var asRead = new List<Released>(_held.Count + 1);
            foreach (var h in _held)
            {
                asRead.Add(new Released(h.Sample, h.Counters, h.At, false));
                SetLine(h.Counters, h.At);
            }
            _held.Clear();
            asRead.AddRange(Release(sample, counters, at));
            return asRead;
        }
    }

    private Released[] Release(T sample, CounterStepGuard.Reading counters, DateTime at)
    {
        // Out-of-order or first read: whatever is held goes out first, as read.
        var output = new List<Released>(_held.Count + 1);
        foreach (var h in _held) output.Add(new Released(h.Sample, h.Counters, h.At, false));
        _held.Clear();
        output.Add(new Released(sample, counters, at, false));
        SetLine(counters, at);
        return output.ToArray();
    }

    private void SetLine(CounterStepGuard.Reading counters, DateTime at)
    {
        _line = new CounterStepGuard.Reading((long[])counters.Values.Clone());
        _lineAt = at;
    }

    private static bool Spiked(CounterStepGuard.Reading line, CounterStepGuard.Reading read)
    {
        for (var i = 0; i < CounterStepGuard.Count; i++)
            if (line.Values[i] > 0 && read.Values[i] >= line.Values[i] * SpikeRatio) return true;
        return false;
    }

    /// <summary>
    /// True when a counter that spiked in the last held read grew past it: a glitch read holds its doubled value, so a
    /// jump that keeps climbing is real traffic (a young counter after a boot).
    /// </summary>
    private bool ClimbsOn(CounterStepGuard.Reading line, CounterStepGuard.Reading read)
    {
        var last = _held[^1].Counters;
        for (var i = 0; i < CounterStepGuard.Count; i++)
            if (line.Values[i] > 0 && last.Values[i] >= line.Values[i] * SpikeRatio && read.Values[i] > last.Values[i])
                return true;
        return false;
    }

    /// <summary>
    /// True when every counter that spiked in a held read is back between the line and its highest held value, and
    /// no counter fell below the line (that is a reset, which the readers handle).
    /// </summary>
    private bool FallsBack(CounterStepGuard.Reading line, CounterStepGuard.Reading read)
    {
        var anySpiked = false;
        for (var i = 0; i < CounterStepGuard.Count; i++)
        {
            var a = line.Values[i];
            var y = read.Values[i];
            if (a <= 0 || y <= 0) continue;
            if (y < a) return false;
            var high = _held.Max(h => h.Counters.Values[i]);
            if (high < a * SpikeRatio) continue;
            anySpiked = true;
            if (y >= high) return false;
        }
        return anySpiked;
    }

    /// <summary>
    /// Puts each counter of a held read that lies outside the reads either side back between them, by time. A counter
    /// already between them is kept as read.
    /// </summary>
    private CounterStepGuard.Reading Repair(
        CounterStepGuard.Reading line, CounterStepGuard.Reading next, CounterStepGuard.Reading held, DateTime heldAt, DateTime nextAt)
    {
        var values = (long[])held.Values.Clone();
        var fraction = (heldAt - _lineAt).TotalSeconds / (nextAt - _lineAt).TotalSeconds;
        for (var i = 0; i < CounterStepGuard.Count; i++)
        {
            long a = line.Values[i], y = next.Values[i], v = values[i];
            if (a <= 0 || y <= 0 || v <= 0 || (v >= a && v <= y)) continue;
            values[i] = a + (long)Math.Round((y - a) * fraction);
        }
        return new CounterStepGuard.Reading(values);
    }
}
