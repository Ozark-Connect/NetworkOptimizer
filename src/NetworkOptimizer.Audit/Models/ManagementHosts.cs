namespace NetworkOptimizer.Audit.Models;

/// <summary>A host that polls network equipment for Network Optimizer: this server or an On-Site Agent.</summary>
/// <param name="Ip">Its address on the audited site.</param>
/// <param name="Name">Its name, for a recommendation.</param>
public sealed record ManagementHost(string Ip, string Name);

/// <summary>One modem, ONT, or dish behind a WAN: one the site's monitoring is set up with, or one that answered the audit.</summary>
/// <param name="Address">The address the firewall sees: a Monitoring Interface's target, never its alias.</param>
/// <param name="Name">The name it is configured with; null when only a Monitoring Interface knows it.</param>
/// <param name="Port">The port it is polled on, or null.</param>
/// <param name="Found">Nothing names it: its web UI answered at a common modem address.</param>
public sealed record ModemManagementAddress(string Address, string? Name, int? Port = null, bool Found = false);
