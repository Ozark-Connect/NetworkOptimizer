using System.Globalization;
using NetworkOptimizer.Storage.Models;
namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// The links the Live surfaces build into the analysis views.
/// <para>
/// One place because there are TWO Live surfaces showing the same tiles - the Monitoring Live View
/// tab and the dashboard's Live View panel - and while each built its own links they drifted. The
/// panel went on opening whichever WAN ISP Health was last left on for as long as it took someone
/// to notice, and its stat tiles never carried a WAN at all. A tile that means the same thing on
/// two pages has to land in the same place from both.
/// </para>
/// </summary>
public static class MonitoringLinks
{
    /// <summary>Chart categories, as the Latency &amp; Packet Loss module names them.</summary>
    public const string FabricCategory = "Fabric";
    public const string AccessIspCategory = "AccessIsp";
    public const string TransitCategory = "Transit";
    public const string CustomCategory = "Custom";
    public const string InternetServiceCategory = "InternetService";

    /// <summary>The chart category a target type is drawn under.</summary>
    public static string CategoryFor(MonitoringTargetType type) => type switch
    {
        MonitoringTargetType.Fabric => FabricCategory,
        MonitoringTargetType.AccessIsp => AccessIspCategory,
        MonitoringTargetType.Transit => TransitCategory,
        // Both name the WAN's own service. Falling through to Custom sent an outage on the
        // service being monitored to the chart for user-added targets.
        MonitoringTargetType.InternetService or MonitoringTargetType.Wan => InternetServiceCategory,
        _ => CustomCategory
    };

    /// <summary>Now as the ?at= links frame their window on, for an alert raised at this instant.</summary>
    public static string NowMs() =>
        new DateTimeOffset(DateTime.UtcNow).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The <c>?at=</c> value meaning the view was live rather than parked on an instant, which
    /// lands the analysis on a trailing window instead of one frozen at the moment of the click.
    /// </summary>
    public const string LiveAtToken = "live";

    /// <summary>The <c>?wan=</c> value that opens Latency and Packet Loss on its LAN scope.</summary>
    public const string LanScopeToken = "lan";

    /// <summary>
    /// Latency and Packet Loss for a category, at a moment, scoped to the WANs on screen.
    /// <para>
    /// LAN and Custom targets are not reached over any one WAN, so those views do not narrow to
    /// whichever WAN the tiles happened to be showing: LAN asks for the LAN scope, Custom for every WAN.
    /// </para>
    /// <para>
    /// The WAN fragment is asked of the scope rather than rebuilt here. This method once took the
    /// selection apart and reassembled it, which drifted from the scope's own rule: it emitted a
    /// filter whenever a key was selected, where the scope emits one only when the site has a
    /// choice worth carrying. Two spellings of one rule is what this class exists to prevent, so
    /// it does not get to keep a second copy of that one either.
    /// </para>
    /// </summary>
    /// <param name="category">Chart category to open.</param>
    /// <param name="at">A Unix-ms instant, or <see cref="LiveAtToken"/>.</param>
    /// <param name="wanScope">The WAN selection on screen, which writes its own query fragment.</param>
    public static string Analysis(string category, string at, LiveWanScope wanScope)
    {
        // LAN targets open on the LAN scope by name: on a single-WAN site "all" is that one WAN, a WAN scope, which
        // hides the LAN category, so the chart fell back to another one.
        var scope = category switch
        {
            FabricCategory => LanScopeToken,
            CustomCategory => LiveWanScope.AllWansToken,
            _ => null,
        };
        return $"/monitoring?tab=performance&category={category}&at={at}"
            + wanScope.QueryFragment(scope);
    }

    /// <summary>
    /// Latency and Packet Loss framed on a window: the instant at its center and how wide it is.
    /// For a jump from a view that IS a window rather than a moment - the ISP Health report reads
    /// over days, and landing on the 15 minutes the moment-jumps frame would throw away the
    /// context its reader is looking at, so the span travels with the instant.
    /// <para>
    /// The WAN rides along even on a site with one, for the same reason every other link here
    /// does: the destination separates that WAN from the LAN, and a link naming neither lands on
    /// whichever of the two was last selected.
    /// </para>
    /// </summary>
    /// <param name="at">Unix-ms instant at the center of the window.</param>
    /// <param name="spanMs">How wide the window is, in milliseconds.</param>
    public static string Analysis(string category, long at, long spanMs, string? wanKey) =>
        $"/monitoring?tab=performance&category={category}&at={at}&span={spanMs}"
        + (string.IsNullOrEmpty(wanKey) ? "" : $"&wan={Uri.EscapeDataString(wanKey)}");

