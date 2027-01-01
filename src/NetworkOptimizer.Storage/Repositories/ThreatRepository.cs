using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Threats.Analysis;
using NetworkOptimizer.Threats.Interfaces;
using NetworkOptimizer.Threats.Models;
using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Storage.Repositories;

/// <summary>
/// Repository for threat events, patterns, and CrowdSec cache.
/// </summary>
public class ThreatRepository : IThreatRepository
{
    private readonly NetworkOptimizerDbContext _context;
    private readonly ILogger<ThreatRepository> _logger;
    private List<ThreatNoiseFilter> _noiseFilters = [];
    private int[]? _severityFilter;

    public ThreatRepository(NetworkOptimizerDbContext context, ILogger<ThreatRepository> logger)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public void SetNoiseFilters(List<ThreatNoiseFilter> filters)
    {
        _noiseFilters = filters;
    }

    public void SetSeverityFilter(int[]? severities)
    {
        _severityFilter = severities;
    }

    /// <summary>
    /// Build a base query for the time range with noise and severity filters applied.
    /// </summary>
    private IQueryable<ThreatEvent> BaseQuery(DateTime from, DateTime to)
    {
        var query = _context.ThreatEvents
            .AsNoTracking()
            .Where(e => e.Timestamp >= from && e.Timestamp <= to);

        query = ApplyNoiseFilters(query);

        if (_severityFilter is { Length: > 0 })
            query = query.Where(e => _severityFilter.Contains(e.Severity));

        return query;
    }

    /// <summary>
    /// WAF events in the range, with no noise or severity filter. The noise filters describe IPS
    /// flows: "my phone, port 443" hid every WAF event from that phone. Any WAF filter is its own.
    /// </summary>
    private IQueryable<ThreatEvent> WafQuery(DateTime from, DateTime to) =>
        _context.ThreatEvents
            .AsNoTracking()
            .Where(e => e.Timestamp >= from && e.Timestamp <= to && e.EventSource == EventSource.Waf);

    /// <summary>
    /// Apply noise filter exclusions to an IQueryable. Each filter adds a WHERE clause
    /// that excludes events matching all non-null filter fields.
    /// Supports CIDR notation (e.g. "10.0.0.0/8") for /8, /16, /24 subnets.
    /// </summary>
    private IQueryable<ThreatEvent> ApplyNoiseFilters(IQueryable<ThreatEvent> query)
    {
        foreach (var f in _noiseFilters)
        {
            var srcIp = f.SourceIp;
            var dstIp = f.DestIp;
            var dstPort = f.DestPort;
            var srcPrefix = ToCidrPrefix(srcIp);
            var dstPrefix = ToCidrPrefix(dstIp);
            var srcIsExact = srcIp != null && srcPrefix == null;
            var dstIsExact = dstIp != null && dstPrefix == null;
            var srcIsCidr = srcPrefix != null;
            var dstIsCidr = dstPrefix != null;

            // Build the exclusion using De Morgan's: keep if ANY condition doesn't match.
            // For CIDR, use StartsWith (translates to LIKE in SQLite).
            if (srcIp != null && dstIp != null && dstPort != null)
            {
                if (srcIsCidr && dstIsCidr)
                    query = query.Where(e => !e.SourceIp.StartsWith(srcPrefix!) || !e.DestIp.StartsWith(dstPrefix!) || e.DestPort != dstPort);
                else if (srcIsCidr)
                    query = query.Where(e => !e.SourceIp.StartsWith(srcPrefix!) || e.DestIp != dstIp || e.DestPort != dstPort);
                else if (dstIsCidr)
                    query = query.Where(e => e.SourceIp != srcIp || !e.DestIp.StartsWith(dstPrefix!) || e.DestPort != dstPort);
                else
                    query = query.Where(e => e.SourceIp != srcIp || e.DestIp != dstIp || e.DestPort != dstPort);
            }
            else if (srcIp != null && dstIp != null)
            {
                if (srcIsCidr && dstIsCidr)
                    query = query.Where(e => !e.SourceIp.StartsWith(srcPrefix!) || !e.DestIp.StartsWith(dstPrefix!));
                else if (srcIsCidr)
                    query = query.Where(e => !e.SourceIp.StartsWith(srcPrefix!) || e.DestIp != dstIp);
                else if (dstIsCidr)
                    query = query.Where(e => e.SourceIp != srcIp || !e.DestIp.StartsWith(dstPrefix!));
                else
                    query = query.Where(e => e.SourceIp != srcIp || e.DestIp != dstIp);
            }
            else if (srcIp != null && dstPort != null)
            {
                if (srcIsCidr)
                    query = query.Where(e => !e.SourceIp.StartsWith(srcPrefix!) || e.DestPort != dstPort);
                else
                    query = query.Where(e => e.SourceIp != srcIp || e.DestPort != dstPort);
            }
            else if (dstIp != null && dstPort != null)
            {
                if (dstIsCidr)
                    query = query.Where(e => !e.DestIp.StartsWith(dstPrefix!) || e.DestPort != dstPort);
                else
                    query = query.Where(e => e.DestIp != dstIp || e.DestPort != dstPort);
            }
            else if (srcIp != null)
            {
                if (srcIsCidr)
                    query = query.Where(e => !e.SourceIp.StartsWith(srcPrefix!));
                else
                    query = query.Where(e => e.SourceIp != srcIp);
            }
            else if (dstIp != null)
            {
                if (dstIsCidr)
                    query = query.Where(e => !e.DestIp.StartsWith(dstPrefix!));
                else
                    query = query.Where(e => e.DestIp != dstIp);
            }
            else if (dstPort != null)
                query = query.Where(e => e.DestPort != dstPort);
        }

        return query;
    }

    /// <summary>
    /// Build a SQL noise filter WHERE clause for raw SQL queries.
    /// Returns empty string if no filters active. Supports CIDR notation.
    /// </summary>
    private string BuildNoiseFilterSql(out List<object> parameters)
    {
        parameters = [];
        if (_noiseFilters.Count == 0) return "";

        var clauses = new List<string>();
        foreach (var f in _noiseFilters)
        {
            var parts = new List<string>();
            if (f.SourceIp != null)
            {
                var prefix = ToCidrPrefix(f.SourceIp);
                if (prefix != null)
                {
                    // CIDR: use NOT LIKE 'prefix%' (manually constructed, prefix is validated)
                    parts.Add($"SourceIp NOT LIKE '{prefix}%'");
                }
                else
                {
                    parts.Add($"SourceIp != {{{parameters.Count}}}");
                    parameters.Add(f.SourceIp);
                }
            }
            if (f.DestIp != null)
            {
                var prefix = ToCidrPrefix(f.DestIp);
                if (prefix != null)
                {
                    parts.Add($"DestIp NOT LIKE '{prefix}%'");
                }
                else
                {
                    parts.Add($"DestIp != {{{parameters.Count}}}");
                    parameters.Add(f.DestIp);
                }
            }
            if (f.DestPort != null) { parts.Add($"DestPort != {{{parameters.Count}}}"); parameters.Add(f.DestPort); }

            if (parts.Count > 0)
                clauses.Add($"({string.Join(" OR ", parts)})");
        }

        return clauses.Count > 0 ? " AND " + string.Join(" AND ", clauses) : "";
    }

