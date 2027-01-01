using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NetworkOptimizer.AgentProtocol;

namespace NetworkOptimizer.Agent;

/// <summary>
/// Enforces Automatic Blocking on the gateway the agent runs on. The server pushes the full set, or a
/// change to the set the agent confirmed; it goes into hash:net ipsets (each entry with its own timeout,
/// written as the entries that changed, or swapped in whole) that one chain
/// matches on new connections, jumped to from the top of FORWARD and INPUT. UniFi's provisioning
/// leaves foreign sets, chains, and jumps alone, so nothing here reprovisions the gateway; the jumps
/// are still re-checked, since a reboot or firmware upgrade clears everything. A second chain, from OUTPUT,
/// only logs the gateway's own connections to the outbound addresses.
/// </summary>
public sealed class GatewayBlocklistEnforcer
{
    /// <summary>The capability string, shared by agent and server.</summary>
    public const string Capability = "gateway-blocklist";

    /// <summary>The agent takes the public lists in their own set, with exceptions to them.</summary>
    public const string ExceptionsCapability = "gateway-blocklist-exceptions";

    /// <summary>The agent takes a change against the set it confirmed, not only whole sets.</summary>
    public const string DeltaCapability = "gateway-blocklist-delta";

    // Shared with the server, which checks the gateway against them in the Security Audit.
    private const string Chain = GatewayBlocklistRules.ChainName;
    private const string BlockV4 = GatewayBlocklistRules.BlockV4;
    private const string BlockV6 = GatewayBlocklistRules.BlockV6;
    private const string FeedV4 = GatewayBlocklistRules.FeedV4;
    private const string FeedV6 = GatewayBlocklistRules.FeedV6;
    private const string GuardV4 = GatewayBlocklistRules.GuardV4;
    private const string GuardV6 = GatewayBlocklistRules.GuardV6;
    private const string OutV4 = GatewayBlocklistRules.OutV4;
    private const string OutV6 = GatewayBlocklistRules.OutV6;
    private const int MaxElements = 262144;
    /// <summary>Kernel log prefix of an outbound drop, read back by <see cref="GatewayBlocklistHitReporter"/>.</summary>
    public const string OutLogPrefix = GatewayBlocklistRules.OutLogPrefix;
    private const int OutLogPerMinute = GatewayBlocklistRules.OutLogPerMinute;
    // ipset's largest timeout; anything longer is clamped to it.
    private const int MaxTtlSeconds = 2147483;
    private static readonly TimeSpan HookCheckEvery = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);

    private readonly string _cachePath;
    private readonly IReadOnlyList<string> _guardHosts;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _gate = new();
    // Pushes not yet applied, in order: a delta builds on the one before it.
    private readonly List<GatewayBlocklistSet> _pending = new();
    // What is applied now; null until the first apply (from the cache or the server).
    private GatewayBlocklistCache.CachedSet? _applied;
    // Whether _applied came from the cache, whose list entries carry old expiries.
    private bool _appliedFromCache;
    private (string Fingerprint, DateTime At)? _saved;
    private bool _feedsOwed;
    // What each set holds, for deltas; a set without state gets a full refill.
    private readonly Dictionary<string, GatewayBlocklistSetState> _state = new();
    private string? _lastPushFingerprint;
    private bool _lastPushFeedsSplit;
    // Whether each list set address came from exactly one list entry, as of the last pass over the lists.
    private bool _listsOneToOne;
    // When the list sets last got the server's fresh 24 h timeouts.
    private DateTime? _listsRefreshedAt;
    private volatile GatewayBlocklistStatus? _lastStatus;
    // Set once the cache was applied or found absent: until then "no status" does not mean "holds nothing".
    private volatile bool _cacheRead;

    /// <summary>Live path: the current tunnel's TrySend, set while a tunnel is up.</summary>
    public volatile Func<AgentMessage, bool>? LiveSend;

    /// <param name="cachePath">Where the last set is kept, so a restart re-applies it before the tunnel is up.</param>
    /// <param name="guardHosts">Hosts (the server's) whose addresses are never blocked.</param>
    public GatewayBlocklistEnforcer(string cachePath, IReadOnlyList<string> guardHosts)
    {
        _cachePath = cachePath;
        _guardHosts = guardHosts;
    }

    /// <summary>Whether ipset and iptables are present and usable (Linux, root). Answered once at startup.</summary>
    public static bool Available()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            return Run("ipset", ["list", "-n"], null).Exit == 0
                && Run("iptables", ["-S", "INPUT"], null).Exit == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Takes the server's set or change; the worker applies them in order.</summary>
    public void Update(GatewayBlocklistSet set)
    {
        lock (_gate)
        {
            // A whole set replaces everything queued before it.
            if (set.BaseFingerprint.Length == 0) _pending.Clear();
            _pending.Add(set);
        }
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    /// <summary>
    /// Re-sends the last status, so a server that just connected learns the current state. An agent that
    /// holds no set says so with an empty fingerprint, and the server sends the whole set at once.
    /// </summary>
    public void Announce()
    {
        if (!_cacheRead) return;
        LiveSend?.Invoke(new AgentMessage { GatewayBlocklistStatus = _lastStatus ?? new GatewayBlocklistStatus { Ok = true } });
    }

    /// <summary>Applies the cached set, then applies pushes and re-checks the jumps for the life of the agent.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        // The previous run's timer must not fire under this one; it is re-armed once a set is applied.
        DisarmCleanup();
        if (LoadCache() is { } cached)
        {
            Console.WriteLine(cached.Enabled
                ? $"Gateway blocklist: re-applying {cached.Entries.Count} cached entr(ies)"
                : "Gateway blocklist: off (cached)");
            Apply(cached, fromCache: true);
            if (_applied is { Enabled: true }) ArmCleanup(DateTime.UtcNow);
        }
        _cacheRead = true;
        if (_lastStatus == null) Announce();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(HookCheckEvery, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            List<GatewayBlocklistSet> pending;
            lock (_gate)
            {
                pending = [.. _pending];
                _pending.Clear();
            }
            try
            {
                if (pending.Count > 0)
                    ApplyPushes(pending);
                else if (_applied is { Enabled: true } applied)
                    Recheck(applied);
                if (_applied is { Enabled: true })
                    ArmCleanup(DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Gateway blocklist: {ex.Message}");
                // An apply that runs out of memory reports nothing to the server, and the public list
                // entries' timeouts then drain the sets; a fresh process re-applies them.
                OutOfMemoryRestart.Report("the gateway blocklist", ex, restartNow: true);
            }
        }
    }

    // Folds the queued pushes into one set and applies it once. A change the agent cannot take is skipped;
    // the fingerprint it then reports (its own, or none) makes the server send the whole set.
    private void ApplyPushes(List<GatewayBlocklistSet> pushes)
    {
        var folded = GatewayBlocklistCache.Fold(_applied, pushes, DateTime.UtcNow);
        if (folded.Diverged)
            Console.WriteLine("Gateway blocklist: the public list entries held do not match the server's count; asking for the whole set");
        else if (folded.Mismatch)
            Console.WriteLine($"Gateway blocklist: a change arrived for a set this agent does not hold (it holds {(_applied?.Fingerprint is { Length: > 0 } held ? held : "none")}); asking for the whole set");
        if (folded.Target != null && !ReferenceEquals(folded.Target, _applied))
            Apply(folded.Target, fromCache: false, folded.ListsUnchanged, folded.ListChanges);
        else if (folded.Mismatch)
            Announce();
    }

    private void Apply(GatewayBlocklistCache.CachedSet set, bool fromCache, bool listsUnchanged = false,
        IReadOnlyList<GatewayBlocklistCache.ListChange>? listChanges = null)
    {
        if (!set.Enabled)
        {
            // Sites that never use gateway blocking are sent "off" on every resend: tear down once.
            if (_applied is not { Enabled: false })
            {
                Teardown();
                _ownLogCheckedAt = DateTime.MinValue;
                DisarmCleanup();
                _cleanupArmedAt = DateTime.MinValue;
                if (_applied != null) Console.WriteLine("Gateway blocklist: off, removed the agent's sets and rules");
            }
            ForgetState();
            _applied = set;
            _appliedFromCache = fromCache;
            if (!fromCache) SaveCache(set, writeFeeds: false, always: false);
            Report(set.Fingerprint, true, false, 0, 0, null);
            return;
        }

        var now = DateTime.UtcNow;
        // A server that does not split the public lists out sends them among the blocks: no deltas then.
        var delta = set.FeedsSplit;
        if (!delta) ForgetState();
        var refreshDue = delta && !fromCache && GatewayBlocklistDelta.RefreshDue(_listsRefreshedAt, now);
        var sets = Sets(delta);
        var skip = !fromCache && GatewayBlocklistDelta.CanSkip(_lastPushFingerprint, _lastPushFeedsSplit, set.Fingerprint, set.FeedsSplit,
            sets.All(s => s.Kind == GatewayBlocklistSetKind.Guard || _state.ContainsKey(s.Name)), refreshDue);
        // A server change that touched no list entry leaves the list sets alone even when the blocks changed.
        var skipLists = skip || (listsUnchanged && delta && !fromCache && !refreshDue
            && sets.Where(s => s.Kind == GatewayBlocklistSetKind.List).All(s => _state.ContainsKey(s.Name)));

        // Split only when something reads the content: an unchanged set with nothing to repair never does.
        Dictionary<string, List<(string Address, int Ttl)>>? blocks = null, lists = null;
        int refusedBlocks = 0, refusedLists = 0;
        List<(string Address, int Ttl)> Content(string name)
        {
            if (name is BlockV4 or BlockV6)
            {
                if (blocks == null)
                {
                    var (v4, v6, r, _) = Split(set.Entries, now);
                    (blocks, refusedBlocks) = (new() { [BlockV4] = v4, [BlockV6] = v6 }, r);
                }
                return blocks[name];
            }
            if (lists == null)
            {
                var (out4, out6, r1, kept1) = Split(set.Outbound ?? [], now);
                var (feed4, feed6, r2, kept2) = Split(set.Feeds ?? [], now);
                (lists, refusedLists) = (new() { [OutV4] = out4, [OutV6] = out6, [FeedV4] = feed4, [FeedV6] = feed6 }, r1 + r2);
                _listsOneToOne = kept1 == out4.Count + out6.Count && kept2 == feed4.Count + feed6.Count;
            }
            return lists[name];
        }
        var (guard4, guard6) = GuardAddresses();
        var guards = new Dictionary<string, List<(string Address, int Ttl)>>
        {
            [GuardV4] = guard4.Select(a => (a, 0)).ToList(),
            [GuardV6] = guard6.Select(a => (a, 0)).ToList(),
        };
        List<(string Address, int Ttl)> Entries(string name) => guards.TryGetValue(name, out var g) ? g : Content(name);

        // A list change goes in from the server's own added and removed entries, with no pass over the lists,
        // while each set address came from one list entry (else a removal could drop an entry another holds).
        Dictionary<string, List<(string Address, int Ttl, bool Added)>>? listOps = null;
        // Sets whose change went in by diffing the whole set instead, for the log.
        var diffed = new List<string>();
        var listChangeable = listChanges is { Count: > 0 } && delta && !fromCache && !refreshDue && !skipLists;
        if (listChangeable && !_listsOneToOne) diffed.Add("lists (shared addresses)");
        if (listChangeable && _listsOneToOne && listChanges != null)
        {
            listOps = new() { [OutV4] = [], [OutV6] = [], [FeedV4] = [], [FeedV6] = [] };
            foreach (var change in listChanges)
            {
                // Refused entries were never in a set.
                if (NetworkOptimizer.Core.Helpers.BlocklistEntry.Canonical(change.Address) is not { } canonical) continue;
                var name = change.Outbound ? (canonical.IsV6 ? OutV6 : OutV4) : (canonical.IsV6 ? FeedV6 : FeedV4);
                listOps[name].Add((canonical.Text, (int)Math.Min(MaxTtlSeconds, change.TtlSeconds), change.Added));
            }
        }

        var exceptions = set.FeedsSplit ? (set.Exceptions ?? []).Select(e => e.ToWire()).OfType<GatewayBlockException>().ToList() : null;
        var errors = new List<string>();
        var refilled = new List<string>();
        var deltaLines = 0;
        var listsWritten = false;
        try
        {
            foreach (var s in sets)
            {
                if (s.Kind == GatewayBlocklistSetKind.List ? skipLists : skip && s.Kind == GatewayBlocklistSetKind.Block) continue;
                var held = _state.GetValueOrDefault(s.Name);
                var change = s.Kind == GatewayBlocklistSetKind.List && listOps != null && held != null
                    ? GatewayBlocklistDelta.PlanListChange(s.Name, held, listOps[s.Name])
                    : null;
                if (s.Kind == GatewayBlocklistSetKind.List && listOps != null && change == null)
                    diffed.Add(held == null ? $"{s.Name} (no state)" : $"{s.Name} (change does not fit)");
                var plan = change?.Plan
                    ?? (!delta ? GatewayBlocklistSetPlan.Refill("no state")
                    : s.Kind == GatewayBlocklistSetKind.List && fromCache ? GatewayBlocklistSetPlan.Refill("cache")
                    : s.Kind == GatewayBlocklistSetKind.List && refreshDue ? GatewayBlocklistSetPlan.Refill(held != null ? "timeout refresh" : "no state")
                    : GatewayBlocklistDelta.Plan(s.Name, s.Kind, held, Entries(s.Name), now));
                // Cleared until the set is written, so a failed write leaves the next push a full refill.
                _state.Remove(s.Name);
                if (plan.Full)
                {
                    FillSet(s.Name, s.Family, Entries(s.Name), withTimeout: s.Kind != GatewayBlocklistSetKind.Guard);
                    if (delta && plan.Reason != "no state" && s.Kind != GatewayBlocklistSetKind.Guard)
                        refilled.Add($"{s.Name} ({plan.Reason})");
                }
                else if (plan.Lines.Count > 0)
                {
                    Check(Run("ipset", ["restore"], string.Join('\n', plan.Lines) + "\n"), $"ipset restore {s.Name}");
                    deltaLines += plan.Lines.Count;
                }
                if (s.Kind == GatewayBlocklistSetKind.List && (plan.Full || plan.Lines.Count > 0)) listsWritten = true;
                // The cache's list entries carry old expiries: they get no state, so the first push refills them.
                if (delta && change != null && !plan.Full)
                {
                    held!.Commit(change.Added, change.Removed);
                    _state[s.Name] = held;
                }
                else if (delta && !(fromCache && s.Kind == GatewayBlocklistSetKind.List))
                    _state[s.Name] = GatewayBlocklistSetState.From(s.Kind, Entries(s.Name), now);
            }
            if (delta) refilled.AddRange(RepairCounts(sets, Entries, now));
            EnsureChain("iptables", GuardV4, BlockV4, OutV4, set.FeedsSplit ? FeedV4 : null, exceptions, v6: false);
            EnsureChain("ip6tables", GuardV6, BlockV6, OutV6, set.FeedsSplit ? FeedV6 : null, exceptions, v6: true);
            // A server that stopped splitting leaves the chain without the feed sets; drop them.
            if (!set.FeedsSplit)
            {
                Run("ipset", ["destroy", FeedV4], null);
                Run("ipset", ["destroy", FeedV6], null);
            }
        }
        catch (CommandException ex)
        {
            errors.Add(ex.Message);
        }
        var hooked = EnsureHooks(out var inserted);
        EnsureOwnContactLog();

        // Only a refill with the server's fresh 24 h expiries renews the list sets' clock.
        if (refreshDue && errors.Count == 0 && sets.Where(s => s.Kind == GatewayBlocklistSetKind.List).All(s => _state.ContainsKey(s.Name)))
            _listsRefreshedAt = now;

        _lastPushFingerprint = !fromCache && errors.Count == 0 ? set.Fingerprint : null;
        _lastPushFeedsSplit = set.FeedsSplit;

        var changed = _applied?.Fingerprint != set.Fingerprint;
        _applied = set;
        _appliedFromCache = fromCache;
        // Never after a failed apply: the set file would name a fingerprint the feeds file does not hold.
        // Without the split every push refills the lists, so the hourly throttle paces both files.
        if (!fromCache && errors.Count == 0) SaveCache(set, writeFeeds: listsWritten, always: delta && listsWritten);

        // Counted from what was parsed, else from what each set holds.
        int Count(string name) => (name is BlockV4 or BlockV6 ? blocks : lists)?[name].Count ?? ActiveCount(name, now);
        var (n4, n6, out46) = (Count(BlockV4) + Count(FeedV4), Count(BlockV6) + Count(FeedV6), Count(OutV4) + Count(OutV6));
        var refused = refusedBlocks + refusedLists;
        if (changed || errors.Count > 0 || refilled.Count > 0 || diffed.Count > 0)
            Console.WriteLine($"Gateway blocklist: {n4} IPv4 and {n6} IPv6 entr(ies) applied"
                + (out46 > 0 ? $", {out46} blocked outbound" : "")
                + (exceptions is { Count: > 0 } ? $", {exceptions.Count} exception(s)" : "")
                + (refused > 0 ? $", {refused} refused (not public)" : "")
                + (inserted > 0 ? $", {inserted} jump(s) inserted" : "")
                + (delta ? $"; {deltaLines} set change(s)" : "")
                + (refilled.Count > 0 ? $"; full refill: {string.Join(", ", refilled)}" : "")
                + (diffed.Count > 0 ? $"; whole-set diff: {string.Join(", ", diffed)}" : "")
                + (errors.Count > 0 ? $"; failed: {string.Join("; ", errors)}" : ""));
        Report(set.Fingerprint, errors.Count == 0, hooked, n4, n6, errors.Count > 0 ? string.Join("; ", errors) : null);
    }

    private sealed record SetSpec(string Name, string Family, GatewayBlocklistSetKind Kind);

    private static List<SetSpec> Sets(bool feedsSplit)
    {
        var sets = new List<SetSpec>
        {
            new(BlockV4, "inet", GatewayBlocklistSetKind.Block),
            new(BlockV6, "inet6", GatewayBlocklistSetKind.Block),
            new(OutV4, "inet", GatewayBlocklistSetKind.List),
            new(OutV6, "inet6", GatewayBlocklistSetKind.List),
        };
        if (feedsSplit)
        {
            sets.Add(new(FeedV4, "inet", GatewayBlocklistSetKind.List));
            sets.Add(new(FeedV6, "inet6", GatewayBlocklistSetKind.List));
        }
        sets.Add(new(GuardV4, "inet", GatewayBlocklistSetKind.Guard));
        sets.Add(new(GuardV6, "inet6", GatewayBlocklistSetKind.Guard));
        return sets;
    }

    // Each set's kernel count against what was applied. A flushed, drained, or missing set is refilled
    // now from this push's content; without this, only the next change or the 12 h refresh would repair it.
    private IEnumerable<string> RepairCounts(List<SetSpec> sets, Func<string, List<(string Address, int Ttl)>> entries, DateTime now)
    {
        var repaired = new List<string>();
        foreach (var s in sets)
        {
            if (!_state.TryGetValue(s.Name, out var state)) continue;
            var listing = Run("ipset", ["list", s.Name, "-t"], null);
            var count = listing.Exit == 0 ? GatewayBlocklistDelta.ParseEntryCount(listing.Stdout) : null;
            var (min, max) = state.ExpectedCount(now);
            if (count is { } c && c >= min && c <= max) continue;
            Console.WriteLine($"Gateway blocklist: {s.Name} holds {count?.ToString() ?? "no readable count"}, expected {(min == max ? $"{min}" : $"{min}-{max}")}; refilling");
            _state.Remove(s.Name);
            var content = entries(s.Name);
            FillSet(s.Name, s.Family, content, withTimeout: s.Kind != GatewayBlocklistSetKind.Guard);
            _state[s.Name] = GatewayBlocklistSetState.From(s.Kind, content, now);
            repaired.Add($"{s.Name} (count mismatch)");
        }
        return repaired;
    }

    private int ActiveCount(string name, DateTime now) => _state.TryGetValue(name, out var s) ? s.ActiveCount(now) : 0;

    private void ForgetState()
    {
        _state.Clear();
        _listsOneToOne = false;
        _lastPushFingerprint = null;
        _listsRefreshedAt = null;
    }

    // The sets and chain outlive a provision; a reboot or someone else's flush does not. Rebuild
    // what is missing and say so only when something was.
    private void Recheck(GatewayBlocklistCache.CachedSet applied)
    {
        var names = Run("ipset", ["list", "-n"], null).Stdout.Split('\n', StringSplitOptions.TrimEntries);
        if (!names.Contains(BlockV4) || !names.Contains(BlockV6)
            || (applied.FeedsSplit && (!names.Contains(FeedV4) || !names.Contains(FeedV6)))
            || Run("iptables", ["-w", LockWaitSeconds, "-S", Chain], null).Exit != 0
            || Run("ip6tables", ["-w", LockWaitSeconds, "-S", Chain], null).Exit != 0)
        {
            Console.WriteLine("Gateway blocklist: sets or chain missing, re-applying");
            _applied = null;
            _ownLogCheckedAt = DateTime.MinValue;
            ForgetState();
            Apply(applied, _appliedFromCache);
            return;
        }
        var hooked = EnsureHooks(out var inserted);
        EnsureOwnContactLog();
        if (inserted > 0)
            Console.WriteLine($"Gateway blocklist: re-inserted {inserted} jump(s) to {Chain}");
        if (inserted > 0 || _lastStatus?.HookPresent != hooked)
            Report(applied.Fingerprint, _lastStatus?.Ok ?? true, hooked, _lastStatus?.V4Entries ?? 0, _lastStatus?.V6Entries ?? 0, _lastStatus?.Error);
    }

    private void Report(string fingerprint, bool ok, bool hooked, int v4, int v6, string? error)
    {
        _lastStatus = new GatewayBlocklistStatus
        {
            Fingerprint = fingerprint,
            Ok = ok,
            HookPresent = hooked,
            V4Entries = v4,
            V6Entries = v6,
            Error = error ?? "",
        };
        LiveSend?.Invoke(new AgentMessage { GatewayBlocklistStatus = _lastStatus });
    }

    /// <summary>
    /// Splits entries by family, dropping anything that is not a public range: the server never sends
    /// those, and the agent refuses them on its own so a bad push cannot cut the site off.
    /// </summary>
    internal static (List<(string Address, int Ttl)> V4, List<(string Address, int Ttl)> V6, int Refused, int Kept) Split(
        IEnumerable<GatewayBlocklistCache.CachedEntry> entries, DateTime now)
    {
        var v4 = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var v6 = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int refused = 0, kept = 0;
        foreach (var entry in entries)
        {
            var ttl = (int)Math.Min(MaxTtlSeconds, Math.Ceiling((entry.ExpiresAt - now).TotalSeconds));
            if (ttl <= 0) continue;
            if (NetworkOptimizer.Core.Helpers.BlocklistEntry.Canonical(entry.Address) is not { } canonical)
            {
                refused++;
                continue;
            }
            kept++;
            var target = canonical.IsV6 ? v6 : v4;
            target[canonical.Text] = Math.Max(ttl, target.GetValueOrDefault(canonical.Text));
        }
        return (v4.Select(kv => (kv.Key, kv.Value)).ToList(), v6.Select(kv => (kv.Key, kv.Value)).ToList(), refused, kept);
    }

    // The server's own addresses: the agent never blocks the path it is managed over.
    private (List<string> V4, List<string> V6) GuardAddresses()
    {
        var v4 = new HashSet<string>();
        var v6 = new HashSet<string>();
        foreach (var host in _guardHosts)
        {
            IPAddress[] addresses;
            try
            {
                addresses = IPAddress.TryParse(host, out var literal) ? [literal] : Dns.GetHostAddresses(host);
            }
            catch (SocketException)
            {
                continue;
            }
            foreach (var a in addresses)
            {
                var ip = a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;
                (ip.AddressFamily == AddressFamily.InterNetworkV6 ? v6 : v4).Add(ip.ToString());
            }
        }
        return (v4.ToList(), v6.ToList());
    }

    // Builds the new contents in a temporary set and swaps it in, so the live set is never half-filled.
    private static void FillSet(string name, string family, IReadOnlyList<(string Address, int Ttl)> entries, bool withTimeout)
    {
        var tmp = name + "_tmp";
        var type = $"hash:net family {family} hashsize 1024 maxelem {MaxElements}" + (withTimeout ? " timeout 0" : "");
        Run("ipset", ["destroy", tmp], null);
        var script = new StringBuilder();
        script.Append("create ").Append(name).Append(' ').Append(type).AppendLine(" -exist");
        script.Append("create ").Append(tmp).Append(' ').Append(type).AppendLine();
        foreach (var (address, ttl) in entries)
        {
            script.Append("add ").Append(tmp).Append(' ').Append(address);
            if (withTimeout) script.Append(" timeout ").Append(ttl);
            script.AppendLine(" -exist");
        }
        script.Append("swap ").Append(tmp).Append(' ').Append(name).AppendLine();
        script.Append("destroy ").Append(tmp).AppendLine();
        Check(Run("ipset", ["restore"], script.ToString()), $"ipset restore {name}");
    }

    // Rewritten only when it differs, so a steady set never touches the rules.
    private static void EnsureChain(string tool, string guardSet, string blockSet, string outSet, string? feedSet,
        IReadOnlyList<GatewayBlockException>? exceptions, bool v6)
    {
        WriteChain(tool, Chain, GatewayBlocklistRules.Chain(Chain, guardSet, blockSet, outSet, OutLogPrefix, OutLogPerMinute, feedSet, exceptions, v6));
    }

    private static void WriteChain(string tool, string chain, string[] wanted)
    {
        var current = Run(tool, ["-w", LockWaitSeconds, "-S", chain], null);
        if (current.Exit == 0)
        {
            // iptables may quote the log prefix when it prints the rule.
            var rules = current.Stdout.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.StartsWith("-A ", StringComparison.Ordinal)).Select(l => l.Replace("\"", "")).ToList();
            if (rules.SequenceEqual(wanted)) return;
            Check(Run(tool, ["-w", LockWaitSeconds, "-F", chain], null), $"{tool} -F {chain}");
        }
        else
        {
            Check(Run(tool, ["-w", LockWaitSeconds, "-N", chain], null), $"{tool} -N {chain}");
        }
        foreach (var rule in wanted)
            Check(Run(tool, ["-w", LockWaitSeconds, .. rule.Split(' ')], null), $"{tool} {rule}");
    }

    // Exactly one jump at the top of FORWARD and INPUT for both families. True when all four are in place.
    // Counted from a listing taken under the xtables lock (-w), so a read that fails or times out on the lock
    // inserts nothing: an unreadable chain must never read as a missing jump. Every insert, extra removed,
    // and failed read is logged, so a duplicate that comes back shows whether this agent added it.
    private static bool EnsureHooks(out int inserted)
    {
        inserted = 0;
        var all = true;
        foreach (var tool in new[] { "iptables", "ip6tables" })
        {
            foreach (var builtin in new[] { "FORWARD", "INPUT" })
            {
                var listing = Run(tool, ["-w", LockWaitSeconds, "-S", builtin], null);
                if (listing.Exit != 0)
                {
                    Console.Error.WriteLine($"Gateway blocklist: could not read {tool} {builtin} (exit {listing.Exit}): {listing.Stderr.Trim()}");
                    all = false;
                    continue;
                }
                var jumps = GatewayBlocklistRules.CountJumps(listing.Stdout, builtin, Chain);
                if (jumps == 0)
                {
                    var insert = Run(tool, ["-w", LockWaitSeconds, "-I", builtin, "1", "-j", Chain], null);
                    if (insert.Exit == 0)
                    {
                        inserted++;
                        Console.WriteLine($"Gateway blocklist: inserted the {tool} {builtin} jump to {Chain}");
                    }
                    else
                    {
                        Console.Error.WriteLine($"Gateway blocklist: could not insert the {tool} {builtin} jump (exit {insert.Exit}): {insert.Stderr.Trim()}");
                        all = false;
                    }
                }
                if (jumps > 1)
                {
                    for (var extra = jumps; extra > 1; extra--)
                        Run(tool, ["-w", LockWaitSeconds, "-D", builtin, "-j", Chain], null);
                    Console.WriteLine($"Gateway blocklist: removed {jumps - 1} extra {tool} {builtin} jump(s) to {Chain}");
                }
            }
        }
        return all;
    }

    private static readonly TimeSpan OwnLogCheckEvery = TimeSpan.FromMinutes(1);
    private DateTime _ownLogCheckedAt = DateTime.MinValue;
    private string? _ownLogProblem;

    // Puts the log-only chain for the gateway's own connections in place, checked once a minute. A failure is
    // logged and never reported to the server, on purpose: it stops no blocking, and a failed status would
    // read as the blocklist being down.
    private void EnsureOwnContactLog()
    {
        if (DateTime.UtcNow - _ownLogCheckedAt < OwnLogCheckEvery) return;
        _ownLogCheckedAt = DateTime.UtcNow;
        string? problem = null;
        foreach (var (tool, v6) in new[] { ("iptables", false), ("ip6tables", true) })
        {
            try
            {
                WriteChain(tool, GatewayBlocklistRules.OwnChainName, GatewayBlocklistRules.OwnChain(v6));
                var listing = Run(tool, ["-w", LockWaitSeconds, "-S", "OUTPUT"], null);
                Check(listing, $"{tool} -S OUTPUT");
                var jumps = GatewayBlocklistRules.CountJumps(listing.Stdout, "OUTPUT", GatewayBlocklistRules.OwnChainName, GatewayBlocklistRules.OwnJumpMatch);
                string[] jump = [.. GatewayBlocklistRules.OwnJumpMatch.Split(' '), "-j", GatewayBlocklistRules.OwnChainName];
                if (jumps == 0)
                    Check(Run(tool, ["-w", LockWaitSeconds, "-I", "OUTPUT", "1", .. jump], null), $"{tool} -I OUTPUT");
                for (var extra = jumps; extra > 1; extra--)
                    Run(tool, ["-w", LockWaitSeconds, "-D", "OUTPUT", .. jump], null);
            }
            catch (CommandException ex)
            {
                problem = ex.Message;
            }
        }
        if (problem != null && problem != _ownLogProblem)
            Console.Error.WriteLine($"Gateway blocklist: the gateway's own connections to listed addresses are not reported: {problem}");
        _ownLogProblem = problem;
    }

    private const string LockWaitSeconds = "5";

    private static readonly string TeardownScript =
        GatewayBlocklistRules.Teardown(Chain, [BlockV4, BlockV6, GuardV4, GuardV6, OutV4, OutV6, FeedV4, FeedV6]);

    private static void Teardown() => Run("/bin/sh", ["-c", TeardownScript], null);

    // Dead-man's switch: a systemd timer, re-armed while the agent runs, tears everything down an hour
    // after the agent stops re-arming it. A restart cancels it first, so deploys keep enforcing; an agent
    // that is gone for good stops dropping traffic nobody reports. Rules do not survive a reboot anyway.
    private static readonly TimeSpan CleanupAfter = TimeSpan.FromHours(1);
    private static readonly TimeSpan CleanupRearmEvery = TimeSpan.FromMinutes(5);
    private const string CleanupUnit = "netopt-blocklist-cleanup";
    private DateTime _cleanupArmedAt = DateTime.MinValue;
    private bool _cleanupFailureLogged;

    private static void DisarmCleanup()
    {
        Run("systemctl", ["stop", CleanupUnit + ".timer", CleanupUnit + ".service"], null);
        Run("systemctl", ["reset-failed", CleanupUnit + ".timer", CleanupUnit + ".service"], null);
    }

    private void ArmCleanup(DateTime now)
    {
        if (now - _cleanupArmedAt < CleanupRearmEvery) return;
        _cleanupArmedAt = now;
        DisarmCleanup();
        var result = Run("systemd-run", [
            $"--unit={CleanupUnit}", $"--on-active={(int)CleanupAfter.TotalSeconds}", "--timer-property=AccuracySec=1min",
            "--description=Network Optimizer: remove the gateway blocklist of an agent that stopped",
            "/bin/sh", "-c", TeardownScript + "; echo 'Gateway blocklist: agent stopped an hour ago, removed its sets and rules'"], null);
        if (result.Exit == 0) _cleanupFailureLogged = false;
        else if (!_cleanupFailureLogged)
        {
            _cleanupFailureLogged = true;
            Console.Error.WriteLine($"Gateway blocklist: could not schedule the cleanup timer: {result.Stderr.Trim()}");
        }
    }

    private GatewayBlocklistCache.CachedSet? LoadCache()
    {
        try
        {
            return GatewayBlocklistCache.Load(_cachePath, AgentJson.Options, warning => Console.Error.WriteLine($"Gateway blocklist: {warning}"));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Gateway blocklist: cache unreadable ({ex.Message}), waiting for the server");
            return null;
        }
    }

    // The same set is re-sent every few minutes; rewriting the file each time only wears the flash.
    // The large feeds file is written only when the list sets were written (a change or the 12 h refresh).
    private void SaveCache(GatewayBlocklistCache.CachedSet set, bool writeFeeds, bool always)
    {
        // A feeds write that failed is owed: the set file must never get ahead of the lists beside it.
        writeFeeds |= _feedsOwed;
        if (!always && !_feedsOwed && _saved is { } saved && saved.Fingerprint == set.Fingerprint && DateTime.UtcNow - saved.At < TimeSpan.FromHours(1))
            return;
        try
        {
            GatewayBlocklistCache.Save(_cachePath, set, writeFeeds, AgentJson.Options);
            _saved = (set.Fingerprint, DateTime.UtcNow);
            _feedsOwed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _feedsOwed = writeFeeds;
            Console.Error.WriteLine($"Gateway blocklist: could not save the cache: {ex.Message}");
        }
    }

    private static void Check((int Exit, string Stdout, string Stderr) result, string what)
    {
        if (result.Exit != 0)
            throw new CommandException($"{what}: {result.Stderr.Trim()}");
    }

    private static (int Exit, string Stdout, string Stderr) Run(string file, IEnumerable<string> args, string? stdin)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"{file} did not start");
        if (stdin != null)
        {
            process.StandardInput.Write(stdin);
            process.StandardInput.Close();
        }
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(CommandTimeout))
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            return (-1, "", $"{file} timed out");
        }
        return (process.ExitCode, stdout.Result, stderr.Result);
    }

    private sealed class CommandException(string message) : Exception(message);
}
