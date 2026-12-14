namespace NetworkOptimizer.AgentProtocol;

/// <summary>How the gateway agent compares one blocklist set's content between pushes.</summary>
public enum GatewayBlocklistSetKind
{
    /// <summary>The site's own blocks: by address and expiry, so an extended block gets its new timeout.</summary>
    Block,

    /// <summary>
    /// Public list and outbound entries: by address only. Their expiry moves on every push (now + 24 h);
    /// the timeouts are renewed by a full refill on <see cref="GatewayBlocklistDelta.FeedRefreshEvery"/>.
    /// </summary>
    List,

    /// <summary>The server's own addresses: no timeouts.</summary>
    Guard,
}

/// <summary>What the agent last applied to one set.</summary>
public sealed class GatewayBlocklistSetState
{
    // Block sets keep each expiry; the large list sets keep addresses only.
    private readonly Dictionary<string, DateTime>? _expiries;
    private readonly HashSet<string>? _addresses;

    private GatewayBlocklistSetState(GatewayBlocklistSetKind kind, Dictionary<string, DateTime>? expiries, HashSet<string>? addresses)
    {
        Kind = kind;
        _expiries = expiries;
        _addresses = addresses;
    }

    public GatewayBlocklistSetKind Kind { get; }

    public int Count => _expiries?.Count ?? _addresses!.Count;

    public IEnumerable<string> Addresses => _expiries?.Keys ?? (IEnumerable<string>)_addresses!;

    /// <summary>The state after <paramref name="entries"/> (address, timeout in seconds) went in at <paramref name="now"/>.</summary>
    public static GatewayBlocklistSetState From(GatewayBlocklistSetKind kind, IEnumerable<(string Address, int Ttl)> entries, DateTime now)
    {
        if (kind == GatewayBlocklistSetKind.Block)
        {
            var expiries = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            foreach (var (address, ttl) in entries) expiries[address] = now.AddSeconds(ttl);
            return new(kind, expiries, null);
        }
        return new(kind, null, new HashSet<string>(entries.Select(e => e.Address), StringComparer.OrdinalIgnoreCase));
    }

    public bool Contains(string address) => _expiries?.ContainsKey(address) ?? _addresses!.Contains(address);

    public bool TryGetExpiry(string address, out DateTime expiry)
    {
        expiry = default;
        return _expiries != null && _expiries.TryGetValue(address, out expiry);
    }

    /// <summary>A list or guard set's state after <paramref name="added"/> went in and <paramref name="removed"/> came out.</summary>
    public void Commit(IEnumerable<string> added, IEnumerable<string> removed)
    {
        if (_addresses == null) throw new InvalidOperationException("Only a list or guard set's state is committed in place.");
        _addresses.ExceptWith(removed);
        _addresses.UnionWith(added);
    }

    /// <summary>Entries the kernel still holds at <paramref name="now"/>: a block set's lapsed entries are gone.</summary>
    public int ActiveCount(DateTime now) => _expiries?.Count(kv => kv.Value > now) ?? _addresses!.Count;

    /// <summary>
    /// The entry count the kernel should report. A block entry within a few seconds of its expiry may be
    /// counted or not, so a block set gives a range; the others are exact.
    /// </summary>
    public (int Min, int Max) ExpectedCount(DateTime now)
    {
        if (_expiries == null) return (_addresses!.Count, _addresses.Count);
        return (_expiries.Count(kv => kv.Value > now.AddSeconds(5)), _expiries.Count(kv => kv.Value > now.AddSeconds(-60)));
    }
}

/// <summary>What to do to one set: a full swap refill, or these <c>ipset restore</c> lines (none when unchanged).</summary>
public sealed record GatewayBlocklistSetPlan(bool Full, IReadOnlyList<string> Lines, string? Reason)
{
    public static GatewayBlocklistSetPlan Refill(string reason) => new(true, [], reason);
}

/// <summary>A list set's plan from the server's change, and the addresses to commit to its state once written.</summary>
public sealed record GatewayListChange(GatewayBlocklistSetPlan Plan, IReadOnlyList<string> Added, IReadOnlyList<string> Removed);

/// <summary>
/// The gateway agent applies only what changed in each set, so a ban change is a few lines instead of
/// a swap of every public list entry. A full refill still runs when there is no reliable state, when the
/// change is large, and every <see cref="FeedRefreshEvery"/> for the list sets, whose 24 h timeouts are
/// the fail-open when the server is gone. Plan: research/gateway-agent-blocking/apply-efficiency-plan.md.
/// </summary>
public static class GatewayBlocklistDelta
{
    /// <summary>Half the list entries' 24 h timeout, so they never lapse while the server is reachable.</summary>
    public static readonly TimeSpan FeedRefreshEvery = TimeSpan.FromHours(12);

