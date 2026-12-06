using NetworkOptimizer.Web.Services.Monitoring.IspHealth;

namespace NetworkOptimizer.Web.Services.Monitoring.PathLocalization;

/// <summary>Which signals put a window over its target's baseline.</summary>
[Flags]
public enum DegradationSignal
{
    None = 0,
    Loss = 1,
    Rtt = 2
}

/// <summary>
/// One closed evaluation window of a target's latency samples.
/// </summary>
/// <param name="Start">Window start (aligned to the window length).</param>
/// <param name="MedianRttMs">Median of the window's per-burst average RTTs; null when nothing answered.</param>
/// <param name="LossPct">Pooled loss across the window's bursts.</param>
/// <param name="Probes">Pings sent in the window.</param>
/// <param name="Signal">What was over baseline. Always None while the target has no baseline yet.</param>
/// <param name="Excluded">Kept out of the baseline: an outage, or an episode the target was degraded in.</param>
/// <param name="Judged">Whether a baseline existed to judge it against.</param>
/// <param name="JitterMs">Median of the window's per-burst jitter; null when too few bursts reported it.</param>
public sealed record DegradationWindow(DateTime Start, double? MedianRttMs, double LossPct, int Probes,
    DegradationSignal Signal, bool Excluded, bool Judged, double? JitterMs = null);

/// <summary>
/// A monitored target's degradation state against its OWN baseline, fed one ping burst at a time.
///
/// Samples fold into fixed evaluation windows (5 min by default). Each closed window is judged against
/// the trailing 24 h of the target's windows: median RTT and mean loss, leaving out windows that were
/// part of an outage or of an episode the target was degraded in, so an evening of degradation never
/// becomes the yardstick it is measured by. A target is degraded after
/// <see cref="IspHealthOptions.PathDegradationConsecutiveWindows"/> degraded windows in a row and clears
/// after as many clean ones.
///
/// Not thread-safe; the owner serializes access.
/// </summary>
public sealed class TargetDegradation
{
    /// <summary>A window this lossy is an outage, never a baseline, whatever the caller says.</summary>
    internal const double OutageLossPct = 50.0;

    /// <summary>Bursts a window needs before its median RTT is read.</summary>
    internal const int MinRttSamples = 3;

    private readonly IspHealthOptions _options;
    private readonly TimeSpan _windowLength;
    private readonly LinkedList<DegradationWindow> _windows = new();

    private DateTime? _openStart;
    private readonly List<double> _openRtts = new();
    private readonly List<double> _openJitters = new();
    private int _openSent;
    private int _openReceived;

    private int _degradedRun;
    private int _cleanRun;
    private DateTime? _runStart;

    public TargetDegradation(string targetId, IspHealthOptions options)
    {
        TargetId = targetId;
        _options = options;
        _windowLength = TimeSpan.FromMinutes(Math.Max(1, options.PathDegradationWindowMinutes));
    }

    public string TargetId { get; }

    /// <summary>Sustained degradation: the consecutive-window test passed and has not cleared.</summary>
    public bool Degraded { get; private set; }

    /// <summary>Start of the first window of the run that made the target degraded.</summary>
    public DateTime? DegradedSince { get; private set; }

    /// <summary>End of the window that cleared the last degradation.</summary>
    public DateTime? ClearedAt { get; private set; }

    /// <summary>Baseline median RTT as of the last closed window.</summary>
    public double? BaselineRttMs { get; private set; }

    /// <summary>Baseline mean loss as of the last closed window.</summary>
    public double? BaselineLossPct { get; private set; }

    /// <summary>End of the window that last completed a run of clean windows long enough to clear, degraded or not.</summary>
    public DateTime? LastCleanRunAt { get; private set; }

    /// <summary>Worst loss since <see cref="DegradedSince"/> among windows that read as loss. A probe lost in a
    /// window degraded only on RTT is noise, not packet loss to report.</summary>
    public double PeakLossPct { get; private set; }

    /// <summary>Worst window median RTT since <see cref="DegradedSince"/>.</summary>
    public double? PeakRttMs { get; private set; }

    /// <summary>Baseline median of the windows' jitter as of the last closed window; null until enough windows carry it.</summary>
    public double? BaselineJitterMs { get; private set; }

    /// <summary>
    /// 95th percentile of window jitter over an episode: its degraded windows from <paramref name="from"/> on,
    /// plus seeded windows, which stand in for the span after a restart. Taken from the episode's open, not
    /// <see cref="DegradedSince"/>, so a target that clears and degrades again keeps the whole span. Queueing
    /// widens it; a route change does not, and one window shared with every target does not move it. Null
    /// when no window in the span carried jitter.
    /// </summary>
    public double? JitterP95Since(DateTime from) => SeriesStats.Percentile(_windows
        .Where(w => w.Start >= from && w.JitterMs.HasValue && (!w.Judged || w.Signal != DegradationSignal.None))
        .Select(w => w.JitterMs!.Value)
        .ToList(), 0.95);

