namespace NetworkOptimizer.Threats;

/// <summary>
/// Whether a site's flow-collection sync point holds when a traffic-flows read fails, so the next poll
/// reads the failed window again. A hold lasts at most <see cref="MaxHold"/>; past it the sync point
/// advances and the window is dropped, and failures keep advancing it until a poll completes, so a
/// console that never answers traffic-flows costs no more reads than a healthy one.
/// </summary>
internal sealed class FlowSyncHold
{
    /// <summary>Long enough to ride out a console restart or a firmware update.</summary>
    public static readonly TimeSpan MaxHold = TimeSpan.FromHours(1);

    private DateTimeOffset? _since;
    private bool _gaveUp;

    /// <summary>When the current hold began, or null when the site is not holding.</summary>
    public DateTimeOffset? Since => _since;

    /// <summary>Every chunk of a poll completed: the next failure may hold again.</summary>
    public void Completed()
    {
        _since = null;
        _gaveUp = false;
    }

    /// <summary>
    /// A chunk failed at <paramref name="now"/>. Returns <see cref="FlowSyncDecision.Hold"/> to keep the
    /// sync point at the failed chunk's start, <see cref="FlowSyncDecision.GiveUp"/> the first time a hold
    /// outlives <see cref="MaxHold"/>, and <see cref="FlowSyncDecision.Advance"/> on every failure after that.
    /// </summary>
    public FlowSyncDecision Failed(DateTimeOffset now)
    {
        if (_gaveUp) return FlowSyncDecision.Advance;
        _since ??= now;
        if (now - _since.Value < MaxHold) return FlowSyncDecision.Hold;
        _since = null;
        _gaveUp = true;
        return FlowSyncDecision.GiveUp;
    }

    /// <summary>
    /// Reads [<paramref name="start"/>, <paramref name="now"/>) in 1-hour chunks, saving the sync point after
    /// each completed chunk. Stops at the first chunk <paramref name="readChunk"/> reports failed and returns
    /// that chunk's start; null when every chunk completed.
    /// </summary>
    public static async Task<DateTimeOffset?> ReadChunksAsync(DateTimeOffset start, DateTimeOffset now,
        Func<DateTimeOffset, DateTimeOffset, Task<bool>> readChunk, Func<DateTimeOffset, Task> saveSyncPoint)
    {
        var cursor = start;
        while (cursor < now)
        {
            var chunkEnd = cursor.AddHours(1);
            if (chunkEnd > now) chunkEnd = now;
            if (!await readChunk(cursor, chunkEnd))
                return cursor;
            await saveSyncPoint(chunkEnd);
            cursor = chunkEnd;
        }
        return null;
    }
}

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
