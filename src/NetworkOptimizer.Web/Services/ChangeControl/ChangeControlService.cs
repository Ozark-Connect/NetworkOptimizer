using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Models.Identity;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.Authorization;
using NetworkOptimizer.Web.Services.Firmware;
using NetworkOptimizer.Web.Services.Monitoring.IspHealth;

namespace NetworkOptimizer.Web.Services.ChangeControl;

/// <summary>The site service behind every Change Control page for the site in context.</summary>
public sealed partial class ChangeControlService : IChangeControlService
{
    private readonly ChangeControlRegistry _registry;
    private readonly ISiteAccessFilter _access;
    private readonly Gates.IAuditContext _audit;
    private readonly SiteContextService _site;
    private readonly Identity.ICallerContext _caller;
    private readonly IEffectiveSiteRoleResolver _roles;
    private readonly IDbContextFactory<NetworkOptimizerDbContext> _mainDb;
    private readonly MonitoringInfluxClient _influx;
    private readonly IspHealthService _isp;
    private readonly ConfigTemplateStore _templates;
    private readonly NetworkOptimizer.Alerts.Interfaces.IAlertRepository _alerts;
    private readonly ILogger<ChangeControlService> _logger;
    private readonly IServiceScopeFactory _scopes;

    public ChangeControlService(ChangeControlRegistry registry, SiteContextService site, Identity.ICallerContext caller,
        IEffectiveSiteRoleResolver roles, IDbContextFactory<NetworkOptimizerDbContext> mainDb, MonitoringInfluxClient influx,
        IspHealthService isp, ConfigTemplateStore templates, NetworkOptimizer.Alerts.Interfaces.IAlertRepository alerts,
        ISiteAccessFilter access, Gates.IAuditContext audit, IServiceScopeFactory scopes, ILogger<ChangeControlService> logger,
        IDisplayTimeZone? displayTime = null, NetworkOptimizer.Alerts.Interfaces.INotificationTimeZoneResolver? siteClock = null,
        IConfiguration? configuration = null)
    {
        _configuration = configuration;
        _displayTime = displayTime;
        _siteClock = siteClock;
        _scopes = scopes;
        _access = access;
        _audit = audit;
        _alerts = alerts;
        _registry = registry;
        _site = site;
        _caller = caller;
        _roles = roles;
        _mainDb = mainDb;
        _influx = influx;
        _isp = isp;
        _templates = templates;
        _logger = logger;
    }

    private readonly IConfiguration? _configuration;
    private readonly IDisplayTimeZone? _displayTime;
    private readonly NetworkOptimizer.Alerts.Interfaces.INotificationTimeZoneResolver? _siteClock;

    /// <summary>The viewer's clock, for text built for the page in front of them.</summary>
    private TimeZoneInfo Viewer => _displayTime?.Zone ?? TimeZoneInfo.Local;

    /// <summary>How the viewer reads dates and times, for the same text.</summary>
    private DisplayFormat ViewerFormat => _displayTime?.Format ?? DisplayFormat.Fallback;

    /// <summary>The site's clock: the hours its traffic and its people keep.</summary>
    private async Task<TimeZoneInfo> SiteZoneAsync(CancellationToken ct) =>
        _siteClock == null ? TimeZoneInfo.Local : await _siteClock.ResolveAsync(_site.Slug, ct);

    /// <summary>
    /// "Oct 20, 16:42 CDT": a time stored with a plan, which everyone reads later, so it is written
    /// on the site's clock and in the notification format (as alerts are), labeled, since no one viewer owns it.
    /// </summary>
    private async Task<string> StoredTimeAsync(DateTime utc, CancellationToken ct)
    {
        var zone = await SiteZoneAsync(ct);
        var format = _siteClock == null ? DisplayFormat.Fallback : await _siteClock.ResolveFormatAsync(_site.Slug, ct);
        return TimeFormatHelper.FormatLabeledDateTime(utc, zone, format);
    }

    private ChangeControlSiteEngine Engine => _registry.GetFor(_site.Slug);
    private PlanCoordinator Plans => _registry.PlansFor(_site.Slug);
    private IChangeControlRepositoryAccessor Repo => Engine.Repositories;
    private string Actor => _caller.Current?.ActorName is { Length: > 0 } n ? n : "unknown";

    private async Task<bool> CallerIsSiteAdminAsync()
    {
        var caller = _caller.Current;
        if (caller == null || caller.IsSystem || caller.AuthenticationDisabled) return true;
        if (caller.Principal == null) return false;
        if (caller.Principal.IsInRole(Roles.Admin)) return true;
        return await _roles.GetEffectiveRoleAsync(caller.Principal, _site.Slug) == SiteRole.SiteAdmin;
    }

    public Task<bool> IsSiteAdminAsync(CancellationToken cancellationToken = default) => CallerIsSiteAdminAsync();

    private async Task<string> SiteNameAsync(CancellationToken ct)
    {
        await using var db = await _mainDb.CreateDbContextAsync(ct);
        return await db.Sites.AsNoTracking().Where(s => s.Slug == _site.Slug).Select(s => s.Name).FirstOrDefaultAsync(ct) ?? _site.Slug;
    }

    // ---------- Changes ----------

    internal static string Who(ConfigChange c) => c.ActorKind switch
    {
        ConfigChangeActorKind.Person => c.ActorName ?? "Admin",
        ConfigChangeActorKind.NetworkOptimizer => c.ActorName is { Length: > 0 } n && n != "Network Optimizer" ? $"Network Optimizer ({n})" : "Network Optimizer",
        ConfigChangeActorKind.LikelyUniFi => c.Kind == ConfigChangeKind.Config ? "UniFi (likely)" : "UniFi",
        ConfigChangeActorKind.Firmware => c.ActorName ?? "Firmware Rollout",
        _ => "Unattributed",
    };

    /// <summary>The newest applied Roll Back of each change, by change ID.</summary>
    internal static Dictionary<int, (int PlanId, DateTime? At)> RollbacksByChange(List<(int ChangeId, int PlanId, DateTime? CompletedAt)> rows) =>
        rows.GroupBy(r => r.ChangeId).ToDictionary(g => g.Key, g => (g.First().PlanId, g.First().CompletedAt));

    /// <summary>
    /// Today's summary for each single-object config change, rebuilt from its stored rows the way the change detail
    /// shows them (nouns, labels, values, port-profile collapse), so changes recorded earlier read the same. Others keep theirs.
    /// </summary>
    internal static async Task<Dictionary<int, string>> SummariesAsync(Storage.Interfaces.IChangeControlRepository r,
        IEnumerable<ConfigChange> changes, CancellationToken ct)
    {
        var config = changes.Where(c => c.Kind == ConfigChangeKind.Config).ToDictionary(c => c.Id);
        if (config.Count == 0) return [];
        var leads = await PlanLeadsAsync(r, config.Values, ct);
        return (await r.GetChangeObjectsAsync(config.Keys.ToList(), ct))
            .GroupBy(o => o.ChangeId)
            .ToDictionary(g => g.Key, g =>
            {
                var change = config[g.Key];
                // An updated object with no rows left to show has nothing to say: keep the stored summary.
                var objects = g.ToList();
                if (objects.All(o => o.Action == ConfigChangeAction.Updated && !ChangeControlSiteEngine.IsPolicyOrder(o.Collection, o.ObjectId)
                        && DisplayFields(o).Fields.Count == 0))
                    return "";
                return StoredSummary(objects, UpgradeContextOf(change.Summary), change.PlanId is { } p ? leads.GetValueOrDefault(p) : null);
            });
    }

    /// <summary>The summary lead for each plan behind these changes ("Re-address Networks applied"), by plan ID.</summary>
    internal static async Task<Dictionary<int, string>> PlanLeadsAsync(Storage.Interfaces.IChangeControlRepository r,
        IEnumerable<ConfigChange> changes, CancellationToken ct)
    {
        var leads = new Dictionary<int, string>();
        foreach (var id in changes.Select(c => c.PlanId).OfType<int>().Distinct())
            if (await r.GetPlanAsync(id, ct) is { } plan) leads[id] = ChangeDescriber.PlanLead(plan.Kind);
        return leads;
    }

    /// <summary>
    /// The person who applied each plan behind these changes, by plan ID. A plan's writes are recorded as Network
    /// Optimizer's, but they were a person's decision, so Changes shows them under that person. A plan nobody
    /// applied by hand (an automatic revert) stays Network Optimizer's.
    /// </summary>
    internal static async Task<Dictionary<int, string>> PlanAppliersAsync(Storage.Interfaces.IChangeControlRepository r,
        IEnumerable<ConfigChange> changes, CancellationToken ct)
    {
        var result = new Dictionary<int, string>();
        foreach (var id in changes.Where(c => c.ActorKind == ConfigChangeActorKind.NetworkOptimizer && c.PlanId != null)
                     .Select(c => c.PlanId!.Value).Distinct())
            if (await r.GetPlanAsync(id, ct) is { AppliedBy: { Length: > 0 } by } && by != "Network Optimizer")
                result[id] = by;
        return result;
    }

