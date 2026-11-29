using NetworkOptimizer.Audit.Models;

namespace NetworkOptimizer.Audit.Analyzers;

/// <summary>
/// Resolves wired ACL paths from controller uplinks and VLAN settings, not from forwarding tables.
/// A path is unknown when the reported links cannot connect both endpoints on the required VLANs.
/// </summary>
internal sealed class SwitchAclTopology
{
    private enum VlanTag { Native, Tagged }

    private readonly ILookup<string, SwitchInfo> _devices;
    private readonly Dictionary<(SwitchInfo Switch, string Network), List<SwitchInfo>?> _chains = new();
    private readonly Dictionary<(SwitchInfo Switch, string Network, string Router), RoutedLeg?> _routedLegs = new();

    private sealed record RoutedLeg(IReadOnlyList<SwitchInfo> ToRouter, IReadOnlyList<SwitchInfo> FromRouter);

    public SwitchAclTopology(IEnumerable<SwitchInfo> switches) =>
        _devices = switches.Where(s => !string.IsNullOrEmpty(s.MacAddress))
            .ToLookup(s => s.MacAddress!, StringComparer.OrdinalIgnoreCase);

    public List<SwitchInfo>? BridgePath(SwitchInfo source, SwitchInfo destination, string networkId)
    {
        if (source == destination)
            return [source];

        var sourceChain = GetChain(source, networkId);
        var destinationChain = GetChain(destination, networkId);
        if (sourceChain == null || destinationChain == null)
            return null;

        // Frames turn at the nearest shared switch. An ACL-capable uplink above it never sees them.
        var common = sourceChain.FirstOrDefault(destinationChain.Contains);
        return common == null ? null : sourceChain.TakeWhile(sw => sw != common).Append(common)
            .Concat(destinationChain.TakeWhile(sw => sw != common).Reverse()).ToList();
    }

    public (IReadOnlyList<SwitchInfo> Before, IReadOnlyList<SwitchInfo> After)? RoutedPath(
        SwitchInfo source, NetworkInfo sourceNetwork, SwitchInfo destination, NetworkInfo destinationNetwork)
    {
        // Different routing owners require next-hop evidence beyond the VLAN assignments.
        if (sourceNetwork.RoutingDeviceMac is not { Length: > 0 } owner ||
            !string.Equals(owner, destinationNetwork.RoutingDeviceMac, StringComparison.OrdinalIgnoreCase))
            return null;

        // Keep the legs separate: a switch traversed after routing can still protect the destination.
        var sourceLeg = GetRoutedLeg(source, sourceNetwork.Id, owner);
        var destinationLeg = GetRoutedLeg(destination, destinationNetwork.Id, owner);
        return sourceLeg != null && destinationLeg != null ? (sourceLeg.ToRouter, destinationLeg.FromRouter) : null;
    }

    private RoutedLeg? GetRoutedLeg(SwitchInfo endpoint, string networkId, string owner)
    {
        var key = (endpoint, networkId, owner);
        if (!_routedLegs.TryGetValue(key, out var leg))
        {
            // Endpoints on the same switch and VLAN share the leg, even when it can't be resolved.
            var toRouter = Resolve(owner) is { } router ? BridgePath(endpoint, router, networkId) : null;
            leg = toRouter == null ? null : new RoutedLeg(toRouter, Enumerable.Reverse(toRouter).ToArray());
            _routedLegs[key] = leg;
        }
        return leg;
    }

    private SwitchInfo? Resolve(string mac) =>
        _devices[mac].Take(2).ToList() is [var sw] && sw.IsAdopted && sw.IsOnline &&
        (sw.Type == "usw" || sw.IsGateway) && !sw.HasUnmanageablePorts ? sw : null;

    private List<SwitchInfo>? GetChain(SwitchInfo start, string networkId)
    {
        var key = (start, networkId);
        if (!_chains.TryGetValue(key, out var chain))
            _chains[key] = chain = UplinkChain(start, networkId);
        return chain;
    }

    private List<SwitchInfo>? UplinkChain(SwitchInfo start, string networkId)
    {
        var chain = new List<SwitchInfo> { start };
        var current = start;
        while (current.UplinkMac is { Length: > 0 } mac && Resolve(mac) is { } parent &&
            current.UplinkLocalPort is int local && current.UplinkRemotePort is int remote &&
            LinkCarries(current, local, parent, remote, networkId))
        {
            if (chain.Contains(parent))
                return null;
            chain.Add(parent);
            current = parent;
        }
        return chain;
    }

