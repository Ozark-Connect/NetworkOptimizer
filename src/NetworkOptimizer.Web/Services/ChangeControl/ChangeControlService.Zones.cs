using System.Text.Json.Nodes;
using NetworkOptimizer.Storage.Models;

namespace NetworkOptimizer.Web.Services.ChangeControl;

/// <summary>The user's choices on the Set Up Zones board.</summary>
public sealed class ZoneChoices
{
    public string Mode { get; init; } = ZoneSetup.TrustMode;
    public Dictionary<string, string> Moves { get; init; } = [];
    public List<string> AddedZones { get; init; } = [];
    public Dictionary<string, bool> Exceptions { get; init; } = [];

    /// <summary>Emptied zones to keep (by ID); the rest are deleted.</summary>
    public List<string> KeepZones { get; init; } = [];

    /// <summary>Zone key to the name given on the board.</summary>
    public Dictionary<string, string> Names { get; init; } = [];
}

public sealed partial class ChangeControlService
{
    /// <summary>
    /// This install's address and ports, for a Servers zone that holds it. Default site only: a managed site's
    /// subnets can repeat the local LAN's, so the address alone does not say the install sits there.
    /// </summary>
    private SelfEndpoint? Self => _configuration == null || !_site.IsDefault ? null : SelfEndpoint.From(_configuration);

    private async Task<(ZoneSetupView Board, ConfigState Live, List<NetworkOptimizer.Audit.Models.NetworkInfo> Networks)> ZoneBoardAsync(ZoneChoices choices, CancellationToken ct)
    {
        var live = await Engine.ReadLiveCheckedAsync(ct);
        var networks = Engine.Evaluator == null ? null : await Engine.Evaluator.GetNetworksAsync(_site.Slug, live, ct);
        if (networks == null) throw new InvalidOperationException("The Security Audit could not read this site's networks. Check the UniFi Console connection.");
        return (ZoneSetup.Build(live, networks, choices.Mode, choices.Moves, choices.AddedZones, choices.Exceptions, choices.KeepZones, choices.Names), live, networks);
    }

    public async Task<ZoneSetupView> GetZoneSetupAsync(ZoneChoices choices, bool runChecks, CancellationToken cancellationToken = default)
    {
        var (board, live, networks) = await ZoneBoardAsync(choices, cancellationToken);
        if (!board.LegacyFirewall
            && await Engine.Repositories.UseAsync((r, c) => r.GetLatestSnapshotWithAsync("firewallrule", c), cancellationToken) is { } legacy)
        {
            board.LegacySnapshotId = legacy.Id;
            board.LegacySnapshotLabel = Local(legacy.TakenAt).ToString(ViewerFormat.DateTime, DisplayFormat.Culture);
        }
        if (runChecks && !board.LegacyFirewall && Engine.Evaluator != null)
        {
            var impact = await Engine.Evaluator.RunImpactAsync(_site.Slug, live,
                ZoneSetup.Desired(live, board, await ClientNetworksAsync(cancellationToken), Self), cancellationToken);
            (board.Checks, var pass) = ZoneSetup.Checks(board, networks, impact);
            board.ChecksPass = pass;
        }
        return board;
    }

    public async Task<int> BuildZonePlanAsync(ZoneChoices choices, int? replaces = null, CancellationToken cancellationToken = default)
    {
        var (board, live, networks) = await ZoneBoardAsync(choices, cancellationToken);
        if (board.LegacyFirewall)
            throw new InvalidOperationException("This site still runs the legacy firewall. Zones need the zone-based firewall first.");
        var zonePlan = ZoneSetup.Plan(live, board, await Plans.InformAddressesAsync(cancellationToken), await ClientNetworksAsync(cancellationToken), Self);
        var desired = zonePlan.Desired;
        var impact = Engine.Evaluator == null ? null : await Engine.Evaluator.RunImpactAsync(_site.Slug, live, desired, cancellationToken);
        var (checks, pass) = ZoneSetup.Checks(board, networks, impact);
        var plan = await Plans.CreateAsync(ConfigPlanKind.Zones, $"Set up zones on {await SiteNameAsync(cancellationToken)}",
            choices.Mode == ZoneSetup.PurposeMode ? "Zones by purpose" : "Zones by trust level", null, null, desired, ZoneSetup.Options(), Actor, cancellationToken,
            doc =>
            {
                AfterZoneWrites(doc, zonePlan.Rehomed);
                var deleted = board.Zones.Where(z => z.Delete).Select(z => z.ExistingId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var op in doc.Operations.Where(o => o.Collection == "firewall_zone" && o.Action == PlanAction.Delete && o.ObjectId != null && deleted.Contains(o.ObjectId)))
                    op.Reasons = ["No networks left after the move"];
                // A covered exception gets the plan's own "not added" note instead.
                foreach (var e in board.Exceptions.Where(e => e.Enabled && e.CoveredBy == null)) doc.Notes.Add($"Exception: {e.Name} ({e.FromTo}). {e.Why}.");
                doc.Notes.AddRange(zonePlan.Notes);
                foreach (var c in checks.Where(c => c.Level != "ok")) doc.Notes.Add($"Security Audit check: {c.Label}: {c.Status}.");
                doc.Context["zone_checks"] = pass ? "pass" : "fail";
            });
        if (replaces is { } earlier) await Plans.SupersedeAsync(earlier, plan, cancellationToken);
        return plan.Id;
    }

