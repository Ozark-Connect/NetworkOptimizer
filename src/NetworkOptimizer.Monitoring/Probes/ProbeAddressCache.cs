using System.Collections.Concurrent;
using System.Net;

namespace NetworkOptimizer.Monitoring.Probes;

/// <summary>
/// Lets a target that is pinged every few seconds by hostname reuse the address its last ping reported,
/// so its name is looked up once per <see cref="ReuseFor"/> instead of on every probe.
/// </summary>
/// <remarks>
/// Some names move between addresses (AWS regional endpoints do), so an address is kept only while it answers
/// every ping: after any loss, which is reported as measured, the next probe goes by name. TCP probes report no
/// address and always go by name.
/// </remarks>
internal sealed class ProbeAddressCache(TimeProvider? time = null)
{
    internal static readonly TimeSpan ReuseFor = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    // Keyed by the whole target: each WAN's source may be given its own answer.
    private readonly ConcurrentDictionary<ProbeTarget, (string Address, DateTimeOffset At)> _known = new();

    /// <summary>Runs <paramref name="ping"/> against the target's remembered address, or its name when there is none.</summary>
    public async Task<PingProbeResult> PingAsync(ProbeTarget target, Func<ProbeTarget, Task<PingProbeResult>> ping)
    {
        if (IPAddress.TryParse(target.Address, out _))
            return await ping(target);

        // Put back only once every ping is answered, so a probe that loses one or throws leaves nothing behind.
        var reuse = _known.TryRemove(target, out var known) && _time.GetUtcNow() - known.At < ReuseFor;
        var result = await ping(reuse ? target with { Address = known.Address } : target);
        if (reuse)
            result = result with { Target = target, ResolvedAddress = known.Address };
        if (result.Received > 0 && result.LossPercent == 0 && IPAddress.TryParse(result.ResolvedAddress, out _))
            _known[target] = (result.ResolvedAddress, reuse ? known.At : _time.GetUtcNow());
        return result;
    }
}
