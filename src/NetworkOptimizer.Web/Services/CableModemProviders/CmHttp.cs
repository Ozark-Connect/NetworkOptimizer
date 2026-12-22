using System.Text.Json;
using NetworkOptimizer.Monitoring.Providers;

namespace NetworkOptimizer.Web.Services.CableModemProviders;

/// <summary>HTTP helpers shared by the cable modem providers that talk to a web UI's API.</summary>
internal static class CmHttp
{
    /// <summary>
    /// The modem's base URL: HTTP on port 80 unless configured otherwise, HTTPS on port 443, HTTP
    /// on any other port. No trailing slash.
    /// </summary>
    internal static string BaseUrl(CmPollContext context)
    {
        var port = context.Port > 0 ? context.Port : 80;
        var scheme = port == 443 ? "https" : "http";
        var suffix = port is 80 or 443 ? "" : $":{port}";
        return $"{scheme}://{context.Host}{suffix}";
    }

    /// <summary>
    /// The HTTPS origin an HTTP request was redirected to, or null when the reply is not such a
    /// redirect. A relative <c>Location</c> resolves against the request's origin.
    /// </summary>
    internal static Uri? HttpsRedirectOrigin(HttpResponseMessage response, Uri requestOrigin)
    {
        if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } location
            || requestOrigin.Scheme != Uri.UriSchemeHttp)
        {
            return null;
        }

        var target = location.IsAbsoluteUri ? location : new Uri(requestOrigin, location);
        return target.Scheme == Uri.UriSchemeHttps ? new Uri(target.GetLeftPart(UriPartial.Authority)) : null;
    }

    /// <summary>The body as JSON; null when it is not JSON (a login page, an HTML error).</summary>
    internal static JsonDocument? TryParseJson(string? body)
    {
        if (string.IsNullOrEmpty(body))
            return null;
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A string property of an object; null when absent, not a string, or not an object.</summary>
    internal static string? JsonString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
