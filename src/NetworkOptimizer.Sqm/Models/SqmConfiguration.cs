namespace NetworkOptimizer.Sqm.Models;

/// <summary>
/// Configuration for SQM (Smart Queue Management) on a WAN interface
/// </summary>
public class SqmConfiguration
{
    /// <summary>
    /// Connection type (determines speed assumptions and tuning)
    /// </summary>
    public ConnectionType ConnectionType { get; set; } = ConnectionType.DocsisCable;

    /// <summary>
    /// Friendly name for this connection (e.g., "Starlink", "Comcast")
    /// </summary>
    public string ConnectionName { get; set; } = "";

    /// <summary>
    /// Advertised/nominal download speed in Mbps (what customer pays for)
    /// </summary>
    public int NominalDownloadSpeed { get; set; } = 300;

    /// <summary>
    /// Advertised/nominal upload speed in Mbps
    /// </summary>
    public int NominalUploadSpeed { get; set; } = 35;

    /// <summary>
    /// Enable upload/egress rate shaping on the WAN interface (not just the IFB).
    /// When false, upstream still gets performance tuning (burst, fq_codel memory)
    /// but the rate is left at whatever UniFi/stock SQM sets.
    /// </summary>
    public bool ShapeUpload { get; set; } = false;

    /// <summary>
    /// Size the download (IFB) HTB burst proportionally to the shaped rate (~1 ms of line
    /// time) instead of the conservative 5 KB clamp. False here; the Adaptive SQM page turns
    /// it on for a new WAN, and a saved WAN keeps its stored value.
    /// Helps on paths where the conservative bucket is only a few packets and throughput
    /// tracks scheduling latency rather than the configured rate; can worsen the loaded
    /// latency tail and interact with an upstream policer.
    /// Egress is unaffected either way.
    /// </summary>
    public bool RateProportionalDownloadBurst { get; set; } = false;

    /// <summary>
    /// Opt-in: replace UniFi's download HTB tree on the IFB with a CAKE root that
    /// Adaptive SQM installs and keeps re-installing after UniFi rebuilds the tree. Per-device
    /// fairness behind NAT and per-packet overhead accounting; UniFi download QoS classes and the
    /// download burst setting do not apply while it is on. Upload stays HTB and fq_codel.
    /// </summary>
    public bool CakeDownload { get; set; } = false;

    /// <summary>
    /// Upload shaping strength (0-1). 0 keeps the upload rate static at nominal, which is what
    /// every deployment did before this setting existed. Above 0 the upload rate follows the
    /// congestion schedule, its dips scaled by this value, never below <see cref="MinUploadSpeed"/>.
    /// </summary>
    public double UploadCongestionSeverity { get; set; } = 0.0;

    /// <summary>Floor for dynamic upload shaping: half of nominal upload.</summary>
    public int MinUploadSpeed => Math.Max(1, (int)(NominalUploadSpeed * ConnectionProfile.MinUploadFraction));

    /// <summary>True when the generated scripts vary the upload rate over the week.</summary>
    public bool DynamicUpload => ShapeUpload && UploadCongestionSeverity > 0;

    /// <summary>Learned 7x24 download curve that replaces the connection type's pattern; null = built-in.</summary>
    public double[,]? LearnedDownloadPattern { get; set; }

    /// <summary>Learned 7x24 upload curve; null = follow the download curve.</summary>
    public double[,]? LearnedUploadPattern { get; set; }

    /// <summary>
    /// Multiplier the speedtest script applies to a measured payload figure before blending it
    /// with the schedule, so both are shaper rates. 1.0 (the default curve) leaves the script as is.
    /// </summary>
    public double MeasuredToShapedFactor { get; set; } = 1.0;

    /// <summary>A learned curve is deployed in place of the connection type's.</summary>
    public bool LearnedMode => LearnedDownloadPattern != null;

    /// <summary>
    /// WAN interface name (e.g., "eth2", "eth4")
    /// </summary>
    public string Interface { get; set; } = "eth2";

