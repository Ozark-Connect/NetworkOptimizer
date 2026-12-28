using Microsoft.JSInterop;
using NetworkOptimizer.Core.Helpers;

namespace NetworkOptimizer.Web.Services;

/// <summary>The viewer's own address on the site, which only their browser can find out.</summary>
public static class ViewerAddress
{
    /// <summary>On site the agent answers well inside this, and the page waits on it.</summary>
    public const int WhoamiTimeoutMs = 500;

    /// <summary>
    /// The address this server sees on the default site, and the one the On-Site Agent sees on a managed one; null when
    /// neither says.
    /// </summary>
    public static async Task<string?> LookUpAsync(IJSRuntime js, SiteContextService site, SiteSpeedTestTargetResolver siteTarget,
        ILogger logger, int whoamiTimeoutMs = WhoamiTimeoutMs)
    {
        try
        {
            string? address;
            if (site.IsDefault)
            {
                address = await js.InvokeAsync<string?>("eval",
                    "fetch('/api/client-dashboard/address').then(r => r.json()).then(j => j.address)");
            }
            else
            {
                var target = await siteTarget.ResolveAsync();
                if (!target.UsesAgent || !UrlSafety.IsSafeHttpUrl(target.BaseUrl)) return null;
                address = await js.InvokeAsync<string?>("eval",
                    $"fetch('{target.BaseUrl}/netopt/whoami', {{signal: AbortSignal.timeout({whoamiTimeoutMs})}})" +
                    ".then(r => r.json()).then(j => j.ip).catch(() => null)");
            }

            // A dual-stack listener reports ::ffff:a.b.c.d; unwrapped, it matches the console's client list.
            return System.Net.IPAddress.TryParse(address, out _) ? NetworkUtilities.NormalizeToIPv4String(address) : null;
        }
        catch (Exception ex)
        {
            // No answer keeps the explicit address, which always works.
            logger.LogDebug(ex, "Own-address lookup failed");
            return null;
        }
    }
}