    /// <summary>
    /// Plan appliers as people are shown: the user's display name, else the username the plan stored.
    /// A suffix such as " (scheduled)" is kept after the name.
    /// </summary>
    internal static async Task<Dictionary<int, string>> ShownAsync(Dictionary<int, string> appliers, IServiceScopeFactory scopes, CancellationToken ct)
    {
        static (string Name, string Suffix) Split(string by) =>
            by.IndexOf(" (", StringComparison.Ordinal) is > 0 and var i ? (by[..i], by[i..]) : (by, "");
        var names = await Identity.UserDisplayNames.ResolveAsync(scopes, appliers.Values.Select(v => Split(v).Name), ct);
        return appliers.ToDictionary(kv => kv.Key, kv =>
        {
            var (name, suffix) = Split(kv.Value);
            return names.GetValueOrDefault(name, name) + suffix;
        });
    }

    internal static ChangeRowView Row(ConfigChange c, string slug, string siteName, int incidentsAfter,
        IReadOnlyDictionary<int, (int PlanId, DateTime? At)>? rollbacks = null, IReadOnlyDictionary<int, string>? summaries = null,
        IReadOnlyDictionary<int, string>? appliers = null)
    {
        var appliedBy = c.ActorKind == ConfigChangeActorKind.NetworkOptimizer && c.PlanId is int plan
            && appliers != null && appliers.TryGetValue(plan, out var by) ? by : null;
        // Device writes recorded before 831f13802 carry the console account's name as a person; they are Network Optimizer's.
        var ours = c.ActorKind == ConfigChangeActorKind.Person && c.ActorName == "Network Optimizer";
        return new()
        {
            RolledBackByPlanId = rollbacks != null && rollbacks.TryGetValue(c.Id, out var rb) ? rb.PlanId : null,
            RolledBackAt = rollbacks != null && rollbacks.TryGetValue(c.Id, out var rba) ? rba.At : null,
            Id = c.Id,
            SiteSlug = slug,
            SiteName = siteName,
            OccurredAt = c.OccurredAt,
            Kind = c.Kind,
            Summary = summaries != null && summaries.TryGetValue(c.Id, out var s) && s.Length > 0 ? s : c.Summary,
            ActorKind = appliedBy != null ? ConfigChangeActorKind.Person : ours ? ConfigChangeActorKind.NetworkOptimizer : c.ActorKind,
            Who = appliedBy != null ? $"{appliedBy} (plan)" : ours ? "Network Optimizer" : Who(c),
            RegressionCount = c.RegressionCount,
            FixCount = c.FixCount,
            Tags = string.IsNullOrEmpty(c.ServiceTagsJson) ? [] : JsonSerializer.Deserialize<List<string>>(c.ServiceTagsJson) ?? [],
            IncidentsAfter = incidentsAfter,
            ManagementPath = c.ManagementPath,
            SnapshotId = c.SnapshotId,
            PreviousSnapshotId = c.PreviousSnapshotId,
            PlanId = c.PlanId,
            HealthDrop = c.HealthBefore is >= 0 and var before && c.HealthAfter is >= 0 and var after ? Math.Round(before - after, 1) : null,
        };
    }