    /// <summary>
    /// IFB (Intermediate Functional Block) device for traffic shaping
    /// </summary>
    public string IfbDevice => $"ifb{Interface}";

    /// <summary>
    /// Maximum download speed in Mbps (ceiling)
    /// </summary>
    public int MaxDownloadSpeed { get; set; } = 285;

    /// <summary>
    /// Minimum download speed floor in Mbps
    /// </summary>
    public int MinDownloadSpeed { get; set; } = 190;

    /// <summary>
    /// Absolute maximum achievable download speed in Mbps
    /// </summary>
    public int AbsoluteMaxDownloadSpeed { get; set; } = 280;

    /// <summary>
    /// Physical WAN link speed in Mbps (e.g., 1000 for 1GbE, 10000 for 10GbE).
    /// Used as a final ceiling in the shaping scripts (with HTB headroom) to prevent
    /// shaping above physical line rate. Null when unknown.
    /// </summary>
    public int? WanLinkSpeedMbps { get; set; }

    /// <summary>
    /// Rate to set on TC during the speedtest probe so the measurement runs unshaped.
    /// 3% above MaxDownloadSpeed (the highest rate the system will ever shape to).
    /// Just enough headroom that TC stays transparent without overshooting physical line rate.
    /// </summary>
    public int SpeedtestProbeRateMbps =>
        Math.Max(100, (int)(MaxDownloadSpeed * 1.03));

    /// <summary>
    /// Overhead multiplier for speedtest results (1.05 = 5% overhead)
    /// </summary>
    public double OverheadMultiplier { get; set; } = 1.05;

    /// <summary>
    /// Ping target host for latency monitoring
    /// </summary>
    public string PingHost { get; set; } = "40.134.217.121";

    /// <summary>
    /// Baseline latency in milliseconds (unloaded optimal ping)
    /// </summary>
    public double BaselineLatency { get; set; } = 17.9;

    /// <summary>
    /// Latency threshold in milliseconds (trigger adjustment when exceeded)
    /// </summary>
    public double LatencyThreshold { get; set; } = 2.2;

    /// <summary>
    /// Rate decrease multiplier when high latency detected (0.97 = 3% decrease per deviation)
    /// </summary>
    public double LatencyDecrease { get; set; } = 0.97;

    /// <summary>
    /// Rate increase multiplier when latency normalizes (1.04 = 4% increase)
    /// </summary>
    public double LatencyIncrease { get; set; } = 1.04;

    /// <summary>
    /// InfluxDB endpoint for metrics collection (optional)
    /// </summary>
    public string? InfluxDbEndpoint { get; set; }

    /// <summary>
    /// InfluxDB token for authentication (optional)
    /// </summary>
    public string? InfluxDbToken { get; set; }

    /// <summary>
    /// InfluxDB organization (optional)
    /// </summary>
    public string? InfluxDbOrg { get; set; }

    /// <summary>
    /// InfluxDB bucket name (optional)
    /// </summary>
    public string? InfluxDbBucket { get; set; }

    /// <summary>
    /// Speedtest schedule (cron format) - default: 6 AM and 6:30 PM
    /// </summary>
    public List<string> SpeedtestSchedule { get; set; } = new() { "0 6 * * *", "30 18 * * *" };

    /// <summary>
    /// Ping adjustment interval in minutes (default: 1)
    /// </summary>
    public int PingAdjustmentInterval { get; set; } = 1;

    /// <summary>
    /// Learning mode enabled - collect baseline data without aggressive adjustments
    /// </summary>
    public bool LearningMode { get; set; } = false;

    /// <summary>
    /// Learning mode start timestamp
    /// </summary>
    public DateTime? LearningModeStarted { get; set; }

    /// <summary>
    /// Optional preferred speedtest server ID
    /// </summary>
    public string? PreferredSpeedtestServerId { get; set; }

    /// <summary>
    /// Calibration runs the Ookla CLI only when the user set an Ookla server ID; otherwise it runs
    /// uwnspeedtest, falling back to the firmware's ui-speed.
    /// </summary>
    public bool UsesOokla => !string.IsNullOrWhiteSpace(PreferredSpeedtestServerId);

