namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// Removes false upward steps of k x 2^32 from one interface's cumulative SNMP counters before they are stored.
/// Some SNMP agents (UniFi APs, some gateway tunnel interfaces) build 64-bit counters from 32-bit driver counts
/// and move the upper half on their own; differenced, one upward step reads as 4.3 billion packets. The guard
/// keeps a per-counter offset so the stored series continues across the step. A downward step reads as a reset
/// to every reader, which is harmless, so it only cancels an offset an earlier upward step left.
/// See research/lan-health/counter-steps/README.md.
/// </summary>
public sealed class CounterStepGuard
{
    /// <summary>The size of one false step: the 32-bit counter range.</summary>
    public const long Step = 1L << 32;

    /// <summary>The most frames a port counts per second: 100 Gbps at the minimum 84-byte frame on the wire.</summary>
    public const double MaxFramesPerSecond = 100e9 / (84 * 8);

    /// <summary>
    /// The same at 25 Gbps, for an interface with no usable speed. Those are virtual interfaces (radios, VLANs,
    /// tunnels, bridges) on gateways and APs, whose fastest ports are 25 Gbps; a physical port reports its speed.
    /// </summary>
    public const double UnknownSpeedFramesPerSecond = 25e9 / (84 * 8);

    /// <summary>How late a device may refresh its counters, so one poll can count traffic from before its window.</summary>
    public static readonly TimeSpan RefreshLag = TimeSpan.FromSeconds(30);

    /// <summary>The counters one interface carries, in <see cref="Reading"/> order.</summary>
    public enum Counter { BytesIn, BytesOut, UcastIn, UcastOut, McastIn, McastOut, BcastIn, BcastOut }

    /// <summary>Number of counters in a reading.</summary>
    public const int Count = 8;

    /// <summary>One poll's raw counters, indexed by <see cref="Counter"/>. A value of 0 or less is "not reported".</summary>
    public readonly record struct Reading(long[] Values)
    {
        /// <summary>Builds a reading from the eight counters.</summary>
        public static Reading Of(long bytesIn, long bytesOut, long ucastIn, long ucastOut, long mcastIn, long mcastOut, long bcastIn, long bcastOut) =>
            new([bytesIn, bytesOut, ucastIn, ucastOut, mcastIn, mcastOut, bcastIn, bcastOut]);

        /// <summary>The value of one counter.</summary>
        public long this[Counter c] => Values[(int)c];
    }

    /// <summary>What the guard did with one poll.</summary>
    public enum Outcome
    {
        /// <summary>No step: the corrected reading is the raw one plus the standing offsets.</summary>
        Normal,

        /// <summary>A false step was removed. The octets read flat for this poll, so no rate comes from it.</summary>
        StepRemoved,

        /// <summary>A packet counter fell without cancelling an offset: a reset, a corrupt read, or a downward step.</summary>
        Fell,
    }

    /// <summary>The corrected reading and what happened.</summary>
    public readonly record struct Result(Reading Corrected, Outcome Outcome, bool OffsetsChanged);

    /// <summary>The state worth keeping across a restart: the offsets and the raw values they were taken against.</summary>
    public sealed record Snapshot(long[] Offsets, long[] LastRaw, DateTime At);

    private readonly object _gate = new();
    private readonly long[] _offset = new long[Count];
    private readonly long[] _lastRaw = new long[Count];
    private readonly DateTime?[] _lastAt = new DateTime?[Count];
    private bool _seeded;

    /// <summary>Restores the state saved before a restart. The first poll compares against it.</summary>
    public void Seed(Snapshot snapshot)
    {
        lock (_gate)
        {
            for (var i = 0; i < Count; i++)
            {
                _offset[i] = i < snapshot.Offsets.Length ? Math.Min(snapshot.Offsets[i], Step / 2) : 0;
                _lastRaw[i] = i < snapshot.LastRaw.Length ? snapshot.LastRaw[i] : 0;
                _lastAt[i] = _lastRaw[i] > 0 ? snapshot.At : null;
            }
            _seeded = true;
        }
    }

    /// <summary>The state to persist, or null when no counter carries an offset.</summary>
    public Snapshot? Save()
    {
        lock (_gate)
        {
            if (!HasOffsets()) return null;
            var at = _lastAt.Where(t => t.HasValue).Select(t => t!.Value).DefaultIfEmpty(DateTime.UtcNow).Max();
            return new Snapshot((long[])_offset.Clone(), (long[])_lastRaw.Clone(), at);
        }
    }