    /// <summary>
    /// Latency and Packet Loss on a LAN target - the gateway's own fabric row, from a live tile -
    /// at a moment. Carries <paramref name="at"/> for the same reason the category tiles do: without
    /// it the destination framed its saved window, so a tile showing what is happening now could
    /// land on some earlier stretch of the day.
    /// <para>
    /// Asks for the LAN scope by name: a link that named none landed in whatever scope the destination
    /// was last left in, and one asking for every WAN is a WAN scope on a single-WAN site; either way
    /// the chart moved off the category, and the target, the link had asked for.
    /// </para>
    /// </summary>
    /// <summary>
    /// Latency and Packet Loss on one fabric target over a window ending at <paramref name="atMs"/>, on the LAN scope:
    /// LAN Health's jump from a link's probe loss to the probe itself. No target opens every LAN probe: the loss
    /// then comes from the probes below a device whose own one is disabled.
    /// </summary>
    public static string FabricTargetWindow(string? targetId, long atMs, long spanMs, string via) =>
        $"/monitoring?tab=performance&category={FabricCategory}"
        + (string.IsNullOrEmpty(targetId) ? "" : $"&target={Uri.EscapeDataString(targetId)}")
        + $"&at={atMs}&span={spanMs}&wan={LanScopeToken}&via={Uri.EscapeDataString(via)}";

    public static string FabricTarget(string? targetId, string at, LiveWanScope wanScope) =>
        $"/monitoring?tab=performance&category={FabricCategory}&at={at}"
        + (string.IsNullOrEmpty(targetId) ? "" : $"&target={Uri.EscapeDataString(targetId)}")
        + wanScope.QueryFragment(LanScopeToken);

    /// <summary>
    /// Device Stats for one device, at a moment. The gateway's CPU, memory and temperature tiles
    /// open here, and they read as history the same way the latency tiles do - so the instant they
    /// were parked on rides along rather than being left behind on the Live view.
    /// <para>
    /// The window that instant lands in is the destination's own business: Device Stats frames an
    /// hour where Latency and Packet Loss frames 15 minutes, because a device warms up over a
    /// shift and a loss spike is over in seconds.
    /// </para>
    /// </summary>
    /// <summary>
    /// A hardware stat tab framed on the moment an alert fired. Those tabs read ?at= as one hour
    /// around the instant, since their counters move over a shift rather than in seconds.
    /// </summary>
    /// <param name="tab">The tab key: sfp, ont, cm, cellular or starlink.</param>
    /// <param name="extra">Any tab-specific selector already formed, e.g. "&ont=3".</param>
    public static string HardwareStats(string tab, DateTime atUtc, string extra = "") =>
        $"/monitoring?tab={tab}&at={new DateTimeOffset(DateTime.SpecifyKind(atUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds()}{extra}";

    /// <summary>
    /// Device Stats, the fleet comparison, at a moment. A link about one device goes to <see cref="Device"/>
    /// instead; the device filter stays for the device page's own "All Device Stats", which opens every
    /// device on the same window.
    /// </summary>
    /// <param name="hours">The preset a live link opens on (the device page's range).</param>
    /// <param name="spanMs">The window width a link parked on an instant opens on (the device page's custom window).</param>
    public static string DeviceStats(string? deviceMac, string at, int? hours = null, long? spanMs = null) =>
        $"/monitoring?tab=devices&at={at}"
        + (hours is int h ? $"&range={h}" : "")
        + (spanMs is long s ? $"&span={s}" : "")
        + (string.IsNullOrEmpty(deviceMac) ? "" : $"&device={Uri.EscapeDataString(deviceMac)}");

    /// <summary>
    /// One device's page, at a moment (<see cref="LiveAtToken"/> or Unix ms): its readings, Device Health charts,
    /// Port Statistics with each port's link, and its events. Every link about a single device lands here.
    /// </summary>
    public static string Device(string deviceMac, string at = LiveAtToken, string? fragment = null) =>
        $"/monitoring/device/{Uri.EscapeDataString(NormalizeMac(deviceMac))}"
        + (at == LiveAtToken ? "" : $"?at={at}")
        + (string.IsNullOrEmpty(fragment) ? "" : $"#{fragment}");

    /// <summary>Opens the site's own gateway, whichever it is: where a site switch from a device's page lands.</summary>
    public const string SiteGatewayPath = "/monitoring/device/gateway";

    /// <summary>What the UI calls the device page, in every hint, tooltip, and link label that points at it.</summary>
    public const string DevicePageName = "Device Details";

    /// <summary>The device page's anchor for its Port Statistics card.</summary>
    public const string PortStatisticsAnchor = "port-statistics";

    /// <summary>The device page's Port Statistics: a switch's or gateway's ports, each with its link.</summary>
    public static string PortStatistics(string deviceMac) => Device(deviceMac, LiveAtToken, PortStatisticsAnchor);

    internal static string NormalizeMac(string mac) => mac.Trim().ToLowerInvariant().Replace('-', ':');

    /// <summary>
    /// The ISP Health report for one WAN. The primary is named like any other: the destination
    /// remembers the WAN it was last left on, so leaving it unnamed opened that one instead.
    /// </summary>
    public static string IspHealth(string? wanKey) =>
        string.IsNullOrEmpty(wanKey)
            ? "/monitoring?tab=isp-health"
            : $"/monitoring?tab=isp-health&wan={Uri.EscapeDataString(wanKey)}";
}
