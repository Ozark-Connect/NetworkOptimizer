using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;

namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>
/// Keeps a gateway agent's vantage bound to the interface its WAN uses now. The vantage names the WAN;
/// the interface is derived from it, so it changes when the WAN moves to another port or encapsulation.
/// </summary>
public static class VantageInterfaceFollow
{
    /// <summary>
    /// The interface this vantage should bind instead of the one it has, or null to leave it: it has no
    /// binding to correct, already matches, or its WAN has no live interface to follow.
    /// </summary>
    /// <param name="context">The vantage.</param>
    /// <param name="liveUplinks">Data-path interface by WAN key (<see cref="GatewayWanHelper.LiveUplinksByWanKey"/>).</param>
    public static string? MovedTo(WanContext context, IReadOnlyDictionary<string, string> liveUplinks)
    {
        if (string.IsNullOrEmpty(context.InterfaceName) || string.IsNullOrEmpty(context.WanInterface)) return null;
        return liveUplinks.TryGetValue(GatewayWanHelper.WanInterfaceKeyFromKey(context.WanInterface), out var live)
            && !string.Equals(live, context.InterfaceName, StringComparison.Ordinal)
                ? live
                : null;
    }

    /// <summary>Rebinds every vantage whose WAN moved, and returns what changed.</summary>
    public static List<(WanContext Context, string From, string To)> Apply(
        IEnumerable<WanContext> contexts, IReadOnlyDictionary<string, string> liveUplinks)
    {
        var moves = new List<(WanContext, string, string)>();
        foreach (var context in contexts)
        {
            if (MovedTo(context, liveUplinks) is not { } to) continue;
            moves.Add((context, context.InterfaceName!, to));
            context.InterfaceName = to;
        }
        return moves;
    }
}
