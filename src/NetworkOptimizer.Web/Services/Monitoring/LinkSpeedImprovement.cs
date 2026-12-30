namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// Whether a link that no longer reads as degraded got better itself. The usual speed is a rolling maximum, so
/// it also falls to a slow link's own speed once the faster readings age out, and that is not a recovery.
/// </summary>
internal static class LinkSpeedImprovement
{
    /// <summary>True when the link is faster than its last degraded reading, or went from half to full duplex at no lower speed.</summary>
    /// <param name="lastSpeedMbps">
    /// Speed of the last degraded reading, never the speed the alert opened at: a link can climb part of the way
    /// and stay there. Null (an alert stored without it) counts as improved.
    /// </param>
    /// <param name="lastFullDuplex">Duplex of that reading, when reported.</param>
    /// <param name="speedMbps">Speed now.</param>
    /// <param name="fullDuplex">Duplex now, when reported.</param>
    public static bool Improved(int? lastSpeedMbps, bool? lastFullDuplex, int speedMbps, bool? fullDuplex) =>
        lastSpeedMbps is not int last
        || speedMbps > last
        || (lastFullDuplex == false && fullDuplex == true && speedMbps >= last);
}