    /// <summary>
    /// Metered WAN (Fixed LTE/5G, or a Data Usage cap under 1 TB): each calibration run is held to
    /// <see cref="ScriptGenerator.LeanCalibrationMaxBytes"/> with a short warmup.
    /// </summary>
    public bool LeanCalibration { get; set; }

    /// <summary>
    /// Baseline blending weight when within 10% threshold (baseline portion)
    /// </summary>
    public double BlendingWeightWithin { get; set; } = 0.60;

    /// <summary>
    /// Baseline blending weight when below 10% threshold (baseline portion)
    /// </summary>
    public double BlendingWeightBelow { get; set; } = 0.80;

    /// <summary>
    /// Safety cap as fraction of max speed (e.g., 0.95 = 95%, 1.0 = no cap).
    /// Fiber uses 1.0 because the WAN link speed already provides headroom.
    /// </summary>
    public double SafetyCapPercent { get; set; } = 0.95;

    /// <summary>
    /// Congestion severity multiplier (0.9-1.1, default 1.0).
    /// Scales the magnitude of baseline schedule dips while keeping 1.0 hours unchanged.
    /// effective = 1.0 - (1.0 - schedule_multiplier) * severity
    /// </summary>
    public double CongestionSeverity { get; set; } = 1.0;

    /// <summary>
    /// Get the ConnectionProfile for this configuration
    /// </summary>
    public ConnectionProfile GetProfile()
    {
        return new ConnectionProfile
        {
            Type = ConnectionType,
            Name = ConnectionName,
            Interface = Interface,
            NominalDownloadMbps = NominalDownloadSpeed,
            NominalUploadMbps = NominalUploadSpeed,
            PingHost = PingHost,
            PreferredSpeedtestServerId = PreferredSpeedtestServerId,
            CustomDownloadPattern = LearnedDownloadPattern,
            CustomUploadPattern = LearnedUploadPattern
        };
    }

    /// <summary>
    /// Apply connection profile settings to calculate optimal parameters
    /// based on connection type and nominal speed
    /// </summary>
    public void ApplyProfileSettings(int? wanLinkSpeedMbps = null)
    {
        var profile = new ConnectionProfile
        {
            Type = ConnectionType,
            Name = ConnectionName,
            Interface = Interface,
            NominalDownloadMbps = NominalDownloadSpeed,
            NominalUploadMbps = NominalUploadSpeed,
            PingHost = PingHost,
            PreferredSpeedtestServerId = PreferredSpeedtestServerId
        };

        // Apply calculated values from profile
        MaxDownloadSpeed = profile.MaxDownloadMbps;
        MinDownloadSpeed = profile.MinDownloadMbps;
        AbsoluteMaxDownloadSpeed = profile.AbsoluteMaxDownloadMbps;
        OverheadMultiplier = profile.OverheadMultiplier;
        BaselineLatency = profile.BaselineLatency;
        LatencyThreshold = profile.LatencyThreshold;
        LatencyDecrease = profile.LatencyDecrease;
        LatencyIncrease = profile.LatencyIncrease;

        // Store link speed; the scripts apply it as a final ceiling (with HTB headroom)
        // rather than pre-clamping AbsoluteMax. Pre-clamping here caused the safety cap to
        // double-discount against the link speed, producing rates well below what a
        // connection with nominal just under line rate could actually shape safely.
        WanLinkSpeedMbps = wanLinkSpeedMbps is > 0 ? wanLinkSpeedMbps : null;

        // Apply blending ratios
        var (withinWeight, _) = profile.GetBlendingRatios(withinThreshold: true);
        var (belowWeight, _) = profile.GetBlendingRatios(withinThreshold: false);
        BlendingWeightWithin = withinWeight;
        BlendingWeightBelow = belowWeight;
        SafetyCapPercent = profile.SafetyCapPercent;
    }

