using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services.ChangeControl;

/// <summary>One changed field. Secret fields never carry values, for any role.</summary>
public sealed record FieldChange(string Path, JsonNode? Old, JsonNode? New, bool Secret = false);

/// <summary>One object's difference between two states.</summary>
public sealed class ObjectDiff
{
    public required string Collection { get; init; }
    public required string ObjectId { get; init; }
    public required string Name { get; init; }
    public required ConfigChangeAction Action { get; init; }
    public List<FieldChange> Fields { get; init; } = [];
    public HashSet<string> Tags { get; } = new(StringComparer.Ordinal);
    public bool ManagementPath { get; set; }
    public bool WanPath { get; set; }

    /// <summary>The NO feature that owns the object, or null.</summary>
    public string? OwnedBy { get; set; }

    /// <summary>A Site Manager Fabric manages the object: "locked" or "overridable" (<see cref="ConfigCollections.FabricState"/>).</summary>
    public string? Fabric { get; set; }

    /// <summary>UniFi generated it (predefined or derived); never written.</summary>
    public bool Generated { get; set; }

    /// <summary>A churn collection (channel plans): recorded, never alerted.</summary>
    public bool Churn { get; set; }

    /// <summary>The object before (null on create).</summary>
    public JsonObject? Before { get; init; }

    /// <summary>The object after (null on delete).</summary>
    public JsonObject? After { get; init; }

    /// <summary>
    /// For a policy order change: the zone pair's policy IDs. UniFi audits a reorder as one index
    /// change per moved policy, never as one event, so attribution matches on these.
    /// </summary>
    public IReadOnlyList<string>? OrderedIds { get; init; }
}

/// <summary>The order of custom firewall policies changed within one zone pair.</summary>
public sealed record PolicyOrderDiff(string SourceZoneId, string DestinationZoneId, string ZonePairName,
    IReadOnlyList<string> Before, IReadOnlyList<string> After);

/// <summary>The difference between two config states.</summary>
public sealed class ConfigDiff
{
    public List<ObjectDiff> Objects { get; } = [];
    public List<PolicyOrderDiff> PolicyOrder { get; } = [];

    /// <summary>Collections skipped because one side could not read them.</summary>
    public List<string> SkippedCollections { get; } = [];

    /// <summary>
    /// Fields a Network app upgrade added to every object of a collection, by collection. Compared
    /// nowhere and reported once, not as a change on each object.
    /// </summary>
    public Dictionary<string, List<string>> SchemaAdditions { get; } = new(StringComparer.Ordinal);

    public bool IsEmpty => Objects.Count == 0 && PolicyOrder.Count == 0;
}

