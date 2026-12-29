namespace NetworkOptimizer.Web.Services.Monitoring.LanHealth;

/// <summary>Counter growth over the window for one end of a link; null fields mean the end does not report that counter.</summary>
public sealed class EndCounters
{
    public double? RxErrors { get; set; }
    public double? TxErrors { get; set; }
    public double? RxDiscards { get; set; }
    public double? TxDiscards { get; set; }
    public double? RxPackets { get; set; }
    public double? TxPackets { get; set; }
    public double? RxBroadcast { get; set; }
    public double? RxMulticast { get; set; }
    public double? LateCollisions { get; set; }
    public double? StpChanges { get; set; }
    /// <summary>The source of the error counts, for "which end" sentences and coverage.</summary>
    public LinkSource? ErrorSource { get; set; }
    /// <summary>A gateway LAN port's own counters read 0 whatever happens (calibration finding 2): never evidence of a clean link.</summary>
    public bool ErrorsBlind { get; set; }
}

/// <summary>One hour's rates and counters for a link, for baselines and the history detectors.</summary>
public sealed record LinkHourSample(
    DateTime Hour,
    double? MaxInBps,
    double? MaxOutBps,
    double? MeanInBps,
    double? MeanOutBps,
    double? BroadcastPps,
    double? MulticastPps,
    double? PacketsPps,
    double? Discards,
    double? Errors,
    double? TxPackets = null);

/// <summary>A speed or duplex reading at a time (console or kernel).</summary>
public sealed record SpeedReading(DateTime At, int SpeedMbps, bool? FullDuplex, LinkSource Source);

/// <summary>
/// A mesh backhaul reading at a time; <paramref name="MloRates"/> holds each MLO link's hour. An hour with no telemetry
/// stores the live signal, so <paramref name="Measured"/> is false for it.
/// </summary>
public sealed record MeshReading(DateTime At, int? SignalDbm, long? TxRateKbps, int? MloMembers, string? ParentMac, IReadOnlyList<MloRate>? MloRates = null, bool Measured = true);

/// <summary>
/// A mesh backhaul's signal baseline starting over: the first measured hour after the gap, the gap's length, and the
/// median signal on each side of it.
/// </summary>
public sealed record MeshSignalRestart(DateTime Since, int GapHours, double BeforeDbm, double AfterDbm);

/// <summary>One MLO link's hour: its band, channel, width, peak PHY rate (Kbps, the higher direction), and mean signal.</summary>
public sealed record MloRate(string Radio, int? Channel, int? WidthMhz, long PeakKbps, int? SignalDbm = null);

/// <summary>
/// A speed test that crossed the link; the result id, device, and direction serve the link page's Speed Tests card.
/// <paramref name="ErrorsDuring"/>: the link counted receive errors while the test ran, so an Error burst in its hour marks it.
/// <paramref name="MarkedBy"/>: the incident that took the test out of the norm comparison, for the verdict's wording.
/// <paramref name="Href"/>: the page that opens the result, set for a WAN Speed Test (it carries the result's WAN).
/// </summary>
public sealed record LinkSpeedTest(DateTime At, double DownMbps, double UpMbps, int? Retransmits, string Shape, string Kind, double? NormDownMbps, double? NormUpMbps, bool DuringIncident,
    int ResultId = 0, string? Device = null, NetworkOptimizer.Storage.Models.SpeedTestDirection Direction = NetworkOptimizer.Storage.Models.SpeedTestDirection.ServerToDevice,
    int DurationSeconds = 10, bool ErrorsDuring = false, LinkIncident? MarkedBy = null, string? Href = null)
{
    /// <summary>A WAN Speed Test: it crossed the link at the WAN's speed, so it is context for an incident and never judges the link.</summary>
    public bool IsWan => LanHealthSpeedTests.IsWanDirection(Direction);

    /// <summary>
    /// The span the test can have run in, a minute before and two after: <see cref="At"/> ends the first direction, and a
    /// merged bidirectional result runs its second direction after it. The UniFi port table shows a test's errors up to
    /// ~90 s after it ends, so the trailing pad covers one inform past that.
    /// </summary>
    public (DateTime Start, DateTime End) Span => (At.AddSeconds(-DurationSeconds).AddMinutes(-1), At.AddSeconds(DurationSeconds).AddMinutes(2));

    /// <summary>The worse of the two directions against its norm (as the Slow Speed Tests finding reads it), or null without a norm.</summary>
    public double? ShareOfNorm => Share(DownMbps, UpMbps, NormDownMbps, NormUpMbps);

    /// <summary>
    /// The worse direction's share of its norm, so one slow direction is never hidden by the other. A direction
    /// the test did not run (0) or with no norm is skipped; null when neither direction counts.
    /// </summary>
    public static double? Share(double downMbps, double upMbps, double? normDownMbps, double? normUpMbps)
    {
        double? down = normDownMbps is > 0 && downMbps > 0 ? downMbps / normDownMbps.Value : null;
        double? up = normUpMbps is > 0 && upMbps > 0 ? upMbps / normUpMbps.Value : null;
        return down is double d && up is double u ? Math.Min(d, u) : down ?? up;
    }
}

