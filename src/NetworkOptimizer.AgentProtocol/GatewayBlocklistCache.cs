using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace NetworkOptimizer.AgentProtocol;

/// <summary>
/// The gateway agent's blocklist cache, re-applied at start before the tunnel is up. Two files: the
/// set itself (bans, exceptions; small, written on each change) and, beside it, the public list and
/// outbound entries (large, written only when they change or their timeouts are renewed), so a ban
/// change never rewrites megabytes of flash.
/// </summary>
public static class GatewayBlocklistCache
{
    /// <summary>The file beside <paramref name="cachePath"/> that holds the feed and outbound entries.</summary>
    public static string FeedsPath(string cachePath) =>
        Path.Combine(Path.GetDirectoryName(cachePath) ?? ".", Path.GetFileNameWithoutExtension(cachePath) + "-feeds.json");

    /// <summary>
    /// The cached set, or null when there is none. Reads the single-file form older agents wrote (feeds
    /// inside the set) as well. A missing or unreadable feeds file loads as no feeds and an empty fingerprint:
    /// the set no longer matches the one the server named, so the agent must not report holding it.
    /// </summary>
    /// <exception cref="IOException">The set file could not be read.</exception>
    /// <exception cref="JsonException">The set file is not a cached set.</exception>
    public static CachedSet? Load(string cachePath, JsonSerializerOptions options, Action<string>? warn = null)
    {
        if (!File.Exists(cachePath)) return null;
        var set = JsonSerializer.Deserialize<CachedSet>(File.ReadAllText(cachePath), options);
        if (set == null || set.Feeds != null || set.Outbound != null) return set;
        var feedsPath = FeedsPath(cachePath);
        try
        {
            if (File.Exists(feedsPath) && JsonSerializer.Deserialize<CachedFeeds>(File.ReadAllText(feedsPath), options) is { } feeds)
                return set with { Feeds = feeds.Feeds, Outbound = feeds.Outbound };
            warn?.Invoke("feeds cache missing, waiting for the server");
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            warn?.Invoke($"feeds cache unreadable ({ex.Message}), waiting for the server");
        }
        return set with { Fingerprint = "" };
    }

    /// <summary>What a run of queued pushes comes to.</summary>
    /// <param name="Target">The set to apply; the set already applied when nothing in the run changed it.</param>
    /// <param name="Mismatch">A change was skipped: it was against a set other than the one held.</param>
    /// <param name="Diverged">A change showed the lists held are not the set's: <paramref name="Target"/> has lost its fingerprint.</param>
    /// <param name="ListsUnchanged">The run added and removed no list entry, so the list sets need no parsing.</param>
    /// <param name="ListChanges">
    /// The list entries the run added and removed, in order, when it is made of changes only (no whole set, no
    /// divergence): the list sets can be written from these alone. Null otherwise.
    /// </param>
    public sealed record Folded(CachedSet? Target, bool Mismatch, bool Diverged, bool ListsUnchanged,
        IReadOnlyList<ListChange>? ListChanges = null);

    /// <summary>One list entry a change added (with its timeout) or removed; <paramref name="Outbound"/> picks the outbound sets.</summary>
    public sealed record ListChange(bool Outbound, string Address, int TtlSeconds, bool Added);

    /// <summary>
    /// Folds queued pushes, in order, onto <paramref name="applied"/>. A whole set replaces what is held. A
    /// change applies only to the set it names, and only when the list counts it states come out right; when
    /// they do not, the set keeps its content and loses its fingerprint, so the server sends the whole set.
    /// </summary>
    public static Folded Fold(CachedSet? applied, IReadOnlyList<GatewayBlocklistSet> pushes, DateTime now)
    {
        var target = applied;
        bool mismatch = false, diverged = false, listsUnchanged = true;
        List<ListChange>? changes = [];
        foreach (var push in pushes)
        {
            if (push.BaseFingerprint.Length == 0)
            {
                target = CachedSet.From(push, now);
                (mismatch, diverged, listsUnchanged) = (false, false, false);
                changes = null;
                continue;
            }
            if (target == null || !target.Takes(push))
            {
                mismatch = true;
                continue;
            }
            var next = target.ApplyDelta(push, now);
            if ((next.Feeds?.Count ?? 0) != push.FeedsCount || (next.Outbound?.Count ?? 0) != push.OutboundCount)
            {
                target = target with { Fingerprint = "" };
                diverged = true;
                changes = null;
                continue;
            }
            target = next;
            listsUnchanged &= push.Feeds.Count + push.FeedsRemoved.Count + push.Outbound.Count + push.OutboundRemoved.Count == 0;
            // Removals first, as ApplyDelta takes them.
            changes?.AddRange(push.FeedsRemoved.Select(a => new ListChange(false, a, 0, false)));
            changes?.AddRange(push.OutboundRemoved.Select(a => new ListChange(true, a, 0, false)));
            changes?.AddRange(push.Feeds.Select(e => new ListChange(false, e.Address, e.TtlSeconds, true)));
            changes?.AddRange(push.Outbound.Select(e => new ListChange(true, e.Address, e.TtlSeconds, true)));
        }
        return new(target, mismatch, diverged, listsUnchanged, changes);
    }