    private static string? ToCidrPrefix(string? value) => NetworkUtilities.GetCidrLikePrefix(value);

    /// <summary>
    /// Build a SQL severity filter clause for raw SQL queries.
    /// Uses literal integers (safe - no user input, only internal int values).
    /// </summary>
    private string BuildSeverityFilterSql()
    {
        if (_severityFilter is not { Length: > 0 }) return "";
        var values = string.Join(",", _severityFilter);
        return $" AND Severity IN ({values})";
    }

    #region Threat Events

    public async Task SaveEventsAsync(List<ThreatEvent> events, CancellationToken cancellationToken = default)
    {
        if (events.Count == 0) return;

        try
        {
            // Get existing InnerAlertIds to skip duplicates
            var newAlertIds = events.Select(e => e.InnerAlertId).ToHashSet();
            var existingIds = await _context.ThreatEvents
                .Where(e => newAlertIds.Contains(e.InnerAlertId))
                .Select(e => e.InnerAlertId)
                .ToHashSetAsync(cancellationToken);

            var newEvents = events
                .Where(e => !existingIds.Contains(e.InnerAlertId))
                .DistinctBy(e => e.InnerAlertId)
                .ToList();
            if (newEvents.Count == 0)
            {
                _logger.LogDebug("All {Count} events already exist, skipping", events.Count);
                return;
            }

            _context.ThreatEvents.AddRange(newEvents);
            await _context.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Saved {New} new threat events ({Skipped} duplicates skipped)",
                newEvents.Count, events.Count - newEvents.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save {Count} threat events", events.Count);
            throw;
        }
    }

    public async Task<List<ThreatEvent>> GetEventsAsync(DateTime from, DateTime to,
        string? sourceIp = null, int? destPort = null, KillChainStage? stage = null,
        int limit = 1000, CancellationToken cancellationToken = default)
    {
        try
        {
            var query = BaseQuery(from, to);

            if (!string.IsNullOrEmpty(sourceIp))
                query = query.Where(e => e.SourceIp == sourceIp);
            if (destPort.HasValue)
                query = query.Where(e => e.DestPort == destPort.Value);
            if (stage.HasValue)
                query = query.Where(e => e.KillChainStage == stage.Value);

            return await query
                .OrderByDescending(e => e.Timestamp)
                .Take(limit)
                .ToListAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get threat events");
            throw;
        }
    }

    public async Task<ThreatSummary> GetThreatSummaryAsync(DateTime from, DateTime to,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // One pass over the range: four separate counts scan it four times.
            var row = await BaseQuery(from, to)
                .GroupBy(e => 1)
                .Select(g => new
                {
                    Total = g.Sum(e => e.Occurrences),
                    Blocked = g.Sum(e => e.Action == ThreatAction.Blocked ? e.Occurrences : 0),
                    UniqueSources = g.Select(e => e.SourceIp).Distinct().Count(),
                    UniquePorts = g.Select(e => e.DestPort).Distinct().Count()
                })
                .FirstOrDefaultAsync(cancellationToken);

            if (row == null) return new ThreatSummary();
            return new ThreatSummary
            {
                TotalEvents = row.Total,
                BlockedCount = row.Blocked,
                DetectedCount = row.Total - row.Blocked,
                UniqueSourceIps = row.UniqueSources,
                UniqueDestPorts = row.UniquePorts
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get threat summary");
            throw;
        }
    }

    public async Task<List<SourceIpSummary>> GetTopSourcesAsync(DateTime from, DateTime to,
        int count = 10, CancellationToken cancellationToken = default)
    {
        try
        {
            return await BaseQuery(from, to)
                .GroupBy(e => e.SourceIp)
                .Select(g => new SourceIpSummary
                {
                    SourceIp = g.Key,
                    EventCount = g.Sum(e => e.Occurrences),
                    CountryCode = g.First().CountryCode,
                    City = g.First().City,
                    Asn = g.First().Asn,
                    AsnOrg = g.First().AsnOrg,
                    MaxSeverity = g.Max(e => e.Severity)
                })
                .OrderByDescending(s => s.EventCount)
                .Take(count)
                .ToListAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get top threat sources");
            throw;
        }
    }

    public async Task<List<SourceIpSummary>> GetSourcesByCategoryAsync(DateTime from, DateTime to,
        ThreatFilterCategory category, int count = 20, CancellationToken cancellationToken = default)
    {
        try
        {
            // Load enabled filters of this category (bypasses _noiseFilters which would
            // exclude them - we want to surface exactly these source IPs).
            var filters = await _context.ThreatNoiseFilters
                .AsNoTracking()
                .Where(f => f.Enabled && f.Category == category && f.SourceIp != null)
                .ToListAsync(cancellationToken);

            if (filters.Count == 0)
                return new List<SourceIpSummary>();

            // Partition filter source IPs into exact matches and CIDR prefixes so the
            // query can OR them in a single Where clause (translates to a small set
            // of OR conditions on real providers and works on the in-memory provider).
            var exactIps = filters
                .Where(f => f.SourceIp != null && !f.SourceIp.Contains('/'))
                .Select(f => f.SourceIp!)
                .Distinct()
                .ToList();

            var cidrPrefixes = filters
                .Select(f => ToCidrPrefix(f.SourceIp))
                .Where(p => p != null)
                .Select(p => p!)
                .Distinct()
                .ToList();

            if (exactIps.Count == 0 && cidrPrefixes.Count == 0)
                return new List<SourceIpSummary>();

            // Build a base query that does NOT apply noise filtering (the whole point
            // is to surface what was suppressed). Severity filter still applies if set.
            var baseQ = _context.ThreatEvents
                .AsNoTracking()
                .Where(e => e.Timestamp >= from && e.Timestamp <= to);

            if (_severityFilter is { Length: > 0 })
                baseQ = baseQ.Where(e => _severityFilter.Contains(e.Severity));

            // Build one sub-query per match shape (exact IPs in one Contains, then one
            // Where per CIDR prefix) and Union them. cidrPrefixes.Any(p => e.SourceIp.StartsWith(p))
            // would be more concise but the EF Core InMemory provider used by tests cannot
            // translate that lambda pattern; per-prefix Union works on both InMemory and SQL.
            var queries = new List<IQueryable<ThreatEvent>>();
            if (exactIps.Count > 0)
                queries.Add(baseQ.Where(e => exactIps.Contains(e.SourceIp)));
            foreach (var prefix in cidrPrefixes)
            {
                var p = prefix; // capture per loop iteration
                queries.Add(baseQ.Where(e => e.SourceIp.StartsWith(p)));
            }

            var matched = queries.Aggregate((a, b) => a.Union(b));

            var rows = await matched
                .GroupBy(e => e.SourceIp)
                .Select(g => new
                {
                    SourceIp = g.Key,
                    EventCount = g.Sum(e => e.Occurrences),
                    CountryCode = g.First().CountryCode,
                    City = g.First().City,
                    Asn = g.First().Asn,
                    AsnOrg = g.First().AsnOrg,
                    MaxSeverity = g.Max(e => e.Severity)
                })
                .OrderByDescending(s => s.EventCount)
                .Take(count)
                .ToListAsync(cancellationToken);

            // Attach the filter's label to each source by re-matching the IP locally.
            // Exact-match filters take precedence over CIDR matches when both apply.
            return rows.Select(r =>
            {
                var label = filters
                    .Where(f => f.Matches(r.SourceIp, null, null))
                    .OrderBy(f => f.SourceIp != null && f.SourceIp.Contains('/') ? 1 : 0)
                    .Select(f => f.Label)
                    .FirstOrDefault(l => !string.IsNullOrEmpty(l));

                return new SourceIpSummary
                {
                    SourceIp = r.SourceIp,
                    EventCount = r.EventCount,
                    CountryCode = r.CountryCode,
                    City = r.City,
                    Asn = r.Asn,
                    AsnOrg = r.AsnOrg,
                    MaxSeverity = r.MaxSeverity,
                    Label = label,
                    MatchedFilterCategory = category
                };
            }).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get sources by category {Category}", category);
            throw;
        }
    }

