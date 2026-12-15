using System.ComponentModel.DataAnnotations;

namespace NetworkOptimizer.Storage.Models;

/// <summary>
/// How loud one of the site's APs is at another, as the observer's scan heard it: one row per
/// (observer, source, band, day), holding the day's strongest sighting. The Channel
/// Recommendation engine reads recent days so a scan snapshot that missed a pair (an AP Agent
/// not yet reporting, an off-channel sweep that skipped it) keeps the measured AP-to-AP signal.
/// Keyed by AP, not BSSID, so a VAP change keeps the history; daily rows let a moved AP age out.
/// </summary>
public class ApSiblingSignal
{
    [Key]
    public int Id { get; set; }

    /// <summary>MAC of the AP whose scan heard the signal (lowercase, colon-separated)</summary>
    [Required]
    [MaxLength(17)]
    public string ObserverMac { get; set; } = "";

    /// <summary>MAC of the site AP that was heard (lowercase, colon-separated)</summary>
    [Required]
    [MaxLength(17)]
    public string SourceMac { get; set; } = "";

    /// <summary>Radio band code - "ng" (2.4 GHz), "na" (5 GHz), "6e" (6 GHz)</summary>
    [Required]
    [MaxLength(10)]
    public string Band { get; set; } = "";

    /// <summary>UTC date the sightings fall on</summary>
    public DateTime BucketDate { get; set; }

    /// <summary>Strongest signal (dBm) heard that day</summary>
    public int SignalDbm { get; set; }

    /// <summary>Collection cycles that heard the source that day</summary>
    public int SampleCount { get; set; }

    /// <summary>Most recent sighting (UTC)</summary>
    public DateTime LastSeenUtc { get; set; }
}
