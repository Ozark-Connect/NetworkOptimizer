using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.ApAgent;
using NetworkOptimizer.Web.Services.Authorization;
using NetworkOptimizer.Web.Services.DevicePage;
using NetworkOptimizer.Web.Services.Monitoring;
using NetworkOptimizer.Web.Services.Monitoring.LanHealth;
using NetworkOptimizer.Web.Services.Monitoring.HealthChecks;
using NetworkOptimizer.Web.Services.Monitoring.RebootReason;

namespace NetworkOptimizer.Web.Endpoints;

public static class DeviceHealthChartEndpoints
{
    public static void Map(WebApplication app)
    {
        // Gate 2 (design doc 06): the whole group carries authorization metadata, which is what
        // architecture test A1 checks. The policy short-circuits when the install has
        // authentication disabled (GlobalRoleHandler).
        var group = app.MapGroup("").RequireAuthorization(Policies.RequireViewer);

        // One device's Wi-Fi history for Device Details. The console holds it, not InfluxDB, so it is its own request: a slow
        // or absent console never holds back the charts drawn from monitoring data.
        group.MapGet("/api/monitoring/devices/{mac}/wifi-metrics", async (
            string mac,
            WiFiOptimizerService wifi,
            int? rangeHours,
            DateTime? from,
            DateTime? to) =>
        {
            var (queryFrom, queryTo) = Window(rangeHours, from, to);
            foreach (var granularity in DeviceWifiMetrics.Granularities(queryTo - queryFrom))
            {
                var rows = await wifi.GetApMetricsAsync([DeviceWifiMetrics.ConsoleMac(mac)], queryFrom, queryTo, granularity);
                var metrics = DeviceWifiMetrics.Build(rows, queryFrom, queryTo, DeviceWifiMetrics.Step(granularity));
                if (metrics.Count > 0) return Results.Ok(new { metrics });
            }
            return Results.Ok(new { metrics = new Dictionary<string, object>() });
        });

        // One device's mesh links on the same window: each band's link speed and signal, both ways. Its own request, as the
        // Wi-Fi history is, so neither waits for the other.
        group.MapGet("/api/monitoring/devices/{mac}/mesh-metrics", async (
            string mac,
            ILanHealthService lanHealth,
            int? rangeHours,
            DateTime? from,
            DateTime? to,
            CancellationToken ct) =>
        {
            var (queryFrom, queryTo) = Window(rangeHours, from, to);
            static object Points(IReadOnlyList<MeshBackhaulPoint> points) => points.Select(p => new { time = p.At, value = p.Value });
            var links = await lanHealth.GetDeviceMeshAsync(mac, queryFrom, queryTo, ct);
            return Results.Ok(new
            {
                links = links.Where(l => l.Lines.Count > 0).Select(l => new
                {
                    id = l.Link.Id,
                    uplink = l.Uplink,
                    parent = l.Link.Upstream.DeviceName,
                    child = l.Link.Downstream.DeviceName,
                    lines = l.Lines.Select(m => new
                    {
                        band = LinkCharts.BandKey(m.Band),
                        up = m.FromChild,
                        speed = Points(m.SpeedBps),
                        signal = Points(m.SignalDbm),
                    }),
                }),
            });
        });

        group.MapGet("/api/monitoring/device-health-chart", async (
            MonitoringInfluxClient influx,
            SiteDbContextFactory siteDbFactory,
            SiteContextService siteContext,
            AgentProbeResultSink probeSink,
            HealthCheckTemplateService templateService,
            WanCounterInterfaces wanCounters,
            UniFiConnectionService connectionService,
            int? rangeHours,
            DateTime? from,
            DateTime? to,
            bool? wanThroughput,
            bool? radioTemps,
            string? device,
            CancellationToken ct) =>
        {
            var (queryFrom, queryTo) = Window(rangeHours, from, to);

            await using var db = siteDbFactory.CreateForSite(siteContext.Slug, siteContext.IsDefault);
            var targets = await db.MonitoringTargets.AsNoTracking()
                .Where(t => t.TargetType == MonitoringTargetType.Fabric && t.RetiredAt == null)
                .OrderBy(t => t.Name)
                .Select(t => new { t.TargetId, t.Name, t.DeviceMac })
                .ToListAsync(ct);

            // The device page pins the charts to its one device. A device with no fabric target (its probe
            // retired or never made) still has health samples, so it charts under the console's name.
            var pin = string.IsNullOrWhiteSpace(device) ? null : NormalizeMac(device);
            if (pin != null)
            {
                targets = targets.Where(t => !string.IsNullOrEmpty(t.DeviceMac) && NormalizeMac(t.DeviceMac) == pin).Take(1).ToList();
                if (targets.Count == 0)
                {
                    var known = (await connectionService.GetDiscoveredDevicesAsync(ct))
                        .FirstOrDefault(d => !string.IsNullOrEmpty(d.Mac) && NormalizeMac(d.Mac) == pin);
                    if (known != null) targets.Add(new { TargetId = (string)null!, Name = known.Name, DeviceMac = (string?)known.Mac });
                }
            }

            if (targets.Count == 0)
                return Results.Ok(new { devices = Array.Empty<object>(), customFields = Array.Empty<object>() });

            var window = MonitoringInfluxClient.DeviceChartWindow(queryTo - queryFrom, targets.Count);
            var deviceMacs = targets
                .Where(t => !string.IsNullOrEmpty(t.DeviceMac))
                .Select(t => t.DeviceMac!)
                .ToList();

            var customOidConfigs = await db.CustomOidConfigurations
                .Where(c => c.Enabled && c.Scope == Storage.Models.CustomOidScope.DeviceLevel
                    && deviceMacs.Contains(c.DeviceMac))
                .ToListAsync(ct);

            var customFieldDefs = customOidConfigs
                .GroupBy(c => c.FieldName)
                .Select(g => new { fieldName = g.Key, description = g.First().Description ?? g.Key })
                .ToList();

            var customFieldNames = customFieldDefs.Select(f => f.fieldName).ToList();

            // Health checks chart below the custom OIDs: one chart per field name, so two devices
            // running the same template share a chart the way custom OIDs do. The threshold and
            // operator come from the first definition of each field; a user who gives two devices
            // different thresholds under one field name sees the first one drawn.
            var healthChecks = await db.HealthCheckDefinitions.AsNoTracking()
                .Where(c => c.Enabled && deviceMacs.Contains(c.DeviceMac))
                .ToListAsync(ct);
            var templates = healthChecks.Count > 0 ? templateService.GetTemplates() : Array.Empty<HealthCheckTemplate>();
            var healthCheckDefs = healthChecks
                .GroupBy(c => c.FieldName)
                .Select(g =>
                {
                    var first = g.First();
                    var template = templates.FirstOrDefault(t => string.Equals(t.Id, first.TemplateId, StringComparison.OrdinalIgnoreCase));
                    return new
                    {
                        fieldName = HealthCheckEvaluation.ValueField(g.Key),
                        name = first.Name,
                        threshold = first.Threshold,
                        op = HealthCheckEvaluation.OperatorSymbol(first.Operator),
                        unit = template?.Unit ?? "",
                    };
                })
                .ToList();

            // The gateway is flagged on every response (from the cached device list), so the chart
            // knows when it is the only device selected. Its summed WAN rates are read only when the
            // chart asks: it shows them only then.
            string? gatewayKey = null;
            // Devices with Wi-Fi radios: access points, and gateways with built-in Wi-Fi. Radio
            // Temperatures shows only while every device on screen is one, and only then are its
            // fields queried.
            var radioKeys = new HashSet<string>(StringComparer.Ordinal);
            // Type and searchable fields for the filters beside the time controls, which match the way
            // the Dashboard's Device Status card does (DeviceStatusFilter).
            var discoveredByMac = new Dictionary<string, NetworkOptimizer.UniFi.DiscoveredDevice>(StringComparer.Ordinal);
            try
            {
                var discovered = await connectionService.GetDiscoveredDevicesAsync(ct);
                foreach (var d in discovered)
                    if (!string.IsNullOrEmpty(d.Mac)) discoveredByMac.TryAdd(NormalizeMac(d.Mac), d);
                var gw = NetworkOptimizer.UniFi.UniFiDiscovery.SiteGateway(discovered);
                if (!string.IsNullOrEmpty(gw?.Mac)) gatewayKey = NormalizeMac(gw.Mac);
                foreach (var d in discovered)
                    if (!string.IsNullOrEmpty(d.Mac) && (d.Type == DeviceType.AccessPoint || d.RadioTable is { Count: > 0 }))
                        radioKeys.Add(NormalizeMac(d.Mac));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }

            object? wanRates = null;
            if (wanThroughput == true)
            {
                // The interfaces the WAN live chart stacks for All WANs, one per WAN. Left null when no
                // WAN resolves, so a site without WAN counters shows no empty card.
                var (gatewayMac, wanIfNames) = await wanCounters.AllAsync(ct);
                if (gatewayMac != null && wanIfNames.Count > 0)
                {
                    var rates = await influx.QueryGatewayWanRatesAsync(gatewayMac, wanIfNames, queryFrom, queryTo, window,
                        sumAcrossInterfaces: true, ct: ct);
                    wanRates = new
                    {
                        download = rates.Select(p => new { time = p.Time.ToString("o"), value = p.DownloadBps }),
                        upload = rates.Select(p => new { time = p.Time.ToString("o"), value = p.UploadBps }),
                    };
                }
            }

            var result = new List<object>();
            var deviceTypes = new List<DeviceType>();
            foreach (var t in targets)
            {
                if (string.IsNullOrEmpty(t.DeviceMac)) continue;
                var points = await influx.QueryDeviceHealthAsync(t.DeviceMac, queryFrom, queryTo, window, ct: ct);

                Dictionary<string, List<(DateTime Time, double Value)>>? customData = null;
                var deviceCustomFields = customOidConfigs
                    .Where(c => c.DeviceMac == t.DeviceMac)
                    .Select(c => c.FieldName)
                    .Distinct()
                    .ToList();
                if (deviceCustomFields.Count > 0)
                    customData = await influx.QueryCustomOidFieldsAsync(
                        t.DeviceMac, deviceCustomFields, queryFrom, queryTo, window, ct: ct);

                Dictionary<string, List<(DateTime Time, double Value)>>? checkData = null;
                var deviceCheckFields = healthChecks
                    .Where(c => c.DeviceMac == t.DeviceMac)
                    .Select(c => HealthCheckEvaluation.ValueField(c.FieldName))
                    .Distinct()
                    .ToList();
                if (deviceCheckFields.Count > 0)
                    checkData = await influx.QueryCustomOidFieldsAsync(
                        t.DeviceMac, deviceCheckFields, queryFrom, queryTo, window, ct: ct);

                var hasRadios = radioKeys.Contains(NormalizeMac(t.DeviceMac));
                discoveredByMac.TryGetValue(NormalizeMac(t.DeviceMac), out var known);
                var type = known?.Type ?? DeviceType.Unknown;
                deviceTypes.Add(type);
                Dictionary<string, List<(DateTime Time, double Value)>>? radioData = null;
                if (radioTemps == true && hasRadios)
                    radioData = await influx.QueryCustomOidFieldsAsync(
                        t.DeviceMac, ApAgentThermalReader.RadioTempFields, queryFrom, queryTo, window, ct: ct);

                result.Add(new
                {
                    name = t.Name,
                    mac = t.DeviceMac,
                    isGateway = gatewayKey != null && NormalizeMac(t.DeviceMac) == gatewayKey,
                    hasRadios,
                    type = type.ToString(),
                    terms = new[] { t.Name, known?.Name, known?.DisplayIpAddress, known?.FriendlyModelName, known?.Model, known?.Firmware, t.DeviceMac }
                        .Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.OrdinalIgnoreCase),
                    typeWords = DeviceStatusFilter.TypeWordsFor(type),
                    radios = radioData?.ToDictionary(
                        kvp => kvp.Key[ApAgentThermalReader.RadioTempFieldPrefix.Length..],
                        kvp => kvp.Value.Select(v => new { time = v.Time.ToString("o"), value = v.Value })),
                    data = points.Select(p => new
                    {
                        time = p.Time.ToString("o"),
                        cpu = p.CpuPercent,
                        mem = p.MemoryUsedPercent,
                        temp = p.TemperatureC,
                        fan = p.FanSpeedRpm,
                        clients = p.ClientCount
                    }),
                    custom = customData?.ToDictionary(
                        kvp => kvp.Key,
                        kvp => kvp.Value.Select(v => new { time = v.Time.ToString("o"), value = v.Value })),
                    checks = checkData?.ToDictionary(
                        kvp => kvp.Key,
                        kvp => kvp.Value.Select(v => new { time = v.Time.ToString("o"), value = v.Value }))
                });
            }

            // Grouped rather than ToDictionary'd: two Fabric targets can carry the same DeviceMac,
            // and a duplicate key would throw out of the whole response - charts included, not
            // just the marks.
            var macsByNormalized = targets
                .Where(t => !string.IsNullOrEmpty(t.DeviceMac))
                .GroupBy(t => NormalizeMac(t.DeviceMac!))
                .ToDictionary(g => g.Key, g => (Key: g.First().DeviceMac!, Name: g.First().Name));

            var events = await BuildAnnotationsAsync(influx, db, macsByNormalized, queryFrom, queryTo, ct, linkFarEnds: pin != null);

            // The device page's own charts: the device's throughput (an access point's from its uplink: its radio
            // interfaces over-count) and its fabric target's latency and loss.
            object? fabricThroughput = null, fabricLatency = null;
            if (pin != null)
            {
                var t0 = targets[0];
                discoveredByMac.TryGetValue(pin, out var pinned);
                if (pinned?.Type is DeviceType.Switch or DeviceType.Gateway or DeviceType.AccessPoint)
                {
                    var isAp = pinned.Type == DeviceType.AccessPoint;
                    var rates = isAp
                        ? await (await ApUplinkThroughput.ResolveAsync(db, pinned, ct)).QueryAsync(influx, queryFrom, queryTo, window, ct: ct)
                        : await influx.QueryDeviceFabricThroughputAsync(t0.DeviceMac!, pinned.Type == DeviceType.Gateway, queryFrom, queryTo, window, ct: ct);
                    fabricThroughput = new
                    {
                        // In the order of the maps' down and up arrows.
                        names = isAp ? new[] { "Download", "Upload" } : new[] { "Ingress", "Egress" },
                        ingress = rates.Select(p => new { time = p.Time.ToString("o"), value = p.DownloadBps }),
                        egress = rates.Select(p => new { time = p.Time.ToString("o"), value = p.UploadBps }),
                    };
                }
                // A gateway only its own agent probes has no latency to show, as its tiles do.
                if (!string.IsNullOrEmpty(t0.TargetId)
                    && !(pinned?.Type == DeviceType.Gateway && await probeSink.GatewayProbedOnlyFromItselfAsync(siteContext.Slug, ct)))
                {
                    var lat = await influx.QueryLatencyAsync(t0.TargetId, queryFrom, queryTo, window, ct: ct);
                    fabricLatency = new
                    {
                        rtt = lat.Select(p => new { time = p.Time.ToString("o"), value = p.RttAvgMs }),
                        loss = lat.Select(p => new { time = p.Time.ToString("o"), value = p.LossPercent }),
                    };
                }
            }

            return Results.Ok(new { devices = result, customFields = customFieldDefs, healthChecks = healthCheckDefs, events, wanThroughput = wanRates, radioTemps = radioTemps == true,
                fabricThroughput, fabricLatency,
                types = DeviceStatusFilter.PresentTypes(deviceTypes)
                    // A monitored device the console does not list (a third-party SNMP device) has no type.
                    .Select(x => new { type = x.Type.ToString(), label = x.Type == DeviceType.Unknown ? "Other" : x.Type.ToDisplayName(), count = x.Count }) });
        });
    }

    /// <summary>
    /// Alert event types that are already covered by a richer source and must not be annotated twice.
    /// The reboot alert and the Influx reboot record describe the same restart, but only the Influx
    /// record carries the category, the evidence and the firmware - and it is written for every boot,
    /// not just the ones recent enough to alert on.
    /// </summary>
    private static readonly HashSet<string> AlertTypesCoveredElsewhere =
        new(StringComparer.OrdinalIgnoreCase)
        {
            DeviceRebootAlertEvaluator.RebootEventType, HealthCheckAlertTypes.Action,
            RadioHealthAlertEvaluator.ThrottleEventType,
        };

    /// <summary>Short label for a health check remedy mark: the check, then what it did.</summary>
    internal static string ActionLabel(string checkName, string remedy)
    {
        var did = remedy switch
        {
            "RestartService" => "restarted service",
            "KillProcess" => "killed process",
            "RebootDevice" => "rebooted",
            "CycleUpstreamPort" => "bounced the link",
            _ => "action",
        };
        return string.IsNullOrWhiteSpace(checkName) ? $"Health check {did}" : $"{checkName}: {did}";
    }

    /// <summary>
    /// Reboot categories the operator did not ask for. Mirrors DeviceRebootReason.IsUnexpected,
    /// which lives in the Web services tier and works on the enum rather than the stored string.
    /// </summary>
    private static readonly HashSet<string> UnexpectedRebootCategories =
        new(StringComparer.OrdinalIgnoreCase)
        {
            nameof(RebootCategory.PowerLoss), nameof(RebootCategory.AbruptStop),
            nameof(RebootCategory.KernelPanic), nameof(RebootCategory.HardwareHang),
            nameof(RebootCategory.Watchdog),
        };

    /// <summary>
    /// The events worth marking on a device's health charts, over the same window as the series.
    /// </summary>
    /// <param name="influx">Time-series client, source of the reboot records.</param>
    /// <param name="db">Site database, source of the device-scoped alert history.</param>
    /// <param name="macsByNormalized">
    /// Charted devices, keyed by normalized MAC so both sources can be matched against them. The
    /// value carries the series key the chart filters on (the target's own MAC spelling) and the
    /// device's display name, which rides down with each event so the mark layer never has to
    /// look a series up.
    /// </param>
    /// <param name="from">Window start.</param>
    /// <param name="to">Window end.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="excludeAlertTypes">Alert types the caller marks itself, left out here (SFP Stats' own SFP alerts).</param>
    /// <param name="excludeLinkAlerts">Leaves out alerts that carry a <c>link_id</c>, for a caller that marks them per port.</param>
    /// <param name="linkFarEnds">Marks a link alert on the downstream device too, for a page about one device.</param>
    internal static async Task<List<object>> BuildAnnotationsAsync(
        MonitoringInfluxClient influx,
        NetworkOptimizerDbContext db,
        Dictionary<string, (string Key, string Name)> macsByNormalized,
        DateTime from,
        DateTime to,
        CancellationToken ct,
        IReadOnlySet<string>? excludeAlertTypes = null,
        bool excludeLinkAlerts = false,
        bool linkFarEnds = false)
    {
        // Carried alongside the payload so the two sources can be merged into one time-ordered
        // list; the payload itself stays an anonymous object to keep the JSON property names
        // literal, the way the rest of this endpoint's response is built.
        var events = new List<(DateTime At, object Payload)>();
        if (macsByNormalized.Count == 0) return new List<object>();

        // Reboots. Influx holds these in the long-term bucket, so this reaches as far back as the
        // chart's 30d preset does - but "one record per boot" is the intent, not the reality, so
        // the raw rows are collapsed to one mark per boot first.
        var reboots = CollapseToOneRecordPerBoot(
            await influx.QueryDeviceRebootsInRangeAsync(from, to, ct));
        var rolloutSteps = reboots.Count == 0 ? [] : await RolloutStepsAsync(db, from, to, ct);

        foreach (var reboot in reboots)
        {
            if (!macsByNormalized.TryGetValue(NormalizeMac(reboot.DeviceMac), out var series)) continue;

            var unexpected = UnexpectedRebootCategories.Contains(reboot.Category);
            events.Add((reboot.BootedAt, new
            {
                key = series.Key,
                device = series.Name,
                time = reboot.BootedAt.ToString("o"),
                kind = "reboot",
                severity = unexpected ? "warning" : "info",
                title = string.IsNullOrWhiteSpace(reboot.Summary) ? "Restarted" : reboot.Summary,
                detail = string.IsNullOrWhiteSpace(reboot.FirmwareVersion)
                    ? reboot.Detail
                    : string.IsNullOrWhiteSpace(reboot.Detail)
                        ? $"Firmware {reboot.FirmwareVersion}"
                        : $"{reboot.Detail}. Firmware {reboot.FirmwareVersion}",
                firmware = FirmwareVersionFormat.ShortOrNull(reboot.FirmwareVersion),
                link = DeviceEventLinks.ForReboot(series.Key, reboot.BootedAt, rolloutSteps),
            }));
        }

        // Health check remedies. Long-term like reboots, and drawn as their own kind: the alert
        // that announced the action is filtered out below so one restart is not marked twice.
        foreach (var action in await influx.QueryHealthCheckEventsAsync(from, to, ct))
        {
            if (!macsByNormalized.TryGetValue(NormalizeMac(action.DeviceMac), out var series)) continue;
            events.Add((action.At, new
            {
                key = series.Key,
                device = series.Name,
                time = action.At.ToString("o"),
                kind = "action",
                severity = action.Severity == "critical" ? "critical" : "warning",
                title = ActionLabel(action.CheckName, action.Remedy),
                detail = action.Detail,
                reading = action.Value?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                link = DeviceEventLinks.OnPage(series.Key, action.At),
            }));
        }

        // Radio thermal throttling. Long-term like reboots; the alert announcing it is filtered out
        // below so one episode is not marked twice.
        foreach (var throttle in await influx.QueryRadioThrottleEventsAsync(from, to, ct))
        {
            if (!macsByNormalized.TryGetValue(NormalizeMac(throttle.DeviceMac), out var series)) continue;
            var radio = string.IsNullOrEmpty(throttle.Band) ? throttle.Radio : throttle.Band;
            events.Add((throttle.At, new
            {
                key = series.Key,
                device = series.Name,
                time = throttle.At.ToString("o"),
                kind = "alert",
                severity = "warning",
                title = $"{radio} radio thermal throttling",
                detail = throttle.Detail,
                reading = throttle.TempC?.ToString("0", System.Globalization.CultureInfo.InvariantCulture) is { } c ? $"{c} °C" : null,
                link = DeviceEventLinks.ForThrottle(series.Key, throttle.At),
            }));
        }

        var alerts = await DeviceAlertsAsync(db, macsByNormalized, from, to, linkFarEnds, ct);

        foreach (var alert in alerts)
        {
            if (AlertTypesCoveredElsewhere.Contains(alert.EventType)) continue;
            if (excludeAlertTypes?.Contains(alert.EventType) == true) continue;
            if (excludeLinkAlerts && SfpChartEndpoints.LinkId(alert.ContextJson) != null) continue;
            var series = alert.Series;

            // TriggeredAt is written as UtcNow but comes back from SQLite as Unspecified, and "o"
            // on an Unspecified value emits no zone - which the browser then reads as LOCAL time,
            // putting every alert mark hours away from the event it describes.
            var triggeredAtUtc = DateTime.SpecifyKind(alert.TriggeredAt, DateTimeKind.Utc);

            events.Add((triggeredAtUtc, new
            {
                key = series.Key,
                device = series.Name,
                time = triggeredAtUtc.ToString("o"),
                kind = "alert",
                severity = alert.Severity switch
                {
                    AlertSeverity.Critical or AlertSeverity.Error => "critical",
                    AlertSeverity.Warning => "warning",
                    _ => "info",
                },
                title = AlertLabel(alert.EventType, alert.Title),
                detail = alert.Message,
                reading = AlertReading(alert.EventType, alert.Message),
                link = DeviceEventLinks.ForAlert(alert.EventType, alert.SourceUrl, alert.ContextJson, series.Key, triggeredAtUtc),
            }));
        }

        return events.OrderBy(e => e.At).Select(e => e.Payload).ToList();
    }

    /// <summary>An alert with the charted device it is marked on.</summary>
    internal sealed record DeviceAlert(string EventType, AlertSeverity Severity, string Title, string Message, DateTime TriggeredAt,
        string? ContextJson, string? SourceUrl, (string Key, string Name) Series);

    /// <summary>
    /// The window's alerts about the charted devices. A link alert is stored on the link's upstream device;
    /// <paramref name="linkFarEnds"/> also returns it for the downstream one. Only for a page about one device: on
    /// charts of every device it would mark the same alert twice.
    /// </summary>
    internal static async Task<List<DeviceAlert>> DeviceAlertsAsync(NetworkOptimizerDbContext db,
        IReadOnlyDictionary<string, (string Key, string Name)> macsByNormalized, DateTime from, DateTime to, bool linkFarEnds, CancellationToken ct)
    {
        // DeviceId holds a MAC for the device evaluators but an unrelated key for others ("all-wans", a WAN key,
        // "network-audit"), in whatever spelling the evaluator had. Narrowing in SQL to a charted device's plausible
        // spellings keeps a noisy 30d window out of memory; the normalized compare below is still the decider.
        var macCandidates = macsByNormalized
            .SelectMany(kvp => new[]
            {
                kvp.Value.Key, kvp.Value.Key.ToLowerInvariant(), kvp.Value.Key.ToUpperInvariant(),
                kvp.Key, kvp.Key.ToUpperInvariant(),
            })
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var rows = await db.AlertHistory.AsNoTracking()
            .Where(a => a.DeviceId != null && a.TriggeredAt >= from && a.TriggeredAt <= to
                && (macCandidates.Contains(a.DeviceId) || (linkFarEnds && a.ContextJson != null && a.ContextJson.Contains("\"link_id\""))))
            .Select(a => new { a.EventType, a.Severity, a.Title, a.Message, a.DeviceId, a.TriggeredAt, a.ContextJson, a.SourceUrl })
            .ToListAsync(ct);
        var alerts = new List<DeviceAlert>();
        foreach (var a in rows)
        {
            if (!macsByNormalized.TryGetValue(NormalizeMac(a.DeviceId!), out var series))
            {
                if (!linkFarEnds || SfpChartEndpoints.LinkId(a.ContextJson) is not { } link) continue;
                series = macsByNormalized.Values.FirstOrDefault(s => LanLinkBuilder.Touches(link, s.Key));
                if (series.Key == null) continue;
            }
            alerts.Add(new(a.EventType, a.Severity, a.Title, a.Message, a.TriggeredAt, a.ContextJson, a.SourceUrl, series));
        }
        return alerts;
    }

    /// <summary>The rollout steps commanded around the window, for a reboot's link to the rollout behind it.</summary>
    private static async Task<List<DeviceEventLinks.RolloutStep>> RolloutStepsAsync(NetworkOptimizerDbContext db, DateTime from, DateTime to, CancellationToken ct)
    {
        var since = from.AddHours(-2);
        var rows = await db.FirmwareRolloutSteps.AsNoTracking()
            .Where(s => s.CommandedAt != null && s.CommandedAt >= since && s.CommandedAt <= to)
            .Select(s => new { s.PlanId, s.DeviceMac, s.CommandedAt, s.BackAt }).ToListAsync(ct);
        return rows.Select(r => new DeviceEventLinks.RolloutStep(r.PlanId, r.DeviceMac,
            DateTime.SpecifyKind(r.CommandedAt!.Value, DateTimeKind.Utc),
            r.BackAt is { } back ? DateTime.SpecifyKind(back, DateTimeKind.Utc) : null)).ToList();
    }

    /// <summary>
    /// Two reboot records this far apart describe the same boot. Matches the tolerance
    /// DeviceRebootTracker itself uses to decide whether a device is still on the boot it
    /// last saw, so the chart and the tracker agree on what "one boot" means.
    /// </summary>
    private static readonly TimeSpan BootMatchTolerance = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Collapses the stored reboot records to one per boot.
    ///
    /// A boot is supposed to occupy a single point, rewritten in place when it is re-probed. In
    /// practice one boot can hold several: on the NAS site, 77 stored records over 90 days
    /// describe 11 real boots, in bursts spanning under a second, carrying different classifier
    /// versions and sometimes contradicting each other on the category. That is a write-path
    /// defect and it is not fixed here; the read side just has to stop reporting one restart as
    /// nine, which is what the reboot-reason display already gets for free by taking only the
    /// latest record per device.
    ///
    /// The survivor is the one classified by the newest rules, since a bumped classifier means
    /// the older records were re-probed precisely because their verdict was not trusted; ties go
    /// to the latest instant, which is what the tracker's own seed query picks.
    ///
    /// Records naming different firmware are never merged, however close together they sit: a
    /// device cannot swap images without restarting, so those are separate boots and each earns
    /// its own mark. This is what keeps a reflash pair - a downgrade and the roll-forward behind
    /// it, minutes apart - from being drawn as one restart.
    /// </summary>
    internal static List<MonitoringInfluxClient.DeviceRebootPoint> CollapseToOneRecordPerBoot(
        IReadOnlyList<MonitoringInfluxClient.DeviceRebootPoint> records)
    {
        var kept = new List<MonitoringInfluxClient.DeviceRebootPoint>();

        foreach (var group in records.GroupBy(r => NormalizeMac(r.DeviceMac)))
        {
            MonitoringInfluxClient.DeviceRebootPoint? best = null;
            // Measured from the boot the cluster opened with, not from whichever record is
            // currently winning it - otherwise the window slides forward with every swap and a
            // long enough run of records would swallow a genuinely separate restart.
            DateTime clusterStart = default;
            string? clusterFirmware = null;

            foreach (var record in group.OrderBy(r => r.BootedAt))
            {
                if (best is not null && record.BootedAt - clusterStart <= BootMatchTolerance
                    && !RebootReasonParser.NamesADifferentImage(clusterFirmware, record.FirmwareVersion))
                {
                    clusterFirmware ??= record.FirmwareVersion;
                    if (record.ClassifierVersion > best.ClassifierVersion
                        || (record.ClassifierVersion == best.ClassifierVersion
                            && record.BootedAt >= best.BootedAt))
                    {
                        best = record;
                    }
                    continue;
                }

                if (best is not null) kept.Add(best);
                best = record;
                clusterStart = record.BootedAt;
                clusterFirmware = record.FirmwareVersion;
            }

            if (best is not null) kept.Add(best);
        }

        return kept;
    }

    /// <summary>
    /// Short label for an alert mark: the alert's own noun, without the device name the chart
    /// already shows. Falls back to the stored title when the event type is not one we name.
    /// </summary>
    internal static string AlertLabel(string eventType, string title) => eventType switch
    {
        "device.offline" => "Offline",
        "device.recovered" => "Recovered",
        DeviceStateAlertEvaluator.UnmanagedEventType => "Not Reporting",
        DeviceStateAlertEvaluator.ManagedEventType => "Reporting Again",
        "monitoring.target_offline" => "Device offline",
        "monitoring.target_recovered" => "Device back online",
        DeviceHealthAlertEvaluator.HighCpuEventType => "High CPU",
        DeviceHealthAlertEvaluator.HighMemoryEventType => "High memory",
        DeviceHealthAlertEvaluator.HighTemperatureEventType => "High temperature",
        // The stored title already names the check; the device the chart shows is trimmed off.
        HealthCheckAlertTypes.Failed or HealthCheckAlertTypes.Recovered => StripDeviceSuffix(title),
        _ => title,
    };

    /// <summary>"JVM GC Thrash on Gateway (site x)" becomes "JVM GC Thrash" for the mark.</summary>
    private static string StripDeviceSuffix(string title)
    {
        var site = title.LastIndexOf(" (site ", StringComparison.Ordinal);
        if (site > 0 && title.EndsWith(')')) title = title[..site];
        var on = title.LastIndexOf(" on ", StringComparison.Ordinal);
        return on > 0 ? title[..on] : title;
    }

    private static readonly Regex ReadingPattern = new(@"(\d+\.?\d*)\s*(%|°?C)(?!\w)", RegexOptions.Compiled);

    /// <summary>
    /// Extracts a short metric reading from the alert message for the collapsed chart tooltip
    /// subtitle (e.g. "65.3 °C", "87%"). The regex matches the first number+unit in the message,
    /// so every Message format in <see cref="DeviceHealthAlertEvaluator"/> must keep the reading
    /// as the first such token - and new health alert types must be added to the switch below.
    /// </summary>
    internal static string? AlertReading(string eventType, string? message)
    {
        if (string.IsNullOrEmpty(message)) return null;
        return eventType switch
        {
            DeviceHealthAlertEvaluator.HighCpuEventType or DeviceHealthAlertEvaluator.HighMemoryEventType or DeviceHealthAlertEvaluator.HighTemperatureEventType
                => ReadingPattern.Match(message) is { Success: true } m
                    ? $"{m.Groups[1].Value}{(m.Groups[2].Value == "%" ? "%" : " °C")}" : null,
            _ => null,
        };
    }

    /// <summary>The window a chart asks for: a range ending now (0 is 15 minutes), or two instants.</summary>
    private static (DateTime From, DateTime To) Window(int? rangeHours, DateTime? from, DateTime? to)
    {
        if (from.HasValue && to.HasValue) return (from.Value.ToUniversalTime(), to.Value.ToUniversalTime());
        var hours = rangeHours ?? 1;
        var now = DateTime.UtcNow;
        return (hours == 0 ? now.AddMinutes(-15) : now.AddHours(-hours), now);
    }

    /// <summary>Strips MAC separators and case so spellings from different sources compare equal.</summary>
    internal static string NormalizeMac(string mac) =>
        mac.Replace(":", "").Replace("-", "").ToLowerInvariant();
}
