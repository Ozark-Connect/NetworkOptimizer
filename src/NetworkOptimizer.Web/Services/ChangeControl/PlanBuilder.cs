using System.Text.Json.Nodes;
using NetworkOptimizer.Core;

namespace NetworkOptimizer.Web.Services.ChangeControl;

/// <summary>What a plan covers and how it matches.</summary>
public sealed class PlanOptions
{
    /// <summary>Desired and live come from the same site: UniFi IDs match.</summary>
    public bool SameSite { get; init; } = true;

    /// <summary>Collections to plan; null plans every writable collection.</summary>
    public IReadOnlySet<string>? Collections { get; init; }

    /// <summary>Delete live objects the desired state does not have (in the collections planned).</summary>
    public bool DeleteMissing { get; init; } = true;

    /// <summary>
    /// A client with config that the desired state lacks is forgotten in UniFi, each one an item to acknowledge. Edit, Roll Back,
    /// and Return to Baseline set it. Restore does not (from another site, every configured client here would be a forget), nor a
    /// revert, which can apply with nobody to review it.
    /// </summary>
    public bool ForgetClients { get; init; }

    /// <summary>What the "never forgets clients" note names when a client is left in place ("Restore"); null says "this plan".</summary>
    public string? KeptClientsBy { get; init; }

    /// <summary>Restrict to these (collection, UniFi ID in the desired state) pairs (Roll Back of one change).</summary>
    public IReadOnlySet<(string Collection, string Id)>? OnlyObjects { get; init; }

    /// <summary>Old device MAC to new device MAC (Replace Device).</summary>
    public IReadOnlyDictionary<string, string> DeviceMap { get; init; } = new Dictionary<string, string>();

    /// <summary>The site is reached through an On-Site Agent.</summary>
    public bool AgentSite { get; init; }

    /// <summary>Console host from the site's connection URL, for the inform-path checks.</summary>
    public string? ConsoleHost { get; init; }

    /// <summary>
    /// Addresses Network Optimizer reaches the site from: the agent host on an agent site, the
    /// server itself otherwise. The lockout pre-flight checks policies and networks against them.
    /// </summary>
    public IReadOnlyList<string> ManagementAddresses { get; init; } = [];

    /// <summary>
    /// The addresses Network Optimizer's own traffic to the console leaves from: on a direct site the routed
    /// source, not every address of a host with legs on many VLANs. The gateway-policy check uses it; empty
    /// falls back to <see cref="ManagementAddresses"/>.
    /// </summary>
    public IReadOnlyList<string> ReachAddresses { get; init; } = [];

    /// <summary>IPv4 addresses devices inform to (from each device's inform_url), for the inform-path check.</summary>
    public IReadOnlyList<string> InformAddresses { get; set; } = [];

    /// <summary>
    /// The console's IPv4 address, as the On-Site Agent on the gateway resolves it, when that agent carries Network
    /// Optimizer's console traffic; null otherwise. A policy from the Gateway zone blocking it is a lockout.
    /// </summary>
    public string? GatewayConsoleAddress { get; set; }

    /// <summary>The console's port with <see cref="GatewayConsoleAddress"/>, from the Console URL.</summary>
    public int? GatewayConsolePort { get; set; }

    /// <summary>
    /// The WAN network groups ("WAN", "WAN2") the gateway carries traffic on, from its device data; null when unknown,
    /// which counts every WAN. A WAN record outside it (UniFi Network's unused default WAN profile) carries no traffic today.
    /// </summary>
    public IReadOnlySet<string>? LiveWanGroups { get; set; }

    /// <summary>The target has no gateway adopted yet: gateway-bound collections wait.</summary>
    public bool TargetHasGateway { get; init; } = true;

    /// <summary>
    /// A template: lists in <see cref="ConfigCollectionDef.MergeOnTemplate"/> add to the target's
    /// entries instead of replacing them (a template's PPSKs join the site's own).
    /// </summary>
    public bool MergeLists { get; init; }
}

/// <summary>
/// Builds a plan: desired state against live state becomes per-object create, update, and delete
/// operations in dependency order (spec "One engine for rollback, restore, and edit"). Nothing here
/// talks to the console; <see cref="PlanExecutor"/> applies the result.
/// </summary>
[VendorSpecific("UniFi", "write bodies per collection allowlist, reference IDs, firewall policy order slots")]
public static class PlanBuilder
{
    /// <summary>Placeholder that means "keep the current secret" (Download YAML redaction).</summary>
    public const string KeepSecret = "<keep current>";

    /// <summary>Prefix of a reference to an object this plan creates; resolved to its new ID at apply.</summary>
    public const string RefPrefix = "@ref:";

    public static PlanDocument Build(ConfigState desired, ConfigState live, PlanOptions options)
    {
        var doc = new PlanDocument();
        // Onto another site, or from another Network version, the target's own values fill what the source
        // lacks, so work on a copy.
        var otherVersion = desired.NetworkAppVersion != null && live.NetworkAppVersion != null
            && !string.Equals(desired.NetworkAppVersion, live.NetworkAppVersion, StringComparison.OrdinalIgnoreCase);
        // A Fabric object on the target stays (a local delete is undone at the next sync), and the desired side gains the
        // references to it (KeepReferencesToFabricObjects). Only a target with Fabric objects takes this path.
        var keepsFabric = options.DeleteMissing
            && live.Collections.Values.Any(list => list.Any(o => ConfigCollections.FabricTemplate(o) != null));
        if (!options.SameSite || otherVersion || !options.DeleteMissing || keepsFabric) desired = desired.Clone();
        var desiredCtx = new ConfigIdentityContext(desired.NamesById());
        var liveCtx = new ConfigIdentityContext(live.NamesById());
        var desiredById = desired.ObjectsById();
        var liveById = live.ObjectsById();

        // Pass 1: match every collection both states have, so references resolve across collections
        // (zones in policies, networks in profiles), including objects this plan never writes.
        var configured = ConfigDiffEngine.ConfiguredClients(desired, live);
        var (matches, idMap) = ObjectMatcher.MatchAll(desired, live, desiredCtx, liveCtx, options.SameSite, (d, o) => Relevant(d, o, options, configured));
        if (!options.SameSite) NoteNameMatchesOnAnotherVlan(matches, doc);

        // A snapshot from another Network version predates the columns the upgrade added.
        if (!options.SameSite || otherVersion)
        {
            // Live objects the source lacks, which this plan deletes: a filled value cannot vouch for a link to them.
            // A Fabric object on the target is not deleted (Site Manager owns it).
            var deleted = options.DeleteMissing
                ? matches.Values.SelectMany(m => m.Pairs).Where(p => p.Left == null && p.Right != null)
                    .Where(p => !keepsFabric || ConfigCollections.FabricTemplate(p.Right!) == null)
                    .Select(p => ConfigState.IdOf(p.Right!)).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : [];
            foreach (var def in ConfigCollections.All.Where(d => matches.ContainsKey(d.Key)))
                foreach (var p in matches[def.Key].Pairs.Where(p => p.Left != null && p.Right != null))
                {
                    // A field the source never carried (an older Network version, a setting never saved there)
                    // is unspecified, not unset: the target keeps its own.
                    foreach (var (k, v) in p.Right!)
                        if (!p.Left!.ContainsKey(k)) p.Left[k] = WithoutIds(v, deleted);
                    // The reverse: a field the target's version no longer has is not written back.
                    if (otherVersion && ConfigDiffEngine.RemovedFields(def, p.Left!, p.Right!, live.Get(def.Key), live.NetworkAppVersion) is { Count: > 0 } removed)
                    {
                        foreach (var k in removed) p.Left!.Remove(k);
                        // One line per collection: a column the upgrade dropped is gone from every object of it. Each
                        // setting is its own object with its own fields, so settings get a line each.
                        var group = def.Key == "setting" ? $"{def.DisplayName} {ConfigState.DisplayName(def, p.Right!)}" : def.DisplayName;
                        if (!doc.RemovedFields.TryGetValue(group, out var set)) doc.RemovedFields[group] = set = new RemovedFieldSet();
                        set.Objects++;
                        foreach (var label in removed.Select(FieldLabel))
                            if (!set.Fields.Contains(label)) set.Fields.Add(label);
                        doc.RemovedFieldsVersion = live.NetworkAppVersion;
                    }
                    if (!options.SameSite && def.KeepTargetValues?.Invoke(p.Left!, p.Right!) is { } what)
                        doc.KeptValues.Add(what);
                    if (options.MergeLists) MergeListsInto(def, p.Left!, p.Right!);
                }
        }

        if (options.SameSite && !options.DeleteMissing) KeepReferencesToKeptObjects(matches);
        if (keepsFabric) KeepReferencesToFabricObjects(matches);
        SetApGroupModes(desired, live, idMap);

        var mgmtNetworks = ConfigDiffEngine.ManagementNetworkIds(live);

        // Pass 2: operations.
        var creates = new Dictionary<string, PlanOperation>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<(ConfigCollectionDef Def, JsonObject? Desired, JsonObject? Live)>();
        foreach (var def in ConfigCollections.All)
        {
            if (options.Collections != null && !options.Collections.Contains(def.Key)) continue;
            if (!desired.Collections.ContainsKey(def.Key)) continue;
            if (!live.Collections.ContainsKey(def.Key))
            {
                doc.Notes.Add($"{def.DisplayName}: not readable on the UniFi Console, not written.");
                continue;
            }
            if (def.Write == null)
            {
                if (HasDifferences(def, matches[def.Key], options))
                    doc.Notes.Add($"{def.DisplayName}: Network Optimizer does not write this collection; differences are listed only.");
                continue;
            }

            var match = matches[def.Key];
            foreach (var conflict in match.Conflicts)
            {
                // A name only objects no plan writes share (UniFi's predefined policies, one per zone pair;
                // Network Optimizer's own Threat Intelligence policies) changes nothing, so it blocks nothing.
                // They stay in matching: their IDs resolve references in other collections.
                if (NeverWritten(def, desired, conflict.Name) && NeverWritten(def, live, conflict.Name)) continue;
                doc.Errors.Add($"{def.Noun} {conflict.Name}: {conflict.Reason}. Use the enforced key or the ID in the file.");
            }

            foreach (var pair in match.Pairs)
            {
                // UniFi copies the primary's name and port and ethernet overrides onto a Managed Shadow
                // Gateway and blocks edits on it: the primary's write is the one that lands.
                if (def.Key == "device" && pair.Right is { } liveDevice && ConfigCollections.IsShadowGateway(liveDevice))
                {
                    if (pair.Left != null && ConfigDiffEngine.CompareObjects(def, liveDevice, pair.Left) != null)
                        doc.Notes.Add($"{ConfigState.DisplayName(def, liveDevice)}: Shadow Gateway, not written. UniFi copies its settings from the primary gateway.");
                    continue;
                }
                if (options.OnlyObjects != null)
                {
                    var id = pair.Left != null ? ConfigState.IdOf(pair.Left) : ConfigState.IdOf(pair.Right!);
                    if (!options.OnlyObjects.Contains((def.Key, id))) continue;
                }
                pending.Add((def, pair.Left, pair.Right));
                if (pair.Left != null && pair.Right == null && def.Write.CreatePath != null)
                {
                    var key = OpKey(def, PlanAction.Create, ConfigState.DisplayName(def, pair.Left), ConfigState.IdOf(pair.Left));
                    creates[ConfigState.IdOf(pair.Left)] = new PlanOperation { Key = key };
                }
            }
        }

        var lanModems = LanCellularModems(live);
        foreach (var (def, d, l) in pending)
        {
            var op = BuildOperation(def, d, l, desiredById, liveById, idMap, creates, desiredCtx, liveCtx, options, doc, mgmtNetworks, otherVersion, lanModems);
            if (op == null) continue;
            // A client's device type is written by MAC, which a partial update's body does not carry (PlanExecutor).
            if (def.Key == "user") op.StationMac = (l ?? d)?["mac"]?.ToString();
            doc.Operations.Add(op);
            // Right after its create, so PlannedState (before Order) applies the two in sequence.
            if (op.Action == PlanAction.Create && def.Key == "wlanconf" && Wpa3AfterCreate(op, def, op.ObjectName) is { } then)
                doc.Operations.Add(then);
        }

        NatRuleOrder.NumberCreates(doc, live);
        AddPolicyOrder(doc, desired, live, idMap, creates, liveCtx, options);
        OwnedPoliciesGoWithTheirZone(doc, live, liveCtx);
        CheckReferrers(doc, live, desired, idMap);
        ZoneMovesAfterTheirTarget(doc, live);
        PolicyWritesAfterZoneMoves(doc, live);

        var planned = PlannedState(live, doc);
        foreach (var finding in LockoutChecker.Check(live, planned, doc, options))
        {
            doc.Lockouts.Add(finding);
            foreach (var key in finding.OperationKeys)
                if (doc.Operations.FirstOrDefault(o => o.Key == key) is { } op)
                {
                    op.Tier = PlanTiers.Lockout;
                    op.ManagementPath = true;
                }
        }
        InternetCutChecker.Check(live, planned, doc);
        RefuseWanZoneMoves(doc, live);
        // A device list without a gateway is a switch-only site; an unread one counts as having one.
        var hasGateway = options.TargetHasGateway && (!live.Collections.ContainsKey("device")
            || live.Get("device").Any(ConfigCollections.IsGateway));
        foreach (var op in doc.Operations)
            op.ProvisionsGateway = op.NeedsGateway || (op.Collection == "networkconf" && hasGateway);

        Order(doc);
        doc.WatchDevices = doc.Operations.Any(o => o.ManagementPath);
        doc.WatchInternet = doc.Operations.Any(o => o.WanPath);
        doc.Collections = doc.Operations.Select(o => o.Collection).Distinct().ToList();
        doc.DeviceMap = options.DeviceMap.ToDictionary(k => k.Key, k => k.Value);
        JoinObjectNotes(doc);
        return doc;
    }