    /// <summary>
    /// Deploys a learned curve instead of the connection type's. The measured peak, converted with
    /// the type's shaper factor, is the ceiling the whole envelope derives from, and each hour is
    /// that ceiling times its learned multiplier. Nominal, the overhead buffer, and the type's
    /// absolute max no longer apply; severity, the ping loop, the floor, and the link clamp do not
    /// change. Call after <see cref="ApplyProfileSettings"/>.
    /// </summary>
    public void ApplyLearnedProfile(LearnedCongestionProfile learned)
    {
        var ceiling = LearnedCongestionProfile.ShapingCeiling(learned.PeakDownloadMbps, ConnectionType);
        var sized = new ConnectionProfile { Type = ConnectionType, NominalDownloadMbps = ceiling };
        var dynamicUpload = DynamicUpload;

        NominalDownloadSpeed = ceiling;
        MaxDownloadSpeed = ceiling;
        AbsoluteMaxDownloadSpeed = ceiling;
        MinDownloadSpeed = sized.MinDownloadMbps;
        OverheadMultiplier = 1.0;
        SafetyCapPercent = 1.0;
        MeasuredToShapedFactor = LearnedCongestionProfile.ShaperFactor(ConnectionType);
        LearnedDownloadPattern = learned.DownloadPattern();
        LearnedUploadPattern = learned.UploadPattern();

        if (dynamicUpload)
            NominalUploadSpeed = LearnedCongestionProfile.ShapingCeiling(learned.PeakUploadMbps, ConnectionType);
    }

    /// <summary>
    /// Create a configuration from a ConnectionProfile
    /// </summary>
    public static SqmConfiguration FromProfile(ConnectionProfile profile)
    {
        var (withinWeight, _) = profile.GetBlendingRatios(withinThreshold: true);
        var (belowWeight, _) = profile.GetBlendingRatios(withinThreshold: false);

        return new SqmConfiguration
        {
            ConnectionType = profile.Type,
            ConnectionName = profile.Name,
            Interface = profile.Interface,
            NominalDownloadSpeed = profile.NominalDownloadMbps,
            NominalUploadSpeed = profile.NominalUploadMbps,
            MaxDownloadSpeed = profile.MaxDownloadMbps,
            MinDownloadSpeed = profile.MinDownloadMbps,
            AbsoluteMaxDownloadSpeed = profile.AbsoluteMaxDownloadMbps,
            OverheadMultiplier = profile.OverheadMultiplier,
            PingHost = profile.PingHost,
            BaselineLatency = profile.BaselineLatency,
            LatencyThreshold = profile.LatencyThreshold,
            LatencyDecrease = profile.LatencyDecrease,
            LatencyIncrease = profile.LatencyIncrease,
            PreferredSpeedtestServerId = profile.PreferredSpeedtestServerId,
            BlendingWeightWithin = withinWeight,
            BlendingWeightBelow = belowWeight,
            SafetyCapPercent = profile.SafetyCapPercent
        };
    }

    /// <summary>
    /// Get a summary of the calculated SQM parameters
    /// </summary>
    public string GetParameterSummary()
    {
        return $"""
            Connection: {ConnectionProfile.GetConnectionTypeName(ConnectionType)} ({ConnectionName})
            Interface: {Interface} (IFB: {IfbDevice})
            Nominal Speed: {NominalDownloadSpeed}/{NominalUploadSpeed} Mbps (down/up)
            Speed Range: {MinDownloadSpeed}-{MaxDownloadSpeed} Mbps (floor-ceiling)
            Absolute Max: {AbsoluteMaxDownloadSpeed} Mbps
            Overhead: {(OverheadMultiplier - 1) * 100:F0}%
            Latency: {BaselineLatency}ms baseline, {LatencyThreshold}ms threshold
            Rate Adjust: -{(1 - LatencyDecrease) * 100:F0}% / +{(LatencyIncrease - 1) * 100:F0}%
            Upload: {(DynamicUpload ? $"dynamic, strength {UploadCongestionSeverity:F2}, floor {MinUploadSpeed} Mbps" : ShapeUpload ? "static" : "perf-tuned only")}
            Profile: {(LearnedDownloadPattern != null ? "learned" : "connection type default")}
            """;
    }
}
