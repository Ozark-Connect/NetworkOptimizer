using System.Text.Json;

namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// Where a row of the device page's Device Events opens: the item the event names, at its moment. An event about the
/// device alone names nothing elsewhere, so it opens the device page's own card framed on that moment.
/// </summary>
/// <param name="Href">The link; a real address for a new tab, also when <paramref name="Card"/> is set.</param>
/// <param name="Tip">The hover, naming the destination.</param>
/// <param name="Card">The device page card the event shows on, for a click that stays on the page; null for another page.</param>
public sealed record DeviceEventLink(string Href, string Tip, string? Card = null);

/// <summary>Resolves <see cref="DeviceEventLink"/>s for reboots, health check actions, and alerts.</summary>
public static class DeviceEventLinks
{
    private const long HourMs = 3_600_000;
    private const string TemperatureCard = "device-chart-temp", CpuCard = "device-chart-cpu", MemoryCard = "device-chart-mem",
        LatencyCard = "device-chart-latency", HealthCard = "device-health-charts-container";

    /// <summary>A boot this close outside a rollout step's own times still belongs to it: the two clocks are not one.</summary>
    private static readonly TimeSpan StepSlack = TimeSpan.FromMinutes(5);

    /// <summary>How long a step with no return recorded can still own a boot.</summary>
    private static readonly TimeSpan OpenStep = TimeSpan.FromHours(1);

    /// <summary>One device's step in a rollout, with whether the rollout has a report to open.</summary>
    public sealed record RolloutStep(int PlanId, bool HasReport, string DeviceMac, DateTime CommandedAt, DateTime? BackAt);

    /// <summary>The device page itself, framed on the moment.</summary>
    public static DeviceEventLink OnPage(string deviceMac, DateTime at, string card = HealthCard) => new(
        MonitoringLinks.Device(deviceMac, Ms(at).ToString(System.Globalization.CultureInfo.InvariantCulture),
            card == MonitoringLinks.PortStatisticsAnchor ? card : null),
        card == MonitoringLinks.PortStatisticsAnchor ? "View Port Statistics at this time" : "View charts at this time", card);

    /// <summary>A reboot: the firmware rollout that caused it, else the charts at the boot.</summary>
    public static DeviceEventLink ForReboot(string deviceMac, DateTime bootedAt, IEnumerable<RolloutStep> steps)
    {
        var mac = Plain(deviceMac);
        var step = steps.Where(s => Plain(s.DeviceMac) == mac && bootedAt >= s.CommandedAt - StepSlack
                && bootedAt <= (s.BackAt ?? s.CommandedAt + OpenStep) + StepSlack)
            .MaxBy(s => s.CommandedAt);
        if (step == null) return OnPage(deviceMac, bootedAt, CpuCard);
        return new(step.HasReport ? $"/firmware-rollout?report={step.PlanId}" : "/firmware-rollout", "View in Firmware Rollout");
    }

    /// <summary>A radio thermal throttle: the temperature charts at the moment.</summary>
    public static DeviceEventLink ForThrottle(string deviceMac, DateTime at) => OnPage(deviceMac, at, TemperatureCard);

    /// <summary>
    /// An alert: the item its own View link names. The stored link carries the site's hostname as it was when the alert
    /// fired; only its path is used, so the row stays in this session. A link back to this device opens the page's card.
    /// </summary>
    public static DeviceEventLink ForAlert(string eventType, string? sourceUrl, string? contextJson, string deviceMac, DateTime at)
    {
        // The alert's own link opens every LAN probe; the target it names opens this device's.
        if (eventType is "monitoring.target_offline" or "monitoring.target_recovered" && Context(contextJson, "target_id") is { } target)
            return new(MonitoringLinks.FabricTargetWindow(target, Ms(at), HourMs, "device"), "View in Network Performance");

        var path = LocalPath(sourceUrl);
        if (path == null) return OnPage(deviceMac, at, CardFor(eventType));
        if (path.Contains($"#{MonitoringLinks.PortStatisticsAnchor}", StringComparison.Ordinal))
            return OnPage(deviceMac, at, MonitoringLinks.PortStatisticsAnchor);
        // Alerts raised before the device page existed point at Device Stats, filtered to the device.
        if (path.StartsWith("/monitoring/device/", StringComparison.OrdinalIgnoreCase) || path.Contains("tab=devices", StringComparison.OrdinalIgnoreCase))
            return OnPage(deviceMac, at, CardFor(eventType));
        return new(path, TipFor(path));
    }

    /// <summary>The path, query, and fragment of a stored link, or null for one that is not an address on this app.</summary>
    internal static string? LocalPath(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (url.StartsWith('/')) return url.StartsWith("//", StringComparison.Ordinal) ? null : url;
        return Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.PathAndQuery + u.Fragment : null;
    }

    private static string TipFor(string path)
    {
        if (path.Contains("tab=lan-health", StringComparison.Ordinal)) return "View in LAN Health";
        if (path.Contains("tab=performance", StringComparison.Ordinal)) return "View in Network Performance";
        if (path.Contains("tab=sfp", StringComparison.Ordinal)) return "View in SFP Stats";
        if (path.Contains("tab=ont", StringComparison.Ordinal)) return "View in ONT Stats";
        if (path.StartsWith("/change-control", StringComparison.Ordinal)) return "View in Change Control";
        if (path.StartsWith("/firmware-rollout", StringComparison.Ordinal)) return "View in Firmware Rollout";
        return "View";
    }

    private static string CardFor(string eventType) => eventType switch
    {
        DeviceHealthAlertEvaluator.HighCpuEventType => CpuCard,
        DeviceHealthAlertEvaluator.HighMemoryEventType => MemoryCard,
        DeviceHealthAlertEvaluator.HighTemperatureEventType => TemperatureCard,
        "device.offline" or "device.recovered" or "monitoring.target_offline" or "monitoring.target_recovered" => LatencyCard,
        _ => HealthCard,
    };

    private static string? Context(string? json, string key)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json)?.GetValueOrDefault(key) is { Length: > 0 } v ? v : null; }
        catch (JsonException) { return null; }
    }

    private static long Ms(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static string Plain(string mac) => mac.Replace(":", "").Replace("-", "").ToLowerInvariant();
}
