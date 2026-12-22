using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Threats;
using NetworkOptimizer.Threats.Interfaces;

namespace NetworkOptimizer.Web.Services;

/// <summary>
/// What the Security Audit needs to know about a site's monitoring: the addresses of the modems, ONTs, and dishes it
/// is set up with, and the hosts that poll them.
/// </summary>
public class AuditEquipmentReader(
    ICmRepository cableModems,
    IOntRepository onts,
    IModemRepository cellularModems,
    IStarlinkRepository dishes,
    IMonitoringInterfaceRepository monitoringInterfaces,
    IInfrastructureSourceProvider agents,
    Monitoring.SiteVantageDnsResolver dns,
    SiteContextService siteContext)
{
    /// <summary>One monitoring setup as configured: a name, a host, and the port it is polled on.</summary>
    internal sealed record Provider(string Name, string Host, int Port);

    /// <summary>The site's enabled monitoring setups, with host names resolved as the site resolves them.</summary>
    public async Task<List<ModemManagementAddress>> GetModemAddressesAsync()
    {
        var providers = (await cableModems.GetEnabledCmConfigurationsAsync()).Select(c => new Provider(c.Name, c.Host, c.Port))
            .Concat((await onts.GetEnabledOntConfigurationsAsync()).Select(c => new Provider(c.Name, c.Host, c.Port)))
            .Concat((await cellularModems.GetEnabledModemConfigurationsAsync()).Select(c => new Provider(c.Name, c.Host, c.Port)))
            .Concat((await dishes.GetEnabledStarlinkConfigurationsAsync()).Select(c => new Provider(c.Name, c.Host, c.Port)))
            .ToList();

        var resolved = new List<Provider>();
        foreach (var provider in providers)
        {
            var host = NetworkUtilities.AuthorityHost(NetworkUtilities.ExtractHostFromUrl(provider.Host));
            if (host != null && await dns.ResolveAsync(siteContext.Slug, host) is { } address)
                resolved.Add(provider with { Host = address });
        }
        return Addresses(resolved, await monitoringInterfaces.GetMonitoringInterfacesAsync());
    }

    /// <summary>This server, on the default site only since it is not on another site's network, and the site's On-Site Agents.</summary>
    public async Task<List<ManagementHost>> GetManagementHostsAsync()
    {
        var hosts = new List<ManagementHost>();
        if (siteContext.IsDefault && InfrastructureFilters.DetectSelfIpv4() is { } self)
            hosts.Add(new ManagementHost(self, "Network Optimizer"));
        foreach (var agent in await agents.GetAgentSourcesAsync(siteContext.Slug, CancellationToken.None))
            if (hosts.All(h => h.Ip != agent.Ip))
                hosts.Add(new ManagementHost(agent.Ip, agent.Name));
        return hosts;
    }

    /// <summary>
    /// The addresses the firewall sees. The gateway rewrites a Monitoring Interface's alias to its target before the
    /// firewall policies run, so a setup polled at the alias is judged at the target.
    /// </summary>
    internal static List<ModemManagementAddress> Addresses(IEnumerable<Provider> providers, IEnumerable<MonitoringInterface> interfaces)
    {
        var enabled = interfaces.Where(i => !i.Disabled && !string.IsNullOrWhiteSpace(i.TargetIp)).ToList();
        var addresses = providers.Select(p => new ModemManagementAddress(
            enabled.FirstOrDefault(i => i.AliasIp == p.Host)?.TargetIp ?? p.Host, p.Name, p.Port > 0 ? p.Port : null)).ToList();
        addresses.AddRange(enabled.Where(i => addresses.All(a => a.Address != i.TargetIp))
            .Select(i => new ModemManagementAddress(i.TargetIp, null)).ToList());
        return addresses.Distinct().ToList();
    }
}