    /// <summary>
    /// Writes the set, and the feeds file too when <paramref name="writeFeeds"/> or when it does not exist
    /// yet. Feeds go first, so a crash between the two leaves a readable pair.
    /// </summary>
    public static void Save(string cachePath, CachedSet set, bool writeFeeds, JsonSerializerOptions options)
    {
        var feedsPath = FeedsPath(cachePath);
        if (writeFeeds || !File.Exists(feedsPath))
            WriteAtomic(feedsPath, JsonSerializer.Serialize(new CachedFeeds(set.Feeds ?? [], set.Outbound ?? []), options));
        WriteAtomic(cachePath, JsonSerializer.Serialize(set with { Feeds = null, Outbound = null }, options));
    }

    private static void WriteAtomic(string path, string json)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>The applied set as kept on disk: expiries are absolute so a restart honors them.</summary>
    public sealed record CachedSet(bool Enabled, string Fingerprint, List<CachedEntry> Entries, List<CachedEntry>? Outbound = null,
        List<CachedEntry>? Feeds = null, List<CachedException>? Exceptions = null, bool FeedsSplit = false)
    {
        public static CachedSet From(GatewayBlocklistSet set, DateTime now) => new(
            set.Enabled,
            set.Fingerprint,
            set.Entries.Select(e => new CachedEntry(e.Address, now.AddSeconds(e.TtlSeconds))).ToList(),
            set.Outbound.Select(e => new CachedEntry(e.Address, now.AddSeconds(e.TtlSeconds))).ToList(),
            set.Feeds.Select(e => new CachedEntry(e.Address, now.AddSeconds(e.TtlSeconds))).ToList(),
            set.Exceptions.Select(CachedException.From).ToList(),
            set.FeedsSplit);

        /// <summary>Whether <paramref name="delta"/> (a message with a base fingerprint) applies to this set.</summary>
        public bool Takes(GatewayBlocklistSet delta) =>
            Enabled && FeedsSplit && delta.Enabled && delta.FeedsSplit && Fingerprint.Length > 0 && Fingerprint == delta.BaseFingerprint;

        /// <summary>
        /// This set changed by <paramref name="delta"/>: entries and exceptions replaced, list entries added
        /// and removed, and every list entry kept renewed to the message's list time to live.
        /// </summary>
        public CachedSet ApplyDelta(GatewayBlocklistSet delta, DateTime now)
        {
            var renewed = now.AddSeconds(delta.ListTtlSeconds);
            List<CachedEntry> Merge(List<CachedEntry>? held, IEnumerable<string> removed, ICollection<GatewayBlockEntry> added)
            {
                var gone = new HashSet<string>(removed, StringComparer.OrdinalIgnoreCase);
                var merged = new List<CachedEntry>((held?.Count ?? 0) + added.Count);
                foreach (var e in held ?? [])
                    if (!gone.Contains(e.Address)) merged.Add(e with { ExpiresAt = renewed });
                merged.AddRange(added.Select(e => new CachedEntry(e.Address, now.AddSeconds(e.TtlSeconds))));
                return merged;
            }
            return new(
                delta.Enabled,
                delta.Fingerprint,
                delta.Entries.Select(e => new CachedEntry(e.Address, now.AddSeconds(e.TtlSeconds))).ToList(),
                Merge(Outbound, delta.OutboundRemoved, delta.Outbound),
                Merge(Feeds, delta.FeedsRemoved, delta.Feeds),
                delta.Exceptions.Select(CachedException.From).ToList(),
                delta.FeedsSplit);
        }
    }

    public sealed record CachedEntry(string Address, DateTime ExpiresAt);

    /// <summary>The feed and outbound entries, in their own file beside the set.</summary>
    public sealed record CachedFeeds(List<CachedEntry> Feeds, List<CachedEntry> Outbound);

    /// <summary>An exception as kept on disk. Addresses are re-checked on apply, as entries are.</summary>
    public sealed record CachedException(bool Inbound, string Device, string Address, List<string> Protocols, int PortFrom, int PortTo)
    {
        public static CachedException From(GatewayBlockException e) =>
            new(e.Inbound, e.Device, e.Address, [.. e.Protocols], e.PortFrom, e.PortTo);

        /// <summary>
        /// The wire form for the rule builder, with malformed fields cleared so a bad push never becomes
        /// an iptables argument. Null when nothing is left to narrow it: that would open a whole list.
        /// </summary>
        public GatewayBlockException? ToWire()
        {
            var e = new GatewayBlockException
            {
                Inbound = Inbound,
                Device = Clean(Device),
                Address = NetworkOptimizer.Core.Helpers.BlocklistEntry.Canonical(Address)?.Text ?? "",
                PortFrom = Math.Clamp(PortFrom, 0, 65535),
                PortTo = Math.Clamp(PortTo, 0, 65535),
            };
            e.Protocols.AddRange(Protocols.Where(p => p is "tcp" or "udp"));
            if (e.Protocols.Count == 0) e.PortFrom = e.PortTo = 0;
            if (e.PortTo < e.PortFrom) e.PortTo = e.PortFrom;
            return e.Device.Length == 0 && e.Address.Length == 0 && e.PortFrom == 0 ? null : e;
        }

        // Any IP or CIDR (a LAN device, or a global IPv6 one); anything else is dropped.
        private static string Clean(string value)
        {
            var parts = value.Split('/');
            if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var ip)) return "";
            var max = ip.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
            if (parts.Length == 2 && (!int.TryParse(parts[1], out var bits) || bits < 0 || bits > max)) return "";
            return parts.Length == 2 ? $"{ip}/{parts[1]}" : ip.ToString();
        }
    }
}