    public async Task<List<TargetPortSummary>> GetTopTargetedPortsAsync(DateTime from, DateTime to,
        int count = 10, CancellationToken cancellationToken = default)
    {
        try
        {
            // Group by (port, protocol) so non-port protocols (ICMP, GRE, etc.)
            // that all share port 0 get separate rows instead of being lumped together
            var top = await BaseQuery(from, to)
                .GroupBy(e => new { e.DestPort, e.Protocol })
                .Select(g => new TargetPortSummary
                {
                    Port = g.Key.DestPort,
                    EventCount = g.Sum(e => e.Occurrences),
                    UniqueSourceIps = g.Select(e => e.SourceIp).Distinct().Count(),
                    Protocol = g.Key.Protocol
                })
                .OrderByDescending(s => s.EventCount)
                .Take(count)
                .ToListAsync(cancellationToken);
            if (top.Count == 0) return top;

            // Top signature for the shown rows only. Never a per-group subquery: it rescans the range for every port.
            var ports = top.Select(t => t.Port).Distinct().ToList();
            var signatures = await BaseQuery(from, to)
                .Where(e => ports.Contains(e.DestPort))
                .GroupBy(e => new { e.DestPort, e.Protocol, e.SignatureName })
                .Select(g => new { g.Key.DestPort, g.Key.Protocol, g.Key.SignatureName, Count = g.Sum(e => e.Occurrences) })
                .ToListAsync(cancellationToken);
            var topSignature = signatures
                .GroupBy(s => (s.DestPort, s.Protocol))
                .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.Count)
                    .ThenBy(s => s.SignatureName, StringComparer.Ordinal).First().SignatureName);
            return top
                .Select(t => t with { TopSignature = topSignature.GetValueOrDefault((t.Port, t.Protocol ?? "")) ?? "" })
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get top targeted ports");
            throw;
        }
    }

    public async Task<Dictionary<string, int>> GetCountryDistributionAsync(DateTime from, DateTime to,
        ThreatAction? actionFilter = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var query = BaseQuery(from, to).Where(e => e.CountryCode != null);
            if (actionFilter.HasValue)
                query = query.Where(e => e.Action == actionFilter.Value);
            return await query
                .GroupBy(e => e.CountryCode!)
                .Select(g => new { Country = g.Key, Count = g.Sum(e => e.Occurrences) })
                .ToDictionaryAsync(g => g.Country, g => g.Count, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get country distribution");
            throw;
        }
    }

    public async Task<List<TimelineBucket>> GetTimelineAsync(DateTime from, DateTime to,
        int bucketMinutes = 60, CancellationToken cancellationToken = default)
    {
        try
        {
            // Use raw SQL with strftime for server-side time truncation (avoids loading all events into memory)
            var noiseFilterSql = BuildNoiseFilterSql(out var extraParams);
            var severityFilterSql = BuildSeverityFilterSql();
            var allParams = new List<object> { from, to };
            // Offset parameter indices in the noise filter SQL by 2 (for from/to)
            // Iterate backwards so {1} doesn't match inside {10}, {11}, etc.
            var offsetFilterSql = noiseFilterSql;
            for (var i = extraParams.Count - 1; i >= 0; i--)
                offsetFilterSql = offsetFilterSql.Replace($"{{{i}}}", $"{{{i + 2}}}");
            allParams.AddRange(extraParams);

            // Bucket expression: for 60min use hour truncation, otherwise use integer division
            // to snap minutes to the nearest bucket boundary.
            // bucketMinutes is a compile-time constant (not user input) so safe to interpolate.
            var bucketExpr = bucketMinutes >= 60
                ? "strftime('%Y-%m-%d %H:00:00', Timestamp)"
                : $"strftime('%Y-%m-%d %H:', Timestamp) || printf('%02d', (CAST(strftime('%M', Timestamp) AS INTEGER) / {bucketMinutes}) * {bucketMinutes}) || ':00'";

            // All dynamic values use parameterized {N} placeholders - safe from injection
#pragma warning disable EF1002
            var buckets = await _context.Database
                .SqlQueryRaw<TimelineBucketRaw>(
                    $$"""
                    SELECT {{bucketExpr}} AS HourStr,
                           SUM(CASE WHEN Severity = 1 THEN Occurrences ELSE 0 END) AS Severity1,
                           SUM(CASE WHEN Severity = 2 THEN Occurrences ELSE 0 END) AS Severity2,
                           SUM(CASE WHEN Severity = 3 THEN Occurrences ELSE 0 END) AS Severity3,
                           SUM(CASE WHEN Severity = 4 THEN Occurrences ELSE 0 END) AS Severity4,
                           SUM(CASE WHEN Severity = 5 THEN Occurrences ELSE 0 END) AS Severity5,
                           SUM(Occurrences) AS Total
                    FROM ThreatEvents
                    WHERE Timestamp >= {0} AND Timestamp <= {1}{{offsetFilterSql}}{{severityFilterSql}}
                    GROUP BY {{bucketExpr}}
                    ORDER BY HourStr
                    """, allParams.ToArray())
                .ToListAsync(cancellationToken);
#pragma warning restore EF1002

            return buckets.Select(b => new TimelineBucket
            {
                Hour = DateTime.TryParse(b.HourStr, out var h) ? DateTime.SpecifyKind(h, DateTimeKind.Utc) : DateTime.MinValue,
                Severity1 = b.Severity1,
                Severity2 = b.Severity2,
                Severity3 = b.Severity3,
                Severity4 = b.Severity4,
                Severity5 = b.Severity5,
                Total = b.Total
            }).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get threat timeline");
            throw;
        }
    }

    public async Task<Dictionary<KillChainStage, int>> GetKillChainDistributionAsync(DateTime from, DateTime to,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var results = await BaseQuery(from, to)
                .GroupBy(e => e.KillChainStage)
                .Select(g => new { Stage = g.Key, Count = g.Sum(e => e.Occurrences) })
                .ToListAsync(cancellationToken);

            return results.ToDictionary(r => r.Stage, r => r.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get kill chain distribution");
            throw;
        }
    }

    public async Task<List<SearchResultEntry>> SearchIpsAsync(DateTime from, DateTime to,
        string? ipExact = null, string? ipPrefix = null, string? countryCode = null,
        int? asnNumber = null, string? asnOrgLike = null, int limit = 200,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var baseQ = BaseQuery(from, to);

            // --- Source IPs grouped ---
            IQueryable<ThreatEvent> srcQuery;
            IQueryable<ThreatEvent> dstQuery;

            // IP searches match on SourceIp OR DestIp - need two GROUP BYs to detect role.
            // Country/ASN searches match on event-level geo fields (which describe the source IP),
            // so only group by SourceIp - the dest IPs in those events are unrelated to the query.
            var ipSearch = false;

            if (ipExact != null)
            {
                srcQuery = baseQ.Where(e => e.SourceIp == ipExact);
                dstQuery = baseQ.Where(e => e.DestIp == ipExact);
                ipSearch = true;
            }
            else if (ipPrefix != null)
            {
                srcQuery = baseQ.Where(e => e.SourceIp.StartsWith(ipPrefix));
                dstQuery = baseQ.Where(e => e.DestIp.StartsWith(ipPrefix));
                ipSearch = true;
            }
            else if (countryCode != null)
            {
                srcQuery = baseQ.Where(e => e.CountryCode == countryCode);
                dstQuery = srcQuery; // unused
            }
            else if (asnNumber != null)
            {
                srcQuery = baseQ.Where(e => e.Asn == asnNumber);
                dstQuery = srcQuery;
            }
            else if (asnOrgLike != null)
            {
                // SQLite's instr() (used by Contains) is case-sensitive; use lower() for case-insensitive match
                var lowerOrg = asnOrgLike.ToLowerInvariant();
                srcQuery = baseQ.Where(e => e.AsnOrg != null && e.AsnOrg.ToLower().Contains(lowerOrg));
                dstQuery = srcQuery;
            }
            else
            {
                return [];
            }

            var sourceGroups = await srcQuery
                .GroupBy(e => e.SourceIp)
                .Select(g => new { Ip = g.Key, Count = g.Sum(e => e.Occurrences), MaxSev = g.Max(e => e.Severity) })
                .OrderByDescending(g => g.Count)
                .Take(limit)
                .ToListAsync(cancellationToken);

            if (!ipSearch)
            {
                // Country/ASN: source IPs only, all marked as "Source"
                return sourceGroups.Select(g => new SearchResultEntry
                {
                    Ip = g.Ip,
                    EventCount = g.Count,
                    AsSourceCount = g.Count,
                    MaxSeverity = g.MaxSev,
                    Role = "Source"
                }).ToList();
            }

            var destGroups = await dstQuery
                .GroupBy(e => e.DestIp)
                .Select(g => new { Ip = g.Key, Count = g.Sum(e => e.Occurrences), MaxSev = g.Max(e => e.Severity) })
                .OrderByDescending(g => g.Count)
                .Take(limit)
                .ToListAsync(cancellationToken);

            // Merge into SearchResultEntry with role detection
            var srcDict = sourceGroups.ToDictionary(g => g.Ip, g => (g.Count, g.MaxSev));
            var dstDict = destGroups.ToDictionary(g => g.Ip, g => (g.Count, g.MaxSev));
            var allIps = srcDict.Keys.Union(dstDict.Keys);

            var results = new List<SearchResultEntry>();
            foreach (var ip in allIps)
            {
                var hasSrc = srcDict.TryGetValue(ip, out var src);
                var hasDst = dstDict.TryGetValue(ip, out var dst);
                var role = hasSrc && hasDst ? "Both" : hasSrc ? "Source" : "Destination";
                results.Add(new SearchResultEntry
                {
                    Ip = ip,
                    AsSourceCount = hasSrc ? src.Count : 0,
                    AsDestCount = hasDst ? dst.Count : 0,
                    EventCount = (hasSrc ? src.Count : 0) + (hasDst ? dst.Count : 0),
                    MaxSeverity = Math.Max(hasSrc ? src.MaxSev : 0, hasDst ? dst.MaxSev : 0),
                    Role = role
                });
            }

            return results.OrderByDescending(r => r.EventCount).Take(limit).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to search IPs");
            throw;
        }
    }

    public async Task<List<SearchResultEntry>> GetTopDestinationIpsAsync(DateTime from, DateTime to,
        int limit = 500, CancellationToken cancellationToken = default)
    {
        try
        {
            return await BaseQuery(from, to)
                .GroupBy(e => e.DestIp)
                .Select(g => new SearchResultEntry
                {
                    Ip = g.Key,
                    EventCount = g.Sum(e => e.Occurrences),
                    AsDestCount = g.Sum(e => e.Occurrences),
                    MaxSeverity = g.Max(e => e.Severity),
                    Role = "Destination"
                })
                .OrderByDescending(r => r.EventCount)
                .Take(limit)
                .ToListAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get top destination IPs");
            throw;
        }
    }

    public async Task<List<ThreatEvent>> GetEventsByIpAsync(string ip, DateTime from, DateTime to,
        int limit = 5000, CancellationToken cancellationToken = default)
    {
        try
        {
            // Never one query with SourceIp OR DestIp: SQLite then reads every match from both indexes and sorts
            // them all to keep the newest, which for a chatty address is the whole table. Each side stops at the limit.
            var bySource = await ApplyNoiseFilters(_context.ThreatEvents.AsNoTracking()
                    .Where(e => e.SourceIp == ip && e.Timestamp >= from && e.Timestamp <= to))
                .OrderByDescending(e => e.Timestamp)
                .Take(limit)
                .ToListAsync(cancellationToken);
            var byDest = await ApplyNoiseFilters(_context.ThreatEvents.AsNoTracking()
                    .Where(e => e.DestIp == ip && e.Timestamp >= from && e.Timestamp <= to))
                .OrderByDescending(e => e.Timestamp)
                .Take(limit)
                .ToListAsync(cancellationToken);
            return bySource.Concat(byDest)
                .DistinctBy(e => e.Id)
                .OrderByDescending(e => e.Timestamp)
                .ThenByDescending(e => e.Id)
                .Take(limit)
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get events for IP {Ip}", ip);
            throw;
        }
    }

    public async Task<List<ThreatEvent>> GetEventsByPortAsync(int port, DateTime from, DateTime to,
        int limit = 5000, CancellationToken cancellationToken = default)
    {
        try
        {
            return await ApplyNoiseFilters(
                _context.ThreatEvents
                    .AsNoTracking()
                    .Where(e => e.DestPort == port && e.Timestamp >= from && e.Timestamp <= to))
                .OrderByDescending(e => e.Timestamp)
                .Take(limit)
                .ToListAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get events for port {Port}", port);
            throw;
        }
    }

    public async Task<List<ThreatEvent>> GetEventsByProtocolAsync(string protocol, DateTime from, DateTime to,
        int limit = 5000, CancellationToken cancellationToken = default)
    {
        try
        {
            return await ApplyNoiseFilters(
                _context.ThreatEvents
                    .AsNoTracking()
                    .Where(e => e.Protocol == protocol && e.Timestamp >= from && e.Timestamp <= to))
                .OrderByDescending(e => e.Timestamp)
                .Take(limit)
                .ToListAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get events for protocol {Protocol}", protocol);
            throw;
        }
    }

    public async Task<int> GetThreatCountByPortAsync(int port, DateTime from, DateTime to,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _context.ThreatEvents
                .Where(e => e.DestPort == port && e.Timestamp >= from && e.Timestamp <= to)
                .SumAsync(e => e.Occurrences, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get threat count for port {Port}", port);
            throw;
        }
    }

    public async Task<Dictionary<int, int>> GetThreatCountsByPortAsync(DateTime from, DateTime to,
        bool incomingOnly = false, CancellationToken cancellationToken = default)
    {
        try
        {
            var query = BaseQuery(from, to);
            if (incomingOnly)
                query = query.Where(e => e.Direction == null || e.Direction.ToLower() == "incoming");

            var results = await query
                .GroupBy(e => e.DestPort)
                .Select(g => new { Port = g.Key, Count = g.Sum(e => e.Occurrences) })
                .ToListAsync(cancellationToken);

            return results.ToDictionary(r => r.Port, r => r.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get threat counts by port");
            throw;
        }
    }

    public async Task PurgeOldEventsAsync(DateTime before, CancellationToken cancellationToken = default)
    {
        try
        {
            var count = await _context.ThreatEvents
                .Where(e => e.Timestamp < before)
                .ExecuteDeleteAsync(cancellationToken);

            if (count > 0)
                _logger.LogInformation("Purged {Count} old threat events before {Before}", count, before);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to purge old threat events");
            throw;
        }
    }

    public async Task<ThreatCompactionResult> CompactEventsAsync(DateTime before, DateTime? from = null,
        TimeSpan? budget = null, CancellationToken cancellationToken = default)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        // Whole hours only, so the cutoff never splits an hour between two runs.
        before = StartOfHour(before);
        var cursor = from is { } resume ? StartOfHour(resume) : await _context.ThreatEvents
            .Where(e => e.EventSource == EventSource.TrafficFlow && e.Timestamp < before)
            .Select(e => (DateTime?)e.Timestamp).MinAsync(cancellationToken) is { } oldest ? StartOfHour(oldest) : before;

        // Outside WAL a commit blocks every reader, so batches stay small enough that a page load barely waits.
        var journal = await _context.Database.SqlQueryRaw<string>("SELECT journal_mode AS Value FROM pragma_journal_mode")
            .SingleAsync(cancellationToken);
        var batchRows = journal.Equals("wal", StringComparison.OrdinalIgnoreCase)
            ? CompactionBatchRows : Math.Min(CompactionBatchRows, NonWalBatchRows);

        var result = new ThreatCompactionResult();
        while (cursor < before)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (started.Elapsed >= budget) return result with { ResumeFrom = cursor };

            // A batch ends at the hour after the row batchRows on, found on the Timestamp index.
            var nth = await _context.ThreatEvents
                .Where(e => e.Timestamp >= cursor && e.Timestamp < before)
                .OrderBy(e => e.Timestamp).Skip(batchRows)
                .Select(e => (DateTime?)e.Timestamp).FirstOrDefaultAsync(cancellationToken);
            var end = nth is { } n && StartOfHour(n).AddHours(1) < before ? StartOfHour(n).AddHours(1) : before;

            var (folded, kept) = await FoldBatchAsync(cursor, end, cancellationToken);
            result = result with { RowsBefore = result.RowsBefore + folded, RowsAfter = result.RowsAfter + kept, Batches = result.Batches + 1 };
            cursor = end;
        }
        return result;
    }

    /// <summary>
    /// Rows per compaction transaction: about half a second of write lock on a server. Never one transaction per
    /// hour: each rewrites the scattered index pages it touches, which wrote 30 times the database's size.
    /// </summary>
    internal int CompactionBatchRows { get; init; } = 20_000;

    /// <summary>Rows per compaction transaction outside WAL (FUSE and network filesystems), where readers wait too.</summary>
    internal int NonWalBatchRows { get; init; } = 5_000;

    private static DateTime StartOfHour(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Folds each hour's same-key Traffic Flow rows in [start, end) into the earliest row of the key, in one
    /// transaction of set-based statements. Never per-row statements from .NET: they cost 20 ms of CPU a row.
    /// </summary>
    private async Task<(int Folded, int Kept)> FoldBatchAsync(DateTime start, DateTime end, CancellationToken ct)
    {
        // The key mirrors the hourly fold: SQLite partitions NULLs together. A server source port stays in it, since
        // Attack Sequences drops UDP from a server port as a late reply; any other source port folds to 0.
        var sourcePort = $"CASE WHEN SourcePort IN ({string.Join(",", FlowInterestFilter.ServerPorts.Order())}) THEN SourcePort ELSE 0 END";
        var key = $"strftime('%Y-%m-%d %H', Timestamp), SourceIp, DestIp, DestPort, Protocol, Action, SignatureId, SignatureName, " +
                  $"Category, Severity, KillChainStage, Domain, Direction, Service, PatternId, {sourcePort}";

        await using var tx = await _context.Database.BeginTransactionAsync(ct);
#pragma warning disable EF1002 // Interpolated text is the fixed key and constant ports; values are parameters.
        await _context.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS temp.ThreatFold", ct);
        await _context.Database.ExecuteSqlRawAsync(
            $$"""
            CREATE TEMP TABLE ThreatFold AS
            SELECT * FROM (
                SELECT Id, row_number() OVER ordered AS Rn, count(*) OVER keyed AS N,
                    max(coalesce(LastSeen, Timestamp)) OVER keyed AS Last, sum(Occurrences) OVER keyed AS Occ,
                    sum(BytesTotal) OVER keyed AS Bytes, {{sourcePort}} AS Port
                FROM ThreatEvents
                WHERE EventSource = {{(int)EventSource.TrafficFlow}} AND Timestamp >= {0} AND Timestamp < {1}
                WINDOW keyed AS (PARTITION BY {{key}}), ordered AS (PARTITION BY {{key}} ORDER BY Timestamp, Id))
            WHERE N > 1
            """, new object[] { start, end }, ct);
#pragma warning restore EF1002
        var counts = await _context.Database.SqlQueryRaw<FoldCounts>(
            "SELECT count(*) AS Folded, coalesce(sum(Rn = 1), 0) AS Kept FROM temp.ThreatFold").SingleAsync(ct);
        await _context.Database.ExecuteSqlRawAsync(
            """
            UPDATE ThreatEvents SET LastSeen = f.Last, Occurrences = f.Occ, BytesTotal = f.Bytes, FlowDurationMs = NULL,
                SourcePort = f.Port
            FROM temp.ThreatFold AS f WHERE f.Id = ThreatEvents.Id AND f.Rn = 1
            """, ct);
        await _context.Database.ExecuteSqlRawAsync(
            "DELETE FROM ThreatEvents WHERE Id IN (SELECT Id FROM temp.ThreatFold WHERE Rn > 1)", ct);
        await _context.Database.ExecuteSqlRawAsync("DROP TABLE temp.ThreatFold", ct);
        await tx.CommitAsync(ct);
        return (counts.Folded, counts.Kept);
    }

    private sealed class FoldCounts
    {
        public int Folded { get; set; }
        public int Kept { get; set; }
    }

    public async Task<int> BackfillGeoDataAsync(Action<List<ThreatEvent>> enrichAction,
        int batchSize = 1000, CancellationToken cancellationToken = default)
    {
        try
        {
            // Pick events that have not yet been processed by the enrichment service.
            // Pre-fix events (where GeoEnriched defaults to false) get a one-time pass;
            // RFC1918 sources will end up with null source geo, which is correct.
            var events = await _context.ThreatEvents
                .Where(e => !e.GeoEnriched)
                .OrderByDescending(e => e.Timestamp)
                .Take(batchSize)
                .ToListAsync(cancellationToken);

            if (events.Count == 0) return 0;

            enrichAction(events);
            await _context.SaveChangesAsync(cancellationToken);
            return events.Count;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to backfill geo data");
            return 0;
        }
    }

    #endregion

    public Task<bool> HasEventAsync(string sourceIp, string destIp, DateTime from, DateTime to, EventSource? eventSource = null,
        string? category = null, string? idPrefix = null, CancellationToken cancellationToken = default) =>
        _context.ThreatEvents.AsNoTracking().AnyAsync(e => e.SourceIp == sourceIp && e.DestIp == destIp
            && e.Timestamp >= from && e.Timestamp <= to
            && (eventSource == null || e.EventSource == eventSource)
            && (category == null || e.Category == category)
            && (idPrefix == null || e.InnerAlertId.StartsWith(idPrefix)), cancellationToken);

    public async Task<List<PublicListContactSummary>> GetPublicListContactsAsync(DateTime from, DateTime to, int limit = 50,
        CancellationToken cancellationToken = default)
    {
        const string listContact = NetworkOptimizer.Threats.Blocking.PublicListContact.Category;
        var rows = await BaseQuery(from, to)
            .Where(e => e.Category == listContact)
            .GroupBy(e => new { e.SourceIp, e.DestIp, e.Action, e.SignatureName })
            .Select(g => new { g.Key.SourceIp, g.Key.DestIp, g.Key.Action, g.Key.SignatureName, Count = g.Sum(e => e.Occurrences), Last = g.Max(e => e.LastSeen ?? e.Timestamp) })
            .ToListAsync(cancellationToken);
        return rows
            .Select(r => new PublicListContactSummary(r.SourceIp, r.DestIp,
                NetworkOptimizer.Threats.Blocking.PublicListContact.ListName(r.SignatureName),
                r.Action != ThreatAction.Blocked, r.Count, r.Last))
            .OrderByDescending(r => r.Connected).ThenByDescending(r => r.LastSeen)
            .Take(limit)
            .ToList();
    }

    public async Task<List<PublicListDropSummary>> GetPublicListDropsAsync(DateTime from, DateTime to, int limit = 200,
        CancellationToken cancellationToken = default)
    {
        const string listContact = NetworkOptimizer.Threats.Blocking.PublicListContact.Category;
        var rows = await BaseQuery(from, to)
            .Where(e => e.Category == listContact && e.Action == ThreatAction.Blocked)
            .GroupBy(e => new { e.SourceIp, e.DestIp, e.Protocol, e.DestPort, e.SignatureName })
            .Select(g => new { g.Key.SourceIp, g.Key.DestIp, g.Key.Protocol, g.Key.DestPort, g.Key.SignatureName, Count = g.Sum(e => e.Occurrences), Last = g.Max(e => e.LastSeen ?? e.Timestamp) })
            .OrderByDescending(r => r.Last)
            .Take(limit)
            .ToListAsync(cancellationToken);
        return rows
            .Select(r => new PublicListDropSummary(r.SourceIp, r.DestIp, r.Protocol, r.DestPort,
                NetworkOptimizer.Threats.Blocking.PublicListContact.ListName(r.SignatureName), r.Count, r.Last))
            .ToList();
    }

    #region Attack Sequences

    public async Task<List<AttackSequence>> GetAttackSequencesAsync(DateTime from, DateTime to,
        int limit = 50, CancellationToken cancellationToken = default)
    {
        try
        {
            // UDP from a server port to an ephemeral port is a late QUIC/DNS/NTP reply the gateway dropped
            // after forgetting the connection. Without a handshake it probes nothing, so it never forms a
            // chain; it stays in the timeline, and DDoS detection still counts it.
            var serverPorts = NetworkOptimizer.Threats.Analysis.FlowInterestFilter.ServerPorts.ToArray();
            const int ephemeralFloor = NetworkOptimizer.Threats.Analysis.FlowInterestFilter.EphemeralPortFloor;
            // A public block list contact alerts on its own; paired with a device's ordinary traffic it would
            // read as a chain that is not one.
            const string listContact = NetworkOptimizer.Threats.Blocking.PublicListContact.Category;
            IQueryable<ThreatEvent> ChainEvents() => BaseQuery(from, to)
                .Where(e => !(e.Protocol.ToUpper() == "UDP" && serverPorts.Contains(e.SourcePort) && e.DestPort >= ephemeralFloor))
                .Where(e => e.Category != listContact);

            // Step 1: Find source IPs with 2+ distinct kill chain stages (SQL-side filtering)
            var candidateIps = await ChainEvents()
                .GroupBy(e => e.SourceIp)
                .Where(g => g.Select(e => e.KillChainStage).Distinct().Count() >= 2)
                .OrderByDescending(g => g.Max(e => e.LastSeen ?? e.Timestamp))
                .Take(limit)
                .Select(g => g.Key)
                .ToListAsync(cancellationToken);

            if (candidateIps.Count == 0) return [];

            // Step 2: Load only events for those IPs (bounded set)
            var events = await ChainEvents()
                .Where(e => candidateIps.Contains(e.SourceIp))
                .Select(e => new
                {
                    e.SourceIp,
                    e.KillChainStage,
                    e.Timestamp,
                    LastSeen = e.LastSeen ?? e.Timestamp,
                    e.Occurrences,
                    e.SignatureName,
                    e.CountryCode,
                    e.AsnOrg
                })
                .ToListAsync(cancellationToken);

            return events
                .GroupBy(e => e.SourceIp)
                .OrderByDescending(g => g.Max(e => e.LastSeen))
                .Select(g => new AttackSequence
                {
                    SourceIp = g.Key,
                    CountryCode = g.First().CountryCode,
                    AsnOrg = g.First().AsnOrg,
                    Stages = g
                        .GroupBy(e => e.KillChainStage)
                        .OrderBy(sg => (int)sg.Key)
                        .Select(sg => new SequenceStage
                        {
                            Stage = sg.Key,
                            FirstSeen = sg.Min(e => e.Timestamp),
                            LastSeen = sg.Max(e => e.LastSeen),
                            EventCount = sg.Sum(e => e.Occurrences),
                            TopSignature = sg.GroupBy(e => e.SignatureName)
                                .OrderByDescending(ng => ng.Sum(e => e.Occurrences))
                                .Select(ng => ng.Key)
                                .FirstOrDefault() ?? ""
                        })
                        .ToList()
                })
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get attack sequences");
            throw;
        }
    }

    #endregion

    public async Task<List<ThreatEvent>> GetWafEventsAsync(DateTime from, DateTime to, string? search, int limit,
        CancellationToken cancellationToken = default)
    {
        var query = WafQuery(from, to);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            var ruleId = long.TryParse(term, out var id) ? id : (long?)null;
            query = query.Where(e => e.SourceIp.Contains(term)
                || (e.Domain != null && e.Domain.Contains(term))
                || (e.Service != null && e.Service.Contains(term))
                || e.SignatureName.Contains(term)
                || (ruleId != null && e.SignatureId == ruleId));
        }
        return await query.OrderByDescending(e => e.Timestamp).Take(limit).ToListAsync(cancellationToken);
    }

    #region Automatic Blocking

    public async Task<Dictionary<string, int>> GetWafEventCountsBySourceAsync(DateTime from, DateTime to,
        CancellationToken cancellationToken = default)
    {
        var rows = await _context.ThreatEvents
            .AsNoTracking()
            .Where(e => e.EventSource == EventSource.Waf && e.Timestamp >= from && e.Timestamp <= to)
            .GroupBy(e => e.SourceIp)
            .Select(g => new { Ip = g.Key, Count = g.Sum(e => e.Occurrences) })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Ip, r => r.Count, StringComparer.OrdinalIgnoreCase);
    }

    public Task<List<ThreatPattern>> GetPatternsSeenAsync(DateTime from, DateTime to,
        CancellationToken cancellationToken = default) =>
        _context.ThreatPatterns
            .AsNoTracking()
            .Where(p => p.LastSeen >= from && p.LastSeen <= to)
            .ToListAsync(cancellationToken);

    public Task<List<ThreatBlock>> GetBlocksAsync(DateTime now, DateTime createdSince,
        CancellationToken cancellationToken = default) =>
        _context.ThreatBlocks
            .AsNoTracking()
            .Where(b => (b.ReleasedAt == null && b.ExpiresAt > now) || b.CreatedAt >= createdSince)
            .OrderByDescending(b => b.CreatedAt)
            .ToListAsync(cancellationToken);

    public async Task<Dictionary<string, int>> GetBlockCountsBySourceAsync(DateTime since,
        CancellationToken cancellationToken = default)
    {
        var rows = await _context.ThreatBlocks
            .AsNoTracking()
            .Where(b => b.CreatedAt >= since)
            .GroupBy(b => b.SourceIp)
            .Select(g => new { Ip = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Ip, r => r.Count, StringComparer.OrdinalIgnoreCase);
    }

    public async Task AddBlocksAsync(List<ThreatBlock> blocks, CancellationToken cancellationToken = default)
    {
        if (blocks.Count == 0) return;
        _context.ThreatBlocks.AddRange(blocks);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public Task<ThreatBlock?> GetBlockAsync(int id, CancellationToken cancellationToken = default) =>
        _context.ThreatBlocks.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, cancellationToken);

    public async Task<bool> ReleaseBlockAsync(int id, string releasedBy, DateTime now,
        CancellationToken cancellationToken = default)
    {
        var block = await _context.ThreatBlocks.FirstOrDefaultAsync(b => b.Id == id, cancellationToken);
        if (block == null || !block.IsActive(now)) return false;
        block.ReleasedAt = now;
        block.ReleasedBy = releasedBy;
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<int> PruneBlocksAsync(DateTime olderThan, CancellationToken cancellationToken = default)
    {
        var old = await _context.ThreatBlocks
            .Where(b => b.ExpiresAt < olderThan || (b.ReleasedAt != null && b.ReleasedAt < olderThan))
            .ToListAsync(cancellationToken);
        if (old.Count == 0) return 0;
        _context.ThreatBlocks.RemoveRange(old);
        await _context.SaveChangesAsync(cancellationToken);
        return old.Count;
    }

    #endregion

    #region WAF

    public async Task<NetworkOptimizer.Threats.Waf.WafSummary> GetWafSummaryAsync(DateTime from, DateTime to,
        int top = 5, CancellationToken cancellationToken = default)
    {
        var waf = WafQuery(from, to);
        var counts = await waf
            .GroupBy(e => e.Action)
            .Select(g => new { Action = g.Key, Count = g.Sum(e => e.Occurrences) })
            .ToListAsync(cancellationToken);
        var rules = await waf
            .GroupBy(e => new { e.SignatureId, e.SignatureName })
            .Select(g => new { g.Key.SignatureId, g.Key.SignatureName, Count = g.Sum(e => e.Occurrences) })
            .OrderByDescending(r => r.Count)
            .Take(top)
            .ToListAsync(cancellationToken);
        var hosts = await waf
            .Where(e => e.Domain != null)
            .GroupBy(e => e.Domain!)
            .Select(g => new { Host = g.Key, Count = g.Sum(e => e.Occurrences) })
            .OrderByDescending(h => h.Count)
            .Take(top)
            .ToListAsync(cancellationToken);

        var blocked = counts.Where(c => c.Action == ThreatAction.Blocked).Sum(c => c.Count);
        var detected = counts.Where(c => c.Action == ThreatAction.Detected).Sum(c => c.Count);
        return new NetworkOptimizer.Threats.Waf.WafSummary
        {
            Total = blocked + detected,
            Blocked = blocked,
            Detected = detected,
            TopRules = rules.Select(r => new NetworkOptimizer.Threats.Waf.WafRuleCount(r.SignatureId, r.SignatureName, r.Count)).ToList(),
            TopHosts = hosts.Select(h => new NetworkOptimizer.Threats.Waf.WafHostCount(h.Host, h.Count)).ToList()
        };
    }

    #endregion

    #region Threat Patterns

    public async Task SavePatternAsync(ThreatPattern pattern, CancellationToken cancellationToken = default)
    {
        try
        {
            // Dedup: match on DedupKey (stable across runs) or fall back to SourceIpsJson for old patterns.
            // 6h window matches the longest detection window (ScanSweep/BruteForce). Ongoing attacks
            // get merged within the window; resumed activity after 6h gets a fresh alert.
            var cutoff = DateTime.UtcNow.AddHours(-6);
            var existing = pattern.DedupKey != null
                ? await _context.ThreatPatterns
                    .FirstOrDefaultAsync(p =>
                        p.DedupKey == pattern.DedupKey &&
                        p.DetectedAt >= cutoff, cancellationToken)
                : await _context.ThreatPatterns
                    .FirstOrDefaultAsync(p =>
                        p.PatternType == pattern.PatternType &&
                        p.SourceIpsJson == pattern.SourceIpsJson &&
                        p.DetectedAt >= cutoff, cancellationToken);

            if (existing != null)
            {
                existing.EventCount = pattern.EventCount;
                existing.DetectedAt = pattern.DetectedAt;
                existing.Description = pattern.Description;
                existing.LastSeen = pattern.LastSeen;
                existing.SourceIpsJson = pattern.SourceIpsJson;
                existing.Confidence = pattern.Confidence;
                _logger.LogDebug("Updated existing pattern {Id}: {Type}", existing.Id, existing.PatternType);
            }
            else
            {
                _context.ThreatPatterns.Add(pattern);
                _logger.LogInformation("Saved new threat pattern: {Type} with {Count} events",
                    pattern.PatternType, pattern.EventCount);
            }

            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save threat pattern");
            throw;
        }
    }

    public async Task<List<ThreatPattern>> GetPatternsAsync(DateTime from, DateTime to,
        PatternType? type = null, int limit = 50, CancellationToken cancellationToken = default)
    {
        try
        {
            var query = _context.ThreatPatterns
                .AsNoTracking()
                .Where(p => p.LastSeen >= from && p.LastSeen <= to);

            if (type.HasValue)
                query = query.Where(p => p.PatternType == type.Value);

            return await query
                .OrderByDescending(p => p.LastSeen)
                .Take(limit)
                .ToListAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get threat patterns");
            throw;
        }
    }

    public async Task<List<ThreatPattern>> GetUnalertedPatternsAsync(CancellationToken cancellationToken = default)
    {
        var cutoff = DateTime.UtcNow.AddHours(-6);
        return await _context.ThreatPatterns
            .Where(p => p.DetectedAt >= cutoff &&
                        (p.LastAlertedAt == null || p.LastSeen > p.LastAlertedAt))
            .OrderByDescending(p => p.LastSeen)
            .ToListAsync(cancellationToken);
    }

    public async Task MarkPatternAlertedAsync(int patternId, DateTime alertedAt, CancellationToken cancellationToken = default)
    {
        var pattern = await _context.ThreatPatterns.FindAsync(new object[] { patternId }, cancellationToken);
        if (pattern != null)
        {
            pattern.LastAlertedAt = alertedAt;
            await _context.SaveChangesAsync(cancellationToken);
        }
    }

    #endregion

    #region CrowdSec Cache

    public async Task PurgeCrowdSecCacheAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var count = await _context.CrowdSecReputations
                .Where(r => r.ExpiresAt < DateTime.UtcNow)
                .ExecuteDeleteAsync(cancellationToken);

            if (count > 0)
                _logger.LogDebug("Purged {Count} expired CrowdSec cache entries", count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to purge CrowdSec cache");
            throw;
        }
    }

    #endregion

    #region Noise Filters

    public async Task<List<ThreatNoiseFilter>> GetNoiseFiltersAsync(CancellationToken cancellationToken = default)
    {
        return await _context.ThreatNoiseFilters
            .AsNoTracking()
            .OrderByDescending(f => f.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task SaveNoiseFilterAsync(ThreatNoiseFilter filter, CancellationToken cancellationToken = default)
    {
        _context.ThreatNoiseFilters.Add(filter);
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Saved noise filter: {Description}", filter.Description);
    }

    public async Task DeleteNoiseFilterAsync(int filterId, CancellationToken cancellationToken = default)
    {
        await _context.ThreatNoiseFilters
            .Where(f => f.Id == filterId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public async Task ToggleNoiseFilterAsync(int filterId, bool enabled, CancellationToken cancellationToken = default)
    {
        await _context.ThreatNoiseFilters
            .Where(f => f.Id == filterId)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.Enabled, enabled), cancellationToken);
    }

    public async Task DemoteAndDisableSystemFilterAsync(int filterId, CancellationToken cancellationToken = default)
    {
        // Load-modify-save instead of ExecuteUpdateAsync: ExecuteUpdate is not
        // supported by the EF Core InMemory provider used by the test suite.
        // SQLite supports it in production but cross-provider compatibility wins
        // here over the marginal efficiency of a single statement.
        var filter = await _context.ThreatNoiseFilters
            .FirstOrDefaultAsync(f => f.Id == filterId, cancellationToken);
        if (filter == null) return;
        filter.IsSystem = false;
        filter.Enabled = false;
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task PromoteToSystemFilterAsync(int filterId, CancellationToken cancellationToken = default)
    {
        var filter = await _context.ThreatNoiseFilters
            .FirstOrDefaultAsync(f => f.Id == filterId, cancellationToken);
        if (filter == null) return;
        filter.IsSystem = true;
        filter.Enabled = true;
        await _context.SaveChangesAsync(cancellationToken);
    }

    #endregion
}


/// <summary>
/// Internal DTO for mapping raw SQL timeline query results.
/// </summary>
internal class TimelineBucketRaw
{
    public string HourStr { get; set; } = string.Empty;
    public int Severity1 { get; set; }
    public int Severity2 { get; set; }
    public int Severity3 { get; set; }
    public int Severity4 { get; set; }
    public int Severity5 { get; set; }
    public int Total { get; set; }
}