    /// <summary>
    /// Whether, from <paramref name="from"/> on, a run of degraded windows long enough to degrade the target
    /// carried real loss or jitter over the congestion detector's elevated line: a queue, not a route change.
    /// </summary>
    public bool QueuedSince(DateTime from)
    {
        var need = Math.Max(1, _options.PathDegradationConsecutiveWindows);
        int run = 0;
        var queued = false;
        foreach (var w in _windows)
        {
            if (w.Start + _windowLength <= from) continue;
            if (!w.Judged || w.Signal == DegradationSignal.None)
            {
                run = 0;
                queued = false;
                continue;
            }
            run++;
            queued |= w.Signal.HasFlag(DegradationSignal.Loss) || JitterElevated(w.JitterMs);
            if (queued && run >= need) return true;
        }
        return false;
    }

    /// <summary>The congestion detector's line: over its factor of baseline and its floor above it.</summary>
    private bool JitterElevated(double? jitter) =>
        jitter is double j && BaselineJitterMs is double b
        && j > b * _options.CongestionJitterFactor && j - b >= _options.CongestionJitterMinDeltaMs;

    public DegradationWindow? LastWindow => _windows.Last?.Value;

    /// <summary>The evaluation window length.</summary>
    public TimeSpan WindowLength => _windowLength;

    /// <summary>The closed windows overlapping [<paramref name="from"/>, <paramref name="to"/>), oldest first.</summary>
    public IReadOnlyList<DegradationWindow> WindowsIn(DateTime from, DateTime to) =>
        _windows.Where(w => w.Start + _windowLength > from && w.Start < to).ToList();

    public DateTime? LastSampleAt { get; private set; }

    /// <summary>Whether enough history exists to judge a window at all.</summary>
    public bool HasBaseline => BaselineRttMs.HasValue || BaselineLossPct.HasValue;

    /// <summary>How far the last window's RTT rose over baseline, for ranking degraded targets.</summary>
    public double RttRiseMs => LastWindow?.MedianRttMs is double m && BaselineRttMs is double b ? Math.Max(0, m - b) : 0;

    /// <summary>Whether the target was heard from recently enough to say anything about it.</summary>
    public bool IsFresh(DateTime now) =>
        LastSampleAt is DateTime t && now - t <= TimeSpan.FromMinutes(_options.PathTargetStaleMinutes);

    /// <summary>
    /// A clean control: fresh, judged against a baseline, not degraded, and its latest window clean.
    /// A target with no baseline yet is unknown, never clean.
    /// </summary>
    public bool IsClean(DateTime now) =>
        IsFresh(now) && !Degraded && LastWindow is { Judged: true, Signal: DegradationSignal.None };

    /// <summary>Whether any window starting at or after <paramref name="from"/> was over baseline. For a short
    /// recent span; over an episode use <see cref="SustainedSince"/>.</summary>
    public bool? ElevatedSince(DateTime from)
    {
        var judged = _windows.Where(w => w.Start + _windowLength > from && w.Judged).ToList();
        if (judged.Count == 0) return null;
        return judged.Any(w => w.Signal != DegradationSignal.None);
    }

    /// <summary>
    /// The dense evidence a monitored hop's series gives a trace (spec 5.3): whether, from <paramref name="from"/>
    /// on, it ran over baseline for as many windows in a row as degrade a target (fewer while the span holds
    /// fewer). Never any single window: over a long episode one stray lost probe would mark every hop elevated.
    /// Null when no window was judged.
    /// </summary>
    public bool? SustainedSince(DateTime from)
    {
        var span = _windows.Where(w => w.Start + _windowLength > from).ToList();
        var judgedCount = span.Count(w => w.Judged);
        if (judgedCount == 0) return null;
        var need = Math.Min(Math.Max(1, _options.PathDegradationConsecutiveWindows), judgedCount);
        var run = 0;
        foreach (var w in span)
        {
            run = w.Judged && w.Signal != DegradationSignal.None ? run + 1 : 0;
            if (run >= need) return true;
        }
        return false;
    }

    /// <summary>
    /// Pooled loss over the windows overlapping [<paramref name="from"/>, <paramref name="until"/>), with
    /// the probes behind it; null when none closed. Open-ended when <paramref name="until"/> is null.
    /// </summary>
    public (double LossPct, int Probes)? LossSince(DateTime from, DateTime? until = null) => LossOver(from, until);

