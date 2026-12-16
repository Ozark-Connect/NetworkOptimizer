namespace NetworkOptimizer.WiFi.Helpers;

/// <summary>
/// Tiers for UniFi's satisfaction score (0-100), shared by every Wi-Fi view that colors one.
/// </summary>
public static class SatisfactionClassification
{
    /// <summary>
    /// The tier for a satisfaction score: "excellent" (80+), "good" (60+), "fair" (40+), or "poor".
    /// Callers prefix it with their own CSS class family ("satisfaction-", "sat-").
    /// </summary>
    public static string Tier(int satisfaction) => satisfaction switch
    {
        >= 80 => "excellent",
        >= 60 => "good",
        >= 40 => "fair",
        _ => "poor"
    };

    /// <summary>
    /// A score to show: UniFi reports a negative value (or none) when it has no score for a link.
    /// </summary>
    public static bool HasScore(int? satisfaction) => satisfaction is >= 0;
}
