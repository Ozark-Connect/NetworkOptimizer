namespace NetworkOptimizer.Web.Services;

/// <summary>What one Re-pair Uplink run reported, as the Access Points card shows it.</summary>
/// <param name="Message">The result line.</param>
/// <param name="Note">A smaller line under it, or null.</param>
/// <param name="Clean">False for a warning: the run failed, a link stayed down, or the AP dropped offline.</param>
public sealed record MeshRepairOutcome(string Message, string? Note, bool Clean);

/// <summary>
/// The Re-pair Uplink runs of one browser session. A run takes one to three minutes, so it is held
/// here, not on the page: it keeps going when the user navigates away, and the page finds the
/// spinner or the result when they come back. Scoped, so it ends with the session.
/// </summary>
public sealed class MeshRepairSession
{
    private readonly IMeshOptimizationService _mesh;
    private readonly SiteContextService _site;
    private readonly ILogger<MeshRepairSession> _logger;
    private readonly object _gate = new();
    private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MeshRepairOutcome> _results = new(StringComparer.OrdinalIgnoreCase);

    public MeshRepairSession(IMeshOptimizationService mesh, SiteContextService site, ILogger<MeshRepairSession> logger)
    {
        _mesh = mesh;
        _site = site;
        _logger = logger;
    }

    /// <summary>Raised when a run starts, finishes, or is dismissed. The argument is true when a run finished.</summary>
    public event Action<bool>? Changed;

    /// <summary>One MAC can exist on two sites, so a run belongs to the site it was started on.</summary>
    private string Key(string mac) => $"{_site.Slug}|{mac}";

    /// <summary>Whether a run is in flight for this AP on the current site.</summary>
    public bool IsRunning(string mac)
    {
        lock (_gate) return _running.Contains(Key(mac));
    }

    /// <summary>The last finished run's result for this AP on the current site, until dismissed or re-run.</summary>
    public MeshRepairOutcome? ResultFor(string mac)
    {
        lock (_gate) return _results.GetValueOrDefault(Key(mac));
    }

    /// <summary>Drops the shown result.</summary>
    public void Dismiss(string mac)
    {
        lock (_gate) _results.Remove(Key(mac));
        Changed?.Invoke(false);
    }

    /// <summary>Starts a run unless one is in flight for this AP. Returns at once; <see cref="Changed"/> reports the end.</summary>
    public void Start(string? host, string? iface, string? apName, string mac)
    {
        var key = Key(mac);
        lock (_gate)
        {
            if (!_running.Add(key)) return;
            _results.Remove(key);
        }
        Changed?.Invoke(false);
        _ = RunAsync(key, host, iface, apName, mac);
    }

    private async Task RunAsync(string key, string? host, string? iface, string? apName, string mac)
    {
        MeshRepairOutcome outcome;
        try
        {
            var result = await _mesh.OptimizeAsync(host, iface, apName, mac);
            // The data lags only when the link actually changed: nothing to wait for otherwise.
            var note = result.Action is "moved" or "restored" ? "It may take a minute for the AP data to update." : null;
            outcome = new MeshRepairOutcome(result.Message, note, result.Ok && !result.LinkStillDown && !result.WentOffline);
        }
        catch (Exception ex)
        {
            // The service logs its own detail; this covers a refusal or a fault before it got that far.
            _logger.LogWarning(ex, "Re-pair Uplink failed for {Ap}", apName ?? mac);
            outcome = new MeshRepairOutcome("Couldn't optimize the mesh uplink. Check the AP's SSH connection.", null, false);
        }

        lock (_gate)
        {
            _running.Remove(key);
            _results[key] = outcome;
        }
        Changed?.Invoke(true);
    }
}