    /// <summary>
    /// Median of the window RTTs overlapping [<paramref name="from"/>, <paramref name="until"/>): the series'
    /// RTT during an episode, comparable to <see cref="BaselineRttMs"/>. Null when no window read one.
    /// </summary>
    public double? RttSince(DateTime from, DateTime? until = null) => SeriesStats.Median(_windows
        .Where(w => w.Start + _windowLength > from && (until == null || w.Start < until) && w.MedianRttMs.HasValue)
        .Select(w => w.MedianRttMs!.Value)
        .ToList());

    /// <summary>
    /// Picks a degradation back up after a restart, for a target whose episode was still open. Seeded
    /// history never moves the degraded state, so without this the restarted target reads clean and
    /// the episode closes as if it had cleared. It clears the usual way from here: enough clean windows.
    /// </summary>
    /// <param name="since">When the degradation began (the episode's open time).</param>
    /// <param name="now">Counts as the last sample, so the target is not taken for silent before its first one.</param>
    public void ResumeDegraded(DateTime since, double? peakLossPct, double? peakRttMs, DateTime now)
    {
        Degraded = true;
        DegradedSince = since;
        PeakLossPct = peakLossPct ?? 0;
        PeakRttMs = peakRttMs;
        _degradedRun = 0;
        _cleanRun = 0;
        LastSampleAt ??= now;
    }

    private (double LossPct, int Probes)? LossOver(DateTime from, DateTime? until = null)
    {
        var windows = _windows.Where(w => w.Start + _windowLength > from && (until == null || w.Start < until) && w.Probes > 0).ToList();
        if (windows.Count == 0) return null;
        var probes = windows.Sum(w => w.Probes);
        return (windows.Sum(w => w.LossPct * w.Probes) / probes, probes);
    }

    /// <summary>
    /// Pre-loads history (5-min means from InfluxDB) so a restart does not cost a day of baseline.
    /// Seeded windows only feed the baseline; they never move the degraded state. Samples recorded
    /// before the seed arrived win: history is only laid in ahead of the first window already held.
    /// </summary>
    /// <param name="windows">Window start, mean RTT, mean loss, mean jitter. The mean stands in for a live
    /// window's median.</param>
    /// <param name="excluded">Spans to leave out of the baseline (past episodes).</param>
    public void Seed(IEnumerable<(DateTime Start, double? RttMs, double? LossPct, double? JitterMs)> windows,
        IReadOnlyList<(DateTime Start, DateTime End)> excluded)
    {
        var before = _windows.First?.Value.Start ?? _openStart ?? DateTime.MaxValue;
        foreach (var (start, rtt, loss, jitter) in windows.Where(w => w.Start < before).OrderByDescending(w => w.Start))
        {
            if (rtt is null && loss is null) continue;
            if (_windows.First is { } first && start >= first.Value.Start) continue;
            var lossPct = loss ?? 0;
            var inEpisode = excluded.Any(e => start < e.End && start + _windowLength > e.Start);
            // A seeded window stands for a full window of bursts, so its loss reads as if it had them.
            _windows.AddFirst(new DegradationWindow(start, rtt, lossPct, _options.PathLossMinProbes,
                DegradationSignal.None, inEpisode || lossPct >= OutageLossPct, Judged: false, jitter));
        }
        Trim();
        RefreshBaseline(DateTime.MaxValue);
    }

    /// <summary>
    /// Folds one ping burst in. Returns the window this sample closed, if it opened a new one.
    /// A sample older than the open window is dropped: replayed backlog says nothing about now.
    /// </summary>
    /// <param name="excludeClosing">Asked once when a window closes: keep it out of the baseline?</param>
    /// <param name="jitterMs">The burst's jitter, when the probe reported one.</param>
    public DegradationWindow? Record(DateTime time, double? rttAvgMs, int sent, int received, Func<bool> excludeClosing,
        double? jitterMs = null)
    {
        var start = CongestionDetector.FloorTime(time, _windowLength);
        if (_openStart is DateTime open && start < open) return null;

        DegradationWindow? closed = null;
        if (_openStart is DateTime current && start > current)
            closed = Close(current, excludeClosing());

        if (_openStart != start)
        {
            _openStart = start;
            _openRtts.Clear();
            _openJitters.Clear();
            _openSent = 0;
            _openReceived = 0;
        }
        if (rttAvgMs is double r) _openRtts.Add(r);
        if (jitterMs is double j) _openJitters.Add(j);
        _openSent += Math.Max(0, sent);
        _openReceived += Math.Clamp(received, 0, Math.Max(0, sent));
        LastSampleAt = time;
        return closed;
    }

