using System.Text.Json;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.Monitoring.IspHealth;

namespace NetworkOptimizer.Web.Services.ChangeControl.SiteHealth;

/// <summary>
/// One 5-minute window of the loss pool: the median loss across its targets, how close the WAN came to
/// saturation (0 idle, 1 at or past <c>LossSaturationLoadFraction</c> of plan), and whether the LAN lost
/// packets alongside it, which makes the loss the LAN's rather than the ISP's. <paramref name="GatewayCpuPct"/>
/// is the gateway's mean CPU in the window and <paramref name="WanMbps"/> the busier direction's mean rate,
/// both for naming a gateway at its limit. <paramref name="GatewayDown"/> marks a window in which a Firmware
/// Rollout had the gateway down: Availability scores that time, so the loss is not scored again.
/// </summary>
public sealed record LossWindow(double LossPct, double Saturation, bool LanLoss, double? GatewayCpuPct = null, double? WanMbps = null,
    bool GatewayDown = false)
{
    /// <summary>The gateway was busy enough in this window that its loss is the gateway's, not the ISP's.</summary>
    public bool GatewayBusy => GatewayCpuPct >= SiteHealthScorer.GatewayBusyCpuPct;
}

/// <summary>One hour's measurements, gathered by <see cref="SiteHealthJob"/>.</summary>
public sealed class HealthHourInputs
{
    public DateTime Hour { get; init; }

    // Internet (primary WAN)
    /// <summary>The hour's loss, for display; scored from <see cref="LossWindows"/> when there are any.</summary>
    public double? LossPct { get; init; }
    /// <summary>The hour's loss pool per 5-minute window, scored by time share.</summary>
    public IReadOnlyList<LossWindow> LossWindows { get; init; } = [];
    public double? IdleRttMs { get; init; }
    public double? LoadedRttMs { get; init; }
    public double LoadedShare { get; init; }
    public double OutageMinutes { get; init; }
    /// <summary>The outage label when the default "WAN outage, N min" would misdescribe it (a partial-only hour).</summary>
    public string? OutageText { get; init; }
    public string? LocalCause { get; init; }
    public double? BaselineRttMs { get; init; }

    // Wi-Fi
    public int WifiSamples { get; init; }
    public int WifiBelow80 { get; init; }
    public int WifiBelow60 { get; init; }
    public string? WorstRadio { get; init; }
    public double WorstRadioShare { get; init; }
    /// <summary>The page for <see cref="WorstRadio"/>.</summary>
    public string? WorstRadioHref { get; init; }

    // Clients
    public int? WirelessClients { get; init; }
    public int? WiredClients { get; init; }

    // Availability
    public double Availability { get; init; }
    public string? AvailabilityText { get; init; }
    /// <summary>The page for the device <see cref="AvailabilityText"/> names.</summary>
    public string? AvailabilityHref { get; init; }

    // LAN
    /// <summary>The hour's Fabric loss, for display; scored from <see cref="FabricWindows"/> when there are any.</summary>
    public double? FabricLossPct { get; init; }
    /// <summary>Median Fabric loss per 5-minute window, scored by time share.</summary>
    public IReadOnlyList<double> FabricWindows { get; init; } = [];
    public bool HasLinkData { get; init; }
    public double LinkImpairment { get; init; }
    public string? LinkText { get; init; }

    /// <summary>LAN Health's impairment for the hour; when set it is the LAN factor, in place of Fabric loss and port errors.</summary>
    public double? LanHealthImpairment { get; init; }
    /// <summary>The worst link's name, for the hover.</summary>
    public string? LanHealthWorst { get; init; }

    /// <summary>These inputs with LAN Health's hour in place of the older LAN inputs.</summary>
    /// <summary>The LAN Health link page for <see cref="LanHealthWorst"/>.</summary>
    public string? LanHealthWorstHref { get; init; }