    /// <summary>A delta past this many lines (or a tenth of the set) is applied as a full refill.</summary>
    public const int MaxDeltaLines = 5000;

    /// <summary>
    /// A block's expiry counts as changed only past this. The agent rebuilds each expiry from its own clock
    /// on every push, so the same expiry moves by about a second; the shortest real extension is minutes.
    /// </summary>
    public static readonly TimeSpan ExpiryTolerance = TimeSpan.FromSeconds(60);

    /// <summary>The plan for set <paramref name="set"/>, going from <paramref name="applied"/> to <paramref name="next"/>.</summary>
    public static GatewayBlocklistSetPlan Plan(string set, GatewayBlocklistSetKind kind, GatewayBlocklistSetState? applied,
        IReadOnlyList<(string Address, int Ttl)> next, DateTime now)
    {
        if (applied == null || applied.Kind != kind) return GatewayBlocklistSetPlan.Refill("no state");

        var adds = new List<string>();
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (address, ttl) in next)
        {
            wanted.Add(address);
            var add = kind switch
            {
                GatewayBlocklistSetKind.Block => !applied.TryGetExpiry(address, out var expiry)
                    || (expiry - now.AddSeconds(ttl)).Duration() > ExpiryTolerance,
                _ => !applied.Contains(address),
            };
            if (add)
                adds.Add(kind == GatewayBlocklistSetKind.Guard
                    ? $"add {set} {address} -exist"
                    : $"add {set} {address} timeout {ttl} -exist");
        }
        var lines = adds;
        foreach (var address in applied.Addresses)
            if (!wanted.Contains(address)) lines.Add($"del {set} {address} -exist");

        var size = Math.Max(applied.Count, next.Count);
        if (lines.Count > MaxDeltaLines || (lines.Count > 0 && lines.Count * 10L > size))
            return GatewayBlocklistSetPlan.Refill("large change");
        return new(false, lines, null);
    }

    /// <summary>
    /// The plan for list set <paramref name="set"/> from the server's own change, in order (<paramref name="ops"/>:
    /// canonical address, timeout, added or removed), with no pass over the set. Only valid while each canonical
    /// address in the set came from exactly one list entry; null when the change breaks that or does not fit
    /// <paramref name="applied"/>, and the caller diffs the whole set instead.
    /// </summary>
    public static GatewayListChange? PlanListChange(string set, GatewayBlocklistSetState applied,
        IReadOnlyList<(string Address, int Ttl, bool Added)> ops)
    {
        if (applied.Kind != GatewayBlocklistSetKind.List) return null;
        var added = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (address, ttl, add) in ops)
        {
            if (add)
            {
                if (ttl <= 0 || added.ContainsKey(address)) return null;
                // Removed earlier in this change: the kernel entry stays.
                if (removed.Remove(address)) continue;
                if (applied.Contains(address)) return null;
                added[address] = ttl;
            }
            else if (!added.Remove(address))
            {
                if (!applied.Contains(address) || !removed.Add(address)) return null;
            }
        }
        var lines = added.Select(a => $"add {set} {a.Key} timeout {a.Value} -exist")
            .Concat(removed.Select(a => $"del {set} {a} -exist"))
            .ToList();
        var size = Math.Max(applied.Count, applied.Count + added.Count - removed.Count);
        var plan = lines.Count > MaxDeltaLines || (lines.Count > 0 && lines.Count * 10L > size)
            ? GatewayBlocklistSetPlan.Refill("large change")
            : new GatewayBlocklistSetPlan(false, lines, null);
        return new(plan, added.Keys.ToList(), removed.ToList());
    }

    /// <summary>Whether the list sets are due their timeout-renewing full refill.</summary>
    public static bool RefreshDue(DateTime? refreshedAt, DateTime now) =>
        refreshedAt is not { } at || now - at >= FeedRefreshEvery;

    /// <summary>
    /// Whether a push can leave the block and list sets alone: the server's fingerprint covers every
    /// address and block expiry the diff compares, so an unchanged one (the periodic re-send) changes nothing.
    /// </summary>
    public static bool CanSkip(string? lastFingerprint, bool lastFeedsSplit, string fingerprint, bool feedsSplit,
        bool everySetHasState, bool refreshDue) =>
        feedsSplit && lastFeedsSplit && lastFingerprint == fingerprint && everySetHasState && !refreshDue;

    /// <summary>The entry count from <c>ipset list &lt;set&gt; -t</c>, or null when the output has none.</summary>
    public static int? ParseEntryCount(string terse)
    {
        foreach (var line in terse.Split('\n', StringSplitOptions.TrimEntries))
            if (line.StartsWith("Number of entries:", StringComparison.Ordinal)
                && int.TryParse(line["Number of entries:".Length..].Trim(), out var count))
                return count;
        return null;
    }
}
