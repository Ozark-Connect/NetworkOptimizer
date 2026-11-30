using System.Text.Json;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Authorization;
using NetworkOptimizer.Web.Services.ClientIcons;
using NetworkOptimizer.Web.Services.LanFlowMap;

namespace NetworkOptimizer.Web.Endpoints;

public static class LanFlowMapEndpoints
{
    private record DevicePlacementRequest(string Mac, double Latitude, double Longitude, int? Floor, double? HeightM);
    private record WanGlobePlacementRequest(string Wan, int? Asn, double Latitude, double Longitude, int? Floor, double? HeightM);
    private record ControlModeBody(string? Mode);

    public static void Map(WebApplication app)
    {
        // Gate 2 (design doc 06): every endpoint is mapped onto a group that carries its
        // authorization policy, which is what architecture test A1 checks. Reads are any
        // authenticated user, running a test is Operator, and changes are Admin.
        var read = app.MapGroup("").RequireAuthorization(Policies.RequireViewer);

        read.MapGet("/api/monitoring/lan-flow-map/snapshot",
            async (LanFlowMapService svc, IClientIcons icons, ILogger<LanFlowMapService> logger, CancellationToken ct) =>
            {
                try
                {
                    var iconTask = icons.GetMapAsync(ct);
                    var snap = await svc.BuildSnapshotAsync(ct);
                    ApplyClientIcons(snap.Nodes, await iconTask);
                    await ApplyIspLogosAsync(snap.Clouds, icons, logger, ct);
                    return Results.Ok(snap);
                }
                catch (Exception ex) when (IsConsoleUnavailable(ex))
                {
                    return ConsoleUnavailable(logger, "snapshot", ex);
                }
            });

        // LAN Health per link, keyed by the map's own link id: a fabric link's "uplink-{child mac}", for the
        // health badge beside its throughput label, and a wired access port's "cli-link-{client mac}", for the
        // double-click through to its link page (fabric: false, so it draws no badge).
        read.MapGet("/api/monitoring/lan-flow-map/link-health",
            async (NetworkOptimizer.Web.Services.Monitoring.LanHealth.ILanHealthService lanHealth, CancellationToken ct) =>
            {
                var report = await lanHealth.GetReportAsync(48, TimeZoneInfo.Utc, NetworkOptimizer.Core.Helpers.DisplayFormat.Fallback, ct);
                return Results.Ok(report.Links
                    .Select(l => (Health: l, MapId: l.Link.IsFabric
                        ? (l.Link.Downstream.DeviceMac.Length > 0 ? $"uplink-{l.Link.Downstream.DeviceMac}" : null)
                        : (string.IsNullOrEmpty(l.Link.ClientMac) ? null : $"cli-link-{l.Link.ClientMac}")))
                    .Where(x => x.MapId != null)
                    .Select(x => new
                    {
                        mapLinkId = x.MapId,
                        fabric = x.Health.Link.IsFabric,
                        linkId = x.Health.Link.Id,
                        score = Math.Round(x.Health.Score),
                        status = NetworkOptimizer.Web.Components.Shared.Monitoring.LanHealthPanel.StatusLabel(x.Health.Status),
                        healthy = x.Health.Score >= NetworkOptimizer.Web.Services.Monitoring.LanHealth.LanHealthScorer.HealthyScore,
                        href = NetworkOptimizer.Web.Services.Monitoring.LanHealth.LanHealthLinks.Link(x.Health.Link.Id),
                    }));
            });

        read.MapGet("/api/monitoring/lan-flow-map/live",
            async (LanFlowMapService svc, IClientIcons icons, ILogger<LanFlowMapService> logger, CancellationToken ct) =>
            {
                try
                {
                    var update = await svc.GetLiveUpdateAsync(ct);
                    if (update.AddedClientNodes.Count > 0)
                        ApplyClientIcons(update.AddedClientNodes, await icons.GetMapAsync(ct));
                    return Results.Ok(update);
                }
                catch (Exception ex) when (IsConsoleUnavailable(ex))
                {
                    return ConsoleUnavailable(logger, "live", ex);
                }
            });

        read.MapGet("/api/monitoring/lan-flow-map/history",
            async (LanFlowMapService svc, IClientIcons icons, ILogger<LanFlowMapService> logger, DateTime at, CancellationToken ct) =>
            {
                try
                {
                    var update = await svc.GetHistoricUpdateAsync(at, ct);
                    if (update.AddedClientNodes.Count > 0)
                        ApplyClientIcons(update.AddedClientNodes, await icons.GetMapAsync(ct));
                    return Results.Ok(update);
                }
                catch (Exception ex) when (IsConsoleUnavailable(ex))
                {
                    return ConsoleUnavailable(logger, "history", ex);
                }
            });

        read.MapGet("/api/monitoring/lan-flow-map/history/range",
            async (LanFlowMapService svc, CancellationToken ct) =>
            {
                var earliest = await svc.GetHistoryStartAsync(ct);
                return Results.Ok(new { earliest });
            });

        read.MapGet("/api/monitoring/lan-flow-map/speed-tests",
            async (LanFlowMapService svc, DateTime? since, DateTime? until, CancellationToken ct) =>
            {
                var fromT = since ?? DateTime.UtcNow.AddDays(-30);
                var toT = until ?? DateTime.UtcNow;
                var items = await svc.BuildSpeedTestOverlayAsync(fromT, toT, limitPerKind: 10, ct: ct);
                return Results.Ok(items);
            });

        // The clients the caller has hidden from the 3D map on this site. ILanMapView is the gate:
        // Viewer on the site in context, which the group's install-wide policy does not check.
        read.MapGet("/api/monitoring/lan-flow-map/hidden-devices",
            async (ILanMapView view) => Results.Ok(await view.GetHiddenDevicesAsync()));

        read.MapPut("/api/monitoring/lan-flow-map/hidden-devices",
            async (string[] macs, ILanMapView view) => Results.Ok(await view.SetHiddenDevicesAsync(macs)));

        // The caller's control mode (Map or Orbit), one choice for every site.
        read.MapGet("/api/monitoring/lan-flow-map/control-mode",
            async (ILanMapView view) => Results.Ok(new ControlModeBody(await view.GetControlModeAsync())));

        read.MapPut("/api/monitoring/lan-flow-map/control-mode",
            async (ControlModeBody body, ILanMapView view) => Results.Ok(new ControlModeBody(await view.SetControlModeAsync(body.Mode))));

        // Placing a device is the same act as placing an AP, and IApMapAdminService already says
        // who may: Site Operator on the site in context. Going through the interface rather than
        // the class puts this endpoint on that gate instead of demanding install-wide Admin, which
        // no Site Admin or Operator could satisfy.
        read.MapPost("/api/monitoring/lan-flow-map/device-placement",
            async (DevicePlacementRequest req, IApMapAdminService apMap, LanFlowMapService svc) =>
            {
                if (string.IsNullOrWhiteSpace(req.Mac))
                    return Results.BadRequest("mac is required");
                await apMap.SaveApLocationAsync(req.Mac, req.Latitude, req.Longitude, req.Floor, req.HeightM);
                svc.InvalidateCache();
                return Results.Ok();
            });

        // Reset Position: forgets a device's saved placement, so the map lays it out again. Same gate as
        // placing it.
        read.MapDelete("/api/monitoring/lan-flow-map/device-placement",
            async (string mac, IApMapAdminService apMap, LanFlowMapService svc) =>
            {
                if (string.IsNullOrWhiteSpace(mac))
                    return Results.BadRequest("mac is required");
                var removed = await apMap.DeleteApLocationAsync(mac);
                svc.InvalidateCache();
                return removed ? Results.NoContent() : Results.NotFound();
            });

        // A WAN globe's position, under its WAN and ISP (LanFlowMapService.WanGlobeKey). Same gate as a device's.
        read.MapPost("/api/monitoring/lan-flow-map/wan-globe-placement",
            async (WanGlobePlacementRequest req, IApMapAdminService apMap, LanFlowMapService svc) =>
            {
                if (string.IsNullOrWhiteSpace(req.Wan))
                    return Results.BadRequest("wan is required");
                await apMap.SaveApLocationAsync(LanFlowMapService.WanGlobeKey(req.Wan, req.Asn), req.Latitude, req.Longitude, req.Floor, req.HeightM);
                svc.InvalidateCache();
                return Results.Ok();
            });

        // Reset Position on a globe: forgets its ISP's spot and any saved before the ASN was known.
        read.MapDelete("/api/monitoring/lan-flow-map/wan-globe-placement",
            async (string wan, int? asn, IApMapAdminService apMap, LanFlowMapService svc) =>
            {
                if (string.IsNullOrWhiteSpace(wan))
                    return Results.BadRequest("wan is required");
                var removed = await apMap.DeleteApLocationAsync(LanFlowMapService.WanGlobeKey(wan, asn));
                if (asn.HasValue) removed |= await apMap.DeleteApLocationAsync(LanFlowMapService.WanGlobeKey(wan, null));
                svc.InvalidateCache();
                return removed ? Results.NoContent() : Results.NotFound();
            });
    }

