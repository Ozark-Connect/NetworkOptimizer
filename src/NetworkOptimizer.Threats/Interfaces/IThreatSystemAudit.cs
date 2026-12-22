namespace NetworkOptimizer.Threats.Interfaces;

/// <summary>
/// Records changes the threat collector makes on its own as system entries in the audit log.
/// Implemented by the web host, which owns the audit log; must never throw or block.
/// </summary>
public interface IThreatSystemAudit
{
    /// <summary>
    /// A noise filter was created, demoted, or promoted without a user action.
    /// </summary>
    /// <param name="change">Short machine-readable change name, e.g. "self_filter_created".</param>
    /// <param name="sourceIp">The filter's source IP.</param>
    /// <param name="siteSlug">The site whose filter changed; null for the default site.</param>
    /// <param name="reason">Why the collector made the change.</param>
    void NoiseFilterChanged(string change, string sourceIp, string? siteSlug, string reason);

    /// <summary>Automatic Blocking blocked a source on a site (Enforce mode only; null site = default).</summary>
    void SourceBlocked(string? siteSlug, string sourceIp, string reason, DateTime expiresAt, IReadOnlyList<string> targets);

    /// <summary>
    /// Automatic Blocking blocked the remote end of an outbound IPS alert on a site, for the site and the sites
    /// sharing its blocks (Enforce mode only; null site = default).
    /// </summary>
    void DestinationBlocked(string? siteSlug, string address, string reason, DateTime expiresAt, string clientIp, long signatureId);

    /// <summary>A site's block ended on its own and its source was removed from the targets.</summary>
    void BlockExpired(string? siteSlug, string sourceIp);

    /// <summary>A site's observed addresses changed in Trusted Sources: new ones seen, replaced ones aged out.</summary>
    void TrustedAddressesChanged(string? siteSlug, IReadOnlyList<string> added, IReadOnlyList<string> dropped);

    /// <summary>A site's gateway blocklist policies were changed to match new connections only.</summary>
    void GatewayPoliciesNarrowed(string? siteSlug, int policies);

    /// <summary>
    /// A site's gateway policies on a missing or retyped Network List were replaced, and retyped groups got their type
    /// back, without a user action.
    /// </summary>
    void GatewayPoliciesRepaired(string? siteSlug, int policies, int groups);

    /// <summary>A site's own outbound Block policies were created with its first outbound block, or removed.</summary>
    void GatewayOutboundPoliciesChanged(string? siteSlug, bool created, int policies);

    /// <summary>A blocking exception reached its expiry and stopped applying.</summary>
    void ExceptionExpired(string? siteSlug, string exceptionId, string description);
}
