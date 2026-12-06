namespace NetworkOptimizer.Monitoring;

/// <summary>
/// Holds back an SNMP error or discard counter that reads lower than its last stored value while the
/// octet counters did not restart. A UniFi gateway applying a provisioned config drops its AgentX
/// sub-agent; for about 10 s after it reconnects these counters read 0 while octets and packets are
/// already right. Stored, that dip differences into the whole counter's worth of errors. A counter still low after <see cref="ClearedAfter"/> was
/// cleared, and its new value is accepted.
/// </summary>
public sealed class ErrorCounterGuard
{
    /// <summary>How long a lower reading must last to be a cleared counter rather than a restart's dip.</summary>
    public static readonly TimeSpan ClearedAfter = TimeSpan.FromMinutes(2);

    private readonly record struct Counter(long Stored, DateTime? LowSince);

    private Counter? _errorsIn, _errorsOut, _discardsIn, _discardsOut;
    private (long In, long Out)? _octetsBeforeReset;

    /// <summary>
    /// The rate calculator confirmed an octet counter reset; these are the octets it last trusted. The next
    /// checked reading decides. Octets below them restarted (a reboot), so every counter takes that reading as its
    /// new baseline. Never reset on the confirmation alone: the config-apply gap reads low octets too, then the old ones return.
    /// </summary>
    public void OctetsReset(long priorInOctets, long priorOutOctets) => _octetsBeforeReset = (priorInOctets, priorOutOctets);

    /// <summary>The four counters to store for this sample; null for one held back.</summary>
    public (long? ErrorsIn, long? ErrorsOut, long? DiscardsIn, long? DiscardsOut) Check(
        long inOctets, long outOctets, long errorsIn, long errorsOut, long discardsIn, long discardsOut, DateTime now)
    {
        if (_octetsBeforeReset is var (priorIn, priorOut))
        {
            _octetsBeforeReset = null;
            if (inOctets < priorIn || outOctets < priorOut)
                _errorsIn = _errorsOut = _discardsIn = _discardsOut = null;
        }
        return (Check(ref _errorsIn, errorsIn, now), Check(ref _errorsOut, errorsOut, now),
                Check(ref _discardsIn, discardsIn, now), Check(ref _discardsOut, discardsOut, now));
    }

    private static long? Check(ref Counter? counter, long value, DateTime now)
    {
        if (counter is not { } prev || value >= prev.Stored
            || (prev.LowSince is DateTime since && now - since >= ClearedAfter))
        {
            counter = new Counter(value, null);
            return value;
        }
        counter = prev with { LowSince = prev.LowSince ?? now };
        return null;
    }
}