    /// <summary>
    /// Gives each WAN globe its ISP's logo by ASN, the one UniFi Network shows, so the maps draw it in
    /// place of the globe. A logo is decoration: one that cannot be had leaves the globe.
    /// </summary>
    private static async Task ApplyIspLogosAsync(IEnumerable<LanCloud> clouds, IClientIcons icons, ILogger logger, CancellationToken ct)
    {
        var withAsn = clouds.Where(c => c.Asn is > 0).ToList();
        if (withAsn.Count == 0)
            return;
        try
        {
            var urls = new Dictionary<int, string?>();
            foreach (var asn in withAsn.Select(c => c.Asn!.Value).Distinct())
                urls[asn] = null;
            await Task.WhenAll(urls.Keys.ToList().Select(async asn => { var url = await icons.GetAsnLogoUrlAsync(asn, ct); lock (urls) urls[asn] = url; }));
            foreach (var cloud in withAsn)
                cloud.LogoUrl = urls[cloud.Asn!.Value];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "LAN map: ISP logos unavailable");
        }
    }

    /// <summary>
    /// Gives each client node its UniFi Network icon, so the map draws it in place of the dot, and
    /// each hub the most specific icon among its members (custom, then a vendor's, then generic).
    /// </summary>
    private static void ApplyClientIcons(IReadOnlyCollection<LanNode> nodes, ClientIconMap icons)
    {
        if (icons.Count == 0)
            return;
        foreach (var node in nodes)
        {
            if (node.Kind is not (LanNodeKind.WiredClient or LanNodeKind.WifiClient))
                continue;
            node.IconUrl = icons.UrlFor(node.Mac);
            // The 3D map's body for the client: how large, how deep, and whether it hugs a wall.
            var body = icons.BodyFor(node.Mac);
            node.BodySizeM = body.SizeM;
            node.BodyDepth = (int)body.Depth;
            node.WallFlat = body.WallFlat;
        }

        foreach (var hub in nodes.Where(n => n.Kind == LanNodeKind.VirtualHub))
            hub.IconUrl = BestIcon(nodes.Where(n => n.ParentId == hub.Id), icons);
    }

    /// <summary>
    /// The most specific icon among clients: highest rank, then the one most of them share, then by
    /// URL so the pick holds still between snapshots.
    /// </summary>
    internal static string? BestIcon(IEnumerable<LanNode> members, ClientIconMap icons) =>
        members
            .Where(m => m.IconUrl != null)
            .GroupBy(m => m.IconUrl!)
            .OrderByDescending(g => g.Max(m => icons.RankFor(m.Mac)))
            .ThenByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key)
            .FirstOrDefault();

    /// <summary>
    /// True for failures that mean the UniFi Console couldn't serve the request right now:
    /// non-JSON bodies (login/error page during reboot or firmware upgrade) or transport
    /// errors. These are transient, so the map endpoints answer 503 and the JS poller
    /// quietly retries on its next tick instead of surfacing an unhandled 500.
    /// </summary>
    private static bool IsConsoleUnavailable(Exception ex) =>
        ex is JsonException or HttpRequestException;

    private static IResult ConsoleUnavailable(ILogger logger, string endpoint, Exception ex)
    {
        logger.LogDebug(ex, "LAN flow map {Endpoint} unavailable - UniFi Console not serving data", endpoint);
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
}
