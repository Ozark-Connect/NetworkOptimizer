using NetworkOptimizer.Threats.Models;

namespace NetworkOptimizer.Threats.Interfaces;

/// <summary>
/// Repository for threat events, patterns, and CrowdSec cache.
/// </summary>
public interface IThreatRepository
{
    // --- Noise Filtering ---
    /// <summary>
    /// Set active noise filters for this repository scope. All subsequent query methods
    /// will automatically exclude events matching these filters.
    /// </summary>
    void SetNoiseFilters(List<ThreatNoiseFilter> filters);

    /// <summary>
    /// WAF events in the range, newest first, noise filters applied. <paramref name="search"/> matches
    /// the source, host, request, rule name, or rule ID.
    /// </summary>
    Task<List<ThreatEvent>> GetWafEventsAsync(DateTime from, DateTime to, string? search, int limit, CancellationToken cancellationToken = default);

    // --- Automatic Blocking ---

    /// <summary>WAF events per source in the range, ignoring noise filters (a trusted source is
    /// exempted by the allowlist instead, so a Noise-only filter never hides an attacker).</summary>
    Task<Dictionary<string, int>> GetWafEventCountsBySourceAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <summary>Patterns whose last event falls in the range, ignoring noise filters.</summary>
    Task<List<ThreatPattern>> GetPatternsSeenAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <summary>Blocks that are active at <paramref name="now"/> or were created since <paramref name="createdSince"/>.</summary>
    Task<List<ThreatBlock>> GetBlocksAsync(DateTime now, DateTime createdSince, CancellationToken cancellationToken = default);

    /// <summary>Blocks per source created since <paramref name="since"/>, for strike counting.</summary>
    Task<Dictionary<string, int>> GetBlockCountsBySourceAsync(DateTime since, CancellationToken cancellationToken = default);

    Task AddBlocksAsync(List<ThreatBlock> blocks, CancellationToken cancellationToken = default);

    Task<ThreatBlock?> GetBlockAsync(int id, CancellationToken cancellationToken = default);

    /// <summary>Marks a block released; false when it does not exist or is not active.</summary>
    Task<bool> ReleaseBlockAsync(int id, string releasedBy, DateTime now, CancellationToken cancellationToken = default);

    /// <summary>Deletes blocks that ended before <paramref name="olderThan"/>.</summary>
    Task<int> PruneBlocksAsync(DateTime olderThan, CancellationToken cancellationToken = default);

    // --- Severity Filtering ---
    /// <summary>
    /// Set active severity filter. When non-null, only events with matching severity levels
    /// are included in query results. Null means all severities.
    /// </summary>
    void SetSeverityFilter(int[]? severities);

    // --- Threat Events ---
    Task SaveEventsAsync(List<ThreatEvent> events, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether an event from <paramref name="sourceIp"/> to <paramref name="destIp"/> was recorded in the window,
    /// optionally only from one source, in one category, or with an id that starts with <paramref name="idPrefix"/>.
    /// </summary>
    Task<bool> HasEventAsync(string sourceIp, string destIp, DateTime from, DateTime to, EventSource? eventSource = null,
        string? category = null, string? idPrefix = null, CancellationToken cancellationToken = default);
    Task<List<ThreatEvent>> GetEventsAsync(DateTime from, DateTime to, string? sourceIp = null, int? destPort = null, KillChainStage? stage = null, int limit = 1000, CancellationToken cancellationToken = default);
    Task<ThreatSummary> GetThreatSummaryAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default);
    Task<List<SourceIpSummary>> GetTopSourcesAsync(DateTime from, DateTime to, int count = 10, CancellationToken cancellationToken = default);