    private DegradationWindow Close(DateTime start, bool exclude)
    {
        // Judged against the baseline as it stood BEFORE this window, so it never grades itself.
        RefreshBaseline(start);
        var median = _openRtts.Count >= MinRttSamples ? SeriesStats.Median(_openRtts) : null;
        var jitter = _openJitters.Count >= MinRttSamples ? SeriesStats.Median(_openJitters) : null;
        var loss = _openSent == 0 ? 0 : 100.0 * (_openSent - _openReceived) / _openSent;
        var judged = HasBaseline;

        var signal = DegradationSignal.None;
        if (judged)
        {
            var baseLoss = BaselineLossPct ?? 0;
            var (pooledLoss, pooledProbes) = PooledLoss(loss);
            if (pooledProbes >= _options.PathLossMinProbes
                && pooledLoss >= Math.Max(_options.PathLossMinPct, baseLoss + _options.PathLossDeltaPct))
                signal |= DegradationSignal.Loss;
            if (median is double m && BaselineRttMs is double b
                && m >= b + Math.Max(_options.PathRttMinDeltaMs, b * _options.PathRttDeltaFraction))
                signal |= DegradationSignal.Rtt;
        }

        var window = new DegradationWindow(start, median, loss, _openSent, signal,
            exclude || loss >= OutageLossPct, judged, jitter);
        _windows.AddLast(window);
        Trim();
        Advance(window);
        return window;
    }

    /// <summary>
    /// The closing window's loss, pooled with the windows just before it while it has too few probes
    /// to read alone: a target polled every minute sends 25 probes in five minutes, not 20 in one.
    /// Never reaches back further than the windows that make a degraded run.
    /// </summary>
    private (double LossPct, int Probes) PooledLoss(double openLoss)
    {
        var probes = _openSent;
        var lost = openLoss * _openSent / 100.0;
        var reach = Math.Max(1, _options.PathDegradationConsecutiveWindows) - 1;
        for (var node = _windows.Last; node != null && reach > 0 && probes < _options.PathLossMinProbes; node = node.Previous, reach--)
        {
            if (node.Value.Excluded) break;
            probes += node.Value.Probes;
            lost += node.Value.LossPct * node.Value.Probes / 100.0;
        }
        return (probes == 0 ? 0 : 100.0 * lost / probes, probes);
    }

    private void Advance(DegradationWindow w)
    {
        if (!w.Judged)
        {
            _degradedRun = _cleanRun = 0;
            _runStart = null;
            return;
        }

        var need = Math.Max(1, _options.PathDegradationConsecutiveWindows);
        if (w.Signal != DegradationSignal.None)
        {
            if (_degradedRun == 0) _runStart = w.Start;
            _degradedRun++;
            _cleanRun = 0;
            if (!Degraded && _degradedRun >= need)
            {
                Degraded = true;
                DegradedSince = _runStart;
                PeakLossPct = 0;
                PeakRttMs = null;
                foreach (var run in _windows.Where(x => x.Start >= _runStart))
                    TrackPeak(run);
            }
            else if (Degraded)
            {
                TrackPeak(w);
            }
        }
        else
        {
            _cleanRun++;
            _degradedRun = 0;
            if (_cleanRun >= need) LastCleanRunAt = w.Start + _windowLength;
            if (Degraded && _cleanRun >= need)
            {
                Degraded = false;
                ClearedAt = w.Start + _windowLength;
            }
        }
    }

    private void TrackPeak(DegradationWindow w)
    {
        if (w.Signal.HasFlag(DegradationSignal.Loss) && w.LossPct > PeakLossPct) PeakLossPct = w.LossPct;
        if (w.MedianRttMs is double m && (PeakRttMs is null || m > PeakRttMs)) PeakRttMs = m;
    }

    /// <param name="before">Windows starting before this count; <see cref="DateTime.MaxValue"/> for all of them.</param>
    private void RefreshBaseline(DateTime before)
    {
        var anchor = before == DateTime.MaxValue ? _windows.Last?.Value.Start.AddTicks(1) : before;
        var usable = anchor is DateTime a
            ? _windows.Where(w => !w.Excluded && w.Start < a && w.Start >= a - TimeSpan.FromHours(_options.PathBaselineHours)).ToList()
            : new List<DegradationWindow>();
        if (usable.Count < _options.PathBaselineMinWindows)
        {
            BaselineRttMs = null;
            BaselineLossPct = null;
            BaselineJitterMs = null;
            return;
        }
        BaselineRttMs = SeriesStats.Median(usable.Where(w => w.MedianRttMs.HasValue).Select(w => w.MedianRttMs!.Value).ToList());
        BaselineLossPct = usable.Average(w => w.LossPct);
        var jitters = usable.Where(w => w.JitterMs.HasValue).Select(w => w.JitterMs!.Value).ToList();
        BaselineJitterMs = jitters.Count >= _options.PathBaselineMinWindows ? SeriesStats.Median(jitters) : null;
    }

    private void Trim()
    {
        if (_windows.Last is not { } last) return;
        var keepFrom = last.Value.Start - TimeSpan.FromHours(_options.PathBaselineHours) - _windowLength;
        while (_windows.First is { } first && first.Value.Start < keepFrom)
            _windows.RemoveFirst();
    }
}
