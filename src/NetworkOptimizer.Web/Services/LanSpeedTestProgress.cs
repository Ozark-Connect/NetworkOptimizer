namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Where a UniFi Device LAN speed test should be, from its start time and duration: iperf3 reports nothing until each
/// direction ends, so progress is the clock. Starting, then from the device, then to it.
/// </summary>
/// <param name="Percent">0 to 100.</param>
/// <param name="Short">The phase in a button's width.</param>
/// <param name="Phase">The phase in words.</param>
public readonly record struct LanSpeedTestProgress(int Percent, string Short, string Phase)
{
    private const double StartingSeconds = 3;

    /// <summary>The progress this long into a test of <paramref name="durationSeconds"/> each way.</summary>
    public static LanSpeedTestProgress At(TimeSpan elapsed, int durationSeconds)
    {
        var s = Math.Max(0, elapsed.TotalSeconds);
        double d = Math.Max(1, durationSeconds);
        if (s < StartingSeconds) return new((int)(s / StartingSeconds * 13), "Starting", "Starting");
        if (s < StartingSeconds + d) return new(13 + (int)((s - StartingSeconds) / d * 43), "↓ Testing", "From device");
        if (s < StartingSeconds + d * 2) return new(56 + (int)((s - StartingSeconds - d) / d * 44), "↑ Testing", "To device");
        return new(100, "Done", "Finishing");
    }
}
