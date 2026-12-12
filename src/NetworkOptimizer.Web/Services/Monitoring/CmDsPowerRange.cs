using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// The downstream power range (dBmV) outside which the cable modem power alert fires. The default
/// is a little wider than the common +/-7 dBmV guideline; DOCSIS receivers accept about +/-15.
/// </summary>
public sealed record CmDsPowerRange(double LowDbmv, double HighDbmv)
{
    /// <summary>Default lower bound.</summary>
    public const double DefaultLowDbmv = -8.0;

    /// <summary>Default upper bound. Matches the level where ISP Health advises a pad.</summary>
    public const double DefaultHighDbmv = 8.0;

    /// <summary>Lowest bound a user can set: the edge of the DOCSIS receive range.</summary>
    public const double MinDbmv = -15.0;

    /// <summary>Highest bound a user can set: the edge of the DOCSIS receive range.</summary>
    public const double MaxDbmv = 15.0;

    /// <summary>How far back inside the range power must come before the alert re-arms.</summary>
    public const double ClearMarginDb = 2.0;

    /// <summary>The built-in range, used when no monitoring settings exist.</summary>
    public static CmDsPowerRange Defaults { get; } = new(DefaultLowDbmv, DefaultHighDbmv);

    /// <summary>
    /// The range from settings, each unset bound defaulted. A pair that does not leave room for the
    /// re-arm margin on both sides falls back to the defaults whole.
    /// </summary>
    public static CmDsPowerRange FromSettings(MonitoringSettings s)
    {
        var range = new CmDsPowerRange(s.CmDsPowerLowDbmv ?? DefaultLowDbmv, s.CmDsPowerHighDbmv ?? DefaultHighDbmv);
        return range.IsValid ? range : Defaults;
    }

    /// <summary>True when low sits below high with room for the re-arm margin from each end.</summary>
    public bool IsValid => HighDbmv - LowDbmv > 2 * ClearMarginDb;

    /// <summary>Power at or inside this re-arms the alert from the low side.</summary>
    public double ClearLowDbmv => LowDbmv + ClearMarginDb;

    /// <summary>Power at or inside this re-arms the alert from the high side.</summary>
    public double ClearHighDbmv => HighDbmv - ClearMarginDb;
}
