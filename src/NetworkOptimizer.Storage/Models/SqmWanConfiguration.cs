using System.ComponentModel.DataAnnotations;

namespace NetworkOptimizer.Storage.Models;

/// <summary>
/// Persisted SQM WAN configuration for deployment.
/// Stores connection type, nominal speeds, and other settings so they
/// can be adjusted and redeployed without re-entering everything.
/// </summary>
public class SqmWanConfiguration
{
    [Key]
    public int Id { get; set; }

    /// <summary>WAN identifier (1 or 2)</summary>
    public int WanNumber { get; set; }

    /// <summary>Whether this WAN is enabled for SQM</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Connection type as int (maps to NetworkOptimizer.Sqm.Models.ConnectionType enum)</summary>
    public int ConnectionType { get; set; } = 0;

    /// <summary>Friendly name for this connection (e.g., "Comcast", "Starlink")</summary>
    [MaxLength(100)]
    public string Name { get; set; } = "";

    /// <summary>WAN interface name (e.g., "eth2", "eth0")</summary>
    [MaxLength(50)]
    public string Interface { get; set; } = "";

    /// <summary>Advertised/nominal download speed in Mbps</summary>
    public int NominalDownloadMbps { get; set; } = 300;

    /// <summary>Advertised/nominal upload speed in Mbps</summary>
    public int NominalUploadMbps { get; set; } = 35;

    /// <summary>Ping target host for latency monitoring</summary>
    [MaxLength(255)]
    public string PingHost { get; set; } = "1.1.1.1";

    /// <summary>Optional preferred Ookla speedtest server ID</summary>
    [MaxLength(50)]
    public string? SpeedtestServerId { get; set; }

    /// <summary>User-overridden baseline latency in ms. Null = use auto-calculated value from connection type.</summary>
    public double? BaselineLatencyMs { get; set; }

    /// <summary>User-overridden latency threshold in ms. Null = use auto-calculated value from connection type.</summary>
    public double? LatencyThresholdMs { get; set; }

    /// <summary>Morning speedtest hour (0-23), default 6 for WAN1, 5 for WAN2</summary>
    public int SpeedtestMorningHour { get; set; } = 6;

    /// <summary>Morning speedtest minute (0-59), default 0</summary>
    public int SpeedtestMorningMinute { get; set; } = 0;

    /// <summary>Evening speedtest hour (0-23), default 18</summary>
    public int SpeedtestEveningHour { get; set; } = 18;

    /// <summary>Evening speedtest minute (0-59), default 30 for WAN1, 0 for WAN2</summary>
    public int SpeedtestEveningMinute { get; set; } = 30;

    /// <summary>Whether the morning speedtest runs. Defaults to true.</summary>
    public bool SpeedtestMorningEnabled { get; set; } = true;

    /// <summary>
    /// Whether the evening speedtest runs. Null = automatic: it runs unless the WAN has a data cap set in Data Usage.
    /// The user's explicit choice wins over the cap.
    /// </summary>
    public bool? SpeedtestEveningEnabled { get; set; }

    /// <summary>
    /// Gateway-local times a scheduled speedtest may run, for code that keeps clear of one. An automatic evening
    /// test counts: whether a data cap turned it off is not known here, and keeping clear of a test that does not
    /// run costs little.
    /// </summary>
    public IEnumerable<(int Hour, int Minute)> ScheduledSpeedtestTimes()
    {
        if (SpeedtestMorningEnabled) yield return (SpeedtestMorningHour, SpeedtestMorningMinute);
        if (SpeedtestEveningEnabled != false) yield return (SpeedtestEveningHour, SpeedtestEveningMinute);
    }

    /// <summary>Congestion severity multiplier (0.9-1.1, default 1.0). Scales the magnitude of schedule dips.</summary>
    public double CongestionSeverity { get; set; } = 1.0;

    /// <summary>User-overridden WAN link speed in Mbps. Null = use auto-detected value from gateway port.</summary>
    public int? LinkSpeedOverrideMbps { get; set; }

    /// <summary>Delay in seconds before running the first speedtest after deploy/boot. Null = use default (5s solo, staggered for dual-WAN).</summary>
    public int? BootDelaySeconds { get; set; }

    /// <summary>Rate-proportional download burst (~1 ms of line time) instead of the conservative 5 KB clamp. The column defaults to false (conservative); the Adaptive SQM page sets it on for a new WAN.</summary>
    public bool RateProportionalDownloadBurst { get; set; } = false;

    /// <summary>Opt-in: CAKE replaces UniFi's download HTB tree on the IFB. Upload stays HTB. Defaults to false.</summary>
    public bool CakeDownload { get; set; } = false;

    /// <summary>Upload shaping strength (0-1). 0 = static nominal upload, the behavior before this setting existed.</summary>
    public double UploadCongestionSeverity { get; set; } = 0.0;

    /// <summary>Deploy with this WAN's learned congestion profile instead of the connection type's default curve.</summary>
    public bool UseLearnedProfile { get; set; } = false;

    /// <summary>When this configuration was created</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>When this configuration was last updated</summary>
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