    private static bool LinkCarries(SwitchInfo child, int local, SwitchInfo parent, int remote, string networkId)
    {
        var left = FindPort(child, local);
        var right = FindPort(parent, remote);
        if (left == null || right == null)
            return false;

        if (!IsAggregate(left) && !IsAggregate(right))
            return left.IsUp && right.IsUp && PortTag(left, networkId) is { } tag && PortTag(right, networkId) == tag;

        return AggregateCarries(child, left, parent, right, networkId);
    }

    private static bool AggregateCarries(SwitchInfo child, PortInfo left, SwitchInfo parent, PortInfo right, string networkId)
    {
        // Uplink indices may point at a member or the aggregate parent, whose own physical link
        // can be down. Take VLAN settings from the parent and link/peer evidence from active members.
        if (child.Type != "usw" || parent.Type != "usw" ||
            ResolveAggregate(child, left) is not { } leftAggregate ||
            ResolveAggregate(parent, right) is not { } rightAggregate)
            return false;

        if (PortTag(leftAggregate, networkId) is not { } tag || PortTag(rightAggregate, networkId) != tag)
            return false;

        if (leftAggregate.ActiveLagMembers is not { Count: > 0 } leftMembers ||
            rightAggregate.ActiveLagMembers is not { Count: > 0 } rightMembers ||
            leftMembers.Count != rightMembers.Count)
            return false;

        return IsVerifiedBundle(child, leftAggregate, leftMembers, parent) &&
            IsVerifiedBundle(parent, rightAggregate, rightMembers, child);
    }

    private static PortInfo? FindPort(SwitchInfo sw, int index) =>
        sw.Ports.Where(p => p.PortIndex == index).Take(2).ToList() is [var port] ? port : null;

    private static bool IsAggregate(PortInfo port) => port.IsLagParent || port.IsLagChild;

    private static PortInfo? ResolveAggregate(SwitchInfo sw, PortInfo port) =>
        port.IsLagParent ? port :
        port.LagParentIndex is int index && FindPort(sw, index) is { IsLagParent: true } parent ? parent : null;

    // An inactive member is fine, but an active member without a matching LLDP peer could carry this flow elsewhere.
    private static bool IsVerifiedBundle(SwitchInfo sw, PortInfo aggregate, IReadOnlyList<int> active, SwitchInfo peer)
    {
        var peerMac = peer.MacAddress?.Replace('-', ':');
        foreach (var index in active)
        {
            if (FindPort(sw, index) is not { IsUp: true, IsEnabled: true, StpState: null or "forwarding" } member ||
                ResolveAggregate(sw, member) != aggregate)
                return false;

            var neighbors = sw.WiredLldpPeers.Where(e => e.PortIndex == index)
                .Select(e => e.PeerMac.Replace('-', ':')).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
            if (neighbors is not [var neighbor] || !string.Equals(neighbor, peerMac, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    // Both ends must carry the VLAN in the same form: tagged or native.
    private static VlanTag? PortTag(PortInfo port, string networkId)
    {
        if (!port.HasReportedForwardMode || port.IsolationEnabled ||
            port.StpState is not (null or "forwarding") ||
            (!string.IsNullOrEmpty(port.PortProfileId) && port.AssignedPortProfile == null) ||
            (port.ForwardMode == "custom" && port.ExcludedNetworkIds == null &&
                !string.Equals(port.NativeNetworkId, networkId, StringComparison.OrdinalIgnoreCase)) ||
            !Carries(port, networkId))
            return null;
        return string.Equals(port.NativeNetworkId, networkId, StringComparison.OrdinalIgnoreCase)
            ? VlanTag.Native : VlanTag.Tagged;
    }

    internal static bool Carries(PortInfo port, string networkId) =>
        port.IsEnabled && !port.IsWan && !port.IsMirrorDestination && port.ForwardMode != "disabled" &&
        (string.Equals(port.NativeNetworkId, networkId, StringComparison.OrdinalIgnoreCase) ||
            (port.TaggedVlanMgmt != "block_all" && port.ForwardMode is "all" or "custom" &&
                port.ExcludedNetworkIds?.Contains(networkId, StringComparer.OrdinalIgnoreCase) != true));
}