    public HealthHourInputs WithLanHealth(double impairment, string? worst, string? worstHref = null) => new()
    {
        Hour = Hour,
        LossPct = LossPct,
        LossWindows = LossWindows,
        IdleRttMs = IdleRttMs,
        LoadedRttMs = LoadedRttMs,
        LoadedShare = LoadedShare,
        OutageMinutes = OutageMinutes,
        OutageText = OutageText,
        LocalCause = LocalCause,
        BaselineRttMs = BaselineRttMs,
        WifiSamples = WifiSamples,
        WifiBelow80 = WifiBelow80,
        WifiBelow60 = WifiBelow60,
        WorstRadio = WorstRadio,
        WorstRadioShare = WorstRadioShare,
        WorstRadioHref = WorstRadioHref,
        WirelessClients = WirelessClients,
        WiredClients = WiredClients,
        Availability = Availability,
        AvailabilityText = AvailabilityText,
        AvailabilityHref = AvailabilityHref,
        FabricLossPct = FabricLossPct,
        FabricWindows = FabricWindows,
        HasLinkData = HasLinkData,
        LinkImpairment = LinkImpairment,
        LinkText = LinkText,
        LanHealthImpairment = impairment,
        LanHealthWorst = worst,
        LanHealthWorstHref = worstHref,
    };
}

/// <summary>One contributor to an hour's impairment, for the hover and the worst label.</summary>
/// <summary>One area's cost in an hour. <paramref name="Href"/> opens the thing itself (a LAN Health link, a device, a radio), when there is one.</summary>
public sealed record HealthContributor(string Area, double Impairment, string Text, string? Href = null);

/// <summary>
/// Site Health for one hour: the share of user-time with good service. Each area's impairment is the
/// share of the people it serves that had a bad time; areas combine by population, so there are no
/// hand-tuned weights between them. Thresholds come from ISP Health's access-technology profile.
/// </summary>
public static class SiteHealthScorer
{
    /// <summary>
    /// Bump when the scoring changes; stored hours at an older version are recomputed. Never for a label or a link:
    /// that recompute re-reads the whole retention from InfluxDB, and the pages fall back when an hour has no link.
    /// </summary>
    public const int Version = 15;

    /// <summary>Gateway CPU at or above this, averaged over a window or an hour, makes that time's Internet impairment local.</summary>
    public const double GatewayBusyCpuPct = 90;

    /// <summary>Loss below this is not felt, so it costs nothing.</summary>
    internal const double NoticeableLossPct = 0.25;

    /// <summary>Idle loss this far above its ceiling is a full impairment for the window.</summary>
    internal const double LossRampPct = 2.5;

    /// <summary>
    /// Loss on a saturated WAN is a full impairment only at this rate. Moderate loss under load degrades
    /// everyone a little; it does not leave most of the site without service.
    /// </summary>
    internal const double LoadedLossFullPct = 10;

    /// <summary>The window loss and Fabric loss are scored in.</summary>
    public const int WindowMinutes = 5;

    /// <summary>Satisfaction at or above this is good service (UniFi's own coloring).</summary>
    public const int GoodSatisfaction = 80;

    /// <summary>
    /// <c>k</c> in the Wi-Fi damping <c>n / (n + k)</c>, where <c>n</c> is the hour's wireless clients:
    /// at <c>k</c> clients the Wi-Fi impairment counts half.
    /// </summary>
    internal const int WifiPopulationDampingClients = 4;

