using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Core.Enums;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Services;

namespace NetworkOptimizer.Web.Services.ApAgent;

/// <summary>
/// Writes one site's AP Agent temperatures to <c>device_health</c> and turns radio TX thermal
/// throttling into events and alerts.
///
/// The CPU temperature lands on <c>temperature_c</c> for access points only, a Wi-Fi gateway in AP
/// mode included. A site's own gateway already has a temperature from SNMP or the console, and a
/// second writer on that field would interleave two sensors on one line. Radio temperatures are
/// their own fields, so they are written for every target.
/// </summary>
public sealed class ApAgentThermalCollector
{
    /// <summary>How long a CPU reading keeps the console's temperature off the same field.</summary>
    public static readonly TimeSpan ReportsFor = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan SettingsCacheTtl = TimeSpan.FromSeconds(60);

    private readonly IServiceProvider _serviceProvider;
    private readonly MonitoringInfluxClient _influx;
    private readonly MonitoringLiveStats _liveStats;
    private readonly MonitoringAlertRegistry _alertRegistry;
    private readonly ILogger<ApAgentThermalCollector> _logger;
    private readonly string _siteSlug;

    private readonly ConcurrentDictionary<string, ApAgentThrottleTracker> _throttle = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _cpuReportedAt = new(StringComparer.OrdinalIgnoreCase);
    private double? _apThreshold;
    private DateTime _apThresholdAt = DateTime.MinValue;

    /// <summary>Creates the collector for one site.</summary>
    public ApAgentThermalCollector(
        IServiceProvider serviceProvider,
        MonitoringInfluxRegistry influxRegistry,
        MonitoringLiveStatsRegistry liveStats,
        MonitoringAlertRegistry alertRegistry,
        ILogger<ApAgentThermalCollector> logger,
        string siteSlug = SiteManagementService.DefaultSiteSlug)
    {
        _serviceProvider = serviceProvider;
        _siteSlug = string.IsNullOrEmpty(siteSlug) ? SiteManagementService.DefaultSiteSlug : siteSlug;
        _influx = influxRegistry.GetFor(_siteSlug);
        _liveStats = liveStats.GetFor(_siteSlug);
        _alertRegistry = alertRegistry;
        _logger = logger;
    }

    /// <summary>Whether this access point's agent supplied its CPU temperature recently.</summary>
    public bool ReportsCpuTemperature(string apMac) =>
        _cpuReportedAt.TryGetValue(ApAgentWifiFieldMapper.NormalizeMac(apMac), out var at)
        && DateTime.UtcNow - at < ReportsFor;

    /// <summary>Records one /radios reply's temperatures. A reply without a thermal block is ignored.</summary>
    public async Task RecordAsync(ApAgentTarget target, ApAgentRadiosPayload payload, CancellationToken ct = default)
    {
        var thermal = payload.Thermal;
        if (thermal == null) return;

        var now = DateTime.UtcNow;
        var mac = ApAgentWifiFieldMapper.NormalizeMac(target.Mac);
        var deviceType = MonitoringCollectionAgent.DescribeDeviceType(target.Role);

        var cpu = CpuTempFor(target, thermal);
        var fields = new List<KeyValuePair<string, object>>();
        if (cpu is { } c) fields.Add(new("temperature_c", c));
        foreach (var (field, value) in ApAgentThermalReader.RadioTemps(payload).OrderBy(kv => kv.Key, StringComparer.Ordinal))
            fields.Add(new(field, value));

        if (fields.Count > 0)
            await _influx.WriteDeviceFieldsAsync(mac, deviceType, fields, now);

        if (cpu is { } cpuC)
        {
            _cpuReportedAt[mac] = now;
            _liveStats.RecordHealth(mac, null, null, cpuC, null, now);
            await _alertRegistry.GetFor(_siteSlug).DeviceHealth.EvaluateAsync(
                mac, target.Name, deviceType, null, null,
                temperatureC: cpuC, tempHighThresholdC: await ApThresholdAsync(ct), ct: ct);
        }

        if (thermal.Radios is { Count: > 0 } radios)
        {
            var bands = ApAgentThermalReader.BandsByRadio(payload);
            var tracker = _throttle.GetOrAdd(mac, _ => new ApAgentThrottleTracker());
            foreach (var onset in tracker.Observe(radios, bands))
                await RecordThrottleAsync(target, mac, deviceType, onset, now, ct);
        }
    }

    /// <summary>The CPU temperature this target's agent supplies, or null on the site's gateway, which has its own source.</summary>
    internal static double? CpuTempFor(ApAgentTarget target, ApAgentThermal thermal) =>
        target.Role == DeviceType.AccessPoint ? ApAgentThermalReader.CpuTempC(thermal) : null;

    private async Task RecordThrottleAsync(
        ApAgentTarget target, string mac, string deviceType, ApRadioThrottleOnset onset, DateTime at, CancellationToken ct)
    {
        var band = onset.BandSuffix is { } b ? ApAgentThermalReader.BandLabel(b) : null;
        var radio = band ?? onset.Radio;
        var detail = onset.TempC is { } t
            ? $"{radio} radio throttled transmit to shed heat at {t} °C (level {onset.Level})."
            : $"{radio} radio throttled transmit to shed heat (level {onset.Level}).";

        _logger.LogInformation("Radio thermal throttling on {Ap} {Radio}: level {Level}, {Temp} C",
            mac, onset.Radio, onset.Level, onset.TempC);

        await _influx.WriteRadioThrottleEventAsync(mac, deviceType, onset.Radio, band, onset.Level, onset.TempC, detail, at);
        await _alertRegistry.GetFor(_siteSlug).RadioHealth.PublishThrottleAsync(mac, target.Name, onset, ct);
    }

    private async Task<double?> ApThresholdAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow - _apThresholdAt < SettingsCacheTtl) return _apThreshold;
        try
        {
            using var scope = _serviceProvider.CreateScope();
            scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_siteSlug);
            var db = scope.ServiceProvider.GetRequiredService<NetworkOptimizerDbContext>();
            _apThreshold = await db.MonitoringSettings.AsNoTracking()
                .Select(s => s.ApTempHighC)
                .FirstOrDefaultAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "AP temperature threshold could not be read (site {Site})", _siteSlug);
        }
        _apThresholdAt = DateTime.UtcNow;
        return _apThreshold;
    }
}
