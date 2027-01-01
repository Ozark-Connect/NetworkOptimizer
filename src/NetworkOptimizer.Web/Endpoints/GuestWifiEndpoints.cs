using NetworkOptimizer.Web.Services.Authorization;
using NetworkOptimizer.Web.Services.GuestWifi;

namespace NetworkOptimizer.Web.Endpoints;

/// <summary>The landing page's own images, for the guest card an operator prints.</summary>
public static class GuestWifiEndpoints
{
    public static void Map(WebApplication app)
    {
        var read = app.MapGroup("").RequireAuthorization(Policies.RequireViewer);

        read.MapGet("/api/guest-wifi/landing-page/images/{image}", async (string image, IGuestWifiService guests, HttpContext context, CancellationToken ct) =>
        {
            // By name only: the enum parser also takes a number.
            LandingPageImage? wanted = image switch { "logo" => LandingPageImage.Logo, "background" => LandingPageImage.Background, _ => null };
            if (wanted == null || await guests.GetLandingPageImageAsync(wanted.Value, ct) is not { } file) return Results.NotFound();
            context.Response.Headers.CacheControl = "private, max-age=300";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(file.Bytes, file.ContentType);
        });
    }
}
