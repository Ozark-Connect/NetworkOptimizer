namespace NetworkOptimizer.Monitoring;

/// <summary>
/// Holds back an SNMP error or discard counter that reads lower than its last stored value while the
/// octet counters did not reset. A UniFi gateway applying a provisioned config drops its AgentX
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

    /// <summary>The four counters to store for this sample; null for one held back.</summary>
    public (long? ErrorsIn, long? ErrorsOut, long? DiscardsIn, long? DiscardsOut) Check(
        long errorsIn, long errorsOut, long discardsIn, long discardsOut, DateTime now) =>
        (Check(ref _errorsIn, errorsIn, now), Check(ref _errorsOut, errorsOut, now),
         Check(ref _discardsIn, discardsIn, now), Check(ref _discardsOut, discardsOut, now));

    /// <summary>The octet counters reset (a reboot): every counter's next reading is its new baseline.</summary>
    public void Reset() => _errorsIn = _errorsOut = _discardsIn = _discardsOut = null;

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