    /// <summary>
    /// Return aggregated event counts grouped by source IP, restricted to source IPs that
    /// match an enabled noise filter of the given category. Bypasses the BaseQuery noise
    /// filter exclusion (since the whole point is to see what was suppressed). Used by
    /// the audit report to render the "Known Infrastructure Activity" and "Trusted User
    /// Activity" sub-tables.
    /// </summary>
    Task<List<SourceIpSummary>> GetSourcesByCategoryAsync(DateTime from, DateTime to, ThreatFilterCategory category, int count = 20, CancellationToken cancellationToken = default);
    Task<List<TargetPortSummary>> GetTopTargetedPortsAsync(DateTime from, DateTime to, int count = 10, CancellationToken cancellationToken = default);
    Task<Dictionary<string, int>> GetCountryDistributionAsync(DateTime from, DateTime to, ThreatAction? actionFilter = null, CancellationToken cancellationToken = default);
    Task<List<TimelineBucket>> GetTimelineAsync(DateTime from, DateTime to, int bucketMinutes = 60, CancellationToken cancellationToken = default);
    Task<Dictionary<KillChainStage, int>> GetKillChainDistributionAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default);
    Task<List<ThreatEvent>> GetEventsByIpAsync(string ip, DateTime from, DateTime to, int limit = 5000, CancellationToken cancellationToken = default);
    Task<List<SearchResultEntry>> SearchIpsAsync(DateTime from, DateTime to, string? ipExact = null, string? ipPrefix = null, string? countryCode = null, int? asnNumber = null, string? asnOrgLike = null, int limit = 200, CancellationToken cancellationToken = default);
    Task<List<SearchResultEntry>> GetTopDestinationIpsAsync(DateTime from, DateTime to, int limit = 500, CancellationToken cancellationToken = default);
    Task<List<ThreatEvent>> GetEventsByPortAsync(int port, DateTime from, DateTime to, int limit = 5000, CancellationToken cancellationToken = default);
    Task<List<ThreatEvent>> GetEventsByProtocolAsync(string protocol, DateTime from, DateTime to, int limit = 5000, CancellationToken cancellationToken = default);
    Task<int> GetThreatCountByPortAsync(int port, DateTime from, DateTime to, CancellationToken cancellationToken = default);
    Task<Dictionary<int, int>> GetThreatCountsByPortAsync(DateTime from, DateTime to, bool incomingOnly = false, CancellationToken cancellationToken = default);
    Task PurgeOldEventsAsync(DateTime before, CancellationToken cancellationToken = default);

    /// <summary>
    /// Folds repeated Traffic Flow events older than <paramref name="before"/> (whole hours) into one row per hour
    /// and key, with <see cref="ThreatEvent.Occurrences"/> holding the count. IPS and WAF events are never folded.
    /// Works oldest first from <paramref name="from"/> (null: the oldest Traffic Flow event) in batches of about
    /// 20,000 rows, and starts no new batch once <paramref name="budget"/> has run out (null: no limit).
    /// </summary>
    Task<ThreatCompactionResult> CompactEventsAsync(DateTime before, DateTime? from = null, TimeSpan? budget = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetch events with null geo data (tracked, not AsNoTracking), enrich via callback, then save.
    /// Returns the count of events enriched. Call in a loop until 0 is returned.
    /// </summary>
    Task<int> BackfillGeoDataAsync(Action<List<ThreatEvent>> enrichAction, int batchSize = 1000, CancellationToken cancellationToken = default);

    // --- Threat Patterns ---
    Task SavePatternAsync(ThreatPattern pattern, CancellationToken cancellationToken = default);
    Task<List<ThreatPattern>> GetPatternsAsync(DateTime from, DateTime to, PatternType? type = null, int limit = 50, CancellationToken cancellationToken = default);
    Task<List<ThreatPattern>> GetUnalertedPatternsAsync(CancellationToken cancellationToken = default);
    Task MarkPatternAlertedAsync(int patternId, DateTime alertedAt, CancellationToken cancellationToken = default);

    // --- Attack Sequences ---
    /// <summary>Devices that reached or tried to reach a public block list address, connected ones first, then most recent.</summary>
    Task<List<PublicListContactSummary>> GetPublicListContactsAsync(DateTime from, DateTime to, int limit = 50, CancellationToken cancellationToken = default);

    /// <summary>Blocked public block list contacts by device, address, protocol, and port, most recent first.</summary>
    Task<List<PublicListDropSummary>> GetPublicListDropsAsync(DateTime from, DateTime to, int limit = 200, CancellationToken cancellationToken = default);

    Task<List<AttackSequence>> GetAttackSequencesAsync(DateTime from, DateTime to, int limit = 50, CancellationToken cancellationToken = default);

    // --- CrowdSec Cache ---
    // The cache is instance-wide (ICtiReputationCache, main database). A site database holds only rows
    // from before it moved; this lets them expire.
    Task PurgeCrowdSecCacheAsync(CancellationToken cancellationToken = default);

    // --- Noise Filters ---
    Task<List<ThreatNoiseFilter>> GetNoiseFiltersAsync(CancellationToken cancellationToken = default);
    Task SaveNoiseFilterAsync(ThreatNoiseFilter filter, CancellationToken cancellationToken = default);
    Task DeleteNoiseFilterAsync(int filterId, CancellationToken cancellationToken = default);
    Task ToggleNoiseFilterAsync(int filterId, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>
    /// Demote a system filter (IsSystem=false) and disable it (Enabled=false). Used when a
    /// management host (this host or an On-Site Agent) leaves an address: the row is kept for
    /// audit history, and the user can delete it.
    /// </summary>
    Task DemoteAndDisableSystemFilterAsync(int filterId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-promote a demoted filter back to IsSystem=true and re-enable it. Used when a
    /// management host returns to an address it had, rather than creating a duplicate row.
    /// </summary>
    Task PromoteToSystemFilterAsync(int filterId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Totals, top CRS rules, and top hosts for netopt-waf events in the range, noise filters applied.
    /// </summary>
    Task<Waf.WafSummary> GetWafSummaryAsync(DateTime from, DateTime to, int top = 5, CancellationToken cancellationToken = default);
}

/// <summary>
/// Aggregated threat stats for a time range.
/// </summary>
public record ThreatSummary
{
    public int TotalEvents { get; init; }
    public int BlockedCount { get; init; }
    public int DetectedCount { get; init; }
    public int UniqueSourceIps { get; init; }
    public int UniqueDestPorts { get; init; }
}

/// <summary>
/// One compaction run: rows folded, rows they became, and batches done.
/// </summary>
public record ThreatCompactionResult
{
    public int RowsBefore { get; init; }
    public int RowsAfter { get; init; }
    public int Batches { get; init; }

    /// <summary>Where a later run resumes when the budget ran out; null once the run reached its cutoff.</summary>
    public DateTime? ResumeFrom { get; init; }
}

/// <summary>
/// Top source IP summary with event count and geo data.
/// </summary>
public record SourceIpSummary
{
    public string SourceIp { get; init; } = string.Empty;
    public int EventCount { get; init; }
    public string? CountryCode { get; set; }
    public string? City { get; set; }
    public int? Asn { get; set; }
    public string? AsnOrg { get; set; }
    public int MaxSeverity { get; init; }

    /// <summary>
    /// When returned from GetSourcesByCategoryAsync, the human-readable label from
    /// the matching noise filter (e.g., "Network Optimizer (device management)").
    /// </summary>
    public string? Label { get; set; }

    /// <summary>
    /// When returned from GetSourcesByCategoryAsync, the category of the matching
    /// noise filter. Null for results from GetTopSourcesAsync.
    /// </summary>
    public ThreatFilterCategory? MatchedFilterCategory { get; set; }

    // CrowdSec CTI enrichment (populated post-query by dashboard service)
    public string? CrowdSecReputation { get; set; }
    public int? ThreatScore { get; set; }
    public string? TopBehaviors { get; set; }
    public List<(string Name, string Label, string? Description)>? MitreTechniques { get; set; }
}

/// <summary>
/// Top targeted port summary.
/// </summary>
public record TargetPortSummary
{
    public int Port { get; init; }
    public int EventCount { get; init; }
    public int UniqueSourceIps { get; init; }
    public string TopSignature { get; init; } = string.Empty;
    /// <summary>Top protocol for this port group (useful when Port=0 for ICMP/GRE etc.)</summary>
    public string? Protocol { get; init; }
}

/// <summary>
/// Hourly bucket for timeline chart.
/// </summary>
public record TimelineBucket
{
    public DateTime Hour { get; init; }
    public int Severity1 { get; init; }
    public int Severity2 { get; init; }
    public int Severity3 { get; init; }
    public int Severity4 { get; init; }
    public int Severity5 { get; init; }
    public int Total { get; init; }
}

/// <summary>
/// A single IP from a search query, with event count and role (Source/Destination/Both).
/// </summary>
public class SearchResultEntry
{
    public string Ip { get; set; } = string.Empty;
    public int EventCount { get; set; }
    public string Role { get; set; } = "Source"; // "Source", "Destination", or "Both"
    public int AsSourceCount { get; set; }
    public int AsDestCount { get; set; }
    public string? CountryCode { get; set; }
    public string? AsnOrg { get; set; }
    public int? Asn { get; set; }
    public int MaxSeverity { get; set; }
}

/// <summary>
/// Multi-stage attack sequence detected for a single source IP.
/// </summary>
public record AttackSequence
{
    public string SourceIp { get; init; } = string.Empty;
    public string? CountryCode { get; init; }
    public string? AsnOrg { get; init; }
    public List<SequenceStage> Stages { get; init; } = [];
}

/// <summary>
/// A single stage within an attack sequence.
/// </summary>
public record SequenceStage
{
    public KillChainStage Stage { get; init; }
    public DateTime FirstSeen { get; init; }
    public DateTime LastSeen { get; init; }
    public int EventCount { get; init; }
    public string TopSignature { get; init; } = string.Empty;
}
