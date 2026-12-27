using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.Web.Services.ChangeControl;

public sealed partial class ChangeControlService
{
    public async Task<int> BuildAuditFixPlanAsync(string issueType, string? target = null, CancellationToken cancellationToken = default)
    {
        // Intrusion Prevention is a setting, not a firewall rule: it needs neither the zone-based firewall nor NAT.
        if (IpsFixes.Types.Contains(issueType))
            return await BuildIpsFixPlanAsync(issueType, target, cancellationToken);
        if (issueType == ModemAccessFix.Type)
            return await BuildModemAccessFixPlanAsync(target, cancellationToken);
        if (issueType == GuestWifiFix.Type)
            return await BuildGuestWifiFixPlanAsync(target, cancellationToken);
        if (!DnsFixes.Types.Contains(issueType))
            throw new InvalidOperationException("Network Optimizer cannot fix this finding for you yet.");
        // Read again now: the finding on screen can be older than the config.
        var live = await Engine.ReadLiveCheckedAsync(cancellationToken);
        if (ZoneSetup.IsLegacy(live))
            throw new InvalidOperationException("This site still runs the legacy firewall. Fix it for me needs the zone-based firewall.");
        if (DnsFixes.Unreadable(live) is { } unreadable)
            throw new InvalidOperationException(unreadable);
        bool allowGuestPublicDns;
        DnsCheckExclusions exclusions;
        using (var scope = _scopes.CreateScope())
        {
            var settings = scope.ServiceProvider.GetRequiredService<ISystemSettingsService>();
            allowGuestPublicDns = await settings.GetAsync(_site.Slug, AuditOptions.AllowGuestPublicDnsKey) is { } value
                && value.Equals("true", StringComparison.OrdinalIgnoreCase);
            exclusions = await DnsCheckExclusions.LoadAsync(key => settings.GetAsync(_site.Slug, key));
        }
        var fix = DnsFixes.Build(live, issueType, allowGuestPublicDns: allowGuestPublicDns, exclusions: exclusions)
            ?? throw new InvalidOperationException("Nothing to fix: every network this can cover is covered, or the fix needs a choice only you can make.");
        var plan = await Plans.CreateAsync(ConfigPlanKind.AuditFix, $"{fix.Title} on {await SiteNameAsync(cancellationToken)}", fix.Title, null, null,
            fix.Desired, new PlanOptions { Collections = new HashSet<string> { "firewall_policy", "nat", "firewallgroup" }, DeleteMissing = false },
            Actor, cancellationToken, doc => doc.Notes.AddRange(fix.Notes));
        return plan.Id;
    }

    /// <summary>Fix it for me for an Open guest Wi-Fi network: a plan that changes only that network's security.</summary>
    private async Task<int> BuildGuestWifiFixPlanAsync(string? wlanId, CancellationToken cancellationToken)
    {
        var live = await Engine.ReadLiveCheckedAsync(cancellationToken);
        if (!live.Collections.ContainsKey("wlanconf"))
            throw new InvalidOperationException("Could not read the Wi-Fi networks from the UniFi Console.");
        var desired = GuestWifiFix.Build(live, wlanId);
        var plan = await Plans.CreateAsync(ConfigPlanKind.AuditFix, $"{GuestWifiFix.Title} on {await SiteNameAsync(cancellationToken)}", GuestWifiFix.Title,
            null, null, desired, new PlanOptions
            {
                Collections = new HashSet<string> { "wlanconf" },
                OnlyObjects = new HashSet<(string, string)> { ("wlanconf", wlanId!) },
                DeleteMissing = false,
            },
            Actor, cancellationToken);
        return plan.Id;
    }

