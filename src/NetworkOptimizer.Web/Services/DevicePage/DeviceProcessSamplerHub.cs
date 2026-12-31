using System.Collections.Concurrent;

namespace NetworkOptimizer.Web.Services.DevicePage;

/// <summary>Where a device's process sampler is.</summary>
public enum DeviceProcessState
{
    /// <summary>The SSH session is opening, or the first tick has not arrived.</summary>
    Connecting,
    /// <summary>Ticks are arriving.</summary>
    Running,
    /// <summary>The session ended with an error; the viewer can retry.</summary>
    Ended,
    /// <summary>The site already runs its cap of samplers.</summary>
    Busy,
}

/// <summary>A viewer's hold on a device's sampler. Dispose to let go; the last one stops the session.</summary>
public sealed class DeviceProcessSubscription : IDisposable
{
    private Action? _release;

    /// <summary>The gateway's shaped WANs, to name the snapshot's shapers by. Empty for any other device.</summary>
    public IReadOnlyList<DeviceShapedWan> Wans { get; internal init; } = [];

    internal DeviceProcessSubscription(Action release) => _release = release;

    /// <summary>A subscription refused before it started: the site is at its cap.</summary>
    internal static DeviceProcessSubscription Refused() => new(() => { });

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

/// <summary>A viewer of a device's processes: its callbacks may fire on any thread.</summary>
public sealed record DeviceProcessViewer(
    Action<DeviceProcessSnapshot> OnSample,
    Action<DeviceProcessState, string?> OnState);

/// <summary>
/// Runs one SSH sampler per device per site, shared by everyone viewing it: two tabs on one device open one session,
/// and the last viewer leaving stops it. A site runs at most <see cref="SiteCap"/> at once, so pages left open on many
/// devices cannot load the console's SSH. Singleton; the per-site instances of the SSH services do the connecting.
/// </summary>
public sealed class DeviceProcessSamplerHub : ISiteScopedRegistry
{
    /// <summary>Samplers a site may run at once.</summary>
    public const int SiteCap = 4;

    /// <summary>Seconds between ticks.</summary>
    public const int IntervalSeconds = 2;

    private readonly ILogger<DeviceProcessSamplerHub> _logger;
    private readonly ConcurrentDictionary<(string Slug, string Mac), Sampler> _samplers = new();
    private readonly object _gate = new();

    public DeviceProcessSamplerHub(ILogger<DeviceProcessSamplerHub> logger) => _logger = logger;

    /// <summary>
    /// Joins the device's sampler, starting it with <paramref name="run"/> when none is running. <paramref name="run"/>
    /// streams the sampler script's output to its callback until the token cancels or the session ends.
    /// <paramref name="wans"/> are the WANs whose shapers the script also reads.
    /// </summary>
    public DeviceProcessSubscription Subscribe(
        string slug,
        string mac,
        DeviceProcessViewer viewer,
        Func<string, Action<string>, CancellationToken, Task<(bool Success, string? Error)>> run,
        IReadOnlyList<DeviceShapedWan>? wans = null)
    {
        Sampler sampler;
        lock (_gate)
        {
            if (!_samplers.TryGetValue((slug, mac), out sampler!))
            {
                if (_samplers.Keys.Count(k => k.Slug == slug) >= SiteCap)
                {
                    viewer.OnState(DeviceProcessState.Busy, null);
                    return DeviceProcessSubscription.Refused();
                }
                sampler = new Sampler(this, slug, mac, run, (wans ?? []).SelectMany(w => new[] { w.Interface, w.IfbInterface }).Distinct().ToList());
                _samplers[(slug, mac)] = sampler;
            }
            sampler.Add(viewer);
        }
        sampler.EnsureStarted();
        return new DeviceProcessSubscription(() => Leave(sampler, viewer)) { Wans = wans ?? [] };
    }

    private void Leave(Sampler sampler, DeviceProcessViewer viewer)
    {
        bool stop;
        lock (_gate)
        {
            stop = sampler.Remove(viewer) == 0;
            if (stop) _samplers.TryRemove(new KeyValuePair<(string, string), Sampler>((sampler.Slug, sampler.Mac), sampler));
        }
        if (stop) sampler.Stop();
    }

    /// <inheritdoc />
    public Func<ValueTask>? EvictSite(string slug)
    {
        List<Sampler> gone;
        lock (_gate)
        {
            gone = _samplers.Where(kv => kv.Key.Slug == slug).Select(kv => kv.Value).ToList();
            foreach (var s in gone) _samplers.TryRemove(new KeyValuePair<(string, string), Sampler>((s.Slug, s.Mac), s));
        }
        if (gone.Count == 0) return null;
        return () => { foreach (var s in gone) s.Stop(); return ValueTask.CompletedTask; };
    }