    public static SiteHealthHour Score(HealthHourInputs x, AccessProfile profile, DateTime nowUtc)
    {
        var contributors = new List<HealthContributor>();

        // Internet: outage, loss, latency are the ISP's unless something local explains them.
        var outage = Math.Clamp(x.OutageMinutes / 60.0, 0, 1);
        var losses = LossImpairment(x, profile);
        var loss = losses.Isp;
        double latency = 0;
        if (x.IdleRttMs is { } rtt)
        {
            // Against a baseline, latency costs only past what a person feels: added milliseconds, not a
            // multiple, which would score a 3 ms rise on fiber and forgive 60 ms on Starlink.
            var allowance = LatencyAllowanceMs(profile);
            var lo = x.BaselineRttMs is { } b ? Math.Max(profile.IdleRttNormalHighMs, b + allowance) : profile.IdleRttNormalHighMs;
            var hi = x.BaselineRttMs is { } b2 ? Math.Max(profile.IdleRttPoorMs, b2 + 3 * allowance) : profile.IdleRttPoorMs;
            latency = 0.5 * Ramp(rtt, lo, hi) + 0.5 * Ramp(rtt, hi, 2 * hi);
        }
        double bloat = 0;
        double? delta = x.LoadedRttMs is { } loaded && x.IdleRttMs is { } idle ? Math.Max(0, loaded - idle) : null;
        if (delta is { } d && x.LoadedShare > 0)
            bloat = Math.Clamp(x.LoadedShare, 0, 1) * Ramp(d, profile.LoadedDeltaAcceptableMs, 4 * profile.LoadedDeltaAcceptableMs);

        var upstream = Combine(outage, loss, latency);
        var isp = x.LocalCause == null ? upstream : 0;
        var local = Combine(x.LocalCause == null ? 0 : upstream, bloat, losses.Gateway, losses.LanPath);
        var hasInternet = x.LossPct != null || x.LossWindows.Count > 0 || x.IdleRttMs != null || x.OutageMinutes > 0;
        double? internet = hasInternet ? Combine(isp, local) : null;

        var where = x.LocalCause is { } cause ? $" ({cause})" : " (ISP)";
        if (outage > 0) contributors.Add(new("Internet", outage, $"{x.OutageText ?? $"WAN outage, {x.OutageMinutes:0} min"}{where}"));
        if (loss > 0) contributors.Add(new("Internet", loss, $"{losses.IspText}{where}"));
        if (losses.Gateway > 0) contributors.Add(new("Internet", losses.Gateway, losses.GatewayText!));
        if (losses.LanPath > 0) contributors.Add(new("Internet", losses.LanPath, losses.LanPathText!));
        if (latency > 0)
            contributors.Add(new("Internet", latency, $"latency {x.IdleRttMs:0.#} ms{(x.BaselineRttMs is { } b ? $" vs {b:0.#} normal" : "")}{where}"));
        if (bloat > 0) contributors.Add(new("Internet", bloat, $"latency +{delta:0} ms under load (bufferbloat)"));

        // Wi-Fi: a sample under 60 counts fully, one between 60 and 80 counts half. Damped by the
        // hour's wireless population, so one poor client of four is not a quarter of the site.
        var damping = x.WirelessClients is int n && n > 0 ? (double)n / (n + WifiPopulationDampingClients) : 1;
        double? wifi = x.WifiSamples > 0
            ? Math.Clamp(((x.WifiBelow80 - x.WifiBelow60) * 0.5 + x.WifiBelow60) / x.WifiSamples, 0, 1) * damping
            : null;
        var clients = (x.WirelessClients ?? 0) + (x.WiredClients ?? 0);
        double? wirelessShare = clients > 0 ? (double)(x.WirelessClients ?? 0) / clients : x.WifiSamples > 0 ? 1 : null;
        var wifiWeighted = (wifi ?? 0) * (wirelessShare ?? 1);
        if (wifiWeighted > 0)
            contributors.Add(new("Wi-Fi", wifiWeighted, x.WorstRadio is { } radio
                ? $"{radio}, {x.WorstRadioShare * 100:0}% of client satisfaction under {GoodSatisfaction}"
                : $"{(double)x.WifiBelow80 / Math.Max(1, x.WifiSamples) * 100:0}% of client satisfaction under {GoodSatisfaction}",
                x.WorstRadio != null ? x.WorstRadioHref : null));

        var availability = Math.Clamp(x.Availability, 0, 1);
        if (availability > 0) contributors.Add(new("Availability", availability, x.AvailabilityText ?? "devices offline", x.AvailabilityHref));

        double? lan;
        if (x.LanHealthImpairment is double lanHealth)
        {
            // LAN Health replaces the Fabric loss and port error inputs from the hour it first rolled up.
            lan = Math.Clamp(lanHealth, 0, 1);
            if (lan > 0) contributors.Add(new("LAN", lan.Value, x.LanHealthWorst ?? "LAN Health", x.LanHealthWorst != null ? x.LanHealthWorstHref : null));
        }
        else
        {
            var (fabric, fabricText) = FabricImpairment(x);
            var link = Math.Clamp(x.LinkImpairment, 0, 1);
            lan = x.FabricLossPct != null || x.FabricWindows.Count > 0 || x.HasLinkData ? Combine(fabric, link) : null;
            if (fabric > 0) contributors.Add(new("LAN", fabric, fabricText!));
            if (link > 0) contributors.Add(new("LAN", link, x.LinkText ?? "port errors"));
        }

        double? health = internet == null && wifi == null && lan == null
            ? null
            : Math.Round(100 * (1 - (internet ?? 0)) * (1 - availability) * (1 - wifiWeighted) * (1 - (lan ?? 0)), 1);

        var top = contributors.Where(c => c.Impairment >= 0.001).OrderByDescending(c => c.Impairment).Take(3).ToList();
        return new SiteHealthHour
        {
            HourStart = x.Hour,
            Health = health,
            Internet = Round(internet),
            InternetIsp = hasInternet ? Round(isp) : null,
            Wifi = Round(wifi),
            Availability = Round(availability),
            Lan = Round(lan),
            WirelessShare = Round(wirelessShare),
            Clients = clients > 0 ? clients : null,
            LossPct = x.LossPct,
            AccessRttMs = x.IdleRttMs,
            LoadedDeltaMs = delta,
            LoadedShare = x.LoadedShare > 0 ? Round(x.LoadedShare) : null,
            Worst = top.FirstOrDefault() is { } w ? Truncate($"{w.Area}: {w.Text}", 200) : null,
            DetailsJson = top.Count > 0 ? Truncate(JsonSerializer.Serialize(top), 2000) : null,
            Version = Version,
            ComputedAt = nowUtc,
        };
    }

    /// <summary>
    /// An hour's loss split by whose it is: the ISP's (unless the hour has a local cause), the gateway's, and the
    /// LAN path's (loss the Fabric targets saw too, while LAN Health drives the LAN factor).
    /// </summary>
    internal readonly record struct LossSplit(double Isp, string? IspText, double Gateway, string? GatewayText,
        double LanPath = 0, string? LanPathText = null);

    /// <summary>
    /// Loss as a share of the hour. Each 5-minute window ramps from <see cref="LossCeiling"/> to
    /// <see cref="LossFullAt"/>, both rising with load, and the windows average by time, so a short burst costs its share
    /// of the hour. A window where the LAN lost packets too is the LAN's: left to the LAN factor when that
    /// factor scores Fabric loss, and scored here as local loss when LAN Health drives it, since LAN Health
    /// does not read Fabric target loss. One where the gateway was busy is the gateway's. The LAN goes first:
    /// it shows the problem is downstream.
    /// </summary>
    internal static LossSplit LossImpairment(HealthHourInputs x, AccessProfile profile)
    {
        if (x.LossWindows.Count == 0)
        {
            if (x.LossPct is not { } l) return default;
            var whole = Ramp(l, LossCeiling(profile, 0), LossFullAt(profile, 0));
            return whole > 0 ? new LossSplit(whole, $"loss {l:0.##}%", 0, null) : default;
        }

        var isp = new List<(LossWindow W, double Impairment)>();
        var gateway = new List<(LossWindow W, double Impairment)>();
        var lanPath = new List<(LossWindow W, double Impairment)>();
        var lanFactorScoresIt = x.LanHealthImpairment is null;
        foreach (var w in x.LossWindows)
        {
            if (w.GatewayDown || (w.LanLoss && lanFactorScoresIt)) continue;
            var impairment = Ramp(w.LossPct, LossCeiling(profile, w.Saturation), LossFullAt(profile, w.Saturation));
            if (impairment <= 0) continue;
            (w.LanLoss ? lanPath : w.GatewayBusy ? gateway : isp).Add((w, impairment));
        }
        var n = x.LossWindows.Count;
        string? IspText() => isp.Count == 0 ? null
            : $"loss {isp.Average(h => h.W.LossPct):0.##}% for {isp.Count * WindowMinutes} min{(isp.Average(h => h.W.Saturation) >= 0.5 ? " under load" : "")}";
        string? LanPathText() => lanPath.Count == 0 ? null
            : $"loss {lanPath.Average(h => h.W.LossPct):0.##}% for {lanPath.Count * WindowMinutes} min (LAN loss too)";
        string? GatewayText()
        {
            if (gateway.Count == 0) return null;
            var mbps = gateway.Where(h => h.W.WanMbps != null).Select(h => h.W.WanMbps!.Value).ToList();
            var at = mbps.Count > 0 ? $" at {mbps.Average():0} Mbps" : "";
            return $"loss {gateway.Average(h => h.W.LossPct):0.##}% for {gateway.Count * WindowMinutes} min{at} (gateway CPU {gateway.Average(h => h.W.GatewayCpuPct!.Value):0}%)";
        }
        return new LossSplit(isp.Sum(h => h.Impairment) / n, IspText(), gateway.Sum(h => h.Impairment) / n, GatewayText(),
            lanPath.Sum(h => h.Impairment) / n, LanPathText());
    }

    /// <summary>
    /// Where loss starts to cost, as ISP Health calibrates Packet Loss: the profile's idle ceiling, rising
    /// quadratically with <paramref name="saturation"/> to its loaded-loss band. Never under
    /// <see cref="NoticeableLossPct"/>, since no one notices less.
    /// </summary>
    internal static double LossCeiling(AccessProfile profile, double saturation)
    {
        var t = Math.Clamp(saturation, 0, 1);
        var ceiling = profile.IdleLossAcceptablePct + t * t * (profile.LoadedLossDownLowPct - profile.IdleLossAcceptablePct);
        return Math.Max(NoticeableLossPct, ceiling);
    }

    /// <summary>
    /// Where loss becomes a full impairment: <see cref="LossRampPct"/> above the idle ceiling, rising with
    /// <paramref name="saturation"/> as the ceiling does, to <see cref="LoadedLossFullPct"/> at full load.
    /// </summary>
    internal static double LossFullAt(AccessProfile profile, double saturation)
    {
        var t = Math.Clamp(saturation, 0, 1);
        var idle = LossCeiling(profile, 0) + LossRampPct;
        var loaded = Math.Max(LoadedLossFullPct, LossCeiling(profile, 1) + LossRampPct);
        return idle + t * t * (loaded - idle);
    }

    /// <summary>Latency allowance floor: no access technology is charged for less added RTT than this.</summary>
    internal const double MinLatencyAllowanceMs = 10;

    /// <summary>
    /// Added RTT over the baseline that costs nothing: twice the profile's poor jitter, so the allowance follows the
    /// medium's own wander (fiber 10 ms, DOCSIS 12, Fixed Wireless 24, Satellite 30, Cellular 40), never under
    /// <see cref="MinLatencyAllowanceMs"/>.
    /// </summary>
    internal static double LatencyAllowanceMs(AccessProfile profile) =>
        Math.Max(MinLatencyAllowanceMs, 2 * (profile.JitterPoorMs ?? 0));

    /// <summary>LAN (Fabric) loss as a share of the hour, by 5-minute window like Internet loss.</summary>
    private static (double Impairment, string? Text) FabricImpairment(HealthHourInputs x)
    {
        if (x.FabricWindows.Count == 0)
            return x.FabricLossPct is { } fl && Ramp(fl, 0.5, 5) is var whole && whole > 0 ? (whole, $"LAN loss {fl:0.#}%") : (0, null);
        var hit = x.FabricWindows.Where(f => Ramp(f, 0.5, 5) > 0).ToList();
        if (hit.Count == 0) return (0, null);
        return (x.FabricWindows.Sum(f => Ramp(f, 0.5, 5)) / x.FabricWindows.Count,
            $"LAN loss {hit.Average():0.#}% for {hit.Count * WindowMinutes} min");
    }

    /// <summary>Health with the ISP's part taken out: what the site itself delivered. Null when unknown.</summary>
    public static double? LocalHealth(SiteHealthHour h) =>
        h.Health is not { } health ? null
        : h.InternetIsp is { } isp && isp < 1 ? Math.Min(100, health / (1 - isp))
        : h.InternetIsp is null ? health : null;

    /// <summary>The stored contributors for an hour.</summary>
    public static List<HealthContributor> Contributors(SiteHealthHour h)
    {
        if (string.IsNullOrEmpty(h.DetailsJson)) return [];
        try { return JsonSerializer.Deserialize<List<HealthContributor>>(h.DetailsJson) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>0 below <paramref name="lo"/>, 1 at or above <paramref name="hi"/>, linear between.</summary>
    internal static double Ramp(double v, double lo, double hi) =>
        hi <= lo ? (v >= hi ? 1 : 0) : Math.Clamp((v - lo) / (hi - lo), 0, 1);

    /// <summary>Independent impairments: the share affected by at least one.</summary>
    internal static double Combine(params double[] parts) => 1 - parts.Aggregate(1.0, (acc, p) => acc * (1 - Math.Clamp(p, 0, 1)));

    private static double? Round(double? v) => v is { } x ? Math.Round(x, 4) : null;

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
