using System.Collections.Concurrent;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.UniFi;

/// <summary>
/// Fills the members of dynamic Network Lists (address groups the console fetches from a URL and stores without
/// members) through the console's own preview of that URL, so readers that match addresses see what the gateway
/// blocks. Members are filled in memory only: a dynamic group written back with members is refused by the console.
/// </summary>
public sealed class DynamicFirewallGroups
{
    /// <summary>How long a list's members are reused before the console is asked again.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromHours(1);

    /// <summary>How long a failed preview is reused, so every config read does not ask the console again.</summary>
    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromMinutes(5);

    private readonly Func<string, string, CancellationToken, Task<IReadOnlyList<string>?>> _preview;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<(string Url, string Type), (IReadOnlyList<string>? Members, DateTimeOffset At)> _cache = new();

    /// <param name="preview">The console's preview of a list: (url, group type) to its entries, or null when unavailable.</param>
    /// <param name="time">Clock for the cache; the system clock when null.</param>
    public DynamicFirewallGroups(Func<string, string, CancellationToken, Task<IReadOnlyList<string>?>> preview,
        TimeProvider? time = null)
    {
        _preview = preview;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Whether a group is a dynamic address list still waiting for its members.</summary>
    public static bool NeedsMembers(UniFiFirewallGroup group) =>
        group.IsDynamic && group.GroupMembers.Count == 0
        && group.GroupType is "address-group" or "ipv6-address-group";

    /// <summary>
    /// Fills <see cref="UniFiFirewallGroup.GroupMembers"/> on every dynamic address list in <paramref name="groups"/>.
    /// Returns the lists that stay empty (preview unavailable or failed); those read as matching no address.
    /// </summary>
    public async Task<IReadOnlyList<UniFiFirewallGroup>> ResolveAsync(IEnumerable<UniFiFirewallGroup> groups,
        CancellationToken cancellationToken = default)
    {
        var unresolved = new List<UniFiFirewallGroup>();
        foreach (var group in groups.Where(NeedsMembers))
        {
            var members = await MembersAsync(group.Url!, group.GroupType, cancellationToken);
            if (members is { Count: > 0 })
                group.GroupMembers = [.. members];
            else
                unresolved.Add(group);
        }
        return unresolved;
    }

    private async Task<IReadOnlyList<string>?> MembersAsync(string url, string type, CancellationToken cancellationToken)
    {
        var key = (url, type);
        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(key, out var cached)
            && now - cached.At < (cached.Members is { Count: > 0 } ? CacheFor : FailureCacheFor))
            return cached.Members;

        IReadOnlyList<string>? members;
        try
        {
            members = await _preview(url, type, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            members = null;
        }
        _cache[key] = (members, now);
        return members;
    }
}