    /// <summary>
    /// The interface's counters really restarted (the rate calculator confirmed an octet reset): every offset is
    /// dropped, so the stored series restarts with the device. Returns true when an offset was dropped.
    /// </summary>
    public bool CountersReset()
    {
        lock (_gate) return DropOffsets();
    }

    /// <summary>Checks one poll and returns the counters to store.</summary>
    public Result Apply(Reading raw, DateTime at, long linkSpeedBps)
    {
        lock (_gate)
        {
            var jumps = new long[Count];
            var stepped = false;
            var fell = false;
            for (var i = (int)Counter.UcastIn; i < Count; i++)
            {
                switch (Classify(i, raw, at, linkSpeedBps, out var jump))
                {
                    case Kind.Step: jumps[i] = jump; stepped = true; break;
                    case Kind.Fell: fell = true; break;
                }
            }

            var changed = false;
            var outcome = Outcome.Normal;
            if (fell)
            {
                // A fall against the state saved before a restart is a reset while the server was down: the rate
                // calculator has no baseline to confirm it, so the offsets go now.
                outcome = Outcome.Fell;
                Array.Clear(_pendingOctetSteps);
                if (_seeded) changed = DropOffsets();
            }
            else if (stepped)
            {
                outcome = Outcome.StepRemoved;
                for (var i = (int)Counter.UcastIn; i < Count; i++)
                    _offset[i] -= jumps[i];
                // Octet steps are not always whole multiples, so the octets take this poll's whole change as offset:
                // they read flat for one poll, which leaves no rate for it rather than a false one.
                for (var o = (int)Counter.BytesIn; o <= (int)Counter.BytesOut; o++)
                {
                    var octetDelta = raw.Values[o] > 0 && _lastRaw[o] > 0 ? raw.Values[o] - _lastRaw[o] : 0;
                    _offset[o] -= octetDelta;
                    // The octets may step a poll or two after the packets: they get that long to step by as much.
                    var k = (long)Math.Round((double)jumps[o == (int)Counter.BytesIn ? (int)Counter.UcastIn : (int)Counter.UcastOut] / Step);
                    _pendingOctetSteps[o] = k > 0 && octetDelta < Step / 2 ? k : 0;
                    _pendingOctetPolls[o] = PendingOctetPolls;
                }
                changed = true;
            }
            else
            {
                changed |= AbsorbLateOctetSteps(raw);
            }
            _seeded = false;

            var corrected = new long[Count];
            for (var i = 0; i < Count; i++)
            {
                var v = raw.Values[i];
                if (v <= 0) { corrected[i] = v; continue; }
                if (_offset[i] != 0 && v + _offset[i] <= 0)
                {
                    // The offset outlived the counter it was taken against (a reset): drop it.
                    _offset[i] = 0;
                    changed = true;
                }
                corrected[i] = v + _offset[i];
                _lastRaw[i] = v;
                _lastAt[i] = at;
            }
            return new Result(new Reading(corrected), outcome, changed);
        }
    }

    /// <summary>How many polls after a packet step the same direction's octets may still step to match it.</summary>
    public const int PendingOctetPolls = 2;

    /// <summary>The most bytes one counted frame can carry (a 64 KB offloaded segment), for a late octet step's remainder.</summary>
    public const long MaxFrameBytes = 65_536;

    private readonly long[] _pendingOctetSteps = new long[Count];
    private readonly int[] _pendingOctetPolls = new int[Count];

    /// <summary>
    /// Removes an octet step that follows its direction's packet step by a poll or two: a whole step of the size the
    /// packets took, with a remainder the poll's packets can carry. Never without that packet step, because a busy
    /// port can move 4 GB in a poll.
    /// </summary>
    private bool AbsorbLateOctetSteps(Reading raw)
    {
        var changed = false;
        for (var o = (int)Counter.BytesIn; o <= (int)Counter.BytesOut; o++)
        {
            if (_pendingOctetSteps[o] <= 0) continue;
            if (_pendingOctetPolls[o]-- <= 0) { _pendingOctetSteps[o] = 0; continue; }
            if (raw.Values[o] <= 0 || _lastRaw[o] <= 0) continue;

            var delta = raw.Values[o] - _lastRaw[o];
            var k = (long)Math.Round((double)delta / Step);
            if (k < 1 || k > _pendingOctetSteps[o]) continue;
            var residual = delta - k * Step;
            var packets = 0L;
            for (var i = o == (int)Counter.BytesIn ? (int)Counter.UcastIn : (int)Counter.UcastOut; i < Count; i += 2)
                if (raw.Values[i] > 0 && _lastRaw[i] > 0 && raw.Values[i] > _lastRaw[i]) packets += raw.Values[i] - _lastRaw[i];
            if (residual < 0 || residual > (packets + 1) * MaxFrameBytes) continue;

            _offset[o] -= k * Step;
            _pendingOctetSteps[o] -= k;
            changed = true;
        }
        return changed;
    }

