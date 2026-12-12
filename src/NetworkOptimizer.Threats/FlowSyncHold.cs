namespace NetworkOptimizer.Threats;

/// <summary>
/// Whether a site's flow-collection sync point holds when a traffic-flows read fails, so the next poll
/// reads the failed window again. A hold lasts at most <see cref="MaxHold"/> without a completed chunk;
/// past it the sync point advances and the window is dropped, and failures keep advancing it until a poll
/// completes, so a console that never answers traffic-flows costs no more reads than a healthy one.
/// While a site catches up it reads chunks the size of a normal poll, a few per poll: a held range read
/// as one query is many pages that must all succeed, on the console least able to serve them.
/// </summary>
internal sealed class FlowSyncHold
{
    /// <summary>Long enough to ride out a console restart or a firmware update.</summary>
    public static readonly TimeSpan MaxHold = TimeSpan.FromHours(1);

    /// <summary>How far before the sync point each read starts, for records the console lists late.</summary>
    public static readonly TimeSpan Overlap = TimeSpan.FromMinutes(2);

    /// <summary>The most chunks one poll reads while catching up.</summary>
    public const int CatchUpChunksPerPoll = 3;

    // The chunk of a read with no failure behind it: a first-run or after-downtime sweep.
    private static readonly TimeSpan SweepChunk = TimeSpan.FromHours(1);

    private DateTimeOffset? _since;
    private bool _gaveUp;
    private bool _catchingUp;

    /// <summary>When the current hold began, or null when the site is not holding.</summary>
    public DateTimeOffset? Since => _since;

    /// <summary>True from a failed read until a poll reads up to the present or the hold gives up.</summary>
    public bool CatchingUp => _catchingUp;

    /// <summary>A poll read up to the present: the next failure may hold again.</summary>
    public void Completed()
    {
        _since = null;
        _gaveUp = false;
        _catchingUp = false;
    }

    /// <summary>
    /// A chunk failed at <paramref name="now"/>. Returns <see cref="FlowSyncDecision.Hold"/> to keep the
    /// sync point at the failed chunk's start, <see cref="FlowSyncDecision.GiveUp"/> the first time a hold
    /// outlives <see cref="MaxHold"/>, and <see cref="FlowSyncDecision.Advance"/> on every failure after that.
    /// </summary>
    public FlowSyncDecision Failed(DateTimeOffset now)
    {
        if (_gaveUp) return FlowSyncDecision.Advance;
        _catchingUp = true;
        _since ??= now;
        if (now - _since.Value < MaxHold) return FlowSyncDecision.Hold;
        _since = null;
        _gaveUp = true;
        _catchingUp = false;
        return FlowSyncDecision.GiveUp;
    }

    /// <summary>
    /// Reads [<paramref name="start"/>, <paramref name="now"/>) and settles the sync point. A site catching
    /// up reads chunks of <paramref name="interval"/> plus <see cref="Overlap"/>, at most
    /// <see cref="CatchUpChunksPerPoll"/>; any other read uses 1-hour chunks with no cap. The sync point is
    /// saved after each completed chunk, which also restarts the hold's clock, and at
    /// <paramref name="now"/> when a failure does not hold.
    /// </summary>
    public async Task<FlowReadOutcome> ReadAsync(DateTimeOffset start, DateTimeOffset now, TimeSpan interval,
        Func<DateTimeOffset, DateTimeOffset, Task<bool>> readChunk, Func<DateTimeOffset, Task> saveSyncPoint)
    {
        var (chunk, maxChunks) = _catchingUp ? (interval + Overlap, CatchUpChunksPerPoll) : (SweepChunk, int.MaxValue);
        var result = await ReadChunksAsync(start, now, chunk, maxChunks, readChunk, async syncPoint =>
        {
            await saveSyncPoint(syncPoint);
            _since = null;
        });

        if (result.FailedAt == null)
        {
            if (result.CaughtUp) Completed();
            return new FlowReadOutcome(null, null, null, result.CaughtUp);
        }

        var heldSince = _since;
        var decision = Failed(now);
        if (decision != FlowSyncDecision.Hold)
            await saveSyncPoint(now);
        return new FlowReadOutcome(result.FailedAt, decision, heldSince, false);
    }

    /// <summary>
    /// Reads [<paramref name="start"/>, <paramref name="now"/>) in chunks of <paramref name="chunk"/>, at
    /// most <paramref name="maxChunks"/>, saving the sync point after each completed chunk. Stops at the
    /// first chunk <paramref name="readChunk"/> reports failed and returns that chunk's start.
    /// </summary>
    public static async Task<FlowChunksResult> ReadChunksAsync(DateTimeOffset start, DateTimeOffset now,
        TimeSpan chunk, int maxChunks,
        Func<DateTimeOffset, DateTimeOffset, Task<bool>> readChunk, Func<DateTimeOffset, Task> saveSyncPoint)
    {
        var cursor = start;
        for (var read = 0; cursor < now; read++)
        {
            if (read >= maxChunks)
                return new FlowChunksResult(null, false);
            var chunkEnd = cursor + chunk;
            // A remainder under half a chunk joins this one: a poll a little late must not become two reads.
            if (now - chunkEnd < chunk / 2) chunkEnd = now;
            if (!await readChunk(cursor, chunkEnd))
                return new FlowChunksResult(cursor, false);
            await saveSyncPoint(chunkEnd);
            cursor = chunkEnd;
        }
        return new FlowChunksResult(null, true);
    }
}

/// <summary>
/// How a chunked read ended: <paramref name="FailedAt"/> is the failed chunk's start, or null when no
/// chunk failed; <paramref name="CaughtUp"/> is true when the read reached the present.
/// </summary>
internal readonly record struct FlowChunksResult(DateTimeOffset? FailedAt, bool CaughtUp);

/// <summary>
/// A poll's flow read after the sync point is settled. <paramref name="Decision"/> is set only when a
/// chunk failed; <paramref name="HeldSince"/> is when the hold that just ended began.
/// </summary>
internal readonly record struct FlowReadOutcome(DateTimeOffset? FailedAt, FlowSyncDecision? Decision,
    DateTimeOffset? HeldSince, bool CaughtUp);

/// <summary>What a failed flow read does to the site's sync point.</summary>
internal enum FlowSyncDecision
{
    /// <summary>Keep the sync point at the failed chunk's start; the next poll reads it again.</summary>
    Hold,
    /// <summary>The hold outlived its bound: advance the sync point and report the dropped window once.</summary>
    GiveUp,
    /// <summary>Advance the sync point, as after a give-up, until a poll completes.</summary>
    Advance,
}