    /// <summary>
    /// Each client's network, which the config copy of clients leaves out (it is telemetry): a client policy's source
    /// follows its clients' network when it moves. Empty when the read fails; the plan then notes those policies instead.
    /// </summary>
    private async Task<Dictionary<string, string>> ClientNetworksAsync(CancellationToken ct)
    {
        var users = await Engine.Api.SendAsync(NetworkOptimizer.UniFi.UniFiApiScope.SiteV1, HttpMethod.Get, "rest/user", null, ct);
        if (!users.IsSuccess || ConfigSnapshotReader.ExtractList(users.Body) is not { } list) return [];
        var connected = await Engine.Api.SendAsync(NetworkOptimizer.UniFi.UniFiApiScope.SiteV1, HttpMethod.Get, "stat/sta", null, ct);
        return ClientNetworks(list, connected.IsSuccess ? ConfigSnapshotReader.ExtractList(connected.Body) : null);
    }

    /// <summary>
    /// Client MAC to its network: the last one it connected on, or an offline client's virtual network override. UniFi can
    /// keep another network as the last one for a client with an override.
    /// </summary>
    /// <param name="connected">The connected clients, or null when unknown, which leaves every client on its last network.</param>
    [NetworkOptimizer.Core.VendorSpecific("UniFi", "rest/user last_connection_network_id, virtual_network_override_enabled, virtual_network_override_id")]
    internal static Dictionary<string, string> ClientNetworks(IEnumerable<JsonObject> users, IEnumerable<JsonObject>? connected)
    {
        var online = connected?.Select(c => c["mac"]?.ToString()).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in users)
        {
            if (u["mac"]?.ToString() is not { Length: > 0 } mac) continue;
            var over = online != null && !online.Contains(mac) ? OverrideNetworkId(u) : null;
            if ((over ?? u["last_connection_network_id"]?.ToString()) is { Length: > 0 } network) result.TryAdd(mac, network);
        }
        return result;
    }

    /// <summary>The network a client's virtual network override puts it on, or null when it has none.</summary>
    private static string? OverrideNetworkId(JsonObject user) =>
        Readdressing.IsTrue(user["virtual_network_override_enabled"]) && user["virtual_network_override_id"]?.ToString() is { Length: > 0 } id ? id : null;

    /// <summary>
    /// A re-homed update verifies its enabled flag and both sides. PlanBuilder already orders every policy write after
    /// the zone writes and verifies policies naming a moved network; this adds the ones moved for their clients or
    /// addresses, which UniFi leaves alone but the plan re-writes whole.
    /// </summary>
    internal static void AfterZoneWrites(PlanDocument doc, IReadOnlySet<string> rehomed)
    {
        foreach (var op in doc.Operations.Where(o => o.Collection == "firewall_policy" && o.Action == PlanAction.Update && o.ObjectId != null && rehomed.Contains(o.ObjectId)))
            foreach (var field in new[] { "enabled", "source", "destination" })
                if (!op.WriteFields.Contains(field) && op.Body is JsonObject body && body.ContainsKey(field)) op.WriteFields.Add(field);
    }

    public async Task<int> BuildLegacyTranslationAsync(int snapshotId, CancellationToken cancellationToken = default)
    {
        var state = await Engine.LoadSnapshotStateAsync(snapshotId, cancellationToken)
            ?? throw new InvalidOperationException("That snapshot is not available.");
        var snap = await Engine.Repositories.UseAsync((r, c) => r.GetSnapshotAsync(snapshotId, c), cancellationToken);
        var live = await Engine.ReadLiveCheckedAsync(cancellationToken);
        if (!LegacyFirewallTranslator.Applies(state, live))
            throw new InvalidOperationException("Translation needs a snapshot with legacy rules and a site on the zone-based firewall.");

        // Firewall only, nothing deleted: policies UniFi's own move created stay, and same-named ones are updated.
        var translation = LegacyFirewallTranslator.Translate(state, live, deleteMissing: false);
        var label = await StoredTimeAsync(snap!.TakenAt, cancellationToken);
        var plan = await Plans.CreateAsync(ConfigPlanKind.Zones, $"Translate legacy firewall rules ({label}) on {await SiteNameAsync(cancellationToken)}",
            $"Snapshot, {label}", snapshotId, null, translation.Desired,
            new PlanOptions { Collections = new HashSet<string> { "firewall_zone", "firewall_policy", "firewallgroup" }, DeleteMissing = false },
            Actor, cancellationToken, doc => AddTranslation(doc, translation), impactBefore: state);
        return plan.Id;
    }
}
