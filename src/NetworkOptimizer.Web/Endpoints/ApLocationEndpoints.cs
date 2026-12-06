using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Authorization;

namespace NetworkOptimizer.Web.Endpoints;

/// <summary>
/// Placement of access points on the floor plan (position, mount, orientation).
/// </summary>
public static class ApLocationEndpoints
{
    public static void Map(WebApplication app)
    {
        // Gate 2 (design doc 06): every endpoint is mapped onto a group that carries its
        // authorization policy, which is what architecture test A1 checks. Reads are any
        // authenticated user, running a test is Operator, and changes are Admin.
        var read = app.MapGroup("").RequireAuthorization(Policies.RequireViewer);
        // Metadata only - IApMapAdminService gates these on the site in context.
        var admin = app.MapGroup("").RequireAuthorization(Policies.RequireViewer);

        // AP Location API endpoints
        read.MapGet("/api/ap-locations", async (NetworkOptimizer.Storage.Services.SiteDbContextFactory siteDbFactory, SiteContextService siteContext) =>
        {
            // The site's own database, matching where the writes below land.
            using var db = siteDbFactory.CreateForSite(siteContext.Slug, siteContext.IsDefault);
            var locations = await db.ApLocations.ToListAsync();
            return Results.Ok(locations);
        });

        // Through the gated service, not the DbContext: the service carries the Site Operator
        // gate, the same one the Signal Map's editing uses. The 3D map's Reposition saves here too, with a height.
        admin.MapPut("/api/ap-locations/{mac}", async (string mac, HttpContext context, IApMapAdminService apMap, NetworkOptimizer.Web.Services.LanFlowMap.LanFlowMapService lanMap) =>
        {
            var request = await context.Request.ReadFromJsonAsync<ApLocationRequest>();
            if (request == null)
            {
                return Results.BadRequest(new { error = "Request body is required" });
            }

            await apMap.SaveApLocationAsync(mac, request.Latitude, request.Longitude, request.Floor ?? 1, request.HeightM);
            lanMap.InvalidateCache();
            return Results.Ok(new { success = true });
        });

        // The 3D map's Reset Position comes here too: its cached snapshot would still hold the old spot.
        admin.MapDelete("/api/ap-locations/{mac}", async (string mac, IApMapAdminService apMap, NetworkOptimizer.Web.Services.LanFlowMap.LanFlowMapService lanMap) =>
        {
            var removed = await apMap.DeleteApLocationAsync(mac);
            lanMap.InvalidateCache();
            return removed ? Results.NoContent() : Results.NotFound();
        });
    }
}