    // Every change is returned: the Network Optimizer source filter on Changes decides whether automatic writes show.
    public async Task<List<ChangeRowView>> GetChangesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var name = await SiteNameAsync(cancellationToken);
        return await Repo.UseAsync(async (r, c) =>
        {
            var changes = await r.GetChangesAsync(fromUtc, toUtc, 2000, c);
            var incidents = await ChangeIncidents.StartedAsync(r, fromUtc, toUtc + ChangeControlSiteEngine.IncidentWindow, c);
            var rollbacks = RollbacksByChange(await r.GetChangeRollbacksAsync(c));
            var summaries = await SummariesAsync(r, changes, c);
            var appliers = await ShownAsync(await PlanAppliersAsync(r, changes, c), _scopes, c);
            return changes.Select(x => Row(x, _site.Slug, name, LinkedAfter(x, incidents), rollbacks, summaries, appliers)).ToList();
        }, cancellationToken);
    }

    /// <summary>Linked incidents that started within the window after a config change. WAN/ISP ones are listed, never counted (spec).</summary>
    internal static int LinkedAfter(ConfigChange x, List<ScopedIncident> incidents) => x.Kind != ConfigChangeKind.Config ? 0
        : incidents.Count(i => i.Relevance == IncidentRelevance.Linked && i.Incident.FirstTriggeredAt >= x.OccurredAt
            && i.Incident.FirstTriggeredAt - x.OccurredAt <= ChangeControlSiteEngine.IncidentWindow);

    internal static IncidentView Incident(ScopedIncident s) => new()
    {
        // The condition's end, not when someone resolved the alert; null while it is still going on.
        Id = s.Incident.Id,
        Title = s.Incident.Title,
        StartedAt = s.Incident.FirstTriggeredAt,
        ResolvedAt = s.End < DateTime.UtcNow.AddMinutes(-1) ? s.End : null,
        Severity = s.Incident.Severity.ToString(),
        IsWan = s.IsWan,
    };

    /// <summary>
    /// Looks up a stored audit to link to. A failure is logged and gives <paramref name="none"/>: the page is worth
    /// showing without its links.
    /// </summary>
    private async Task<T> FindAuditAsync<T>(Func<StoredAuditFinder, Task<T>> work, T none)
    {
        try
        {
            return await StoredAuditFinder.UseAsync(_scopes, _site.Slug, work);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not find the stored Security Audit to link to on {Site}", _site.Slug);
            return none;
        }
    }

    /// <summary>The audit that shows each impact line of a change.</summary>
    internal static async Task<Dictionary<ImpactLine, string>> AuditLinksAsync(StoredAuditFinder audits, IEnumerable<ImpactLine> impact, DateTime changedAt, CancellationToken ct)
    {
        var links = new Dictionary<ImpactLine, string>();
        foreach (var line in impact)
            if (await audits.LinkAsync(line, changedAt, ct) is { } url) links[line] = url;
        return links;
    }

    public async Task<ChangeDetailView?> GetChangeDetailAsync(int changeId, CancellationToken cancellationToken = default)
    {
        var name = await SiteNameAsync(cancellationToken);
        var loaded = await Repo.UseAsync<(ConfigChange change, List<ConfigChangeObject> objects, List<ScopedIncident> incidents, List<SiteHealthHour> health,
            Dictionary<int, (int PlanId, DateTime? At)> rollbacks)?>(async (r, c) =>
        {
            var change = await r.GetChangeAsync(changeId, c);
            if (change == null) return null;
            var objects = await r.GetChangeObjectsAsync([change.Id], c);
            var incidents = await ChangeIncidents.StartedAsync(r, change.OccurredAt, change.OccurredAt + ChangeControlSiteEngine.IncidentWindow, c);
            var health = await r.GetHealthHoursAsync(change.OccurredAt.AddHours(-4), change.OccurredAt.AddHours(5), c);
            return (change, objects, incidents, health, RollbacksByChange(await r.GetChangeRollbacksAsync(c)));
        }, cancellationToken);
        if (loaded is not { } l) return null;
        var appliers = await ShownAsync(await Repo.UseAsync((r, c) => PlanAppliersAsync(r, [l.change], c), cancellationToken), _scopes, cancellationToken);

        var metrics = HealthDeltas(l.health, l.change.OccurredAt)
            .Concat(await new SiteMetricsReader(_influx, _isp, _logger).BeforeAfterAsync(l.change.OccurredAt, cancellationToken)).ToList();
        var impact = string.IsNullOrEmpty(l.change.ImpactJson) ? [] : JsonSerializer.Deserialize<List<ImpactLine>>(l.change.ImpactJson) ?? [];
        var person = l.change.ActorKind == ConfigChangeActorKind.Person && l.change.ActorName != "Network Optimizer";
        return new ChangeDetailView
        {
            Row = Row(l.change, _site.Slug, name, LinkedAfter(l.change, l.incidents), l.rollbacks, appliers: appliers),
            Objects = l.objects.Select(ObjectView).ToList(),
            Impact = impact,
            AuditLinks = impact.Count == 0 ? new Dictionary<ImpactLine, string>()
                : await FindAuditAsync(a => AuditLinksAsync(a, impact, l.change.OccurredAt, cancellationToken), []),
            IncidentsAfter = l.incidents.Select(Incident).ToList(),
            BeforeAfter = metrics,
            MadeBy = person && !string.IsNullOrEmpty(l.change.ActorName) ? l.change.ActorName : null,
            MadeVia = person ? AppName(l.change.ActorPlatform) : null,
            MadeFromIp = person && !string.IsNullOrEmpty(l.change.ActorIp) ? l.change.ActorIp : null,
            MadeOn = !person ? null : l.change.ActorPlatform switch { "IOS" or "ANDROID" => "phone", "WEB" => "desktop", _ => null },
            CanRollBack = l.change.Kind == ConfigChangeKind.Config && l.change.PreviousSnapshotId != null && !l.rollbacks.ContainsKey(l.change.Id),
            Facts = Facts(l.change),
        };
    }

    /// <summary>
    /// Site Health and each area's points lost, 3 hours before vs. the 3 full hours after, ISP impairment
    /// removed: a change cannot cause upstream loss. Areas that moved less than a point are left out.
    /// </summary>
    internal static List<MetricDelta> HealthDeltas(IReadOnlyList<SiteHealthHour> hours, DateTime at)
    {
        var floor = SiteHealth.SiteHealthJob.FloorHour(at);
        var before = hours.Where(h => h.HourStart >= floor.AddHours(-3) && h.HourStart < floor).ToList();
        var after = hours.Where(h => h.HourStart >= floor.AddHours(1) && h.HourStart < floor.AddHours(4)).ToList();
        if (before.Count == 0 || after.Count == 0) return [];
        static double? Mean(IEnumerable<double?> values)
        {
            var known = values.OfType<double>().ToList();
            return known.Count > 0 ? known.Average() : null;
        }
        var rows = new List<MetricDelta>();
        if (Mean(before.Select(SiteHealth.SiteHealthScorer.LocalHealth)) is { } hb && Mean(after.Select(SiteHealth.SiteHealthScorer.LocalHealth)) is { } ha)
            rows.Add(new MetricDelta("Site Health (3 h)", hb.ToString("0.#", CultureInfo.InvariantCulture), ha.ToString("0.#", CultureInfo.InvariantCulture), ha < hb - 3));
        foreach (var (label, value) in new (string, Func<SiteHealthHour, double>)[]
                 {
                     ("Internet, local", SiteHealth.SiteHealthSeriesBuilder.Local), ("Wi-Fi", SiteHealth.SiteHealthSeriesBuilder.WifiWeighted),
                     ("Availability", h => h.Availability ?? 0), ("LAN", h => h.Lan ?? 0),
                 })
        {
            var b = before.Average(value) * 100;
            var a = after.Average(value) * 100;
            if (Math.Abs(a - b) < 1) continue;
            rows.Add(new MetricDelta($"{label}, points lost", b.ToString("0.#", CultureInfo.InvariantCulture), a.ToString("0.#", CultureInfo.InvariantCulture), a > b));
        }
        return rows;
    }

    // Recorded this long after it happened means it came from history, not from a live device read.
    private static readonly TimeSpan ImportedAfter = TimeSpan.FromHours(1);

    internal static List<(string Label, string Value)> Facts(ConfigChange c)
    {
        if (c.Kind is not (ConfigChangeKind.DeviceFirmware or ConfigChangeKind.NetworkAppUpgrade)) return [];
        var facts = new List<(string, string)>();
        // Firmware rows read "<device>: firmware ..." (ChangeControlSiteEngine, FirmwareHistoryImport.Summary).
        if (c.Kind == ConfigChangeKind.DeviceFirmware && c.Summary.IndexOf(": firmware", StringComparison.Ordinal) is > 0 and var end)
            facts.Add(("Device", c.Summary[..end]));
        facts.Add(("From", FirmwareVersionFormat.ShortOrNull(c.VersionFrom) ?? "Not recorded"));
        facts.Add(("To", FirmwareVersionFormat.ShortOrNull(c.VersionTo) ?? "Not recorded"));
        facts.Add(("Upgraded by", c.ActorKind switch
        {
            ConfigChangeActorKind.Firmware => c.ActorName ?? "Firmware Rollout",
            ConfigChangeActorKind.LikelyUniFi => "Outside Network Optimizer (UniFi Console or auto-update)",
            _ => Who(c),
        }));
        if (c.DetectedAt - c.OccurredAt > ImportedAfter)
            facts.Add(("Recorded", c.FirmwareRolloutPlanId != null ? "From Firmware Rollout history" : "From reboot history"));
        return facts;
    }

    /// <summary>"UniFi Web App" for UniFi's access method, or the method itself when it is not one of its apps.</summary>
    internal static string? AppName(string? accessMethod) => accessMethod switch
    {
        "WEB" => "UniFi Web App",
        "IOS" => "UniFi iOS App",
        "ANDROID" => "UniFi Android App",
        _ => Platform(accessMethod),
    };

    /// <summary>UniFi's audit access method as shown: "WEB" reads Web, "MOBILE" Mobile; acronyms (API, SSH) stay.</summary>
    internal static string? Platform(string? accessMethod) =>
        accessMethod is { Length: > 0 } m && m.All(c => !char.IsLower(c)) ? ChangeDescriber.Title(m.ToLowerInvariant().Replace('_', ' ')) : accessMethod;

    // "Port 2 (Desk)" at the start of a saved label; group 1 is the bare "Port 2".
    [System.Text.RegularExpressions.GeneratedRegex(@"^(Port \d+) \([^)]*\)")]
    private static partial System.Text.RegularExpressions.Regex PortNamePrefix();

    /// <summary>
    /// The policies a recorded order change moved, or null when it is not one or nothing moved.
    /// Changes recorded before the order rows kept their lists are split back from the joined text.
    /// </summary>
    private static List<OrderMove>? OrderMovesOf(ConfigChangeObject o, List<StoredField> stored)
    {
        if (!ChangeControlSiteEngine.IsPolicyOrder(o.Collection, o.ObjectId)) return null;
        if (stored.FirstOrDefault(f => f.Path == "order") is not { } order) return null;
        var before = order.OldItems ?? order.Old?.Split(", ").ToList() ?? [];
        var after = order.NewItems ?? order.New?.Split(", ").ToList() ?? [];
        var moves = PolicyOrderMoves.Compute(before, after);
        return moves.Count > 0 ? moves : null;
    }

    /// <summary>
    /// A stored object's rows as the change detail shows them, and the policies it moved when it is a
    /// policy order change. The one reading of stored rows: the detail, the Changes list's summaries,
    /// and the summary written at detection all come from here, so they cannot disagree.
    /// </summary>
    internal static (List<StoredField> Fields, List<OrderMove>? Moves) DisplayFields(ConfigChangeObject o)
    {
        var stored = JsonSerializer.Deserialize<List<StoredField>>(o.FieldsJson) ?? [];
        // Labels are saved at detection; relabel from the path so rows recorded earlier get today's names.
        // What only the object at detection could name is kept from the saved label: a port's given name
        // ("Port 2 (Desk)") and a suppressed alert's signature. A synthetic row (_security) keeps its own.
        foreach (var f in stored.Where(f => !f.Path.StartsWith('_')))
        {
            var label = ChangeDescriber.LabelFor(f.Path);
            if (PortNamePrefix().Match(f.Label) is { Success: true } named && label.StartsWith(named.Groups[1].Value + " ", StringComparison.Ordinal))
                label = named.Value + label[named.Groups[1].Value.Length..];
            if (SignaturePrefix().Match(label) is { Success: true } generic && f.Label.IndexOf(": ", StringComparison.Ordinal) is > 0 and var colon
                && !f.Label.StartsWith("Suppressed Signature ", StringComparison.Ordinal))
                label = f.Label[..colon] + label[generic.Length..];
            f.Label = label;
        }
        return (ChangeDescriber.ForDisplay(stored), OrderMovesOf(o, stored));
    }

    // "Suppressed Signature 1" at the start of a label LabelFor writes without the setting in hand.
    [System.Text.RegularExpressions.GeneratedRegex(@"^Suppressed Signature \d+(?=: )")]
    private static partial System.Text.RegularExpressions.Regex SignaturePrefix();

    /// <summary>A stored object as a summary sees it. A policy order change carries its moves, even none.</summary>
    internal static SummaryObject SummaryObjectOf(ConfigChangeObject o)
    {
        var (fields, moves) = DisplayFields(o);
        var order = ChangeControlSiteEngine.IsPolicyOrder(o.Collection, o.ObjectId);
        return ChangeDescriber.ForSummary(o, fields, order ? moves ?? [] : null);
    }

    /// <summary>
    /// The summary of a change from its stored objects: written at detection, rebuilt for the Changes list,
    /// and used to rewrite stored summaries. <paramref name="context"/> is the upgrade context
    /// (<see cref="ChangeDescriber.UpgradeContext"/> and anything after it); <paramref name="lead"/> names the plan.
    /// </summary>
    internal static string StoredSummary(IReadOnlyList<ConfigChangeObject> objects, string? context, string? lead) =>
        ChangeDescriber.GroupSummary(objects.Select(SummaryObjectOf).ToList(), context, lead);

    /// <summary>The upgrade context a stored summary ends with ("during Network app upgrade (plus ...)"), or null.</summary>
    internal static string? UpgradeContextOf(string summary) =>
        summary.IndexOf(ChangeDescriber.UpgradeContext, StringComparison.Ordinal) is >= 0 and var at ? summary[at..] : null;

    internal static ChangeObjectView ObjectView(ConfigChangeObject o)
    {
        var (fields, moves) = DisplayFields(o);
        var summaryObject = ChangeDescriber.ForSummary(o, fields,
            ChangeControlSiteEngine.IsPolicyOrder(o.Collection, o.ObjectId) ? moves ?? [] : null);
        return new ChangeObjectView
        {
            OrderMoves = moves,
            Collection = o.Collection,
            CollectionName = ConfigCollections.Get(o.Collection)?.DisplayName ?? o.Collection,
            ObjectId = o.ObjectId,
            Name = ChangeControlSiteEngine.IsPolicyOrder(o.Collection, o.ObjectId)
                ? ChangeDescriber.PolicyOrderDisplayName(o.ObjectName)
                : ChangeDescriber.SettingName(o.Collection, o.ObjectName, fields.Select(f => f.Label)) ?? o.ObjectName,
            Action = o.Action,
            Fields = fields,
            OwnedBy = o.OwnedBy,
            Fabric = o.Fabric,
            ChangeText = ChangeDescriber.ObjectChangeText(summaryObject),
        };
    }

    public async Task<List<ChangeRowView>> GetChangesBeforeAsync(int incidentId, CancellationToken cancellationToken = default)
    {
        var name = await SiteNameAsync(cancellationToken);
        var changes = await Repo.UseAsync(async (r, c) =>
        {
            if (await r.GetIncidentAsync(incidentId, ChangeIncidents.EventTypes, c) is not { } found
                || ChangeIncidents.Classify(found.Alerts) != IncidentRelevance.Linked)
                return new List<ConfigChange>();
            var start = found.Incident.FirstTriggeredAt;
            return await r.GetChangesAsync(start - ChangeControlSiteEngine.IncidentWindow, start, 100, c);
        }, cancellationToken);
        return changes.Where(c => c.Kind == ConfigChangeKind.Config).Select(c => Row(c, _site.Slug, name, 1)).ToList();
    }

    // ---------- Snapshots ----------

    /// <param name="shown">Display names by username, for the person who took a manual snapshot; the username otherwise.</param>
    internal static (string Text, string Dot) TriggerLabel(ConfigSnapshot s, IReadOnlyDictionary<string, string>? shown = null) => s.Trigger switch
    {
        ConfigSnapshotTrigger.Daily => ("Daily", ""),
        ConfigSnapshotTrigger.Initial => ("First snapshot", ""),
        ConfigSnapshotTrigger.Manual => ($"Taken by {(s.TriggerDetail != null && shown?.GetValueOrDefault(s.TriggerDetail) is { Length: > 0 } name ? name : s.TriggerDetail)}", "person"),
        ConfigSnapshotTrigger.BeforeApply => ($"Before {s.TriggerDetail}", "no"),
        ConfigSnapshotTrigger.AfterApply => ($"After {s.TriggerDetail}", "no"),
        ConfigSnapshotTrigger.BeforeFirmwareRollout => ("Before Firmware Rollout", "firmware"),
        ConfigSnapshotTrigger.NetworkAppUpgrade => ("After Network app upgrade", "firmware"),
        _ when s.TriggerDetail == "Network Optimizer" => ("Network Optimizer", "no"),
        _ when string.IsNullOrEmpty(s.TriggerDetail) => ("Unattributed", "unattributed"),
        _ => (s.TriggerDetail!, "person"),
    };

    public async Task<SnapshotListView> GetSnapshotsAsync(CancellationToken cancellationToken = default)
    {
        return await Repo.UseAsync(async (r, c) =>
        {
            var snaps = await r.GetSnapshotsAsync(limit: 1000, cancellationToken: c);
            var changes = await r.GetConfigChangeTimesAsync(c);
            var (audits, liveAudit) = await FindAuditAsync(async a =>
            {
                var bySnapshot = new Dictionary<int, int>();
                foreach (var s in snaps.Where(s => s.AuditIssueCount != null))
                    if (await a.OnConfigAsync(s.TakenAt, s.Id, changes, c) is { } audit) bySnapshot[s.Id] = audit.Id;
                return (bySnapshot, (await a.OnConfigAsync(DateTime.UtcNow, null, changes, c))?.Id);
            }, ([], null));
            var (count, _) = await r.GetSnapshotTotalsAsync(c);
            var settings = await r.GetSettingsAsync(c);
            var stored = _registry.BlobBytes(_site.Slug);
            var takers = snaps.Where(s => s.Trigger == ConfigSnapshotTrigger.Manual && !string.IsNullOrEmpty(s.TriggerDetail))
                .Select(s => s.TriggerDetail!).Distinct();
            var shown = await Identity.UserDisplayNames.ResolveAsync(_scopes, takers, c);
            var rows = snaps.Select(s =>
            {
                var (text, dot) = TriggerLabel(s, shown);
                // A pinned snapshot that sits right before a Network app upgrade reads as such.
                if (s.Pinned && s.PinReason == "Before Network app upgrade") (text, dot) = ("Before Network app upgrade", "firmware");
                return new SnapshotRowView
                {
                    Id = s.Id,
                    TakenAt = s.TakenAt,
                    Trigger = text,
                    TriggerDot = dot,
                    ChangedObjects = s.ChangedObjectCount,
                    IssueCount = s.AuditIssueCount,
                    RegressionCount = s.AuditRegressionCount,
                    AuditId = audits.TryGetValue(s.Id, out var auditId) ? auditId : null,
                    Pinned = s.Pinned,
                    IsBaseline = s.IsBaseline,
                    PinReason = s.PinReason,
                };
            }).ToList();
            return new SnapshotListView { Rows = rows, Count = count, StoredBytes = stored, Settings = settings, LiveIssueCount = rows.FirstOrDefault(r => r.IssueCount != null)?.IssueCount, LiveAuditId = liveAudit };
        }, cancellationToken);
    }

    private async Task<(ConfigState State, string Label, string Detail)> LoadSideAsync(int? snapshotId, CancellationToken ct)
    {
        if (snapshotId == null) return (await Engine.ReadLiveCheckedAsync(ct), "Now", "Live config");
        var snap = await Repo.UseAsync((r, c) => r.GetSnapshotAsync(snapshotId.Value, c), ct) ?? throw new InvalidOperationException("Snapshot not found.");
        var state = await Engine.LoadSnapshotStateAsync(snap.Id, ct) ?? throw new InvalidOperationException("Snapshot content not found.");
        var tags = new List<string>();
        if (snap.IsBaseline) tags.Add("Baseline");
        var shown = snap.Trigger == ConfigSnapshotTrigger.Manual && !string.IsNullOrEmpty(snap.TriggerDetail)
            ? await Identity.UserDisplayNames.ResolveAsync(_scopes, [snap.TriggerDetail], ct) : null;
        var (text, dot) = TriggerLabel(snap, shown);
        // A change snapshot is labeled with who made the change; a name keeps its own casing.
        tags.Add(snap.Trigger switch
        {
            ConfigSnapshotTrigger.Change => dot == "unattributed" ? "after an unattributed change" : $"after a change by {text}",
            ConfigSnapshotTrigger.Manual => char.ToLowerInvariant(text[0]) + text[1..] + " snapshot",
            _ => text.ToLowerInvariant() + " snapshot",
        });
        var detail = string.Join(", ", tags);
        return (state, TimeFormatHelper.FormatLocalDateTime(snap.TakenAt, Viewer, ViewerFormat), char.ToUpperInvariant(detail[0]) + detail[1..]);
    }

    private DateTime Local(DateTime utc) => TimeFormatHelper.ToLocal(utc, Viewer);

    public async Task<CompareView> CompareAsync(int? fromSnapshotId, int? toSnapshotId, CancellationToken cancellationToken = default)
    {
        try
        {
            var from = await LoadSideAsync(fromSnapshotId, cancellationToken);
            var to = await LoadSideAsync(toSnapshotId, cancellationToken);
            var diff = ConfigDiffEngine.Compare(from.State, to.State);
            var beforeNames = ConfigIdentityContext.ForBefore(from.State, to.State);
            var afterNames = new ConfigIdentityContext(to.State.NamesById());
            var fromTime = from.State.ReadAt;
            var toTime = toSnapshotId == null ? DateTime.UtcNow : to.State.ReadAt;

            var objects = new List<CompareObjectView>();
            foreach (var o in diff.Objects.Where(x => !x.Generated))
            {
                var record = ChangeControlSiteEngine.ToRecord(o, beforeNames, afterNames);
                var latest = await Repo.UseAsync((r, c) => r.GetLatestObjectChangeAsync(o.Collection, o.ObjectId, fromTime, toTime, c), cancellationToken);
                string? whenWho = null, note = null;
                if (latest is { } l)
                {
                    whenWho = $"{TimeFormatHelper.FormatLocalDate(l.Change.OccurredAt, Viewer, ViewerFormat)}, {Who(l.Change)}";
                    if (l.Change.ActorKind is ConfigChangeActorKind.LikelyUniFi or ConfigChangeActorKind.NoAdminRecorded && ChangeDescriber.IsUpgradeSummary(l.Change.Summary))
                        note = "During a Network app upgrade. No AUDIT event matches.";
                }
                var view = ObjectView(record);
                if (o.Action == ConfigChangeAction.Created) KeyFields.Apply(view, o, afterNames, to.State);
                else if (o.Action == ConfigChangeAction.Deleted) KeyFields.Apply(view, o, beforeNames, from.State);
                objects.Add(new CompareObjectView { Object = view, WhenWho = whenWho, Note = note });
            }
            foreach (var order in diff.PolicyOrder)
                objects.Add(new CompareObjectView { Object = ObjectView(ChangeControlSiteEngine.ToRecord(ChangeControlSiteEngine.PolicyOrderObject(order, afterNames), beforeNames, afterNames)) });

            var impact = new List<ImpactLine>();
            if (ImpactAnalyzer.Triggers(objects.Select(o => o.Object.Collection)) && Engine.Evaluator != null)
            {
                var result = await Engine.Evaluator.RunImpactAsync(_site.Slug, from.State, to.State, cancellationToken);
                if (result != null) impact = [.. result.Regressions, .. result.Fixes];
            }

            return new CompareView
            {
                FromLabel = from.Label,
                FromDetail = from.Detail,
                ToLabel = to.Label,
                ToDetail = to.Detail,
                FromSnapshotId = fromSnapshotId,
                ToSnapshotId = toSnapshotId,
                Impact = impact,
                Objects = objects,
            };
        }
        catch (InvalidOperationException ex)
        {
            return new CompareView { Error = ex.Message };
        }
    }

    public async Task<List<TimelineLane>> GetLanesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default) =>
        await new SiteMetricsReader(_influx, _isp, _logger).LanesAsync(fromUtc, toUtc, cancellationToken);

    /// <returns>The first rebuilt change's ID, or 0 when the current engine finds nothing changed.</returns>
    public async Task<int> RecomputeChangeAsync(int changeId, CancellationToken cancellationToken = default) =>
        (await Engine.RecomputeAsync(changeId, cancellationToken)).FirstOrDefault()?.Id ?? 0;

    public async Task<int?> TakeSnapshotAsync(CancellationToken cancellationToken = default) =>
        (await Engine.TakeSnapshotAsync(ConfigSnapshotTrigger.Manual, Actor, null, cancellationToken))?.Id
        ?? throw new InvalidOperationException("Could not read the live config.");

    public Task PinSnapshotAsync(int snapshotId, CancellationToken cancellationToken = default) => SetPinAsync(snapshotId, true, cancellationToken);

    public Task UnpinSnapshotAsync(int snapshotId, CancellationToken cancellationToken = default) => SetPinAsync(snapshotId, false, cancellationToken);

    private Task SetPinAsync(int snapshotId, bool pinned, CancellationToken ct) =>
        Repo.UseAsync(async (r, c) =>
        {
            var s = await r.GetSnapshotAsync(snapshotId, c) ?? throw new InvalidOperationException("Snapshot not found.");
            s.Pinned = pinned;
            s.PinReason = pinned ? $"Pinned by {Actor}" : null;
            await r.UpdateSnapshotAsync(s, c);
        }, ct);

    public async Task<(string From, string To)> CompareYamlAsync(int? fromSnapshotId, int? toSnapshotId, IReadOnlyCollection<string>? collections = null, CancellationToken cancellationToken = default)
    {
        var from = (await LoadSideAsync(fromSnapshotId, cancellationToken)).State;
        var to = YamlConverter.InOrderOf((await LoadSideAsync(toSnapshotId, cancellationToken)).State, from);
        return (YamlConverter.Export(from, collections, includeSecrets: false), YamlConverter.Export(to, collections, includeSecrets: false));
    }

    public async Task<string> DownloadYamlAsync(int? snapshotId, IReadOnlyCollection<string>? collections = null, CancellationToken cancellationToken = default) =>
        YamlConverter.Export((await LoadSideAsync(snapshotId, cancellationToken)).State, collections, includeSecrets: false);

    public async Task<string> DownloadYamlWithSecretsAsync(int? snapshotId, CancellationToken cancellationToken = default) =>
        "# Contains secrets in clear text. Store it like a password.\n"
        + YamlConverter.Export((await LoadSideAsync(snapshotId, cancellationToken)).State, null, includeSecrets: true);

    public async Task<string> DownloadDiffAsync(int? fromSnapshotId, int? toSnapshotId, CancellationToken cancellationToken = default)
    {
        var view = await CompareAsync(fromSnapshotId, toSnapshotId, cancellationToken);
        if (view.Error != null) throw new InvalidOperationException(view.Error);
        var sb = new StringBuilder();
        sb.AppendLine($"Compare: {view.FromLabel} ({view.FromDetail}) to {view.ToLabel} ({view.ToDetail})");
        foreach (var i in view.Impact) sb.AppendLine($"{i.Kind}: {i.Title}. {i.Detail}");
        foreach (var o in view.Objects)
        {
            sb.AppendLine($"{o.Object.Action} {o.Object.CollectionName}: {o.Object.Name}{(o.WhenWho == null ? "" : $" ({o.WhenWho})")}");
            foreach (var f in o.Object.Fields)
                sb.AppendLine(f.Secret ? $"  {f.Label}: changed" : $"  {f.Label}: {f.Old} -> {f.New}");
        }
        return sb.ToString();
    }

    // ---------- Edit ----------

    // The Edit tab reads its base per collection, per typing pause, per Show: one live read serves them
    // for a while (a group of four collections was four whole-Console reads). Review Plan reads fresh.
    private (string Slug, DateTime At, ConfigState State)? _editLive;
    private static readonly TimeSpan EditLiveReuse = TimeSpan.FromSeconds(30);

    // A read in flight, shared: checks a second apart each started their own, seconds long behind an
    // On-Site Agent. Not cancelled by one caller, since the others wait on it too.
    private (string Slug, Task<ConfigState> Read)? _editLiveRead;

    private async Task<ConfigState> EditBaseAsync(int? snapshotId, CancellationToken ct)
    {
        if (snapshotId != null) return (await LoadSideAsync(snapshotId, ct)).State;
        if (_editLive is { } cached && cached.Slug == _site.Slug && DateTime.UtcNow - cached.At < EditLiveReuse) return cached.State.Clone();
        if (_editLiveRead is not { } inFlight || inFlight.Slug != _site.Slug || inFlight.Read.IsCompleted)
            _editLiveRead = inFlight = (_site.Slug, ReadEditLiveAsync());
        return (await inFlight.Read.WaitAsync(ct)).Clone();
    }

    private async Task<ConfigState> ReadEditLiveAsync()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        // Checked: an unread console must not be cached for EditLiveReuse as an empty base.
        var live = await Engine.ReadLiveCheckedAsync(CancellationToken.None);
        _logger.LogDebug("Change Control Edit: read the live config of {Site} in {Ms} ms", _site.Slug, watch.ElapsedMilliseconds);
        _editLive = (_site.Slug, DateTime.UtcNow, live);
        return live;
    }

    public async Task<(string Yaml, Dictionary<string, int> Counts, string Schema, string FileYaml)> GetEditBaseAsync(int? snapshotId, string collection, CancellationToken cancellationToken = default)
    {
        var state = await EditBaseAsync(snapshotId, cancellationToken);
        var counts = state.Collections.ToDictionary(k => k.Key, k => k.Key == "user" ? k.Value.Count(ConfigDiffEngine.HasClientConfig) : k.Value.Count);
        var schema = ConfigCollections.Get(collection) is { } def ? YamlConverter.EditSchema(state, [def]).ToJsonString() : "{}";
        return (YamlConverter.Export(state, [collection], SecretMode.Mask, ids: true), counts, schema,
            YamlConverter.Export(state, [collection], includeSecrets: false));
    }

    public async Task<string> GetNewObjectYamlAsync(int? snapshotId, string collection, CancellationToken cancellationToken = default)
    {
        var def = ConfigCollections.Get(collection) is { } d && NewObjects.CanAdd(d) ? d : throw new InvalidOperationException("Objects of this collection cannot be added here.");
        var state = await EditBaseAsync(snapshotId, cancellationToken);
        return NewObjects.Yaml(def, state, await NewObjects.ReadDefaultsAsync(Engine.Api, def, cancellationToken));
    }

    public async Task<string?> RevealSecretAsync(int? snapshotId, string token, CancellationToken cancellationToken = default)
    {
        if (YamlConverter.SecretTokenPath(token) is not { } path)
        {
            _audit.SetTarget(null, "Not a masked secret");
            return null;
        }
        var state = await EditBaseAsync(snapshotId, cancellationToken);
        if (YamlConverter.FindSecret(state, path) is not { } found)
        {
            _audit.SetTarget(path, "Not found; nothing shown");
            return null;
        }
        // The audit names which secret was shown, never its value.
        _audit.SetTarget(path, $"{found.Def.Noun} {ConfigState.DisplayName(found.Def, found.Object)}: {ChangeDescriber.LabelFor(found.Field)}");
        return YamlConverter.ScalarText(found.Value);
    }

    public Task<string> GenerateSecretAsync(Secrets.SecretKind kind, CancellationToken cancellationToken = default) =>
        Task.FromResult(Secrets.SecretGenerator.Generate(kind));

    /// <summary>
    /// Edit tab files (one per collection group, keyed by its first collection) parsed onto a base state.
    /// Two passes: the first collects every object the edit creates, so a file can reference an object
    /// another file creates (a WLAN on a new network), whichever order the files come in.
    /// </summary>
    internal static (ConfigState Desired, List<YamlProblem> Problems, HashSet<string> Collections) ParseEdits(
        ConfigState baseState, IReadOnlyDictionary<string, string> files)
    {
        var declared = new ConfigState();
        var firstPass = ParseFiles(null, null).Desired;
        foreach (var (key, list) in firstPass.Collections)
        {
            var created = list.Where(o => ConfigState.IdOf(o).StartsWith(YamlConverter.TempIdPrefix, StringComparison.Ordinal)).ToList();
            if (created.Count > 0) declared.Collections[key] = created;
        }
        // The first pass's whole edit: a delete in one file is checked against what the other files leave referring to it.
        var (desired, problems, touched) = ParseFiles(declared, firstPass);

        (ConfigState Desired, List<YamlProblem> Problems, HashSet<string> Touched) ParseFiles(ConfigState? others, ConfigState? edited)
        {
            var state = baseState.Clone();
            var found = new List<YamlProblem>();
            var collections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (collection, text) in files)
            {
                var def = ConfigCollections.Get(collection);
                if (def == null) continue;
                var parsed = YamlConverter.Parse(text, state, YamlConverter.FileName(def), others, edited);
                found.AddRange(parsed.Problems);
                foreach (var (c, list) in parsed.Collections)
                {
                    state.Collections[c] = list;
                    collections.Add(c);
                }
            }
            return (state, found, collections);
        }
        // A delete takes list references with it, so the plan carries those updates too.
        touched.UnionWith(DeleteCascade.Apply(baseState, desired, touched));
        return (desired, problems, touched);
    }

    public async Task<YamlValidation> ValidateYamlAsync(int? snapshotId, IReadOnlyDictionary<string, string> filesByCollection, CancellationToken cancellationToken = default)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var baseState = await EditBaseAsync(snapshotId, cancellationToken);
        var baseMs = watch.ElapsedMilliseconds;
        var (desired, problems, touched) = ParseEdits(baseState, filesByCollection);
        var parseMs = watch.ElapsedMilliseconds - baseMs;
        var plan = touched.Count == 0 ? null : PlanBuilder.Build(desired, baseState, new PlanOptions { Collections = touched, ForgetClients = true });
        _logger.LogDebug("Change Control Edit: checked {Files} file(s) ({Touched} collections touched): base {BaseMs} ms, parse {ParseMs} ms, plan {PlanMs} ms",
            filesByCollection.Count, touched.Count, baseMs, parseMs, watch.ElapsedMilliseconds - baseMs - parseMs);
        var ops = plan?.Operations ?? [];
        // Plan errors (a kept secret with nothing to keep, a dangling reference) block Review Plan too.
        // Only from live: from a snapshot this plans against the snapshot, while Review Plan plans against live.
        if (snapshotId == null)
        {
            var edited = filesByCollection.Keys.Select(ConfigCollections.Get).OfType<ConfigCollectionDef>().ToList();
            foreach (var error in plan?.Errors ?? [])
            {
                // Already on its own line from the file's check (a network subnet).
                if (problems.Any(p => p.Message == error)) continue;
                // Errors start with the object's noun ("WLAN Home: ..."); file them under that collection.
                var def = edited.FirstOrDefault(d => error.StartsWith(d.Noun + " ", StringComparison.Ordinal)) ?? edited.FirstOrDefault();
                problems.Add(new YamlProblem("Error", def == null ? "" : YamlConverter.FileName(def), 1, error));
            }
        }
        return new YamlValidation
        {
            Problems = problems,
            EditedObjects = ops.Count,
            EditedCollections = ops.Select(o => o.Collection).Distinct().Count(),
            EditedByCollection = ops.GroupBy(o => o.Collection).ToDictionary(g => g.Key, g => g.Count()),
            DeletedByCollection = ops.Where(o => o.Action == PlanAction.Delete).GroupBy(o => o.Collection).ToDictionary(g => g.Key, g => g.Count()),
        };
    }

    public Task<(long SnapshotBytes, long ConsoleBackupBytes)> GetStorageAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(_registry.StorageBytes(_site.Slug));

    public async Task<List<(string Name, string EventType, bool Enabled)>> GetAlertRulesAsync(CancellationToken cancellationToken = default) =>
        (await _alerts.GetRulesAsync(cancellationToken))
            .Where(r => r.EventTypePattern.StartsWith("change.", StringComparison.Ordinal))
            .Select(r => (r.Name, r.EventTypePattern, r.IsEnabled)).ToList();

    // ---------- Plans ----------

    public async Task<int> BuildRollbackToSnapshotAsync(int snapshotId, CancellationToken cancellationToken = default)
    {
        var snap = await Repo.UseAsync((r, c) => r.GetSnapshotAsync(snapshotId, c), cancellationToken) ?? throw new InvalidOperationException("Snapshot not found.");
        var state = await Engine.LoadSnapshotStateAsync(snapshotId, cancellationToken) ?? throw new InvalidOperationException("Snapshot content not found.");
        var label = await StoredTimeAsync(snap.TakenAt, cancellationToken);
        var plan = await Plans.CreateAsync(ConfigPlanKind.RollbackSnapshot, $"Roll Back {await SiteNameAsync(cancellationToken)} to {label}",
            $"Snapshot, {label}", snapshotId, null, state, new PlanOptions { ForgetClients = true }, Actor, cancellationToken,
            doc =>
            {
                doc.Context["source_detail"] = snap.Pinned ? snap.PinReason ?? "Pinned" : TriggerLabel(snap).Text;
                doc.Context["source_taken_at"] = snap.TakenAt.ToString("o");
            });
        return plan.Id;
    }

    public async Task<int> BuildRollbackOfChangeAsync(int changeId, CancellationToken cancellationToken = default)
    {
        var (change, objects) = await Repo.UseAsync(async (r, c) =>
        {
            var ch = await r.GetChangeAsync(changeId, c) ?? throw new InvalidOperationException("Change not found.");
            return (ch, await r.GetChangeObjectsAsync([ch.Id], c));
        }, cancellationToken);
        if (change.PreviousSnapshotId is not { } prev) throw new InvalidOperationException("No snapshot before this change.");
        if ((await Repo.UseAsync((r, c) => r.GetChangeRollbacksAsync(c), cancellationToken)).Any(x => x.ChangeId == change.Id))
            throw new InvalidOperationException("This change is already rolled back.");
        var state = await Engine.LoadSnapshotStateAsync(prev, cancellationToken) ?? throw new InvalidOperationException("Snapshot content not found.");
        var only = objects.Where(o => !o.ObjectId.StartsWith("order:", StringComparison.Ordinal)).Select(o => (o.Collection, o.ObjectId)).ToHashSet();
        var plan = await Plans.CreateAsync(ConfigPlanKind.RollbackChange, $"Roll Back: {change.Summary}",
            $"Change, {await StoredTimeAsync(change.OccurredAt, cancellationToken)}", prev, null, state,
            new PlanOptions { OnlyObjects = only, Collections = objects.Select(o => o.Collection).ToHashSet(), ForgetClients = true }, Actor, cancellationToken,
            rollsBackChangeId: change.Id);
        return plan.Id;
    }

    public async Task<int> BuildEditPlanAsync(int? snapshotId, IReadOnlyDictionary<string, string> filesByCollection, int? replaces = null, CancellationToken cancellationToken = default)
    {
        var baseState = (await LoadSideAsync(snapshotId, cancellationToken)).State;
        var (desired, problems, touched) = ParseEdits(baseState, filesByCollection);
        if (problems.Any(p => p.Level == "Error"))
            throw new InvalidOperationException("Fix the errors before Review Plan.");
        // Name the collections the edit changes, not every collection the uploaded file carries.
        var changed = PlanBuilder.Build(desired, baseState, new PlanOptions { Collections = touched, ForgetClients = true }).Operations
            .Select(o => o.Collection).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var named = ConfigCollections.All.Where(d => changed.Contains(d.Key)).Select(d => d.DisplayName).ToList();
        var plan = await Plans.CreateAsync(ConfigPlanKind.Edit, $"Edit {await SiteNameAsync(cancellationToken)}: {(named.Count > 0 ? string.Join(", ", named) : "no changes")}",
            snapshotId == null ? "YAML edit of the live config" : "YAML edit of a snapshot", snapshotId, null, desired,
            new PlanOptions { Collections = touched, ForgetClients = true }, Actor, cancellationToken);
        if (replaces is { } earlier) await Plans.SupersedeAsync(earlier, plan, cancellationToken);
        return plan.Id;
    }

    public async Task<int> BuildReturnToBaselineAsync(CancellationToken cancellationToken = default)
    {
        var (state, label, options, snapshotId) = await BaselineStateAsync(cancellationToken) ?? throw new InvalidOperationException("No Baseline is set.");
        var plan = await Plans.CreateAsync(ConfigPlanKind.Baseline, $"Return {await SiteNameAsync(cancellationToken)} to Baseline",
            label, snapshotId, null, state, options, Actor, cancellationToken);
        return plan.Id;
    }

    public async Task<int> BuildApplyTemplateAsync(int templateId, CancellationToken cancellationToken = default)
    {
        var (view, state) = await _templates.LoadWithReferencesAsync(templateId, cancellationToken) ?? throw new InvalidOperationException("Template not found.");
        var options = TemplateOptions(view);
        var plan = await Plans.CreateAsync(ConfigPlanKind.Template, $"Apply template {view.Name} to {await SiteNameAsync(cancellationToken)}",
            $"Template {view.Name}", null, null, state, options, Actor, cancellationToken);
        return plan.Id;
    }

    /// <summary>
    /// A template onto this site: its own collections only (the state also holds its references, matched
    /// and never written), nothing deleted, and its PPSKs added to the site's own unless it replaces them.
    /// </summary>
    private static PlanOptions TemplateOptions(TemplateView view) => new()
    {
        SameSite = false,
        DeleteMissing = false,
        MergeLists = !view.ReplaceLists,
        Collections = view.Collections.ToHashSet(StringComparer.OrdinalIgnoreCase),
    };

    private async Task<(ConfigState State, string Label, PlanOptions Options, int? SnapshotId)?> BaselineStateAsync(CancellationToken ct)
    {
        var settings = await Repo.UseAsync((r, c) => r.GetSettingsAsync(c), ct);
        if (settings.BaselineTemplateId is { } tid && await _templates.LoadWithReferencesAsync(tid, ct) is { } t)
            return (t.State, $"Template {t.View.Name}", TemplateOptions(t.View), null);
        var baseline = await Repo.UseAsync((r, c) => r.GetBaselineSnapshotAsync(c), ct);
        if (baseline == null) return null;
        var state = await Engine.LoadSnapshotStateAsync(baseline.Id, ct);
        return state == null ? null : (state, $"Baseline, {await StoredTimeAsync(baseline.TakenAt, ct)}", new PlanOptions { ForgetClients = true }, baseline.Id);
    }

    public async Task<PlanView?> GetPlanAsync(int planId, CancellationToken cancellationToken = default)
    {
        var loaded = await Plans.LoadAsync(planId, cancellationToken);
        if (loaded == null) return null;
        var (plan, doc, acks) = loaded.Value;
        var settings = await Repo.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);
        var isAdmin = await CallerIsSiteAdminAsync();
        Redact(doc);
        var connection = _registry.Connection(_site.Slug);
        return new PlanView
        {
            Plan = plan,
            Doc = doc,
            Acks = acks,
            Result = string.IsNullOrEmpty(plan.ResultJson) ? null : JsonSerializer.Deserialize<PlanResult>(plan.ResultJson),
            // Never for a reverted or failed plan: its completion time is the revert's, and the audit after that shows the old config.
            AuditAfter = plan is { Status: ConfigPlanStatus.Applied or ConfigPlanStatus.Watching, CompletedAt: { } appliedAt }
                ? await FindAuditAsync(a => a.FirstAfterAsync(appliedAt, cancellationToken), null) : null,
            SiteName = await SiteNameAsync(cancellationToken),
            SiteDetail = connection.IsViaAgent ? "On-Site Agent" : "direct",
            ApprovalsOn = settings.ApprovalsEnabled,
            ApprovalRequired = ApprovalRequired(settings, plan, doc, isAdmin),
            CallerIsSiteAdmin = isAdmin,
            Remaining = PlanReadiness.Remaining(doc, acks, isAdmin),
            ConfirmationText = PlanReadiness.ConfirmationText(doc),
            WatchMinutes = connection.IsViaAgent ? settings.AgentCommitWindowMinutes : settings.CommitWindowMinutes,
            DeviceCount = doc.Context.TryGetValue("watch_online", out var w) ? w.Split(',', StringSplitOptions.RemoveEmptyEntries).Length : 0,
            QuietestHourSuggestion = settings.ScheduleQuietestHour && !ConfigPlanStatuses.Terminal.Contains(plan.Status)
                ? await QuietestHourAsync(cancellationToken) : null,
        };
    }

    /// <summary>The next start of the hour with the least WAN traffic over the last 14 days.</summary>
    private async Task<DateTime?> QuietestHourAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var throughput = await new SiteMetricsReader(_influx, _isp, _logger).WanThroughputAsync(now.AddDays(-14), now, ct);
        if (throughput.Count < 24) return null;
        // The site's hours: its traffic follows its own day, whoever is reading the plan.
        var zone = await SiteZoneAsync(ct);
        var byHour = throughput
            .Where(p => p.Down != null)
            .GroupBy(p => TimeFormatHelper.ToLocal(p.Time, zone).Hour)
            .Select(g => (Hour: g.Key, Mean: g.Average(p => (p.Down ?? 0) + (p.Up ?? 0))))
            .OrderBy(x => x.Mean).FirstOrDefault();
        var localNow = TimeFormatHelper.ToLocal(now, zone);
        var next = DateTime.SpecifyKind(localNow.Date.AddHours(byHour.Hour), DateTimeKind.Unspecified);
        if (next <= localNow) next = next.AddDays(1);
        // An hour skipped by a spring-forward change does not exist; ConvertTimeToUtc throws on it.
        while (zone.IsInvalidTime(next)) next = next.AddMinutes(30);
        return TimeZoneInfo.ConvertTimeToUtc(next, zone);
    }

    /// <summary>Removes write bodies before a plan leaves the service: they can hold secrets.</summary>
    private static void Redact(PlanDocument doc)
    {
        foreach (var op in doc.Operations) op.Body = null;
    }

    /// <summary>
    /// Approvals on: Operators submit, Admins apply their own plans directly, except a plan with a
    /// security regression, which needs a Site Admin's approval even for an Admin. The emergency
    /// exception lets an Operator roll back to a snapshot from the last 24 hours without approval.
    /// </summary>
    internal static bool ApprovalRequired(ChangeControlSettings settings, ConfigPlan plan, PlanDocument doc, bool isAdmin)
    {
        if (!settings.ApprovalsEnabled) return false;
        if (doc.Regressions.Count > 0) return true;
        if (isAdmin) return false;
        if (settings.EmergencyRollbackWithoutApproval && plan.Kind == ConfigPlanKind.RollbackSnapshot
            && doc.Context.TryGetValue("source_taken_at", out var taken)
            && DateTime.TryParse(taken, null, System.Globalization.DateTimeStyles.RoundtripKind, out var takenAt)
            && DateTime.UtcNow - takenAt <= TimeSpan.FromHours(24))
            return false;
        return true;
    }

    public Task<bool?> GetGatewayProvisioningAsync(CancellationToken cancellationToken = default) =>
        Plans.GatewayProvisioningAsync(cancellationToken);

    public async Task<List<PlanSummaryView>> GetPlansAsync(bool inProgressOnly, CancellationToken cancellationToken = default)
    {
        var name = await SiteNameAsync(cancellationToken);
        var plans = await Repo.UseAsync((r, c) => r.GetPlansAsync(inProgressOnly ? ConfigPlanStatuses.InProgress : null, 100, c), cancellationToken);
        return plans.Select(p => Summary(p, _site.Slug, name, Viewer, ViewerFormat)).ToList();
    }

    /// <param name="zone">The viewer's clock, for the times in <see cref="PlanSummaryView.Detail"/>.</param>
    /// <param name="format">How the viewer reads those times.</param>
    internal static PlanSummaryView Summary(ConfigPlan p, string slug, string siteName, TimeZoneInfo zone, DisplayFormat format) => new()
    {
        Id = p.Id,
        SiteSlug = slug,
        SiteName = siteName,
        Name = p.Name,
        Status = p.Status,
        WatchUntil = p.WatchUntil,
        StartedAt = p.CompletedAt,
        Detail = p.Status switch
        {
            ConfigPlanStatus.PendingApproval => $"{TimeFormatHelper.Pluralize(p.ObjectCount, "object")}{(p.ScheduledFor is { } s ? $", scheduled {TimeFormatHelper.FormatLocalDateTime(s, zone, format)}" : "")}",
            ConfigPlanStatus.Scheduled or ConfigPlanStatus.Approved => p.ScheduledFor is { } s2 ? $"Scheduled {TimeFormatHelper.FormatLocalDateTime(s2, zone, format)}" : "Approved, ready to apply",
            ConfigPlanStatus.Watching => $"Commit-confirmed until {TimeFormatHelper.ToLocal(p.WatchUntil ?? DateTime.UtcNow, zone).ToString(format.Time, DisplayFormat.Culture)}",
            ConfigPlanStatus.Applied => $"Applied {TimeFormatHelper.FormatLocalDateTime(p.CompletedAt ?? p.UpdatedAt, zone, format)}",
            ConfigPlanStatus.Reverted => p.Message ?? "Reverted",
            ConfigPlanStatus.Failed => p.Message ?? "Failed",
            _ => $"{TimeFormatHelper.Pluralize(p.ObjectCount, "object")}, {TimeFormatHelper.Pluralize(p.DeviceCount, "device")}",
        },
    };

    public async Task SavePlanAsync(int planId, PlanAcknowledgements acks, DateTime? scheduledForUtc, bool applyOnApproval, CancellationToken cancellationToken = default)
    {
        await Plans.SaveAcknowledgementsAsync(planId, acks, cancellationToken);
        await Plans.ScheduleAsync(planId, scheduledForUtc, applyOnApproval, cancellationToken);
    }

    public Task SubmitPlanAsync(int planId, CancellationToken cancellationToken = default) => Plans.SubmitAsync(planId, Actor, cancellationToken);

    public Task ApprovePlanAsync(int planId, CancellationToken cancellationToken = default) => Plans.ApproveAsync(planId, Actor, cancellationToken);

    public async Task<string?> ApplyPlanAsync(int planId, CancellationToken cancellationToken = default)
    {
        var loaded = await Plans.LoadAsync(planId, cancellationToken) ?? throw new InvalidOperationException("Plan not found.");
        var settings = await Repo.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);
        var isAdmin = await CallerIsSiteAdminAsync();
        var needsApproval = ApprovalRequired(settings, loaded.Plan, loaded.Doc, isAdmin);
        if (loaded.Plan.ScheduledFor is { } at && at > DateTime.UtcNow && !needsApproval)
        {
            // A schedule set on an approval-free plan books it rather than applying now. Readiness is
            // checked here with the booker's role: the scheduled tick applies without a person present.
            var remaining = PlanReadiness.Remaining(loaded.Doc, loaded.Acks, isAdmin);
            if (remaining.Count > 0) return "Still open: " + string.Join(", ", remaining) + ".";
            var plan = loaded.Plan;
            plan.Status = ConfigPlanStatus.Scheduled;
            plan.AppliedBy = Actor;
            await Repo.UseAsync((r, c) => r.UpdatePlanAsync(plan, c), cancellationToken);
            return null;
        }
        return await Plans.ApplyAsync(planId, new PlanActor(Actor, isAdmin), needsApproval, automatic: false, cancellationToken);
    }

    public Task CancelPlanAsync(int planId, CancellationToken cancellationToken = default) => Plans.CancelAsync(planId, cancellationToken);

    public async Task<string?> RevertPlanAsync(int planId, CancellationToken cancellationToken = default)
    {
        var loaded = await Plans.LoadAsync(planId, cancellationToken) ?? throw new InvalidOperationException("Plan not found.");
        var isAdmin = await CallerIsSiteAdminAsync();
        var settings = await Repo.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);
        // An Operator reverts without approval only inside the emergency window (spec: 24 hours).
        var recent = loaded.Plan.CompletedAt is { } done && DateTime.UtcNow - done <= TimeSpan.FromHours(24);
        if (!isAdmin && settings.ApprovalsEnabled && !(settings.EmergencyRollbackWithoutApproval && recent))
            return "Approvals are on for this site. A Site Admin reverts this plan, or roll back to the snapshot taken before it from Snapshots and submit that plan.";
        return await Plans.RevertAsync(planId, $"Reverted by {Actor}", [], automatic: false, cancellationToken, new PlanActor(Actor, isAdmin));
    }

    public async Task<byte[]?> GetPlanReportPdfAsync(int planId, CancellationToken cancellationToken = default)
    {
        var plan = await Repo.UseAsync((r, c) => r.GetPlanAsync(planId, c), cancellationToken);
        var report = RolloutReport.Parse(plan?.ReportJson);
        return report == null ? null : new RolloutReportPdfGenerator(timeZone: Viewer, format: ViewerFormat).GenerateReportBytes(report, await SiteNameAsync(cancellationToken));
    }

    // ---------- Settings, Baseline, drift ----------

    public Task<ChangeControlSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
        Repo.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);

    public async Task SaveSettingsAsync(ChangeControlSettings settings, CancellationToken cancellationToken = default)
    {
        settings.KeepEveryChangeDays = Math.Clamp(settings.KeepEveryChangeDays, 1, 3650);
        settings.KeepDailyDays = Math.Clamp(settings.KeepDailyDays, settings.KeepEveryChangeDays, 3650);
        settings.PollIntervalSeconds = Math.Clamp(settings.PollIntervalSeconds, 30, 600);
        settings.CommitWindowMinutes = Math.Clamp(settings.CommitWindowMinutes, 1, 60);
        settings.AgentCommitWindowMinutes = Math.Clamp(settings.AgentCommitWindowMinutes, 1, 120);
        settings.ConsoleBackupsToKeep = Math.Clamp(settings.ConsoleBackupsToKeep, 0, 100);
        await Repo.UseAsync((r, c) => r.SaveSettingsAsync(settings, c), cancellationToken);
        Engine.PollSoon();
    }

    public async Task SetBaselineAsync(int? snapshotId, CancellationToken cancellationToken = default)
    {
        await Repo.UseAsync(async (r, c) =>
        {
            await r.SetBaselineSnapshotAsync(snapshotId, c);
            if (snapshotId != null)
            {
                var settings = await r.GetSettingsAsync(c);
                settings.BaselineTemplateId = null;
                await r.SaveSettingsAsync(settings, c);
            }
        }, cancellationToken);
    }

    public async Task AcceptLiveAsBaselineAsync(CancellationToken cancellationToken = default)
    {
        var snap = await Engine.TakeSnapshotAsync(ConfigSnapshotTrigger.Manual, Actor, $"Baseline, accepted by {Actor}", cancellationToken)
                   ?? throw new InvalidOperationException("Could not read the live config.");
        await SetBaselineAsync(snap.Id, cancellationToken);
    }

    public async Task SetBaselineTemplateAsync(int? templateId, CancellationToken cancellationToken = default)
    {
        await Repo.UseAsync(async (r, c) =>
        {
            var settings = await r.GetSettingsAsync(c);
            settings.BaselineTemplateId = templateId;
            await r.SaveSettingsAsync(settings, c);
            if (templateId != null) await r.SetBaselineSnapshotAsync(null, c);
        }, cancellationToken);
    }

    public async Task<DriftView> GetDriftAsync(CancellationToken cancellationToken = default)
    {
        var baseline = await BaselineStateAsync(cancellationToken);
        if (baseline is not { } b) return new DriftView();
        var latest = await Repo.UseAsync((r, c) => r.GetLatestSnapshotAsync(c), cancellationToken);
        if (latest == null || await Engine.LoadSnapshotStateAsync(latest.Id, cancellationToken) is not { } current) return new DriftView { HasBaseline = true, BaselineLabel = b.Label };
        var drift = DriftCalculator.DriftObjects(b.State, current, b.Options);
        var views = new List<CompareObjectView>();
        foreach (var o in drift.Objects)
        {
            var view = ObjectView(ChangeControlSiteEngine.ToRecord(o, drift.BeforeNames, drift.AfterNames));
            if (o.Action == ConfigChangeAction.Created) KeyFields.Apply(view, o, drift.AfterNames, current);
            else if (o.Action == ConfigChangeAction.Deleted) KeyFields.Apply(view, o, drift.BeforeNames, b.State);
            views.Add(new CompareObjectView { Object = view });
        }
        var settings = await Repo.UseAsync((r, c) => r.GetSettingsAsync(c), cancellationToken);
        return new DriftView
        {
            HasBaseline = true,
            BaselineLabel = b.Label,
            BaselineSnapshotId = b.SnapshotId,
            BaselineTemplateId = settings.BaselineTemplateId,
            Objects = views,
        };
    }
}