    /// <summary>
    /// Fix it for me for a modem's exposed management: Block policies for its address, with an Allow for each host
    /// that monitors it. A failed read refuses the plan, since a block built without those hosts stops monitoring.
    /// </summary>
    private async Task<int> BuildModemAccessFixPlanAsync(string? address, CancellationToken cancellationToken)
    {
        var live = await Engine.ReadLiveCheckedAsync(cancellationToken);
        if (ZoneSetup.IsLegacy(live))
            throw new InvalidOperationException("This site still runs the legacy firewall. Fix it for me needs the zone-based firewall.");
        if (DnsFixes.Unreadable(live) is { } unreadable)
            throw new InvalidOperationException(unreadable);
        var devices = await Engine.Api.SendAsync(UniFiApiScope.SiteV1, HttpMethod.Get, "stat/device", null, cancellationToken);
        var groups = await Engine.Api.SendAsync(UniFiApiScope.SiteV1, HttpMethod.Get, "rest/firewallgroup", null, cancellationToken);
        // The fix goes above a device's own Allow, which only the client lists can place on a network.
        var clients = await Engine.Api.SendAsync(UniFiApiScope.SiteV1, HttpMethod.Get, "stat/sta", null, cancellationToken);
        var history = await Engine.Api.SendAsync(UniFiApiScope.SiteV2, HttpMethod.Get, "clients/history?withinHours=720", null, cancellationToken);
        if (devices.Status != 200 || groups.Status != 200 || clients.Status != 200 || history.Status != 200)
            throw new InvalidOperationException("The plan could not be built. Check the UniFi Console connection and try again.");
        ModemAccessFix.Equipment equipment;
        using (var doc = JsonDocument.Parse(devices.Body))
        using (var groupsDoc = JsonDocument.Parse(groups.Body))
        using (var clientsDoc = JsonDocument.Parse(clients.Body))
        using (var historyDoc = JsonDocument.Parse(history.Body))
        using (var scope = _scopes.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<SiteContextService>().OverrideSite(_site.Slug);
            var reader = scope.ServiceProvider.GetRequiredService<AuditEquipmentReader>();
            var overrides = await scope.ServiceProvider.GetRequiredService<ISystemSettingsService>()
                .GetAsync(_site.Slug, AuditOptions.NetworkPurposeOverridesKey);
            var modems = ModemAccessFix.WithAudited(await reader.GetModemAddressesAsync(), address);
            equipment = new ModemAccessFix.Equipment(modems, ModemAccessAnalyzer.UniFiModemsOf(doc.RootElement),
                await reader.GetManagementHostsAsync(),
                string.IsNullOrEmpty(overrides) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(overrides),
                groupsDoc.RootElement.UnwrapDataArray().Select(g => g.Deserialize<UniFiFirewallGroup>()).OfType<UniFiFirewallGroup>().ToList(),
                Audit.Models.KnownClient.Index(clientsDoc.RootElement.UnwrapDataArray().Select(c => c.Deserialize<UniFiClientResponse>()).OfType<UniFiClientResponse>(),
                    historyDoc.RootElement.UnwrapDataArray().Select(c => c.Deserialize<UniFiClientDetailResponse>()).OfType<UniFiClientDetailResponse>()),
                // Cloned: the document is disposed before the fix reads it.
                doc.RootElement.Clone());
        }
        var fix = ModemAccessFix.Build(live, address, equipment)
            ?? throw new InvalidOperationException("Nothing to fix: no untrusted network can reach this address now. Run the audit again.");
        var plan = await Plans.CreateAsync(ConfigPlanKind.AuditFix, $"{ModemAccessFix.Title} on {await SiteNameAsync(cancellationToken)}", ModemAccessFix.Title,
            null, null, fix.Desired, new PlanOptions { Collections = new HashSet<string> { "firewall_policy" }, DeleteMissing = false },
            Actor, cancellationToken, doc => doc.Notes.AddRange(fix.Notes));
        return plan.Id;
    }

    /// <summary>
    /// Fix it for me for an Intrusion Prevention finding: a plan that changes only the <c>ips</c> setting. Off reads the
    /// console's turn-on defaults first; a failed or unexpected read refuses the plan rather than guess a category list.
    /// </summary>
    private async Task<int> BuildIpsFixPlanAsync(string issueType, string? networkId, CancellationToken cancellationToken)
    {
        var live = await Engine.ReadLiveCheckedAsync(cancellationToken);
        JsonNode? defaults = null;
        if (issueType == Audit.IssueTypes.IpsOff)
        {
            var response = await Engine.Api.SendAsync(UniFiApiScope.SiteV2, HttpMethod.Get, IpsFixes.DefaultsPath, null, cancellationToken);
            defaults = response.Status == 200 ? ParseOrNull(response.Body) : null;
            if (defaults == null)
                _logger.LogWarning("Intrusion Prevention defaults read failed (HTTP {Status}); Fix it for me refused", response.Status);
        }
        IntrusionPreventionGateway? gateway = null;
        if (issueType == Audit.IssueTypes.IpsNetworkExcluded)
        {
            var devices = await Engine.Api.SendAsync(UniFiApiScope.SiteV1, HttpMethod.Get, "stat/device", null, cancellationToken);
            if (devices.Status == 200 && ParseDocumentOrNull(devices.Body) is { } doc)
                using (doc)
                    gateway = IntrusionPreventionAnalyzer.ReadGateway(doc.RootElement, "Gateway");
        }

        var fix = IpsFixes.Build(live, issueType, networkId, defaults, gateway);
        var plan = await Plans.CreateAsync(ConfigPlanKind.AuditFix, $"{fix.Title} on {await SiteNameAsync(cancellationToken)}", fix.Title, null, null,
            fix.Desired, new PlanOptions
            {
                Collections = new HashSet<string> { "setting" },
                OnlyObjects = new HashSet<(string, string)> { ("setting", fix.SettingId) },
                DeleteMissing = false,
            },
            Actor, cancellationToken, doc => doc.Notes.AddRange(fix.Notes));
        return plan.Id;

        static JsonNode? ParseOrNull(string body)
        {
            try { return JsonNode.Parse(body); }
            catch (JsonException) { return null; }
        }

        static JsonDocument? ParseDocumentOrNull(string body)
        {
            try { return JsonDocument.Parse(body); }
            catch (JsonException) { return null; }
        }
    }
}