/// <summary>Everything known about one link over the scoring window, from every source.</summary>
public sealed class LinkEvidence
{
    public LinkRecord Link { get; init; } = new();
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public List<LinkEvent> Events { get; init; } = [];
    public List<LinkEventAligner.Observer> Observers { get; init; } = [];
    public EndCounters Upstream { get; init; } = new();
    public EndCounters Downstream { get; init; } = new();
    /// <summary>Hourly samples for the window, newest last.</summary>
    public List<LinkHourSample> Hours { get; init; } = [];
    /// <summary>Hourly samples before the window (up to 4 weeks), for "its own normal".</summary>
    public List<LinkHourSample> BaselineHours { get; init; } = [];
    public List<SpeedReading> Speeds { get; init; } = [];
    /// <summary>The speed this link usually negotiates (the fastest seen over the baseline window).</summary>
    public int? UsualSpeedMbps { get; init; }
    public List<MeshReading> Mesh { get; init; } = [];
    public List<MeshReading> MeshBaseline { get; init; } = [];
    /// <summary>The site's radio rate results with client evidence, from the live report; null: judge the backhaul alone.</summary>
    public IReadOnlyList<RadioRateFinding>? RadioRate { get; set; }
    /// <summary>
    /// The first hour after the latest known firmware basis change on the link (<see cref="MeshSignalBasis"/>): the
    /// signal reading steps across one with no change in radiated power, so it compares only after it.
    /// </summary>
    public DateTime? MeshSignalSince { get; init; }
    /// <summary>The latest long gap the backhaul came back from at a lower signal; its normal is read only after it.</summary>
    public MeshSignalRestart? MeshRestart { get; init; }
    /// <summary>The boundary that latest change crossed (<see cref="NetworkOptimizer.Storage.Models.LanHealthLinkHour.MeshSignalBasis"/>).</summary>
    public string? MeshSignalBasis { get; init; }
    /// <summary>PoE draw readings on the upstream port.</summary>
    public List<(DateTime At, double Watts)> PoeDraw { get; init; } = [];
    /// <summary>Probe loss over the window to devices below the link (APs only; switches are poor targets).</summary>
    public double? ProbeLossPct { get; init; }
    /// <summary>Loss to the shared parent's own probe target, so subtree loss can be told from upstream loss.</summary>
    public double? ParentProbeLossPct { get; init; }
    /// <summary>The parent device's name, for "against N% to {parent}".</summary>
    public string? ParentName { get; init; }
    /// <summary>Median of the hourly probe RTT gap over the parent's, ms (the parent's RTT is 0 when it has no probe).</summary>
    public double? RttGapMs { get; init; }
    /// <summary>The same gap over the baseline hours, when at least a day of them has both RTTs.</summary>
    public double? RttGapBaselineMs { get; init; }
    /// <summary>Mesh backhaul: the parent's transmit retries over attempts in the window, percent, and the attempts.</summary>
    public double? MeshRetryPct { get; init; }
    public double MeshTxAttempts { get; init; }
    public double? MeshRetryPctBaseline { get; init; }
    /// <summary>Frames the parent dropped to the mesh child after retries in the window.</summary>
    public double MeshTxDropped { get; init; }
    /// <summary>The child's own side toward its parent (AP Agent), when it reports one.</summary>
    public double? MeshChildRetryPct { get; init; }
    public double? MeshChildRetryPctBaseline { get; init; }
    public double MeshChildTxDropped { get; init; }
    /// <summary>The window's median hour of the reading closest to weak, over both ends and every MLO link.</summary>
    public int? MeshWorstSignalDbm { get; init; }
    public string? MeshWorstSignalRadio { get; init; }
    public bool MeshWorstSignalAtParent { get; init; }
    /// <summary>On an access port: the client was idle (sleep, WoL standby) in these spans.</summary>
    public List<(DateTime Start, DateTime End)> ClientIdle { get; init; } = [];
    /// <summary>The link's speed over 30 days, condensed by Config Optimizer's WAN check: how often it dropped below its usual speed.</summary>
    public NetworkOptimizer.Diagnostics.Models.WanLinkSpeedHistory? SpeedHistory { get; init; }
    /// <summary>SFP receive power now and its 7-day best, dBm; module temperature now.</summary>
    public double? SfpRxPowerDbm { get; init; }
    public double? SfpRxPowerBestDbm { get; init; }
    public double? SfpTemperatureC { get; init; }
    public List<LinkSpeedTest> SpeedTests { get; init; } = [];
    /// <summary>Change Control changes to the link's ports or port profile in the window, oldest first (live report only).</summary>
    public List<LinkChange> Changes { get; set; } = [];
    /// <summary>Repairs marked on the link by resolving its alert, oldest first (live report only).</summary>
    public List<LinkRepair> Repairs { get; set; } = [];
    /// <summary>Clean days of history before the current run of trouble began, when known.</summary>
    public int? HistoryDays { get; init; }
    /// <summary>
    /// When the link's current run of drops, relinks, loss or error bursts began: back from the latest until 24 quiet
    /// hours. Every incident detector's onset.
    /// </summary>
    public DateTime? TroubleSince { get; set; }
    /// <summary>When the link's chronic fault began (a 3-day quiet gap ends it), for Link Flapping's duration weight only.</summary>
    public DateTime? ChronicSince { get; set; }
}
