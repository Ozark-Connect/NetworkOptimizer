using System.Text.Json.Nodes;
using NetworkOptimizer.Core;

namespace NetworkOptimizer.Web.Services.ChangeControl;

/// <summary>
/// A NAT rule's rule_index. UniFi Network stores a rule created without one as null, and Network 11.2 then fails to read
/// the whole NAT list (HTTP 500). UniFi's own NAT form numbers a new rule after the highest index (0 for the first).
/// </summary>
[VendorSpecific("UniFi", "nat rule_index: the client numbers a new rule; a null index breaks the Network 11.2 NAT read")]
public static class NatRuleOrder
{
    public const string Field = "rule_index";

    /// <summary>The index a new rule takes: one past the highest, or 0 when no rule has one.</summary>
    public static int Next(IEnumerable<JsonObject> rules)
    {
        var indexes = rules.Select(Index).Where(i => i != null).Select(i => i!.Value).ToList();
        return indexes.Count == 0 ? 0 : indexes.Max() + 1;
    }

    /// <summary>The rule's index, or null when it has none.</summary>
    public static int? Index(JsonObject rule) =>
        int.TryParse(rule[Field]?.ToString(), out var i) ? i : null;

    /// <summary>
    /// Numbers each NAT create in the plan after the live rules, in plan order. Every create path (Fix it for me,
    /// a Template, Migrate / Restore) builds its body from the write allowlist, which carries no index.
    /// </summary>
    public static void NumberCreates(PlanDocument doc, ConfigState live)
    {
        var next = Next(live.Get("nat"));
        foreach (var op in doc.Operations.Where(o => o.Collection == "nat" && o.Action == PlanAction.Create))
            if (op.Body is JsonObject body)
                body[Field] = next++;
    }

    /// <summary>
    /// DNS redirect DNAT rules with no index, disabled ones too (Network 11.2 fails on any). UniFi's own form always
    /// writes one, so these came through the API; each redirect matches only its own Network, so numbering it after the
    /// others changes nothing it matches.
    /// </summary>
    public static List<JsonObject> UnnumberedRedirects(ConfigState live) =>
        live.Collections.ContainsKey("nat")
            ? live.Get("nat").Where(r => Index(r) == null && r["is_predefined"]?.ToString() != "true"
                && r["in_interface"]?.ToString() is { Length: > 0 } && LockoutChecker.RedirectsDns(live, AsEnabled(r))).ToList()
            : [];

    private static JsonObject AsEnabled(JsonObject rule)
    {
        var copy = (JsonObject)rule.DeepClone();
        copy["enabled"] = true;
        return copy;
    }

    /// <summary>The update body that gives a rule its index: the rule as the write allowlist sends it, plus the index.</summary>
    public static JsonObject NumberedBody(ConfigCollectionDef def, JsonObject rule, int index)
    {
        var body = new JsonObject();
        foreach (var (k, v) in rule)
            if (def.Write?.Allowlist?.Contains(k) != false) body[k] = v?.DeepClone();
        body[Field] = index;
        return body;
    }
}
