namespace NetworkOptimizer.Diagnostics.Models;

/// <summary>
/// What the gateway itself says about the switch rule that diverts 802.11r key frames, read over SSH.
/// </summary>
public class FastRoamingGatewayState
{
    /// <summary>True when the switch chip's rule table diverts EtherType 0x88B7 to the CPU port.</summary>
    public bool RulePresent { get; init; }

    /// <summary>
    /// Interface pairs (switch side, outside) where a traffic control filter already forwards the key frames.
    /// </summary>
    public IReadOnlySet<(string From, string To)> ForwardedPairs { get; init; } = new HashSet<(string, string)>();
}