/// <summary>
/// Compares two config states per diff-engine.md: canonical JSON per object, read-only and churn
/// fields dropped, set arrays as sets, keyed arrays element by element, secrets by hash only.
/// </summary>
public static partial class ConfigDiffEngine
{
    /// <summary>Compares two states of the same site (IDs are meaningful on both sides).</summary>
    /// <param name="dropUpgradeRemoved">
    /// Across an upgrade, leave out fields the after version no longer has (<see cref="RemovedFields"/>): Drift from
    /// Baseline, where the Baseline cannot be returned to there. Change history keeps them, as the upgrade's own change.
    /// </param>
    public static ConfigDiff Compare(ConfigState before, ConfigState after, bool sameSite = true, bool dropUpgradeRemoved = false)
    {
        var diff = new ConfigDiff();
        var beforeCtx = new ConfigIdentityContext(before.NamesById());
        var afterCtx = new ConfigIdentityContext(after.NamesById());
        var mgmtNetworks = ManagementNetworkIds(before).Concat(ManagementNetworkIds(after)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var configured = ConfiguredClients(before, after);
        var (matches, idMap) = ObjectMatcher.MatchAll(before, after, beforeCtx, afterCtx, sameSite, (d, o) => Relevant(d, o, configured));
        var upgraded = before.NetworkAppVersion != null && after.NetworkAppVersion != null
            && !string.Equals(before.NetworkAppVersion, after.NetworkAppVersion, StringComparison.OrdinalIgnoreCase);

        foreach (var def in ConfigCollections.All)
        {
            var inBefore = before.Collections.ContainsKey(def.Key);
            var inAfter = after.Collections.ContainsKey(def.Key);
            if (!inBefore && !inAfter) continue;
            if (!inBefore || !inAfter)
            {
                // One side could not read it (or predates it): never report everything created or deleted.
                diff.SkippedCollections.Add(def.Key);
                continue;
            }

            var match = matches[def.Key];
            var added = upgraded ? AddedFields(match) : [];
            if (added.Count > 0) diff.SchemaAdditions[def.Key] = [.. added.Order(StringComparer.Ordinal)];
            foreach (var pair in match.Pairs)
            {
                // A secret the new version no longer returns (Network 11's x_uplink_password) is hidden, not changed.
                var skip = upgraded && pair.Left != null && pair.Right != null
                    ? added.Concat(pair.Left.Select(p => p.Key).Where(k => !pair.Right.ContainsKey(k) && ConfigCollections.IsSecretField(def, k)))
                        .Concat(dropUpgradeRemoved ? RemovedFields(def, pair.Left, pair.Right, after.Get(def.Key), after.NetworkAppVersion) : [])
                        .ToHashSet(StringComparer.Ordinal)
                    : added;
                var objDiff = CompareObjects(def, pair.Left, pair.Right, mgmtNetworks, idMap, skip);
                if (objDiff != null) diff.Objects.Add(objDiff);
            }
        }

        diff.PolicyOrder.AddRange(ComparePolicyOrder(before, after, afterCtx));
        return diff;
    }

    /// <summary>
    /// Clients with no user config are equivalent to absent, so a new device joining is not a change. A client
    /// configured on either side is kept on both (<paramref name="configured"/>): clearing its last setting is an
    /// update, not a deletion a rollback would answer by re-creating a client UniFi still has.
    /// </summary>
    internal static List<JsonObject> Relevant(ConfigCollectionDef def, IReadOnlyList<JsonObject> objects, IReadOnlySet<string> configured) =>
        def.Key == "user" ? objects.Where(o => HasClientConfig(o) || (ClientKey(o) is { } k && configured.Contains(k))).ToList() : objects.ToList();

    /// <summary>MACs of the clients either state configures.</summary>
    internal static HashSet<string> ConfiguredClients(ConfigState a, ConfigState b) =>
        a.Get("user").Concat(b.Get("user")).Where(HasClientConfig).Select(ClientKey).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string? ClientKey(JsonObject o) => o["mac"]?.ToString() is { Length: > 0 } mac ? mac.ToLowerInvariant() : null;

    /// <summary>True when a client record carries anything a user set.</summary>
    public static bool HasClientConfig(JsonObject o)
    {
        foreach (var field in ClientConfigMarkers)
        {
            var v = o[field];
            if (v == null) continue;
            if (v is JsonValue val)
            {
                if (val.TryGetValue<bool>(out var b)) { if (b) return true; continue; }
                if (val.TryGetValue<string>(out var s)) { if (!string.IsNullOrWhiteSpace(s)) return true; continue; }
                return true;
            }
            if (v is JsonArray arr && arr.Count > 0) return true;
            if (v is JsonObject obj && obj.Count > 0) return true;
        }
        return false;
    }

    private static readonly string[] ClientConfigMarkers =
    [
        "name", "note", "use_fixedip", "fixed_ap_enabled", "blocked", "local_dns_record_enabled",
        "virtual_network_override_enabled", "dev_id_override", "network_members_group_ids", "usergroup_id", "ai_icon",
    ];

    /// <summary>Networks devices are managed on: each device's mgmt_network_id and current connection network, plus the default LAN.</summary>
    public static HashSet<string> ManagementNetworkIds(ConfigState state)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in state.Get("device"))
        {
            if (d["mgmt_network_id"]?.ToString() is { Length: > 0 } m) ids.Add(m);
            if (d[ConfigCollections.DeviceMetaField]?["connection_network_id"]?.ToString() is { Length: > 0 } c) ids.Add(c);
        }
        foreach (var n in state.Get("networkconf"))
            if (ConfigCollections.NetworkKey(n) == "vlan:1") ids.Add(ConfigState.IdOf(n));
        return ids;
    }

    /// <summary>
    /// Top-level fields an object had in another Network version that <paramref name="version"/> no longer has: absent
    /// from the object and from every other object of its collection (Network 11 still leaves some null fields out, a
    /// client's override network among them). A setting is the only object of its key, so it decides alone. Only from
    /// Network 11; MongoDB left any unset field out. Secrets stay: Network 11 stores some it no longer returns.
    /// </summary>
    public static List<string> RemovedFields(ConfigCollectionDef def, JsonObject other, JsonObject current,
        IReadOnlyList<JsonObject> currentCollection, string? version) =>
        StoresEveryField(version)
            ? other.Select(p => p.Key).Where(k => !current.ContainsKey(k) && !ConfigCollections.IsSecretField(def, k)
                && (def.Key == "setting" || currentCollection.All(o => !o.ContainsKey(k)))).ToList()
            : [];

    /// <summary>True from Network 11 (PostgreSQL), which returns its columns on every object.</summary>
    internal static bool StoresEveryField(string? version) =>
        version != null && int.TryParse(version.Split('.')[0], out var major) && major >= 11;

    /// <summary>
    /// Top-level fields present on every paired object after and on none before: columns a Network app
    /// upgrade added. Network 11's move to PostgreSQL writes every column MongoDB left out.
    /// </summary>
    private static HashSet<string> AddedFields(MatchResult match)
    {
        var pairs = match.Pairs.Where(p => p.Left != null && p.Right != null).ToList();
        if (pairs.Count == 0) return [];
        var added = pairs[0].Right!.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var p in pairs)
            added.RemoveWhere(k => p.Left!.ContainsKey(k) || !p.Right!.ContainsKey(k));
        return added;
    }

    /// <summary>
    /// True when the fields both objects carry are equal, references mapped through <paramref name="idMap"/>.
    /// Pairs same-named objects whose IDs changed; a field only one side has says nothing either way.
    /// </summary>
    public static bool SharedFieldsEqual(ConfigCollectionDef def, JsonObject left, JsonObject right, IReadOnlyDictionary<string, string> idMap)
    {
        var shared = left.Select(p => p.Key).Where(right.ContainsKey).ToHashSet(StringComparer.Ordinal);
        var l = new JsonObject(left.Where(p => shared.Contains(p.Key)).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
        var r = new JsonObject(right.Where(p => shared.Contains(p.Key)).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
        var fields = new List<FieldChange>();
        CompareNode(def, "", l, r, fields, ConfigCollections.OwnedBy(def, right) != null, idMap);
        return fields.Count == 0;
    }

    /// <summary>
    /// Compares one matched (or unmatched) pair; null when equal. References on the before side are
    /// mapped through <paramref name="idMap"/>, so an object that kept its target under a new ID is unchanged.
    /// </summary>
    public static ObjectDiff? CompareObjects(ConfigCollectionDef def, JsonObject? before, JsonObject? after, IReadOnlySet<string>? mgmtNetworks = null,
        IReadOnlyDictionary<string, string>? idMap = null, IReadOnlySet<string>? skipFields = null)
    {
        var any = after ?? before!;
        var owned = ConfigCollections.OwnedBy(def, any);
        var generated = def.IsGenerated?.Invoke(any) == true;

        ObjectDiff Make(ConfigChangeAction action, List<FieldChange> fields) => new()
        {
            Collection = def.Key,
            ObjectId = ConfigState.IdOf(any),
            Name = ConfigState.DisplayName(def, any),
            Action = action,
            Fields = fields,
            Before = before,
            After = after,
            OwnedBy = owned,
            Fabric = ConfigCollections.FabricState(after ?? before),
            Generated = generated,
            Churn = def.Churn,
        };

        ObjectDiff result;
        if (before == null)
            result = Make(ConfigChangeAction.Created, []);
        else if (after == null)
            result = Make(ConfigChangeAction.Deleted, []);
        else
        {
            var fields = new List<FieldChange>();
            CompareNode(def, "", before, after, fields, owned != null, idMap, skipFields);
            if (fields.Count == 0) return null;
            result = Make(ConfigChangeAction.Updated, fields);
        }

        Classify(def, result, any, mgmtNetworks);
        return result;
    }

    private static void Classify(ConfigCollectionDef def, ObjectDiff diff, JsonObject obj, IReadOnlySet<string>? mgmtNetworks)
    {
        var paths = diff.Fields.Count > 0 ? diff.Fields.Select(f => f.Path).ToList() : [""];
        foreach (var path in paths)
        {
            if (def.TagsForField != null)
                foreach (var tag in def.TagsForField(obj, path))
                    diff.Tags.Add(tag);
            if (def.IsManagementField?.Invoke(obj, path) == true)
            {
                // A network edit only reaches the management path when devices are managed on it, and a
                // switch port's only when the port carries a device: its uplink, or an AP or switch below it.
                diff.ManagementPath |= def.Key switch
                {
                    "networkconf" => mgmtNetworks == null || mgmtNetworks.Contains(diff.ObjectId),
                    "device" when PortOverrideIndex().Match(path) is { Success: true } m => CarriesDevice(obj, int.Parse(m.Groups[1].Value)),
                    _ => true,
                };
            }
        }
        // Deleting a network or profile devices are managed through is a management-path change.
        if (diff.Action == ConfigChangeAction.Deleted && def.Key is "networkconf" && mgmtNetworks?.Contains(diff.ObjectId) == true)
            diff.ManagementPath = true;
        diff.WanPath = def.IsWanPath?.Invoke(obj) == true;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^port_overrides\[port_idx=(\d+)\]")]
    private static partial System.Text.RegularExpressions.Regex PortOverrideIndex();

    /// <summary>
    /// Whether a switch port carries a device: the switch's own uplink, or a port with an LLDP neighbor.
    /// Without the port facts (an older snapshot), every port counts, as it did before.
    /// </summary>
    internal static bool CarriesDevice(JsonObject device, int portIdx)
    {
        if (device[ConfigCollections.DeviceMetaField] is not JsonObject meta || meta["ports"] is not JsonArray ports) return true;
        static int? Idx(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : int.TryParse(n?.ToString(), out var j) ? j : null;
        var uplink = ports.OfType<JsonObject>().Any(p => Idx(p["port_idx"]) == portIdx && p["is_uplink"]?.GetValueKind() == System.Text.Json.JsonValueKind.True);
        var neighbor = (meta["lldp"] as JsonArray ?? []).OfType<JsonObject>().Any(l => Idx(l["local_port_idx"]) == portIdx);
        return uplink || neighbor;
    }

    /// <summary>Fields that change on their own anywhere: timestamps and last-seen values.</summary>
    public static bool IsChurnField(string name) =>
        name.EndsWith("_time", StringComparison.Ordinal) || name.StartsWith("last_", StringComparison.Ordinal)
        || name is "uptime" or "_uptime";

    private static void CompareNode(ConfigCollectionDef def, string path, JsonObject before, JsonObject after, List<FieldChange> fields, bool noOwned,
        IReadOnlyDictionary<string, string>? idMap = null, IReadOnlySet<string>? skipFields = null)
    {
        var keys = before.Select(p => p.Key).Union(after.Select(p => p.Key), StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var isTop = path.Length == 0;
            if (isTop && (key is "_id" or "id" or "site_id" or "external_id" or ObjectMatcher.LegacyIdField || def.IsReadOnly(after, key))) continue;
            if (isTop && skipFields?.Contains(key) == true) continue;
            if (IsChurnField(key)) continue;
            if (isTop && noOwned && ConfigCollections.NoOwnedContentFields.Contains(key)) continue;
            if (isTop && def.Key == "user" && key == ConfigCollections.ApLockMacField && ApLockOff(before, after)) continue;

            var childPath = isTop ? key : $"{path}.{key}";
            // Identical before mapping is unchanged: Network 11 renumbered the Default WLAN group but left
            // the APs pointing at its old ID, which mapping alone would report as a change.
            if (idMap is { Count: > 0 } && CanonicalJson.DeepEquals(before[key], after[key])) continue;
            var b = Remap(before[key], idMap);
            var a = after[key];
            if (isTop && def.FieldDefaults.TryGetValue(key, out var fallback))
            {
                b ??= JsonValue.Create(fallback);
                a ??= JsonValue.Create(fallback);
            }

            if (ConfigCollections.IsSecretField(def, key))
            {
                if (HashOf(b) != HashOf(a)) fields.Add(new FieldChange(childPath, null, null, Secret: true));
                continue;
            }

            if (isTop && def.KeyedArrays.TryGetValue(key, out var keyField) && (b is JsonArray || a is JsonArray))
            {
                CompareKeyedArray(def, key, childPath, b as JsonArray, a as JsonArray, keyField, fields, noOwned);
                continue;
            }

            if (isTop && def.WholeFields.Contains(key))
            {
                if (!CanonicalJson.DeepEquals(b, a) && !(IsEmpty(b) && IsEmpty(a))) fields.Add(new FieldChange(childPath, b, a));
                continue;
            }

            if (b is JsonObject bo && a is JsonObject ao)
            {
                CompareNode(def, childPath, bo, ao, fields, noOwned);
                continue;
            }

            if (def.SetArrays.Contains(key) && (b is JsonArray || a is JsonArray))
            {
                var bs = AsSet(b as JsonArray);
                var asSet = AsSet(a as JsonArray);
                if (!bs.SetEquals(asSet)) fields.Add(Shown(def, childPath, b, a));
                continue;
            }

            // A list of entries of the same length compares entry by entry, so the row names the field that differs
            // inside ("Mdns proxy custom 1 networks"), not "1 items to 1 items".
            if (b is JsonArray { Count: > 0 } bl && a is JsonArray al && bl.Count == al.Count
                && bl.All(e => e is JsonObject) && al.All(e => e is JsonObject))
            {
                for (var i = 0; i < bl.Count; i++)
                    CompareNode(def, $"{childPath}[entry={i + 1}]", (JsonObject)bl[i]!, (JsonObject)al[i]!, fields, noOwned);
                continue;
            }

            if (!CanonicalJson.DeepEquals(SetsSorted(def, b), SetsSorted(def, a)) && !(IsEmpty(b) && IsEmpty(a)) && !SameNumber(b, a))
                fields.Add(Shown(def, childPath, b, a));
        }
    }

    /// <summary>
    /// True when the AP lock is off on both sides, so the AP MAC UniFi left behind says nothing. False when neither
    /// side carries the switch: the plan verify compares one field alone, and must still see a wrong MAC.
    /// </summary>
    private static bool ApLockOff(JsonObject before, JsonObject after) =>
        (before.ContainsKey(ConfigCollections.ApLockField) || after.ContainsKey(ConfigCollections.ApLockField))
        && !ConfigCollections.IsApLocked(before) && !ConfigCollections.IsApLocked(after);

    /// <summary>
    /// A copy with every set array nested anywhere inside sorted and every empty nested field dropped, so
    /// order or a false/empty field 10.6 left out, inside a list of objects, is not a change.
    /// </summary>
    private static JsonNode? SetsSorted(ConfigCollectionDef def, JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.Where(p => !IsEmpty(p.Value)).Select(p => KeyValuePair.Create(p.Key,
            def.SetArrays.Contains(p.Key) && p.Value is JsonArray set
                ? new JsonArray(set.Select(e => SetsSorted(def, e)).OrderBy(CanonicalJson.Serialize, StringComparer.Ordinal).ToArray())
                : SetsSorted(def, p.Value)))),
        JsonArray arr => new JsonArray(arr.Select(e => SetsSorted(def, e)).ToArray()),
        _ => node?.DeepClone(),
    };

    /// <summary>A copy of <paramref name="before"/> with every ID and reference replaced by its match in <paramref name="after"/>.</summary>
    public static ConfigState InAfterIds(ConfigState before, ConfigState after)
    {
        var (_, idMap) = ObjectMatcher.MatchAll(before, after, new ConfigIdentityContext(before.NamesById()),
            new ConfigIdentityContext(after.NamesById()), matchById: true, (d, o) => Relevant(d, o, ConfiguredClients(before, after)));
        var copy = before.Clone();
        foreach (var key in copy.Collections.Keys.ToList())
            copy.Collections[key] = copy.Collections[key].Select(o => (JsonObject)Remap(o, idMap)!).ToList();
        return copy;
    }

    /// <summary>A copy of <paramref name="node"/> with every ID in <paramref name="idMap"/> replaced by its match.</summary>
    private static JsonNode? Remap(JsonNode? node, IReadOnlyDictionary<string, string>? idMap)
    {
        if (idMap == null || idMap.Count == 0 || node == null) return node;
        return node switch
        {
            JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Remap(p.Value, idMap)))),
            JsonArray arr => new JsonArray(arr.Select(e => Remap(e, idMap)).ToArray()),
            JsonValue v when v.TryGetValue<string>(out var s) && idMap.TryGetValue(s, out var mapped) && mapped != s => JsonValue.Create(mapped),
            _ => node.DeepClone(),
        };
    }

    /// <summary>A number and a string holding the same number ("4109" and 4109): UniFi stores some fields either way.</summary>
    private static bool SameNumber(JsonNode? b, JsonNode? a) =>
        AsNumber(b) is { } x && AsNumber(a) is { } y && x == y;

    private static decimal? AsNumber(JsonNode? n) => n is JsonValue v
        ? v.TryGetValue<decimal>(out var d) ? d
          : v.TryGetValue<string>(out var s) && decimal.TryParse(s, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : null
        : null;

    // A value holding nested secrets (PPSK entries) is compared whole but shown with those secrets
    // hidden; when only a secret differs, the change is a secret change with no values at all.
    private static FieldChange Shown(ConfigCollectionDef def, string path, JsonNode? before, JsonNode? after)
    {
        var b = HideSecrets(def, before);
        var a = HideSecrets(def, after);
        return CanonicalJson.DeepEquals(b, a) ? new FieldChange(path, null, null, Secret: true) : new FieldChange(path, b, a);
    }

    private const string Hidden = "(hidden)";

    private static JsonNode? HideSecrets(ConfigCollectionDef def, JsonNode? n) => n switch
    {
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key,
            ConfigCollections.IsSecretField(def, p.Key) && p.Value != null ? (JsonNode?)JsonValue.Create(Hidden) : HideSecrets(def, p.Value)))),
        JsonArray a => new JsonArray(a.Select(e => HideSecrets(def, e)).ToArray()),
        _ => n?.DeepClone(),
    };

    private static void CompareKeyedArray(ConfigCollectionDef def, string field, string path, JsonArray? before, JsonArray? after,
        string keyField, List<FieldChange> fields, bool noOwned)
    {
        Dictionary<string, JsonObject> Index(JsonArray? arr)
        {
            var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            if (arr == null) return map;
            foreach (var o in arr.OfType<JsonObject>())
                if (o[keyField]?.ToString() is { Length: > 0 } k) map.TryAdd(k, o);
            return map;
        }

        var b = Index(before);
        var a = Index(after);
        foreach (var key in b.Keys.Union(a.Keys).OrderBy(k => k, StringComparer.Ordinal))
        {
            var elementPath = $"{path}[{keyField}={key}]";
            b.TryGetValue(key, out var bo);
            a.TryGetValue(key, out var ao);
            if (bo == null || ao == null)
            {
                if (def.UnsetElement?.Invoke(field, (bo ?? ao)!) == true) continue;
                fields.Add(Shown(def, elementPath, bo, ao));
                continue;
            }
            CompareNode(def, elementPath, bo, ao, fields, noOwned);
        }
    }

    private static HashSet<string> AsSet(JsonArray? arr) =>
        arr == null ? [] : arr.Select(CanonicalJson.Serialize).ToHashSet(StringComparer.Ordinal);

    // An absent field reads as unset: UniFi treats a missing flag as false, and Network 11's PostgreSQL
    // store writes false, 0, and empty values into every column MongoDB left out.
    private static bool IsEmpty(JsonNode? n) =>
        n == null || (n is JsonArray arr && arr.Count == 0) || (n is JsonValue v &&
            ((v.TryGetValue<string>(out var s) && s.Length == 0) || (v.TryGetValue<bool>(out var flag) && !flag) || (v.TryGetValue<decimal>(out var num) && num == 0)));

    /// <summary>Hash of a secret's canonical value. Only ever compared, never stored or shown.</summary>
    public static string HashOf(JsonNode? node) =>
        node == null ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalJson.Serialize(node))));

    /// <summary>Custom policy order per zone pair, compared for policies present on both sides.</summary>
    public static IEnumerable<PolicyOrderDiff> ComparePolicyOrder(ConfigState before, ConfigState after, ConfigIdentityContext ctx)
    {
        var b = PolicyOrder(before);
        var a = PolicyOrder(after);
        foreach (var (pair, afterIds) in a)
        {
            if (!b.TryGetValue(pair, out var beforeIds)) continue;
            var common = afterIds.Intersect(beforeIds, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var bOrder = beforeIds.Where(common.Contains).ToList();
            var aOrder = afterIds.Where(common.Contains).ToList();
            if (bOrder.SequenceEqual(aOrder, StringComparer.OrdinalIgnoreCase)) continue;
            var parts = pair.Split('>');
            yield return new PolicyOrderDiff(parts[0], parts[1], $"{ctx.NameOf(parts[0])} to {ctx.NameOf(parts[1])}", bOrder, aOrder);
        }
    }

    /// <summary>Custom (non-generated) policy IDs per "source>destination" zone pair, ordered by index.</summary>
    public static Dictionary<string, List<string>> PolicyOrder(ConfigState state)
    {
        var def = ConfigCollections.Get("firewall_policy")!;
        return state.Get("firewall_policy")
            .Where(p => def.IsGenerated?.Invoke(p) != true)
            .GroupBy(p => $"{p["source"]?["zone_id"]}>{p["destination"]?["zone_id"]}")
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(p => p["index"] is JsonValue v && v.TryGetValue<long>(out var i) ? i : long.MaxValue)
                      .Select(ConfigState.IdOf).ToList());
    }
}