    private enum Kind { None, Step, Fell }

    /// <summary>
    /// Classifies one packet counter's change. For a step, <paramref name="jump"/> is the change to remove: the
    /// whole steps, plus any dip left over (a counter that dips reads as a reset to every reader).
    /// </summary>
    private Kind Classify(int i, Reading raw, DateTime at, long linkSpeedBps, out long jump)
    {
        jump = 0;
        var value = raw.Values[i];
        var last = _lastRaw[i];
        if (value <= 0 || last <= 0 || _lastAt[i] is not DateTime lastAt) return Kind.None;
        var elapsed = (at - lastAt).TotalSeconds;
        if (elapsed <= 0) return Kind.None;

        var delta = value - last;
        if (delta >= 0 && delta < Step / 2) return Kind.None;

        // Both reads inside 32 bits: a real 32-bit counter, whose wrap the readers already treat as a reset.
        if (value <= uint.MaxValue && last <= uint.MaxValue) return Kind.None;

        // The most real frames this window can hold: what the link carries in the time. After a gap too long for that
        // to rule out a whole step, what the same direction's octets can carry instead. Octets refresh apart from
        // packets, so they only stand in for the time bound, never tighten it.
        var bound = MaxFrames(linkSpeedBps, elapsed);
        if (bound >= Step / 2 && OctetDelta(i, raw) is long octets && octets >= 0)
            bound = (double)octets / MinFrameBytes;
        if (bound < Step / 2)
        {
            // No real traffic reaches 2^31 frames in this window, so a whole-step change within that bound of one is
            // the agent's upper half moving, never traffic.
            var k = (long)Math.Round((double)delta / Step);
            var residual = delta - k * Step;
            var candidate = k * Step + Math.Min(residual, 0);
            var allowed = k > 0
                ? !OctetsCover(i, delta, raw)
                // Downward only back toward an offset an upward step left, never past it.
                : _offset[i] - candidate < Step / 2;
            if (k != 0 && Math.Abs(residual) <= bound && allowed)
            {
                jump = candidate;
                return Kind.Step;
            }
        }
        return delta < 0 ? Kind.Fell : Kind.None;
    }

    /// <summary>
    /// True when the same direction's octets grew enough to carry <paramref name="packets"/> real frames. A frame
    /// is at least 60 bytes, so real traffic always grows the octets by far more than <see cref="MinFrameBytes"/>
    /// per packet; a false step grows them by about one byte per counted packet, or not at all.
    /// </summary>
    private bool OctetsCover(int i, long packets, Reading raw) =>
        OctetDelta(i, raw) is long octets && octets >= packets * MinFrameBytes;

    /// <summary>This poll's change in the octets of packet counter <paramref name="i"/>'s direction, or null when unreported.</summary>
    private long? OctetDelta(int i, Reading raw)
    {
        var o = i is (int)Counter.UcastIn or (int)Counter.McastIn or (int)Counter.BcastIn
            ? (int)Counter.BytesIn
            : (int)Counter.BytesOut;
        return raw.Values[o] > 0 && _lastRaw[o] > 0 ? raw.Values[o] - _lastRaw[o] : null;
    }

    /// <summary>Bytes per frame below any real frame (60 without the FCS), with margin for how agents count.</summary>
    public const long MinFrameBytes = 32;

    /// <summary>The most frames the port could count in a window of <paramref name="elapsedSeconds"/>.</summary>
    internal static double MaxFrames(long linkSpeedBps, double elapsedSeconds)
    {
        // 0 is unreported; exactly uint.MaxValue is a 32-bit ifSpeed pinned at its ceiling, which says nothing above it.
        var fps = linkSpeedBps > 0 && linkSpeedBps != uint.MaxValue
            ? Math.Min(linkSpeedBps / (84.0 * 8), MaxFramesPerSecond)
            : UnknownSpeedFramesPerSecond;
        return fps * (elapsedSeconds + RefreshLag.TotalSeconds);
    }

    private bool HasOffsets() => _offset.Any(o => o != 0);

    private bool DropOffsets()
    {
        var had = HasOffsets();
        Array.Clear(_offset);
        Array.Clear(_pendingOctetSteps);
        return had;
    }
}
