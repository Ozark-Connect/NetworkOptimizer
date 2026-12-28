using NetworkOptimizer.Storage.Services;

namespace NetworkOptimizer.Web.Services.ApAgent;

/// <summary>
/// Which raw rows to read for one client's history, sized so a long range costs a small box no more
/// than a short one.
///
/// Up to <see cref="FullReadLimit"/> every row is read. Past it the plan reads one minute out of each
/// stride, which is enough to fill a value the console left out but not to replace its averages.
/// </summary>
public sealed class MeasuredHistoryPlan
{
    /// <summary>Longest range read in full. The page asks for 5-minute points up to here.</summary>
    public static readonly TimeSpan FullReadLimit = TimeSpan.FromHours(48);

    /// <summary>Oldest rows worth asking for, which also gives "All" a start.</summary>
    public static readonly TimeSpan MaxRange = TimeSpan.FromDays(90);

    /// <summary>Most slices one history read may take, whatever the range.</summary>
    public const int MaxSlices = 720;

    private const int SlicesPerRead = 72;
    private static readonly TimeSpan FullReadSpan = TimeSpan.FromHours(6);
    private static readonly TimeSpan SliceLength = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MinStride = TimeSpan.FromMinutes(15);

    // At this stride, looking for the client in the slices alone costs less than scanning the whole range.
    // Below it the scan is short, and opening every slice costs more.
    private static readonly TimeSpan FindInSlicesStride = TimeSpan.FromHours(1);

    private MeasuredHistoryPlan(DateTime from, DateTime to, TimeSpan step, bool partial)
    {
        From = from;
        To = to;
        PresenceWindow = step;
        IsPartial = partial;
    }

    /// <summary>Start of the range read.</summary>
    public DateTime From { get; }

    /// <summary>End of the range read.</summary>
    public DateTime To { get; }

    /// <summary>Window to ask presence on: one read span, or one stride.</summary>
    public TimeSpan PresenceWindow { get; }

    /// <summary>Whether the rows cover only slices of each bucket.</summary>
    public bool IsPartial { get; }

    /// <summary>
    /// The slices to look for the client in, newest first, one group per query. Null when one scan of the
    /// whole range is cheaper. The rows read are the same either way: they come from these slices only.
    /// </summary>
    public IEnumerable<IReadOnlyCollection<(DateTime From, DateTime To)>>? FindInSlices()
    {
        if (!IsPartial || PresenceWindow < FindInSlicesStride) return null;

        var step = PresenceWindow.Ticks;
        var slices = new List<(DateTime From, DateTime To)>();
        for (var t = (To - DateTime.UnixEpoch).Ticks / step * step; DateTime.UnixEpoch.AddTicks(t) + SliceLength > From; t -= step)
        {
            var slice = Clip(DateTime.UnixEpoch.AddTicks(t));
            if (slice.To > slice.From) slices.Add(slice);
        }
        return slices.Chunk(SlicesPerRead);
    }

    /// <summary>One query: the radios that held the client, and the times to read them.</summary>
    public sealed record Read(
        IReadOnlyCollection<(string ApMac, string Band)> Radios,
        IReadOnlyCollection<(DateTime From, DateTime To)> Slices);

    /// <summary>Plans the range, for points one <paramref name="bucket"/> apart.</summary>
    public static MeasuredHistoryPlan For(DateTime from, DateTime to, TimeSpan bucket)
    {
        // Whole seconds, as the queries write them: a slice under a second long becomes an empty range,
        // and Flux rejects every slice in the query with it.
        from = WholeSecond(from);
        to = WholeSecond(to);
        if (to - from > MaxRange) from = to - MaxRange;
        if (bucket < TimeSpan.FromHours(1) && to - from <= FullReadLimit)
            return new MeasuredHistoryPlan(from, to, FullReadSpan, partial: false);

        // Whole minutes, rounded up: a stride rounded down would pass the slice cap.
        var stride = TimeSpan.FromMinutes(Math.Ceiling((to - from).TotalMinutes / MaxSlices));
        return new MeasuredHistoryPlan(from, to, stride > MinStride ? stride : MinStride, partial: true);
    }

    /// <summary>The queries to run, newest first, skipping every window no radio held the client in.</summary>
    public IEnumerable<Read> Reads(IReadOnlyList<MonitoringInfluxClient.WifiClientPresence> presence)
    {
        // The first window starts at the range, not on the step, so floor it back onto its step.
        // From the Unix epoch, as Flux does: a step that does not divide a day drifts from any other origin.
        var windows = presence
            .GroupBy(p => (p.WindowStart - DateTime.UnixEpoch).Ticks / PresenceWindow.Ticks * PresenceWindow.Ticks)
            .OrderByDescending(w => w.Key)
            .Select(w => (Slice: Clip(DateTime.UnixEpoch.AddTicks(w.Key)), Radios: w.Select(p => (p.ApMac, p.Band))))
            .Where(w => w.Slice.To > w.Slice.From);

        foreach (var group in windows.Chunk(IsPartial ? SlicesPerRead : 1))
            yield return new Read(
                group.SelectMany(w => w.Radios).Distinct().ToList(),
                group.Select(w => w.Slice).ToList());
    }

    private static DateTime WholeSecond(DateTime t) => t.AddTicks(-(t.Ticks % TimeSpan.TicksPerSecond));

    private (DateTime From, DateTime To) Clip(DateTime windowStart)
    {
        var end = windowStart + (IsPartial ? SliceLength : PresenceWindow);
        return (windowStart > From ? windowStart : From, end < To ? end : To);
    }
}