    /// <summary>
    /// UniFi Network's UI keeps every WAN in the External zone; its API takes any zone, and the Security Audit and the
    /// firewall read External from the WANs. A write that moves a WAN to another zone is refused; one back to External is not.
    /// </summary>
    private static void RefuseWanZoneMoves(PlanDocument doc, ConfigState live)
    {
        if (live.Get("firewall_zone").FirstOrDefault(z => z["zone_key"]?.ToString() == "external") is not { } external) return;
        var externalId = ConfigState.IdOf(external);
        foreach (var op in doc.Operations.Where(o => o.Collection == "networkconf" && o.Action != PlanAction.Delete && o.Body is JsonObject))
        {
            var liveNet = op.ObjectId == null ? null : live.Get("networkconf").FirstOrDefault(n => ConfigState.IdOf(n) == op.ObjectId);
            if ((op.Body!["purpose"] ?? liveNet?["purpose"])?.ToString() != "wan") continue;
            if (op.Body!["firewall_zone_id"]?.ToString() is not { Length: > 0 } zone
                || string.Equals(zone, externalId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(zone, liveNet?["firewall_zone_id"]?.ToString(), StringComparison.OrdinalIgnoreCase)) continue;
            var error = $"WAN {op.ObjectName}: UniFi Network keeps every WAN in the External zone. Set its Firewall Zone back to External.";
            if (!doc.Errors.Contains(error)) doc.Errors.Add(error);
        }
    }

    /// <summary>
    /// A network paired by name onto another VLAN ID (names come first across sites): what it carries
    /// lands on that VLAN here, and a written network moves to the source's VLAN ID. Said once per network.
    /// </summary>
    private static void NoteNameMatchesOnAnotherVlan(Dictionary<string, MatchResult> matches, PlanDocument doc)
    {
        if (!matches.TryGetValue("networkconf", out var networks)) return;
        static string Vlan(JsonObject o) =>
            o["vlan_enabled"] is JsonValue e && e.TryGetValue<bool>(out var on) && on && o["vlan"]?.ToString() is { Length: > 0 } v ? $"VLAN {v}" : "VLAN 1";
        foreach (var pair in networks.Pairs.Where(p => p.MatchedBy == "name" && p.Left != null && p.Right != null))
        {
            var (source, here) = (Vlan(pair.Left!), Vlan(pair.Right!));
            if (source == here) continue;
            var note = $"Network {ConfigState.DisplayName(ConfigCollections.Get("networkconf"), pair.Right!)}: matched by name; {source} in the source, {here} here.";
            if (!doc.Notes.Contains(note)) doc.Notes.Add(note);
        }
    }

    /// <summary>
    /// The target's entries the desired list does not have (by the merge key), then the desired list's own:
    /// an entry with the same key is the desired one. A template therefore never removes an entry.
    /// </summary>
    internal static void MergeListsInto(ConfigCollectionDef def, JsonObject desired, JsonObject live)
    {
        foreach (var (field, key) in def.MergeOnTemplate)
        {
            if (desired[field] is not JsonArray want || live[field] is not JsonArray have) continue;
            var keys = want.OfType<JsonObject>().Select(e => e[key]?.ToString()).Where(k => k != null).ToHashSet(StringComparer.Ordinal);
            desired[field] = new JsonArray(have.OfType<JsonObject>().Where(e => e[key]?.ToString() is not { } k || !keys.Contains(k))
                .Select(e => (JsonNode?)e.DeepClone()).Concat(want.Select(e => e?.DeepClone())).ToArray());
        }
    }

    private static List<JsonObject> Relevant(ConfigCollectionDef def, IReadOnlyList<JsonObject> objects, PlanOptions options,
        IReadOnlySet<string> configured)
    {
        var list = ConfigDiffEngine.Relevant(def, objects, configured);
        if (def.Key == "device" && options.DeviceMap.Count > 0)
        {
            // Replace Device: the desired device carries the old MAC; rename it so it matches the new one.
            list = list.Select(o =>
            {
                var mac = o["mac"]?.ToString()?.ToLowerInvariant();
                if (mac == null || !options.DeviceMap.TryGetValue(mac, out var newMac)) return o;
                var copy = (JsonObject)o.DeepClone();
                copy["mac"] = newMac;
                copy.Remove("_id");
                return copy;
            }).ToList();
        }
        return list;
    }

    /// <summary>
    /// Objects named <paramref name="name"/> exist and none is written by a plan: generated, or owned by a
    /// Network Optimizer feature. A key conflict names no object, so it is never excused here.
    /// </summary>
    private static bool NeverWritten(ConfigCollectionDef def, ConfigState state, string name)
    {
        var named = state.Get(def.Key).Where(o => ConfigState.DisplayName(def, o) == name).ToList();
        return named.Count > 0 && named.All(o => def.IsGenerated?.Invoke(o) == true || ConfigCollections.OwnedBy(def, o) != null);
    }

    private static bool HasDifferences(ConfigCollectionDef def, MatchResult match, PlanOptions options) =>
        match.Pairs.Where(p => def.IsGenerated?.Invoke(p.Left ?? p.Right!) != true)
            .Any(p => p.Left == null || p.Right == null || ConfigDiffEngine.CompareObjects(def, p.Right, p.Left) != null);

    private static string OpKey(ConfigCollectionDef def, PlanAction action, string name, string id) =>
        $"{def.Key}:{action.ToString().ToLowerInvariant()}:{name}:{id}";

    private static PlanOperation? BuildOperation(
        ConfigCollectionDef def, JsonObject? desired, JsonObject? live,
        Dictionary<string, (string Collection, JsonObject Object)> desiredById,
        Dictionary<string, (string Collection, JsonObject Object)> liveById,
        Dictionary<string, string> idMap, Dictionary<string, PlanOperation> creates,
        ConfigIdentityContext desiredCtx, ConfigIdentityContext liveCtx, PlanOptions options, PlanDocument doc, IReadOnlySet<string> mgmtNetworks,
        bool otherVersion = false, IReadOnlyList<string>? lanModems = null)
    {
        var name = ConfigState.DisplayName(def, desired ?? live!);
        var write = def.Write!;

        // UniFi derives these (predefined, Return, Isolated Networks policies): never created, updated, or deleted.
        if ((desired != null && def.IsGenerated?.Invoke(desired) == true) || (live != null && def.IsGenerated?.Invoke(live) == true))
            return null;
        var owned = ConfigCollections.OwnedBy(def, desired ?? live!);
        if (owned != null)
        {
            // Once per name: another site's feature can own several same-named objects, one per zone pair.
            if (live == null)
                AddObjectNote(doc, def, name, $"managed by {owned}, which re-provisions it.", $"managed by {owned}, which re-provisions them.");
            return null;
        }

        // Delete.
        if (desired == null)
        {
            if (!options.DeleteMissing) return null;
            // UniFi's own warning, per lock state: a locked Site Manager object deleted here reappears at the next sync.
            if (ConfigCollections.FabricTemplate(live!) != null)
            {
                if (ConfigCollections.FabricLocked(live!))
                    AddObjectNote(doc, def, name, "created through Site Manager. Remove it from Site Manager, or it reappears after the next sync. Not deleted.",
                        "created through Site Manager. Remove them from Site Manager, or they reappear after the next sync. Not deleted.", unwritable: true);
                else
                    AddObjectNote(doc, def, name, "created through Site Manager. To permanently delete it, remove it from Site Manager. Not deleted.",
                        "created through Site Manager. To permanently delete them, remove them from Site Manager. Not deleted.", unwritable: true);
                return null;
            }
            // A WLAN's own AP group (Specific APs on that WLAN) is removed by UniFi with the WLAN; deleting it
            // ourselves races that removal, and fails while the WLAN still points at it.
            if (def.Key == "apgroups" && live!["for_wlanconf"] is JsonValue fw && fw.TryGetValue<bool>(out var forWlan) && forWlan)
            {
                AddObjectNote(doc, def, name, "belongs to a WLAN; UniFi removes it with that WLAN.", "each belong to a WLAN; UniFi removes each with its WLAN.");
                return null;
            }
            if (DeleteCascade.CannotDelete(def, live!))
            {
                AddObjectNote(doc, def, name, "built into UniFi; never deleted.", "built into UniFi; never deleted.");
                return null;
            }
            var forgets = write.DeletePath == null && write.BatchDeletePath == null && write.ForgetPath != null;
            var forget = forgets && options.ForgetClients;
            if (forgets && !forget)
            {
                AddObjectNote(doc, def, name, $"not in the source; {options.KeptClientsBy ?? "this plan"} never forgets clients. Remove it in Edit to forget it.",
                    $"not in the source; {options.KeptClientsBy ?? "this plan"} never forgets clients. Remove them in Edit to forget them.");
                return null;
            }
            if (!forget && write.DeletePath == null && write.BatchDeletePath == null)
            {
                AddObjectNote(doc, def, name, "is not in the source, and UniFi has no delete for it; left in place.", "are not in the source, and UniFi has no delete for them; left in place.");
                return null;
            }
            if (forget)
                return new PlanOperation
                {
                    Key = OpKey(def, PlanAction.Delete, name, ConfigState.IdOf(live!)),
                    Collection = def.Key,
                    Action = PlanAction.Delete,
                    ObjectId = ConfigState.IdOf(live!),
                    ObjectName = name,
                    // forget-sta takes MACs, not IDs.
                    Body = new JsonObject { ["mac"] = live!["mac"]?.DeepClone() },
                    Order = def.Order,
                    ChangeText = DescribeObject(def, live!, liveCtx),
                    Tier = PlanTiers.Acknowledge,
                    Reasons = ["Forgets the client in UniFi Network"],
                };
            return new PlanOperation
            {
                Key = OpKey(def, PlanAction.Delete, name, ConfigState.IdOf(live!)),
                Collection = def.Key,
                Action = PlanAction.Delete,
                ObjectId = ConfigState.IdOf(live!),
                ObjectName = name,
                Fabric = ConfigCollections.FabricState(live),
                Order = def.Order,
                ChangeText = DescribeObject(def, live!, liveCtx),
                Tier = PlanTiers.Acknowledge,
                Reasons = ["Delete"],
                NeedsGateway = write.NeedsGateway,
                WanPath = def.IsWanPath?.Invoke(live!) == true,
            };
        }

        var remapped = (JsonObject)Remap(desired, desiredById, idMap, creates, options, doc, $"{def.Noun} {name}")!;
        if (def.Key == "wlanconf" && PmfProblem(remapped) is { } pmf && $"{def.Noun} {name}: {pmf}" is var pmfError && !doc.Errors.Contains(pmfError))
            doc.Errors.Add(pmfError);
        // Only a subnet the plan writes: a live one UniFi already holds is not ours to refuse.
        if (def.Key == "networkconf" && remapped["ip_subnet"]?.ToString() != live?["ip_subnet"]?.ToString()
            && SubnetProblem(remapped) is { } subnetProblem && $"{def.Noun} {name}: {subnetProblem}" is var subnetError && !doc.Errors.Contains(subnetError))
            doc.Errors.Add(subnetError);
        if (def.Key == "setting" && remapped["key"]?.ToString() == "doh")
            foreach (var problem in DohServerNameProblems(remapped))
                if ($"{def.Noun} {name}: {problem}" is var dohError && !doc.Errors.Contains(dohError))
                    doc.Errors.Add(dohError);
        RestoreKeptSecrets(def, live, remapped, doc, name);
        if (live != null)
            foreach (var field in remapped.Select(p => p.Key).ToList())
            {
                // Fields never compared or written (external_id, legacy_id) have nothing to keep or report.
                if (field is "_id" or "id" or "site_id" or "external_id" or ObjectMatcher.LegacyIdField || def.IsReadOnly(remapped, field)) continue;
                var liveValue = live[field];
                // Identical before mapping: the live object still points at an old ID UniFi renumbered (Network 11's
                // Default WLAN group), and writing the mapped ID would change what nothing asked to change.
                var keep = CanonicalJson.DeepEquals(desired[field], liveValue);
                // A secret from another Network version: 11's stored form of a 10.6 secret is unproven, and a
                // wrong one breaks the WAN or VPN using it. The live secret stays, and one 11 no longer returns
                // (x_uplink_password) stays unwritten.
                if (!keep && otherVersion && ConfigCollections.IsSecretField(def, field))
                {
                    keep = true;
                    doc.KeptSecrets.Add($"{def.Noun} {name}: {FieldLabel(field)}");
                }
                // A snapshot from another Network version can reference objects it never captured (client groups
                // before 11): those IDs mean nothing here, and writing them would drop the live references.
                if (!keep && otherVersion && UnresolvedIds(desired[field], idMap, liveById, creates).Any())
                {
                    keep = true;
                    if (!doc.KeptReferences.TryGetValue(def.DisplayName, out var labels)) doc.KeptReferences[def.DisplayName] = labels = [];
                    if (!labels.Contains(FieldLabel(field))) labels.Add(FieldLabel(field));
                }
                if (!keep) continue;
                if (liveValue == null) remapped.Remove(field);
                else remapped[field] = liveValue.DeepClone();
            }
        // After the keeps above: a snapshot list equal to the live one can still name a modem gone since.
        if (def.Key == "networkconf" && ApplyLteModems(remapped, live, lanModems) is { } lte)
        {
            AddObjectNote(doc, def, name, lte.Note, lte.PluralNote);
            if (lte.Blocked) return null;
        }
        // Onto another site, an update must not write an ID that means nothing here: a template saved
        // without its references (before they were kept) carries the source site's network IDs in its PPSKs.
        if (live != null && !options.SameSite)
            foreach (var field in remapped.Select(p => p.Key).Where(k => k is not "_id" and not "id" and not "site_id" and not "external_id"
                         and not ObjectMatcher.LegacyIdField && !def.IsReadOnly(remapped, k) && !ConfigCollections.IsSecretField(def, k)).ToList())
            {
                if (CanonicalJson.DeepEquals(remapped[field], live[field]) || !UnresolvedIds(remapped[field], idMap, liveById, creates).Any()) continue;
                var unresolved = $"{def.Noun} {name}: its {FieldLabel(field).ToLowerInvariant()} names an object that is not on this console. Recreate the template from its site so it carries the objects it references.";
                if (!doc.Errors.Contains(unresolved)) doc.Errors.Add(unresolved);
            }
        // A field YAML leaves out (a locked zone's networks) keeps its live value; absent is not "empty".
        if (live != null && def.HiddenInYaml != null)
            foreach (var (field, value) in live)
                if (!remapped.ContainsKey(field) && def.HiddenInYaml(live, field))
                    remapped[field] = value?.DeepClone();

        // Create.
        if (live == null)
        {
            if (write.CreatePath == null)
            {
                if (def.Key == "device")
                {
                    AddObjectNote(doc, def, $"{name} ({desired["mac"]})", "not adopted on this console. Its config is written when it adopts.",
                        "not adopted on this console. Their config is written when they adopt.");
                    return null;
                }
                AddObjectNote(doc, def, name, "UniFi has no create for it; not written.", "UniFi has no create for them; not written.");
                return null;
            }
            // An ID that matches nothing here (an object deleted since, or one the source never captured) is refused
            // by UniFi (api.err.IdInvalid). Dropped from a list it costs one member; as a single reference the
            // object cannot be built, so it is left out with a note instead of failing on the console.
            foreach (var field in remapped.Select(p => p.Key).Where(k => k is not "_id" and not "id" and not "site_id" and not "external_id" and not ObjectMatcher.LegacyIdField
                         && !def.IsReadOnly(remapped, k) && !ConfigCollections.IsSecretField(def, k)).ToList())
            {
                if (!UnresolvedIds(remapped[field], idMap, liveById, creates).Any()) continue;
                var (pruned, single) = PruneUnresolved(remapped[field], idMap, liveById, creates);
                if (single)
                {
                    AddObjectNote(doc, def, name, $"not created. Its {FieldLabel(field).ToLowerInvariant()} is an object that is not on this console.",
                        $"not created. Each one's {FieldLabel(field).ToLowerInvariant()} is an object that is not on this console.");
                    return null;
                }
                remapped[field] = pruned;
                var note = $"{def.DisplayName}: references to objects not on this console were left out ({FieldLabel(field)}).";
                if (!doc.Notes.Contains(note)) doc.Notes.Add(note);
            }
            var body = CreateBody(def, remapped, doc, name);
            var op = creates[ConfigState.IdOf(desired)];
            op.Collection = def.Key;
            op.Action = PlanAction.Create;
            op.ObjectName = name;
            op.Body = body;
            // UniFi gives a new firewall policy its own index (grounding.md 2026-10-23: stored 10000 whatever was sent);
            // the plan's reorder places it, and verify checks that. Checked here, every copy read "Not applied: Index".
            op.WriteFields = body.Select(p => p.Key).Where(k => k is not "_id" and not "id" && !(def.Key == "firewall_policy" && k == "index")).ToList();
            op.Order = def.Order;
            op.ChangeText = DescribeObject(def, desired, desiredCtx);
            op.NeedsGateway = write.NeedsGateway;
            op.WanPath = def.IsWanPath?.Invoke(desired) == true;
            var created = ConfigDiffEngine.CompareObjects(def, null, desired);
            if (created != null) ApplyTags(op, created);
            // What the create writes, as an update shows its changes: Review Plan and the Config Delta list
            // fields, and a create had none, so a new WLAN's PPSKs never showed. Compared with an empty
            // object, every field it sets is a row (CompareObjects against null reports only the create).
            if (ConfigDiffEngine.CompareObjects(def, new JsonObject { ["_id"] = ConfigState.IdOf(desired) }, desired) is { } written)
            {
                // Values as written: the mapped body, named as on this site, a reference to another create by its name.
                var names = live == null ? liveById.ToDictionary(e => e.Key, e => ConfigState.DisplayName(ConfigCollections.Get(e.Value.Collection), e.Value.Object)) : [];
                foreach (var (refId, refName) in RefNames(creates)) names[refId] = refName;
                var here = new ConfigIdentityContext(names);
                op.Fields = ChangeDescriber.ForDisplay(written.Fields.SelectMany(f => CreateRows(def, f, remapped, here)).ToList());
            }
            return op;
        }

        // Update.
        var diff = ConfigDiffEngine.CompareObjects(def, live, remapped, mgmtNetworks);
        if (diff == null) return null;
        diff = DropKeptSecrets(diff);
        if (diff.Fields.Count == 0) return null;
        // The console refuses a local edit to a locked Fabric object, whatever the source; Site Manager is where it changes.
        if (ConfigCollections.FabricLocked(live))
        {
            AddObjectNote(doc, def, name, "centrally managed by the Fabric and cannot be edited locally. Change it in Site Manager.",
                "centrally managed by the Fabric and cannot be edited locally. Change them in Site Manager.", unwritable: true);
            return null;
        }

        var update = new PlanOperation
        {
            Key = OpKey(def, PlanAction.Update, name, ConfigState.IdOf(live)),
            Collection = def.Key,
            Action = PlanAction.Update,
            ObjectId = ConfigState.IdOf(live),
            ObjectName = name,
            Fabric = ConfigCollections.FabricState(live),
            Order = def.Order,
            NeedsGateway = write.NeedsGateway,
            DevicePhase = def.Key == "device",
        };
        var updateBody = UpdateBody(def, live, remapped, diff, update.WriteFields);
        update.Body = updateBody;
        // A value can point at an object this plan creates (a policy moving into a new zone): name it as a create's rows do.
        var updateCtx = liveCtx.With(RefNames(creates));
        update.Fields = diff.Fields.Select(f =>
        {
            var (oldText, newText) = ChangeDescriber.Values(f.Old, f.New, updateCtx, updateCtx);
            return new StoredField
            {
                Path = f.Path,
                Label = ChangeDescriber.LabelFor(f.Path, remapped, live),
                Old = f.Secret ? null : oldText,
                New = f.Secret ? null : newText,
                Secret = f.Secret,
            };
        }).ToList();
        if (def.Key == "wlanconf" && ChangeDescriber.Rows(diff).FirstOrDefault(r => r.Label == ChangeDescriber.SecurityProtocol) is { } sec)
        {
            update.Fields.RemoveAll(f => ChangeDescriber.LabelFor(f.Path) == ChangeDescriber.SecurityLabel);
            update.Fields.Insert(0, new StoredField { Path = "_security", Label = ChangeDescriber.SecurityProtocol, Old = sec.Old, New = sec.New });
        }
        // Display rows only; the write uses Body.
        update.Fields = ChangeDescriber.ForDisplay(update.Fields);
        // From the display rows, so the one-line text reads values as they do ("Notify (IDS)", not "ids").
        update.ChangeText = ChangeDescriber.ChangeText(update.Fields);
        ApplyTags(update, diff);
        update.ManagementPath = diff.ManagementPath;
        update.WanPath = diff.WanPath;
        if (def.Key == "wlanconf" && diff.Fields.Any(f => f.Path == "x_passphrase"))
            AddReason(update, $"A passphrase change disconnects every client on {name}");
        if (update.WanPath) AddReason(update, "WAN path change");
        return update;
    }

    /// <summary>Each object this plan creates, by its <c>@ref:</c> token, named from its operation key ("firewall_zone:create:IoT:..." is IoT).</summary>
    private static IEnumerable<(string Id, string Name)> RefNames(Dictionary<string, PlanOperation> creates) =>
        creates.Values.Where(c => c.Key.Length > 0)
            .Select(c => (RefPrefix + c.Key, c.Key.Split(':') is { Length: > 2 } parts ? parts[2] : c.Key));

    /// <summary>
    /// A WPA mode and PMF setting UniFi refuses together (api.err.InvalidSecurityPmfModeCombination,
    /// scratch site, Network 11.0.97, 2026-10-29): WPA3 only needs PMF required; WPA2/WPA3 transition
    /// needs it optional or required; WPA2 takes any. UniFi's own UI changes PMF with the mode; the file
    /// says what to set instead of changing it.
    /// </summary>
    internal static string? PmfProblem(JsonObject wlan)
    {
        if (wlan["pmf_mode"] is not JsonValue p || !p.TryGetValue<string>(out var pmf)) return null;
        static bool On(JsonObject o, string field) => o[field] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        if (!On(wlan, "wpa3_support")) return null;
        if (!On(wlan, "wpa3_transition") && pmf != "required")
            return $"WPA3 only needs pmf_mode: required; UniFi refuses {pmf}.";
        if (On(wlan, "wpa3_transition") && pmf == "disabled")
            return "WPA2/WPA3 transition needs pmf_mode: optional or required; UniFi refuses disabled.";
        return null;
    }

    /// <summary>
    /// Custom DoH server names UniFi refuses: a name may not contain whitespace. UniFi reports only the generic
    /// app.err.DohCustomServersInvalidConfiguration, so the reason is said here, before the write.
    /// </summary>
    internal static IEnumerable<string> DohServerNameProblems(JsonObject doh) =>
        (doh["custom_servers"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(s => s["server_name"] is JsonValue v && v.TryGetValue<string>(out var n) ? n : null)
            .Where(n => n != null && n.Any(char.IsWhiteSpace))
            .Select(n => $"DoH server name \"{n}\" contains a space, which UniFi Network does not allow.");

    /// <summary>
    /// A network subnet UniFi refuses (api.err.IncorrectIPSubnetSpec, Network 11, 2026-10-29):
    /// ip_subnet is the gateway's own address with its prefix ("10.69.30.1/24"), never the network's
    /// or the broadcast address. Null when it is fine or there is none (a VLAN-only network).
    /// </summary>
    internal static string? SubnetProblem(JsonObject network)
    {
        if (network["ip_subnet"] is not JsonValue v || !v.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text)) return null;
        if (Readdressing.ParseSubnet(text) is not { } subnet || Readdressing.ParseIp(text.Trim().Split('/')[0]) is not { } ip)
            return $"Subnet {text} is not the gateway's address with its prefix, such as 192.168.30.1/24.";
        var broadcast = subnet.Network | ~subnet.Mask;
        if (ip == subnet.Network || ip == broadcast)
            return $"Subnet {text} is the network's {(ip == subnet.Network ? "own" : "broadcast")} address; UniFi needs the gateway's, such as {Readdressing.Format(subnet.Network + 1)}/{subnet.Prefix}.";
        return null;
    }

    /// <summary>
    /// A network's LTE/5G backup modem list (the Applies To modems behind <c>lte_lan_enabled</c>). An admin
    /// sets it in UniFi Network's form (an upgrade can fill it too), so never make it read-only. <see cref="ApplyLteModems"/> fits it to each console.
    /// </summary>
    internal const string LteDevicesField = "lte_lan_enabled_devices";

    /// <summary>
    /// The MACs of the console's LAN-connected cellular modems (U-LTE, U5G), or null when its device list
    /// was not read. A gateway with a built-in modem is a gateway, not one of these.
    /// </summary>
    internal static IReadOnlyList<string>? LanCellularModems(ConfigState live)
    {
        if (!live.Collections.ContainsKey("device")) return null;
        static string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return live.Get("device")
            .Where(d => d["adopted"] is not JsonValue a || !a.TryGetValue<bool>(out var adopted) || adopted)
            .Where(d =>
            {
                var meta = d[ConfigCollections.DeviceMetaField];
                var (model, shortname) = (S(d["model"]), S(meta?["shortname"]));
                return UniFi.UniFiProductDatabase.IsCellularModem(model, shortname, S(d["type"]) ?? S(meta?["type"]))
                    && !UniFi.UniFiProductDatabase.IsCellularGateway(model, shortname);
            })
            .Select(d => S(d["mac"])?.ToLowerInvariant()).OfType<string>().Distinct().ToList();
    }

    /// <summary>
    /// Sets the modem list a network write carries the way UniFi Network's form does on this console. With
    /// backup on: the desired modems that are LAN modems here; if none are, its one LAN modem, or with several
    /// the list the network already has here. With backup off, no list. Returns a plan note, and whether the
    /// network cannot be written, or null.
    /// </summary>
    internal static (string Note, string PluralNote, bool Blocked)? ApplyLteModems(JsonObject network, JsonObject? live, IReadOnlyList<string>? lanModems)
    {
        static void KeepLive(JsonObject n, JsonObject? l)
        {
            if (l?[LteDevicesField] is { } value) n[LteDevicesField] = value.DeepClone();
            else n.Remove(LteDevicesField);
        }
        var on = network["lte_lan_enabled"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        // An unread device list says nothing about the modems here, and backup off sends no list.
        if (lanModems == null || !on)
        {
            KeepLive(network, live);
            return null;
        }
        if (lanModems.Count == 0)
        {
            KeepLive(network, live);
            return ("LTE/5G backup is on, but this console has no LAN-connected cellular modem; its modem list is left out.",
                "LTE/5G backup is on, but this console has no LAN-connected cellular modem; their modem lists are left out.", false);
        }
        var wanted = (network[LteDevicesField] as JsonArray ?? []).Select(e => e?.ToString()).OfType<string>().ToList();
        var here = wanted.Where(m => lanModems.Contains(m, StringComparer.OrdinalIgnoreCase)).ToList();
        if (here.Count > 0)
        {
            network[LteDevicesField] = new JsonArray(here.Select(m => (JsonNode?)JsonValue.Create(m)).ToArray());
            return here.Count < wanted.Count ? ("modems not on this console were left out of its LTE/5G backup modem list.",
                "modems not on this console were left out of their LTE/5G backup modem lists.", false) : null;
        }
        if (lanModems.Count == 1)
        {
            network[LteDevicesField] = new JsonArray(JsonValue.Create(lanModems[0]));
            return null;
        }
        if (live?[LteDevicesField] is JsonArray { Count: > 0 })
        {
            KeepLive(network, live);
            return null;
        }
        // UniFi Network requires a modem choice here, except on a VLAN-only network.
        if (network["purpose"]?.ToString() == "vlan-only")
        {
            KeepLive(network, live);
            return null;
        }
        return ("not written. LTE/5G backup is on and this console has several LAN-connected cellular modems: choose which ones it uses under Applies To in UniFi Network, then build the plan again.",
            "not written. LTE/5G backup is on and this console has several LAN-connected cellular modems: choose which ones each uses under Applies To in UniFi Network, then build the plan again.", true);
    }

    // Fields a WLAN create cannot set (scratch site, Network 11.0.97, 2026-10-29): UniFi stores WPA3 off
    // and PMF disabled whatever the create sends, so 6 GHz, which needs WPA3, is refused
    // (api.err.Wpa3MandatoryFor6GHzBand). An update afterwards sets them.
    private static readonly string[] Wpa3Fields = ["wpa3_support", "wpa3_transition", "wpa3_enhanced_192", "wpa3_fast_roaming", "pmf_mode", "wlan_bands"];

    /// <summary>
    /// Gives each desired WLAN with AP groups the ap_group_mode they mean: "all" for the built-in All APs
    /// group, "groups" otherwise. UniFi's UI writes the two together; a WLAN written without the mode is
    /// stored without one, and that UI then shows it on no APs. Other modes are left as they are.
    /// </summary>
    internal static void SetApGroupModes(ConfigState desired, ConfigState live, IReadOnlyDictionary<string, string>? idMap = null)
    {
        if (!desired.Collections.ContainsKey("wlanconf")) return;
        var builtIn = desired.Get("apgroups").Concat(live.Get("apgroups"))
            .Where(g => g["attr_hidden_id"]?.ToString() == "default")
            .Select(ConfigState.IdOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A source site's ID counts by the live ID it maps to (Migrate, templates).
        bool IsBuiltIn(string id) => builtIn.Contains(id) || (idMap?.TryGetValue(id, out var to) == true && builtIn.Contains(to));
        foreach (var wlan in desired.Get("wlanconf"))
        {
            if (wlan["ap_group_ids"] is not JsonArray { Count: > 0 } ids) continue;
            var mode = wlan["ap_group_mode"]?.ToString();
            if (mode is not (null or "all" or "groups")) continue;
            var meant = ids.All(i => i?.ToString() is { } id && IsBuiltIn(id)) ? "all" : "groups";
            if (mode != meant) wlan["ap_group_mode"] = meant;
        }
    }

    /// <summary>
    /// For a WLAN create that wants WPA3 or 6 GHz: creates it on WPA2 without 6 GHz, and returns the
    /// update that then sets what the create could not. Null when the create needs no second step.
    /// </summary>
    private static PlanOperation? Wpa3AfterCreate(PlanOperation create, ConfigCollectionDef def, string name)
    {
        var body = create.Body as JsonObject;
        var wantsWpa3 = body?["wpa3_support"] is JsonValue w && w.TryGetValue<bool>(out var on) && on;
        var bands = (body?["wlan_bands"] as JsonArray)?.Select(b => b?.ToString()).ToList();
        if (body == null || (!wantsWpa3 && bands?.Contains("6g") != true)) return null;

        var later = new JsonObject();
        foreach (var field in Wpa3Fields)
            if (body[field] is { } value) later[field] = value.DeepClone();
        body["wpa3_support"] = false;
        body["wpa3_transition"] = false;
        if (body.ContainsKey("wpa3_enhanced_192")) body["wpa3_enhanced_192"] = false;
        if (body.ContainsKey("wpa3_fast_roaming")) body["wpa3_fast_roaming"] = false;
        body["pmf_mode"] = "disabled";
        if (bands != null)
        {
            var withoutSix = bands.Where(b => b != "6g").ToList();
            body["wlan_bands"] = new JsonArray((withoutSix.Count > 0 ? withoutSix : ["5g"]).Select(b => (JsonNode?)b).ToArray());
        }
        create.WriteFields = body.Select(p => p.Key).Where(k => k is not "_id" and not "id").ToList();

        return new PlanOperation
        {
            Key = OpKey(def, PlanAction.Update, name, RefPrefix + create.Key),
            Collection = def.Key,
            Action = PlanAction.Update,
            ObjectId = RefPrefix + create.Key,
            ObjectName = name,
            Order = def.Order,
            Body = later,
            WriteFields = later.Select(p => p.Key).ToList(),
            Fields = later.Select(p => new StoredField
            {
                Path = p.Key,
                Label = ChangeDescriber.LabelFor(p.Key),
                Old = ChangeDescriber.Value(body[p.Key], null),
                New = ChangeDescriber.Value(p.Value, null),
            }).ToList(),
            ChangeText = "WPA3 and bands, set right after the create: UniFi creates every WLAN on WPA2",
            NeedsGateway = create.NeedsGateway,
        };
    }

    /// <summary>
    /// A create's field as Review Plan rows: one row, or for a list of objects one row per entry naming
    /// its fields ("Private Preshared Keys 1: Network Gaming"). Secrets are never shown, nested ones included.
    /// </summary>
    private static IEnumerable<StoredField> CreateRows(ConfigCollectionDef def, FieldChange f, JsonObject desired, ConfigIdentityContext ctx)
    {
        var label = ChangeDescriber.LabelFor(f.Path, desired);
        if (!f.Secret && desired[f.Path] is JsonArray list && list.Count > 0 && list.All(e => e is JsonObject))
        {
            for (var i = 0; i < list.Count; i++)
            {
                var parts = ((JsonObject)list[i]!).Where(p => !ConfigCollections.IsSecretField(def, p.Key) && p.Value is not null)
                    .Select(p => $"{ChangeDescriber.LabelFor(p.Key)} {ChangeDescriber.Value(p.Value, ctx)}");
                yield return new StoredField { Path = $"{f.Path}[{i}]", Label = $"{label} {i + 1}", Old = "none", New = string.Join(", ", parts) };
            }
            yield break;
        }
        yield return new StoredField
        {
            Path = f.Path,
            Label = label,
            Old = "none",
            New = f.Secret ? null : ChangeDescriber.Value(f.New, ctx),
            Secret = f.Secret,
        };
    }

    private static void ApplyTags(PlanOperation op, ObjectDiff diff)
    {
        op.Tags = diff.Tags.OrderBy(t => t).ToList();
        foreach (var tag in diff.Tags.Where(ServiceTags.ClassD.Contains))
            AddReason(op, $"Service tag: {tag}");
        op.ManagementPath |= diff.ManagementPath;
    }

    private static void AddReason(PlanOperation op, string reason)
    {
        if (!op.Reasons.Contains(reason)) op.Reasons.Add(reason);
        op.Tier = Math.Max(op.Tier, PlanTiers.Acknowledge);
    }

    /// <summary>Removes secret field changes the desired side asked to keep (the redaction placeholder).</summary>
    private static ObjectDiff DropKeptSecrets(ObjectDiff diff)
    {
        var after = diff.After;
        var kept = diff.Fields.Where(f => f.Secret && ValueAt(after, f.Path) is JsonValue v && v.TryGetValue<string>(out var s) && s == KeepSecret).ToList();
        if (kept.Count == 0) return diff;
        var fields = diff.Fields.Except(kept).ToList();
        var copy = new ObjectDiff
        {
            Collection = diff.Collection,
            ObjectId = diff.ObjectId,
            Name = diff.Name,
            Action = diff.Action,
            Fields = fields,
            Before = diff.Before,
            After = diff.After,
            OwnedBy = diff.OwnedBy,
            Fabric = diff.Fabric,
            Generated = diff.Generated,
            ManagementPath = diff.ManagementPath,
            WanPath = diff.WanPath,
        };
        foreach (var t in diff.Tags) copy.Tags.Add(t);
        return copy;
    }

    /// <summary>
    /// Puts the live value back wherever a nested secret (a PPSK entry's password) is the redaction
    /// placeholder; top-level secrets are left to <see cref="DropKeptSecrets"/> and CreateBody.
    /// List entries pair with live entries by their non-secret fields, in order among equals. A
    /// placeholder with nothing to keep is a plan error, so it is never written as a value.
    /// </summary>
    private static void RestoreKeptSecrets(ConfigCollectionDef def, JsonObject? live, JsonObject desired, PlanDocument doc, string name)
    {
        foreach (var (key, value) in desired.ToList())
            if (!ConfigCollections.IsSecretField(def, key)) RestoreNested(def, live?[key], value);
        if (desired.Any(p => !ConfigCollections.IsSecretField(def, p.Key) && HasKept(def, p.Value)))
            doc.Errors.Add($"{def.Noun} {name}: a list entry keeps its secret as {KeepSecret} but matches no existing entry. Enter the value in the file.");
    }

    private static void RestoreNested(ConfigCollectionDef def, JsonNode? live, JsonNode? desired)
    {
        switch (desired)
        {
            case JsonObject d:
                foreach (var (k, v) in d.ToList())
                {
                    if (!ConfigCollections.IsSecretField(def, k)) RestoreNested(def, (live as JsonObject)?[k], v);
                    else if (IsKept(v) && (live as JsonObject)?[k] is { } kept && !IsKept(kept)) d[k] = kept.DeepClone();
                }
                break;
            case JsonArray d:
                var pool = (live as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
                foreach (var entry in d.OfType<JsonObject>())
                {
                    var shape = CanonicalJson.Serialize(WithoutSecrets(def, entry));
                    var match = pool.FirstOrDefault(p => CanonicalJson.Serialize(WithoutSecrets(def, p)) == shape);
                    if (match == null) continue;
                    pool.Remove(match);
                    RestoreNested(def, match, entry);
                }
                break;
        }
    }

    private static bool IsKept(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && s == KeepSecret;

    private static bool HasKept(ConfigCollectionDef def, JsonNode? n) => n switch
    {
        JsonObject o => o.Any(p => ConfigCollections.IsSecretField(def, p.Key) ? IsKept(p.Value) : HasKept(def, p.Value)),
        JsonArray a => a.Any(e => HasKept(def, e)),
        _ => false,
    };

    private static JsonNode? WithoutSecrets(ConfigCollectionDef def, JsonNode? n) => n switch
    {
        JsonObject o => new JsonObject(o.Where(p => !ConfigCollections.IsSecretField(def, p.Key))
            .Select(p => KeyValuePair.Create(p.Key, WithoutSecrets(def, p.Value)))),
        JsonArray a => new JsonArray(a.Select(e => WithoutSecrets(def, e)).ToArray()),
        _ => n?.DeepClone(),
    };

    private static JsonNode? ValueAt(JsonObject? o, string path)
    {
        JsonNode? node = o;
        foreach (var part in path.Split('.'))
        {
            if (node is not JsonObject obj) return null;
            node = obj[part];
        }
        return node;
    }

    /// <summary>
    /// Replaces source-site IDs with live IDs (or <c>@ref:</c> tokens for objects this plan creates)
    /// and old device MACs with new ones. An ID that maps nowhere is an error: the plan would write a
    /// dangling reference.
    /// </summary>
    private static JsonNode? Remap(JsonNode? node, Dictionary<string, (string Collection, JsonObject Object)> desiredById,
        Dictionary<string, string> idMap, Dictionary<string, PlanOperation> creates, PlanOptions options, PlanDocument doc, string owner,
        string? fieldName = null)
    {
        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var (k, v) in obj)
                    copy[k] = k is "_id" or "id" or "site_id" ? v?.DeepClone() : Remap(v, desiredById, idMap, creates, options, doc, owner, k);
                return copy;
            case JsonArray arr:
                return new JsonArray(arr.Select(e => Remap(e, desiredById, idMap, creates, options, doc, owner, fieldName)).ToArray());
            case JsonValue val when val.TryGetValue<string>(out var s):
                if (options.DeviceMap.TryGetValue(s.ToLowerInvariant(), out var newMac)) return newMac;
                if (idMap.TryGetValue(s, out var liveId) && desiredById.ContainsKey(s)) return liveId;
                if (creates.TryGetValue(s, out var create)) return RefPrefix + create.Key;
                // An edit's temporary ID that is not one of this plan's creates must not reach the console as a value.
                if (s.StartsWith(YamlConverter.TempIdPrefix, StringComparison.Ordinal))
                {
                    var unresolved = $"{owner}: {fieldName ?? "a field"} refers to an object from the edit that is not created by this plan.";
                    if (!doc.Errors.Contains(unresolved)) doc.Errors.Add(unresolved);
                    return val.DeepClone();
                }
                if (!desiredById.TryGetValue(s, out var target)) return val.DeepClone();
                var targetDef = ConfigCollections.Get(target.Collection);
                var targetName = ConfigState.DisplayName(targetDef, target.Object);
                var err = $"{owner} references {targetDef?.Noun ?? target.Collection} {targetName}, which is not on the console and is not created by this plan.";
                if (!doc.Errors.Contains(err)) doc.Errors.Add(err);
                return val.DeepClone();
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>ID-shaped strings in a value that map to nothing: no match, no live object, no create.</summary>
    private static IEnumerable<string> UnresolvedIds(JsonNode? node, Dictionary<string, string> idMap,
        Dictionary<string, (string Collection, JsonObject Object)> liveById, Dictionary<string, PlanOperation> creates) => node switch
        {
            JsonObject o => o.SelectMany(p => p.Key is "_id" or "id" ? [] : UnresolvedIds(p.Value, idMap, liveById, creates)),
            JsonArray a => a.SelectMany(e => UnresolvedIds(e, idMap, liveById, creates)),
            JsonValue v when v.TryGetValue<string>(out var s) && LooksLikeId(s) && !idMap.ContainsKey(s) && !liveById.ContainsKey(s) && !creates.ContainsKey(s) => [s],
            _ => [],
        };

    /// <summary>
    /// A copy with unresolved IDs removed from every list; <c>Single</c> is true when one sits where a list is not,
    /// so it cannot be removed without leaving the field without its value.
    /// </summary>
    private static (JsonNode? Node, bool Single) PruneUnresolved(JsonNode? node, Dictionary<string, string> idMap,
        Dictionary<string, (string Collection, JsonObject Object)> liveById, Dictionary<string, PlanOperation> creates)
    {
        bool Unresolved(JsonNode? n) => UnresolvedIds(n, idMap, liveById, creates).Any();
        switch (node)
        {
            case JsonArray arr:
                {
                    var copy = new JsonArray();
                    var single = false;
                    foreach (var e in arr)
                    {
                        if (e is JsonValue && Unresolved(e)) continue;
                        var (p, s) = PruneUnresolved(e, idMap, liveById, creates);
                        single |= s;
                        copy.Add(p);
                    }
                    return (copy, single);
                }
            case JsonObject obj:
                {
                    var copy = new JsonObject();
                    var single = false;
                    foreach (var (k, v) in obj)
                    {
                        var (p, s) = PruneUnresolved(v, idMap, liveById, creates);
                        single |= s;
                        copy[k] = p;
                    }
                    return (copy, single);
                }
            default:
                return (node?.DeepClone(), Unresolved(node));
        }
    }

    /// <summary>A UniFi object ID: a 24-hex ObjectId (Network 10) or a UUID (Network 11).</summary>
    private static bool LooksLikeId(string s) =>
        (s.Length == 24 && s.All(Uri.IsHexDigit)) || (s.Length == 36 && Guid.TryParse(s, out _));

    private static string FieldLabel(string field) => ChangeDescriber.LabelFor(field);

    private static JsonObject CreateBody(ConfigCollectionDef def, JsonObject desired, PlanDocument doc, string name)
    {
        var body = new JsonObject();
        foreach (var (k, v) in desired)
        {
            // UniFi's own bookkeeping IDs (Network 11's copy of a 10.x ObjectId, the cloud ID): never written.
            if (k is "_id" or "id" or "site_id" or "external_id" or ObjectMatcher.LegacyIdField || k == ConfigCollections.DeviceMetaField) continue;
            if (def.IsReadOnly(desired, k) && !(def.Write!.Allowlist?.Contains(k) ?? false)) continue;
            if (def.Write!.Allowlist != null && !def.Write.Allowlist.Contains(k)) continue;
            if (ConfigCollections.IsSecretField(def, k) && v is JsonValue sv && sv.TryGetValue<string>(out var s) && s == KeepSecret)
            {
                doc.Errors.Add($"{def.Noun} {name}: {ChangeDescriber.LabelFor(k)} is redacted in the source. Enter a value for it in the file.");
                continue;
            }
            body[k] = v?.DeepClone();
        }
        DropAnyMatchType(def, body);
        return body;
    }

    /// <summary>
    /// UniFi drops matching_target_type SPECIFIC from a firewall policy's ANY source or destination
    /// (none of the main site's ANY matches carry it, Network 11.0.97), though its own create defaults
    /// send it; sent, the create read back as "Not applied by UniFi: Destination". OBJECT stays.
    /// </summary>
    internal static void DropAnyMatchType(ConfigCollectionDef def, JsonObject body)
    {
        if (def.Key != "firewall_policy") return;
        foreach (var side in new[] { "source", "destination" })
            if (body[side] is JsonObject match && match["matching_target"]?.ToString() == "ANY"
                && match["matching_target_type"]?.ToString() == "SPECIFIC")
                match.Remove("matching_target_type");
    }

    private static JsonObject UpdateBody(ConfigCollectionDef def, JsonObject live, JsonObject desired, ObjectDiff diff, List<string> writeFields)
    {
        var changedTop = diff.Fields.Select(f => TopField(f.Path)).Distinct(StringComparer.Ordinal).ToList();
        writeFields.AddRange(changedTop);
        var write = def.Write!;

        if (write.PartialUpdate)
        {
            var partial = new JsonObject();
            foreach (var field in changedTop)
                partial[field] = desired[field]?.DeepClone() ?? (JsonNode?)EmptiedList(live, field) ?? ClearedClientText(def, live, field);
            DropAnyMatchType(def, partial);
            return partial;
        }

        // Full object: the live object with the changed fields from the desired side. v2 endpoints
        // then keep only their allowlist, since the strict ones reject anything else.
        var merged = (JsonObject)live.DeepClone();
        foreach (var field in changedTop)
        {
            if (desired.ContainsKey(field)) merged[field] = desired[field]?.DeepClone();
            else if (EmptiedList(live, field) is { } empty) merged[field] = empty;
            else merged.Remove(field);
        }
        merged.Remove("site_id");
        merged.Remove(ConfigCollections.DeviceMetaField);
        if (write.Allowlist != null)
            foreach (var key in merged.Select(p => p.Key).ToList())
                if (!write.Allowlist.Contains(key) && write.KeepOnUpdate?.Contains(key) != true) merged.Remove(key);
        DropAnyMatchType(def, merged);
        return merged;
    }

    /// <summary>
    /// An empty list for a list field the desired side leaves out: UniFi stores no empty list (it reads back missing,
    /// grounding.md 2026-10-29), so "missing" means empty, and a v1 PUT keeps a field it is not sent. Leaving it out
    /// would keep the live list (a deleted network still in a port profile's excluded networks).
    /// </summary>
    private static JsonArray? EmptiedList(JsonObject live, string field) => live[field] is JsonArray ? new JsonArray() : null;

    /// <summary>
    /// An empty string for a client's text field the desired side leaves out (a name line removed in Edit): rest/user
    /// clears with "", and refuses null with api.err.InvalidPayload.
    /// </summary>
    [NetworkOptimizer.Core.VendorSpecific("UniFi", "rest/user PUT rejects null text fields; \"\" clears them")]
    private static JsonValue? ClearedClientText(ConfigCollectionDef def, JsonObject live, string field) =>
        def.Key == "user" && live[field] is JsonValue v && v.TryGetValue<string>(out _) ? JsonValue.Create("") : null;

    /// <summary>The top-level field of a diff path ("port_overrides[port_idx=4].name" is port_overrides).</summary>
    public static string TopField(string path)
    {
        var end = path.IndexOfAny(['.', '[']);
        return end < 0 ? path : path[..end];
    }

    private static string DescribeObject(ConfigCollectionDef def, JsonObject o, ConfigIdentityContext ctx) => def.Key switch
    {
        "static_dns" => $"{o["record_type"]} {o["value"]}",
        "firewall_policy" => $"{ChangeDescriber.Value(o["action"])}, {ctx.NameOf(o["source"]?["zone_id"]?.ToString())} to {ctx.NameOf(o["destination"]?["zone_id"]?.ToString())}",
        "networkconf" => o["vlan"] != null ? $"VLAN {o["vlan"]}, {o["ip_subnet"]}" : o["ip_subnet"]?.ToString() ?? "",
        "user" => string.Join(", ", new[] { o["fixed_ip"]?.ToString() is { Length: > 0 } ip ? "Fixed IP " + ip : null, o["name"]?.ToString() is { Length: > 0 } ? "name" : null }.Where(s => s != null)),
        _ => "",
    };

    private static void AddPolicyOrder(PlanDocument doc, ConfigState desired, ConfigState live, Dictionary<string, string> idMap,
        Dictionary<string, PlanOperation> creates, ConfigIdentityContext liveCtx, PlanOptions options)
    {
        if (options.Collections != null && !options.Collections.Contains("firewall_policy")) return;
        if (!desired.Collections.ContainsKey("firewall_policy") || !live.Collections.ContainsKey("firewall_policy")) return;
        var def = ConfigCollections.Get("firewall_policy")!;

        // Only a create the plan writes: one it registered and then left out (a Threat Intelligence policy the Baseline has and
        // the console does not yet) would sit in the reorder unresolved, and the reorder would wait on it forever.
        string Map(string id) => idMap.TryGetValue(id, out var l) ? l
            : creates.TryGetValue(id, out var c) && doc.Operations.Contains(c) ? RefPrefix + c.Key : id;
        // A pair can be a zone this plan creates: named as a create's rows name it.
        var pairCtx = liveCtx.With(RefNames(creates));

        var liveOrder = ConfigDiffEngine.PolicyOrder(live);
        var onConsole = live.Get("firewall_policy").Select(ConfigState.IdOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deleted = doc.Operations.Where(o => o.Action == PlanAction.Delete && o.Collection == "firewall_policy").Select(o => o.ObjectId).ToHashSet();
        foreach (var group in desired.Get("firewall_policy").Where(p => def.IsGenerated?.Invoke(p) != true)
                     .GroupBy(p => (Src: p["source"]?["zone_id"]?.ToString() ?? "", Dst: p["destination"]?["zone_id"]?.ToString() ?? "")))
        {
            var src = Map(group.Key.Src);
            var dst = Map(group.Key.Dst);
            var desiredIds = group.OrderBy(p => p["index"] is JsonValue v && v.TryGetValue<long>(out var i) ? i : long.MaxValue)
                .Select(p => Map(ConfigState.IdOf(p))).ToList();
            var current = liveOrder.GetValueOrDefault($"{src}>{dst}", []).Where(id => !deleted.Contains(id)).ToList();
            // One the console does not have and the plan does not create (Threat Intelligence's, not re-created yet) is no order to write.
            var desiredExisting = desiredIds.Where(onConsole.Contains).ToList();
            var needs = desiredIds.Any(id => id.StartsWith(RefPrefix, StringComparison.Ordinal))
                ? desiredIds.Count > 1
                : !current.Where(desiredExisting.Contains).SequenceEqual(desiredExisting);
            if (!needs) continue;

            // Custom policies are ordered per zone pair, split into the slots before and after UniFi's
            // predefined ones; a policy keeps the slot it has in the desired state.
            var predefinedMin = live.Get("firewall_policy")
                .Where(p => def.IsGenerated?.Invoke(p) == true && p["source"]?["zone_id"]?.ToString() == src && p["destination"]?["zone_id"]?.ToString() == dst)
                .Select(p => p["index"] is JsonValue v && v.TryGetValue<long>(out var i) ? i : long.MaxValue)
                .DefaultIfEmpty(long.MaxValue).Min();
            var before = new JsonArray();
            var after = new JsonArray();
            // The slot is the desired index when there is one (a Roll Back, a restore: from a snapshot),
            // else the console's: an edited file carries no index, and without this every policy above
            // UniFi's predefined ones would be moved below them. A new one goes before them, where UniFi
            // puts a custom policy: after them it sits below Allow All Traffic and never matches.
            // A console can list one id twice (issue #1333): the first copy stands.
            var liveIndex = live.Get("firewall_policy").GroupBy(ConfigState.IdOf, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key,
                g => g.First()["index"] is JsonValue lv && lv.TryGetValue<long>(out var li) ? li : long.MaxValue, StringComparer.OrdinalIgnoreCase);
            foreach (var p in group.OrderBy(p => p["index"] is JsonValue v && v.TryGetValue<long>(out var i) ? i : long.MaxValue))
            {
                var id = Map(ConfigState.IdOf(p));
                // Only policies the console has or the plan creates: a Roll Back's snapshot can name one
                // deleted since, and UniFi refuses a reorder that lists it.
                if (!liveIndex.ContainsKey(id) && !id.StartsWith(RefPrefix, StringComparison.Ordinal)) continue;
                var idx = p["index"] is JsonValue v && v.TryGetValue<long>(out var i) ? i
                    : liveIndex.TryGetValue(id, out var li) ? li : long.MinValue;
                (idx < predefinedMin ? before : after).Add(id);
            }
            // UniFi refuses a reorder that leaves out a policy the pair still has (ShouldIncludeFirewallPolicyInBatchUpdate).
            // The reorder runs before the deletes, so a policy about to be deleted is one, and so is any the desired state
            // does not place here but the plan leaves here: one outside a Roll Back's objects, Threat Intelligence's under
            // an ID the Baseline predates. Each keeps its spot, right after the policy it follows on the console now.
            var inPair = live.Get("firewall_policy")
                .Where(p => def.IsGenerated?.Invoke(p) != true && p["source"]?["zone_id"]?.ToString() == src && p["destination"]?["zone_id"]?.ToString() == dst)
                .OrderBy(p => liveIndex.GetValueOrDefault(ConfigState.IdOf(p), long.MaxValue)).ToList();
            var listed = before.Concat(after).Select(n => n!.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool MovesOut(string id) => doc.Operations.Any(o => o.Action == PlanAction.Update && o.Collection == "firewall_policy"
                && string.Equals(o.ObjectId, id, StringComparison.OrdinalIgnoreCase) && o.Body is JsonObject b
                && (b["source"]?["zone_id"]?.ToString() is { } bs && bs != src || b["destination"]?["zone_id"]?.ToString() is { } bd && bd != dst));
            var order = inPair.Select(ConfigState.IdOf).ToList();
            foreach (var p in inPair)
            {
                var id = ConfigState.IdOf(p);
                if (listed.Contains(id) || (!deleted.Contains(id) && MovesOut(id))) continue;
                var slot = liveIndex.GetValueOrDefault(id, long.MaxValue) < predefinedMin ? before : after;
                // After the nearest policy ahead of it on the console that this slot lists; first when there is none.
                var at = 0;
                for (var k = order.IndexOf(id) - 1; k >= 0; k--)
                {
                    var prev = slot.Select(n => n!.ToString()).ToList().FindIndex(x => string.Equals(x, order[k], StringComparison.OrdinalIgnoreCase));
                    if (prev >= 0) { at = prev + 1; break; }
                }
                slot.Insert(at, id);
                listed.Add(id);
            }

            // For Review Plan: worked out on IDs, since two policies can share a name, and shown with names.
            var moves = PolicyOrderMoves.ComputeWithAdded(order, before.Concat(after).Select(n => n!.ToString()).ToList())
                .Select(m => PolicyOrderMoves.Named(m, pairCtx.NameOf)).ToList();
            doc.Operations.Add(new PlanOperation
            {
                Key = $"firewall_policy:reorder:{src}>{dst}",
                Collection = "firewall_policy",
                Action = PlanAction.Reorder,
                ObjectName = ChangeDescriber.PolicyOrderName($"{pairCtx.NameOf(src)} to {pairCtx.NameOf(dst)}"),
                Order = 7,
                SourceZoneId = src,
                DestinationZoneId = dst,
                Body = new JsonObject
                {
                    ["source_zone_id"] = src,
                    ["destination_zone_id"] = dst,
                    ["before_predefined_ids"] = before,
                    ["after_predefined_ids"] = after,
                },
                ChangeText = "Order changed",
                OrderMoves = moves.Count > 0 ? moves : null,
                NeedsGateway = true,
                // After the updates of the policies it lists: one moving into this pair is not in it until written, and UniFi
                // refuses a reorder naming it (api.err.FirewallPolicyNotFound). A lockout's update is written last, past the reorders.
                After = doc.Operations.Where(o => o.Collection == "firewall_policy" && o.Action == PlanAction.Update && o.ObjectId != null && listed.Contains(o.ObjectId))
                    .Select(o => o.Key).ToList(),
            });
        }
    }

    /// <summary>
    /// Deleting an object that is still referenced is refused unless the plan also changes every
    /// referrer (spec "Safety tiers"). Referrers are always listed.
    /// </summary>
    private static void CheckReferrers(PlanDocument doc, ConfigState live, ConfigState desired, Dictionary<string, string> idMap)
    {
        var deletes = doc.Operations.Where(o => o.Action == PlanAction.Delete && o.ObjectId != null).ToList();
        if (deletes.Count == 0) return;
        var deletedIds = deletes.Select(d => d.ObjectId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var updatesById = doc.Operations.Where(o => o.Action == PlanAction.Update && o.ObjectId != null)
            .GroupBy(o => o.ObjectId!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        // A network's firewall_zone_id mirrors zone membership: a zone write that takes the network fixes it.
        var rehomed = doc.Operations.Where(o => o.Collection == "firewall_zone" && o.Action is PlanAction.Create or PlanAction.Update)
            .SelectMany(o => o.Body?["network_ids"] as JsonArray ?? []).Select(n => n?.ToString()).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var del in deletes)
        {
            var still = new List<string>();
            foreach (var (collection, list) in live.Collections)
            {
                var def = ConfigCollections.Get(collection);
                foreach (var o in list)
                {
                    var oid = ConfigState.IdOf(o);
                    if (oid.Equals(del.ObjectId, StringComparison.OrdinalIgnoreCase) || deletedIds.Contains(oid)) continue;
                    // A reference in a field UniFi manages (Etherlighting's network colors) is UniFi's to clean up, and so
                    // is a port's exclusion of a network: UniFi adds each new network to them and takes a deleted one out.
                    if (!References(ReferencesToCheck(def, o), del.ObjectId!)) continue;
                    // The referrer is fixed when the plan's update no longer carries the reference.
                    if (updatesById.TryGetValue(oid, out var upd) && upd.Body is JsonObject body && !References(MergeForCheck(o, body), del.ObjectId!))
                        continue;
                    if (del.Collection == "firewall_zone" && collection == "networkconf" && rehomed.Contains(oid)) continue;
                    if (def?.IsGenerated?.Invoke(o) == true) continue;
                    still.Add($"{def?.Noun ?? collection} {ConfigState.DisplayName(def, o)}");
                }
            }
            del.Referrers = still;
            if (still.Count > 0)
                doc.Errors.Add($"{ConfigCollections.Get(del.Collection)?.Noun} {del.ObjectName} cannot be deleted while it is still referenced by: {string.Join(", ", still)}.");
        }
    }

    /// <summary>
    /// The part of an object whose references can block a delete: without the fields UniFi manages and cleans up itself
    /// (read-only fields, port exclusions). The Edit tab's warning uses it too, so it never names a referrer the plan skips.
    /// </summary>
    internal static JsonNode? ReferencesToCheck(ConfigCollectionDef? def, JsonObject o) => WithoutExclusions(WithoutReadOnly(def, o));

    private static JsonObject WithoutReadOnly(ConfigCollectionDef? def, JsonObject o)
    {
        if (def == null || !o.Any(p => def.IsReadOnly(o, p.Key))) return o;
        var copy = new JsonObject();
        foreach (var (k, v) in o)
            if (!def.IsReadOnly(o, k)) copy[k] = v?.DeepClone();
        return copy;
    }

    /// <summary>
    /// The object without its excluded-network lists, at any depth (a port profile's, a device port override's). UniFi
    /// removes a deleted network from them itself (AUDIT, UDR7, Network 11, 2026-10-30: the port profiles' edit on a
    /// network delete), so an exclusion never keeps a network from being deleted.
    /// </summary>
    private static JsonNode? WithoutExclusions(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.Where(p => p.Key != "excluded_networkconf_ids").Select(p => KeyValuePair.Create(p.Key, WithoutExclusions(p.Value)))),
        JsonArray a => new JsonArray(a.Select(WithoutExclusions).ToArray()),
        _ => node?.DeepClone(),
    };

    /// <summary>
    /// A copy of a list with the given IDs taken out (a WAN's Passthrough VLANs naming a network the plan deletes).
    /// Any other value is copied as is.
    /// </summary>
    private static JsonNode? WithoutIds(JsonNode? value, IReadOnlySet<string> ids) =>
        value is JsonArray arr && ids.Count > 0
            ? new JsonArray(arr.Where(e => !(e is JsonValue v && v.TryGetValue<string>(out var s) && ids.Contains(s))).Select(e => e?.DeepClone()).ToArray())
            : value?.DeepClone();

    private static JsonObject MergeForCheck(JsonObject live, JsonObject body)
    {
        var merged = (JsonObject)live.DeepClone();
        foreach (var (k, v) in body) merged[k] = v?.DeepClone();
        return merged;
    }

    private static bool References(JsonNode? node, string id) => node switch
    {
        JsonObject o => o.Any(p => p.Key is not "_id" and not "id" && References(p.Value, id)),
        JsonArray a => a.Any(e => References(e, id)),
        JsonValue v when v.TryGetValue<string>(out var s) => string.Equals(s, id, StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>The live state with the plan's writes applied (for the lockout pre-flight).</summary>
    public static ConfigState PlannedState(ConfigState live, PlanDocument doc)
    {
        var planned = live.Clone();
        foreach (var op in doc.Operations)
        {
            if (!planned.Collections.TryGetValue(op.Collection, out var list)) continue;
            switch (op.Action)
            {
                case PlanAction.Delete:
                    list.RemoveAll(o => ConfigState.IdOf(o).Equals(op.ObjectId, StringComparison.OrdinalIgnoreCase));
                    break;
                case PlanAction.Create when op.Body is JsonObject body:
                    var created = (JsonObject)body.DeepClone();
                    created["_id"] = RefPrefix + op.Key;
                    list.Add(created);
                    break;
                case PlanAction.Update when op.Body is JsonObject body:
                    var target = list.FirstOrDefault(o => ConfigState.IdOf(o).Equals(op.ObjectId, StringComparison.OrdinalIgnoreCase));
                    if (target != null)
                        foreach (var (k, v) in body) target[k] = v?.DeepClone();
                    break;
            }
        }
        foreach (var op in doc.Operations.Where(o => o.Action == PlanAction.Reorder && o.Body is JsonObject))
            ApplyPolicyOrder(planned, (JsonObject)op.Body!);
        return planned;
    }

    /// <summary>
    /// Gives a reorder's policies the order it writes, as rising indexes. Without it a new policy has no index,
    /// which the Security Audit reads as first in its pair and <see cref="ZonePaths"/> as 10000, while the
    /// console puts it where the reorder says. A policy keeps its live index when the order allows, so a plan
    /// that only appends one moves no other index.
    /// </summary>
    private static void ApplyPolicyOrder(ConfigState planned, JsonObject reorder)
    {
        var byId = planned.Get("firewall_policy").GroupBy(ConfigState.IdOf, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var slot in new[] { "before_predefined_ids", "after_predefined_ids" })
        {
            var policies = (reorder[slot] as JsonArray ?? []).Select(n => byId.GetValueOrDefault(n?.ToString() ?? "")).OfType<JsonObject>().ToList();
            static long? Index(JsonObject p) => p["index"] is JsonValue v && v.TryGetValue<long>(out var i) ? i : null;
            var firstKnown = policies.FindIndex(p => Index(p) != null);
            // New policies ahead of the first one with an index sit just below it; with none at all, at UniFi's first custom index.
            var previous = firstKnown < 0 ? 9999 : Index(policies[firstKnown])!.Value - firstKnown - 1;
            foreach (var p in policies)
            {
                var index = Index(p) is { } live && live > previous ? live : previous + 1;
                p["index"] = index;
                previous = index;
            }
        }
    }

    /// <summary>
    /// Apply order (spec, diff-engine.md): creates and updates by collection order, policy order after
    /// policies, devices after site objects, deletes in reverse after their referrers change, and
    /// anything that can cut a management path last.
    /// </summary>
    /// <summary>Re-sorts a plan after a caller changed operation order (Re-address moves the console's network last).</summary>
    internal static void Reorder(PlanDocument doc) => Order(doc);

    private static void Order(PlanDocument doc)
    {
        // Deletes go after everything, management-path updates included: those updates are what move
        // ports and devices off a profile or network the plan deletes (CheckReferrers relies on it).
        int Rank(PlanOperation o) => o.Action == PlanAction.Delete ? 3 : o.ManagementPath ? 2 : 1;
        doc.Operations = AfterTheirCreates(doc.Operations
            .OrderBy(Rank)
            .ThenBy(o => o.Action == PlanAction.Delete ? -o.Order : o.Order)
            .ThenBy(o => o.ObjectName, StringComparer.OrdinalIgnoreCase)
            .ToList());

        doc.WriteOrder.Clear();
        var step = new List<PlanOperation>();
        string? stepGroup = null;
        foreach (var op in doc.Operations)
        {
            var group = Rank(op) == 3 ? "delete" : Rank(op) == 2 ? "last" : GroupFor(op);
            if (stepGroup != null && group != stepGroup)
            {
                doc.WriteOrder.Add(Step(step, stepGroup));
                step = [];
            }
            stepGroup = group;
            step.Add(op);
        }
        if (step.Count > 0) doc.WriteOrder.Add(Step(step, stepGroup!));
        doc.WriteOrder.Add(new WriteStep { Title = "Verify", Detail = "New snapshot, compared with the plan" });
    }

    /// <summary>
    /// Moves each operation after the creates it references (a setting naming a network the plan
    /// creates), keeping the given order otherwise. Collection order alone writes settings first.
    /// </summary>
    private static List<PlanOperation> AfterTheirCreates(List<PlanOperation> ops)
    {
        var byKey = ops.ToDictionary(o => o.Key, StringComparer.Ordinal);
        // A body naming a create, or an update of an object this plan creates (a new WLAN's WPA3 step).
        var needs = ops.ToDictionary(o => o.Key, o => RefsIn(o.Body)
            .Concat(o.ObjectId is { } id && id.StartsWith(RefPrefix, StringComparison.Ordinal) ? [id[RefPrefix.Length..]] : [])
            .Concat(o.After)
            .Where(k => k != o.Key && byKey.ContainsKey(k)).ToHashSet(), StringComparer.Ordinal);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<PlanOperation>(ops.Count);
        var pending = new List<PlanOperation>(ops);
        while (pending.Count > 0)
        {
            var next = pending.FirstOrDefault(o => needs[o.Key].All(placed.Contains)) ?? pending[0];
            pending.Remove(next);
            placed.Add(next.Key);
            result.Add(next);
        }
        return result;
    }

    /// <summary>
    /// With deletes off, a live object the source lacks stays, so the references to it stay too: a kept network keeps
    /// its zone and its tagged ports. Without this the plan strips it from Internal, which UniFi refuses
    /// (api.err.NetworkCantBeRemovedFromDefaultZone), and untags it everywhere though it still exists.
    /// </summary>
    internal static void KeepReferencesToKeptObjects(Dictionary<string, MatchResult> matches)
    {
        var kept = matches.Values
            .SelectMany(m => m.Pairs.Where(p => p.Left == null && p.Right != null).Select(p => ConfigState.IdOf(p.Right!)))
            .Where(id => id.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (kept.Count == 0) return;
        foreach (var p in matches.Values.SelectMany(m => m.Pairs).Where(p => p.Left != null && p.Right != null))
            AddBack(p.Left!, p.Right!, kept);
    }

    /// <summary>
    /// A Fabric object this plan leaves in place keeps every reference to it, as a kept object does. A list the source
    /// lacks altogether gains it too: a port profile with no exclusions before the Fabric pushed a network excludes it
    /// now, and dropping that would tag the network on the profile's ports.
    /// </summary>
    internal static void KeepReferencesToFabricObjects(Dictionary<string, MatchResult> matches)
    {
        var kept = matches.Values
            .SelectMany(m => m.Pairs.Where(p => p.Left == null && p.Right != null && ConfigCollections.FabricTemplate(p.Right) != null)
                .Select(p => ConfigState.IdOf(p.Right!)))
            .Where(id => id.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (kept.Count == 0) return;
        foreach (var p in matches.Values.SelectMany(m => m.Pairs).Where(p => p.Left != null && p.Right != null))
            AddBack(p.Left!, p.Right!, kept, fillAbsent: true);
    }

    /// <summary>
    /// A note about one object, "{Noun} {name}: {rest}", noted once. <paramref name="pluralRest"/> is the same note for
    /// several objects, which <see cref="JoinObjectNotes"/> uses. Unwritable: also a reason the plan may be empty.
    /// </summary>
    private static void AddObjectNote(PlanDocument doc, ConfigCollectionDef def, string name, string rest, string pluralRest, bool unwritable = false)
    {
        var text = $"{def.Noun} {name}: {rest}";
        if (doc.Notes.Contains(text)) return;
        doc.Notes.Add(text);
        if (unwritable) doc.Unwritable.Add(text);
        doc.ObjectNotes.Add(new ObjectNote(text, def.DisplayName, name, pluralRest));
    }

    /// <summary>
    /// Objects of one collection with the same note share one row, "Networks IoT, Home: {pluralRest}", at the first
    /// one's place in <see cref="PlanDocument.Notes"/> and <see cref="PlanDocument.Unwritable"/>.
    /// </summary>
    internal static void JoinObjectNotes(PlanDocument doc)
    {
        foreach (var group in doc.ObjectNotes.GroupBy(n => (n.Collection, n.PluralRest)).Where(g => g.Count() > 1))
        {
            var texts = group.Select(n => n.Text).ToHashSet();
            var joined = $"{group.Key.Collection} {string.Join(", ", group.Select(n => n.Name))}: {group.Key.PluralRest}";
            foreach (var list in new[] { doc.Notes, doc.Unwritable })
            {
                var at = list.FindIndex(texts.Contains);
                if (at < 0) continue;
                list.RemoveAll(texts.Contains);
                list.Insert(at, joined);
            }
        }
    }

    /// <summary>A change the console will not take (a Fabric's object): noted once, and kept as a reason the plan may be empty.</summary>
    private static void AddUnwritable(PlanDocument doc, string note)
    {
        if (doc.Notes.Contains(note)) return;
        doc.Notes.Add(note);
        doc.Unwritable.Add(note);
    }

    /// <summary>
    /// Puts kept IDs back into the desired lists that held them live (port lists matched by port_idx). With
    /// <paramref name="fillAbsent"/>, a list the desired side lacks (or holds as null) is created with just the kept IDs.
    /// </summary>
    private static void AddBack(JsonNode desired, JsonNode live, HashSet<string> kept, bool fillAbsent = false)
    {
        switch (desired, live)
        {
            case (JsonObject d, JsonObject l):
                foreach (var (k, lv) in l)
                {
                    if (lv == null) continue;
                    if (d[k] is { } dv) AddBack(dv, lv, kept, fillAbsent);
                    else if (fillAbsent && lv is JsonArray la && la.All(n => n is JsonValue)
                             && la.Select(n => n?.ToString()).OfType<string>().Where(kept.Contains).ToList() is { Count: > 0 } ids)
                        d[k] = new JsonArray(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
                }
                break;
            case (JsonArray d, JsonArray l) when l.All(n => n is JsonValue):
                var have = d.Select(n => n?.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var id in l.Select(n => n?.ToString()).OfType<string>().Where(kept.Contains).Where(id => !have.Contains(id)).ToList())
                    d.Add(id);
                break;
            case (JsonArray d, JsonArray l):
                for (var i = 0; i < l.Count; i++)
                {
                    if (l[i] is not JsonObject lo) continue;
                    var idx = lo["port_idx"]?.ToString();
                    var match = idx != null
                        ? d.OfType<JsonObject>().FirstOrDefault(o => o["port_idx"]?.ToString() == idx)
                        : i < d.Count ? d[i] as JsonObject : null;
                    if (match != null) AddBack(match, lo, kept, fillAbsent);
                }
                break;
        }
    }

    /// <summary>
    /// A zone that gives up a network writes after the zone that takes it. UniFi refuses to leave a
    /// network in no zone (api.err.NetworkCantBeRemovedFromDefaultZone), so the name order is not safe.
    /// </summary>
    private static void ZoneMovesAfterTheirTarget(PlanDocument doc, ConfigState live)
    {
        static HashSet<string> Ids(JsonNode? node) =>
            (node?["network_ids"] as JsonArray ?? []).Select(n => n?.ToString()).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

        var zones = doc.Operations.Where(o => o.Collection == "firewall_zone" && o.Action != PlanAction.Delete && o.Body?["network_ids"] is JsonArray).ToList();
        // UniFi keeps a deleted network's ID in its zone, and refuses to drop it while the network exists: the zone
        // update that drops it writes after the delete.
        var networkDeletes = doc.Operations.Where(o => o.Collection == "networkconf" && o.Action == PlanAction.Delete && o.ObjectId != null)
            .ToDictionary(o => o.ObjectId!, o => o.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var op in zones.Where(o => o.Action == PlanAction.Update))
        {
            var liveZone = live.Get("firewall_zone").FirstOrDefault(z => ConfigState.IdOf(z).Equals(op.ObjectId, StringComparison.OrdinalIgnoreCase));
            var given = Ids(liveZone);
            given.ExceptWith(Ids(op.Body));
            if (given.Count == 0) continue;
            op.After.AddRange(zones.Where(t => t != op && Ids(t.Body).Overlaps(given)).Select(t => t.Key).Except(op.After));
            op.After.AddRange(given.Where(networkDeletes.ContainsKey).Select(id => networkDeletes[id]).Except(op.After));
            // Only clearing out deleted networks: the networks are gone either way, so a refusal is reported, never fatal.
            var taken = Ids(op.Body);
            taken.ExceptWith(Ids(liveZone));
            if (taken.Count == 0 && given.All(networkDeletes.ContainsKey)) op.ContinueOnError = true;
        }
    }

    /// <summary>
    /// A zone the plan deletes (a Roll Back of Set Up Zones) takes Network Optimizer's own policies in it with it:
    /// Threat Intelligence writes one per zone, the plan never writes them otherwise, and the zone cannot go while they
    /// name it. They are deleted before the zone; Threat Intelligence rewrites its policies for the zones left once the
    /// plan applies (PlanCoordinator.ZonesChanged).
    /// </summary>
    private static void OwnedPoliciesGoWithTheirZone(PlanDocument doc, ConfigState live, ConfigIdentityContext liveCtx)
    {
        var zones = doc.Operations.Where(o => o.Collection == "firewall_zone" && o.Action == PlanAction.Delete && o.ObjectId != null)
            .Select(o => o.ObjectId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (zones.Count == 0) return;
        var def = ConfigCollections.Get("firewall_policy")!;
        var deleting = doc.Operations.Where(o => o.Action == PlanAction.Delete && o.Collection == def.Key && o.ObjectId != null)
            .Select(o => o.ObjectId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var policy in live.Get(def.Key))
        {
            var id = ConfigState.IdOf(policy);
            if (ConfigCollections.OwnedBy(def, policy) is not { } owner || deleting.Contains(id)) continue;
            if (!zones.Contains(policy["source"]?["zone_id"]?.ToString() ?? "") && !zones.Contains(policy["destination"]?["zone_id"]?.ToString() ?? "")) continue;
            var name = ConfigState.DisplayName(def, policy);
            doc.Operations.Add(new PlanOperation
            {
                Key = OpKey(def, PlanAction.Delete, name, id),
                Collection = def.Key,
                Action = PlanAction.Delete,
                ObjectId = id,
                ObjectName = name,
                Order = def.Order,
                ChangeText = DescribeObject(def, policy, liveCtx),
                // Direct: the zone's own delete is the acknowledgement, and the owner rewrites these anyway.
                Tier = PlanTiers.Direct,
                Reasons = [$"In a zone this plan deletes; {owner} rewrites its policies for the zones left"],
                NeedsGateway = def.Write!.NeedsGateway,
            });
        }
    }

    /// <summary>
    /// A plan that moves networks between zones writes every policy after every zone write: the zone write pauses each
    /// policy naming a network it moves and strips that network (UDR7, Network 11, 2026-10-30), so a policy written
    /// first is undone. Holds for any such plan: Set Up Zones, its Roll Back (which moves the networks back), an edit.
    /// A policy update naming a moved network also verifies enabled and both sides, which that zone write changes.
    /// </summary>
    private static void PolicyWritesAfterZoneMoves(PlanDocument doc, ConfigState live)
    {
        static HashSet<string> Ids(JsonNode? node) =>
            (node?["network_ids"] as JsonArray ?? []).Select(n => n?.ToString()).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

        var liveZones = live.Get("firewall_zone").ToDictionary(ConfigState.IdOf, StringComparer.OrdinalIgnoreCase);
        var moved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var zoneKeys = new List<string>();
        foreach (var op in doc.Operations.Where(o => o.Collection == "firewall_zone" && o.Action is PlanAction.Create or PlanAction.Update && o.Body?["network_ids"] is JsonArray))
        {
            var added = Ids(op.Body);
            if (op.ObjectId != null && liveZones.TryGetValue(op.ObjectId, out var was)) added.ExceptWith(Ids(was));
            if (added.Count == 0) continue;
            moved.UnionWith(added);
            zoneKeys.Add(op.Key);
        }
        if (zoneKeys.Count == 0) return;

        var livePolicies = live.Get("firewall_policy").GroupBy(ConfigState.IdOf, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        bool NamesMoved(JsonNode? policy) => policy != null && (Ids(policy["source"]).Overlaps(moved) || Ids(policy["destination"]).Overlaps(moved));
        foreach (var op in doc.Operations.Where(o => o.Collection == "firewall_policy" && o.Action is PlanAction.Create or PlanAction.Update))
        {
            op.After.AddRange(zoneKeys.Except(op.After));
            if (op.Action != PlanAction.Update || op.Body is not JsonObject body) continue;
            if (!NamesMoved(body) && !(op.ObjectId != null && NamesMoved(livePolicies.GetValueOrDefault(op.ObjectId)))) continue;
            foreach (var field in new[] { "enabled", "source", "destination" })
                if (!op.WriteFields.Contains(field) && body.ContainsKey(field)) op.WriteFields.Add(field);
        }
    }

    private static IEnumerable<string> RefsIn(JsonNode? node) => node switch
    {
        JsonObject o => o.SelectMany(p => RefsIn(p.Value)),
        JsonArray a => a.SelectMany(RefsIn),
        JsonValue v when v.TryGetValue<string>(out var s) && s.StartsWith(RefPrefix, StringComparison.Ordinal) => [s[RefPrefix.Length..]],
        _ => [],
    };

    private static string GroupFor(PlanOperation op) => op.Order switch
    {
        <= 2 => "base",
        <= 5 => op.Collection == "wlanconf" ? "wlan" : "base",
        <= 7 => "firewall",
        9 => "clients",
        10 => "devices",
        _ => "routes",
    };

    private static WriteStep Step(List<PlanOperation> ops, string group)
    {
        var gateway = ops.Any(o => o.NeedsGateway || o.ProvisionsGateway) ? "One gateway provision" : null;
        var detail = group switch
        {
            "last" => "Management path: changes that can cut a device off",
            "delete" => "Deletes, after their referrers change",
            "firewall" => gateway ?? "Firewall",
            "devices" => "Devices re-provision",
            "base" => gateway ?? "No dependencies",
            _ => gateway ?? "",
        };
        var groups = ops.GroupBy(o => o.Collection)
            .Select(g => new WriteStepGroup { Collection = ConfigCollections.Get(g.Key)?.DisplayName ?? g.Key, Names = g.Select(o => o.ObjectName).ToList() })
            .ToList();
        return new WriteStep
        {
            Title = string.Join(", ", groups.Select(g => g.Collection)),
            Detail = detail,
            OperationKeys = ops.Select(o => o.Key).ToList(),
            Groups = groups,
        };
    }
}