    /// <summary>Samplers running for a site, for tests and logs.</summary>
    public int RunningFor(string slug) => _samplers.Keys.Count(k => k.Slug == slug);

    private sealed class Sampler
    {
        private readonly DeviceProcessSamplerHub _hub;
        private readonly Func<string, Action<string>, CancellationToken, Task<(bool Success, string? Error)>> _run;
        private readonly IReadOnlyList<string> _shaperInterfaces;
        private readonly List<DeviceProcessViewer> _viewers = [];
        private readonly CancellationTokenSource _cts = new();
        private DeviceProcessSnapshot? _last;
        private (DeviceProcessState State, string? Error) _state = (DeviceProcessState.Connecting, null);
        private int _started;

        public string Slug { get; }
        public string Mac { get; }

        public Sampler(DeviceProcessSamplerHub hub, string slug, string mac,
            Func<string, Action<string>, CancellationToken, Task<(bool Success, string? Error)>> run,
            IReadOnlyList<string> shaperInterfaces)
        {
            _hub = hub;
            _shaperInterfaces = shaperInterfaces;
            Slug = slug;
            Mac = mac;
            _run = run;
        }

        public void Add(DeviceProcessViewer viewer)
        {
            DeviceProcessSnapshot? last;
            (DeviceProcessState, string?) state;
            lock (_viewers)
            {
                _viewers.Add(viewer);
                last = _last;
                state = _state;
            }
            // A viewer joining a running session sees its state and latest tick at once, not after the next one.
            viewer.OnState(state.Item1, state.Item2);
            if (last != null) viewer.OnSample(last);
        }

        public int Remove(DeviceProcessViewer viewer)
        {
            lock (_viewers)
            {
                _viewers.Remove(viewer);
                return _viewers.Count;
            }
        }

        public void EnsureStarted()
        {
            if (Interlocked.Exchange(ref _started, 1) == 0) _ = Task.Run(LoopAsync);
        }

        public void Stop()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        private async Task LoopAsync()
        {
            var ct = _cts.Token;
            // The script ends itself after its tick cap: reopen while someone still watches. An error ends the loop;
            // the viewer's Retry starts a new sampler.
            while (!ct.IsCancellationRequested)
            {
                var parser = new DeviceProcessSampleParser();
                SetState(DeviceProcessState.Connecting, null);
                (bool Success, string? Error) result;
                try
                {
                    result = await _run(DeviceProcessSampleParser.Script(IntervalSeconds, shaperInterfaces: _shaperInterfaces), chunk =>
                    {
                        foreach (var snap in parser.Feed(chunk, DateTime.UtcNow)) Publish(snap);
                    }, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _hub._logger.LogWarning(ex, "Process sampler for {Mac} on {Site} failed", Mac, Slug);
                    result = (false, ex.Message);
                }
                if (ct.IsCancellationRequested) return;
                if (!result.Success || _last == null)
                {
                    SetState(DeviceProcessState.Ended, string.IsNullOrWhiteSpace(result.Error) ? "the device closed the session" : result.Error);
                    _hub.Drop(this);
                    return;
                }
                _last = null;
            }
        }

        private void Publish(DeviceProcessSnapshot snap)
        {
            DeviceProcessViewer[] viewers;
            var first = false;
            lock (_viewers)
            {
                first = _state.State != DeviceProcessState.Running;
                _last = snap;
                _state = (DeviceProcessState.Running, null);
                viewers = [.. _viewers];
            }
            foreach (var v in viewers)
            {
                try
                {
                    if (first) v.OnState(DeviceProcessState.Running, null);
                    v.OnSample(snap);
                }
                catch (Exception ex) { _hub._logger.LogDebug(ex, "Process viewer callback failed"); }
            }
        }

        private void SetState(DeviceProcessState state, string? error)
        {
            DeviceProcessViewer[] viewers;
            lock (_viewers)
            {
                if (_state == (state, error)) return;
                _state = (state, error);
                viewers = [.. _viewers];
            }
            foreach (var v in viewers)
            {
                try { v.OnState(state, error); }
                catch (Exception ex) { _hub._logger.LogDebug(ex, "Process viewer callback failed"); }
            }
        }
    }

    /// <summary>An ended sampler leaves the table, so a Retry starts a fresh one and the cap counts only live ones.</summary>
    private void Drop(Sampler sampler)
    {
        lock (_gate)
        {
            _samplers.TryRemove(new KeyValuePair<(string, string), Sampler>((sampler.Slug, sampler.Mac), sampler));
        }
    }
}
