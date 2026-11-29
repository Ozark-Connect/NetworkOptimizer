using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services.Monitoring;

/// <summary>What Save in the discovery review does to one candidate's target on this WAN.</summary>
public enum ReviewRowChange
{
    None,
    /// <summary>Save adds it, monitored.</summary>
    New,
    /// <summary>Save adds it paused, so the decline sticks.</summary>
    NewPaused,
    /// <summary>Save pauses its saved target.</summary>
    Pausing,
    /// <summary>Save resumes its saved target.</summary>
    Resuming,
}

/// <summary>
/// The discovery review's diff: what an operator's Save will change, per row and in total. It mirrors
/// <see cref="UpstreamTracerService.CommitResultsAsync(bool, CancellationToken, string?)"/> (a test holds
/// the two together) and reads the live checkboxes, so it follows every click.
/// </summary>
public static class UpstreamReviewDiff
{
    /// <summary>The change for an access hop: an unchecked new hop is added paused unless it never answered.</summary>
    public static ReviewRowChange For(UpstreamTracerState state, AccessHopCandidate hop)
    {
        if (!state.ReviewHasBaseline) return ReviewRowChange.None;
        return hop.SavedEnabled switch
        {
            null => hop.Enabled ? ReviewRowChange.New : hop.Unreachable ? ReviewRowChange.None : ReviewRowChange.NewPaused,
            true => hop.Enabled ? ReviewRowChange.None : ReviewRowChange.Pausing,
            false => hop.Enabled ? ReviewRowChange.Resuming : ReviewRowChange.None,
        };
    }

    /// <summary>The change for a transit router or path-end host: only an unchecked new path-end host is added paused.</summary>
    public static ReviewRowChange For(UpstreamTracerState state, TransitAsnCandidate candidate)
    {
        if (!state.ReviewHasBaseline || candidate.Method == DiscoveryMethod.Unresolved
            || string.IsNullOrEmpty(candidate.TargetId)) return ReviewRowChange.None;
        return candidate.SavedEnabled switch
        {
            null => candidate.Enabled ? ReviewRowChange.New
                : candidate.Method == DiscoveryMethod.PathProxy ? ReviewRowChange.NewPaused : ReviewRowChange.None,
            true => candidate.Enabled ? ReviewRowChange.None : ReviewRowChange.Pausing,
            false => candidate.Enabled ? ReviewRowChange.Resuming : ReviewRowChange.None,
        };
    }

    /// <summary>The rows' names by change, in review order, for the report.</summary>
    public static Dictionary<ReviewRowChange, List<string>> ByChange(UpstreamTracerState state)
    {
        var result = new Dictionary<ReviewRowChange, List<string>>();
        void Add(ReviewRowChange change, string? name)
        {
            if (change == ReviewRowChange.None) return;
            if (!result.TryGetValue(change, out var names)) result[change] = names = new List<string>();
            names.Add(string.IsNullOrWhiteSpace(name) ? "(unnamed)" : name);
        }
        foreach (var hop in state.AccessHops) Add(For(state, hop), hop.Label ?? hop.Address);
        foreach (var t in state.TransitAsns.Where(t => t.Method != DiscoveryMethod.PathProxy))
            Add(For(state, t), t.Label ?? t.AsnName ?? t.HopAddress);
        foreach (var t in state.TransitAsns.Where(t => t.Method == DiscoveryMethod.PathProxy))
            Add(For(state, t), t.Label ?? t.PathProxyTarget);
        return result;
    }

    /// <summary>The networks Save pauses (No longer on your path, Keep Active unchecked).</summary>
    public static List<RemovedTransitAsn> NetworksPausing(UpstreamTracerState state) =>
        state.ReviewHasBaseline ? state.RemovedTransitAsns.Where(r => !r.Keep).ToList() : new();

    /// <summary>Whether Save changes anything at all, the ISP-change answer included.</summary>
    public static bool HasChanges(UpstreamTracerState state) =>
        ByChange(state).Count > 0 || NetworksPausing(state).Count > 0
        || state.ReviewUnproposedAccess.Count > 0 || state.IspChange is { Confirmed: true };
}
