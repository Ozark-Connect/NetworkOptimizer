using System.Collections.Concurrent;

namespace NetworkOptimizer.Web.Services.DevicePage;

/// <summary>A LAN speed test started from a device's page: running until <see cref="Finished"/>, then its outcome.</summary>
public sealed record DeviceSpeedTestRun(DateTime StartedUtc, int DurationSeconds)
{
    public bool Finished { get; init; }

    /// <summary>What went wrong, or null for a test that finished cleanly or still runs.</summary>
    public string? Error { get; init; }
}

/// <summary>
/// The speed tests started from device pages, per site and device, so a page left and opened again (or open in another
/// tab) shows the same test. It only watches: the gated speed test services run the test, check the role, and save the result.
/// </summary>
public sealed class DeviceSpeedTestTracker(ILogger<DeviceSpeedTestTracker> logger) : ISiteScopedRegistry
{
    private readonly ConcurrentDictionary<(string Slug, string Mac), DeviceSpeedTestRun> _runs = new();

    /// <summary>A device's test started or finished: site, then MAC. Raised on the test's thread.</summary>
    public event Action<string, string>? Changed;

    /// <summary>The device's running test, or its last outcome. Null with none since the app started.</summary>
    public DeviceSpeedTestRun? Get(string slug, string mac) => _runs.GetValueOrDefault((slug, mac));

    /// <summary>
    /// Starts a test unless the device already has one running. <paramref name="test"/> returns its error, or null.
    /// The returned task ends with the test and never throws; nobody has to wait for it.
    /// </summary>
    public Task StartAsync(string slug, string mac, int durationSeconds, Func<Task<string?>> test)
    {
        var key = (slug, mac);
        var run = new DeviceSpeedTestRun(DateTime.UtcNow, durationSeconds);
        var held = _runs.AddOrUpdate(key, run, (_, current) => current.Finished ? run : current);
        return ReferenceEquals(held, run) ? RunAsync(key, run, test) : Task.CompletedTask;
    }

    private async Task RunAsync((string Slug, string Mac) key, DeviceSpeedTestRun run, Func<Task<string?>> test)
    {
        Raise(key);
        string? error;
        try { error = await test(); }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Speed test from the device page failed for {Mac} on site {Site}", key.Mac, key.Slug);
            error = ex.Message;
        }
        // Not when the site was removed meanwhile: its entry is gone and stays gone.
        _runs.TryUpdate(key, run with { Finished = true, Error = error }, run);
        Raise(key);
    }

    // One page's failing handler never stops another page's, or the test.
    private void Raise((string Slug, string Mac) key)
    {
        foreach (var handler in Changed?.GetInvocationList() ?? [])
        {
            try { ((Action<string, string>)handler)(key.Slug, key.Mac); }
            catch (Exception ex) { logger.LogDebug(ex, "A device page could not take a speed test update"); }
        }
    }

    /// <inheritdoc />
    public Func<ValueTask>? EvictSite(string slug)
    {
        foreach (var key in _runs.Keys.Where(k => k.Slug == slug)) _runs.TryRemove(key, out _);
        return null;
    }
}
