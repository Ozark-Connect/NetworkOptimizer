namespace NetworkOptimizer.Audit.Models;

/// <summary>A dynamic Network List (filled from a URL) whose addresses could not be read.</summary>
/// <param name="Name">The list's name in UniFi Network.</param>
/// <param name="Url">The URL it is filled from.</param>
/// <param name="IsIpv6">Whether it holds IPv6 addresses.</param>
public sealed record UnreadNetworkList(string Name, string Url, bool IsIpv6)
{
    /// <summary>
    /// The URL as findings show it. Findings reach alerts and PDF reports, so a sign-in or a query, which can hold a key, is left out.
    /// </summary>
    public string DisplayUrl => Uri.TryCreate(Url, UriKind.Absolute, out var uri)
        ? uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
        : Url;
}

/// <summary>A DoH block that cannot be checked, because the Network List it uses could not be read.</summary>
public sealed record UnreadDohBlock(string RuleName, UnreadNetworkList List);
