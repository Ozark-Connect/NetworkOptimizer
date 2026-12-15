using System.Text.Json.Nodes;
using FluentAssertions;
using NetworkOptimizer.Audit;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Web.Services.ChangeControl;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

/// <summary>Fix it for me on Intrusion Prevention: shapes from captured rest/setting and turn-on defaults responses.</summary>
public class IpsFixesTests
{
    private const string SettingId = "setting-ips";
    private static readonly IntrusionPreventionGateway Udr7 = new("Gateway", "UDMA67A", ReportsSuricata: true, MemoryBytes: null);

    private static JsonObject Net(string id, string name, int? vlan, string purpose = "corporate", bool enabled = true)
    {
        var n = new JsonObject { ["_id"] = id, ["name"] = name, ["purpose"] = purpose, ["enabled"] = enabled };
        if (vlan != null) { n["vlan"] = vlan.Value; n["vlan_enabled"] = true; }
        return n;
    }

    private static JsonObject Ips(string mode, params string[] networks) => new()
    {
        ["_id"] = SettingId, ["key"] = "ips", ["ips_mode"] = mode,
        ["advanced_filtering_preference"] = mode == "disabled" ? "disabled" : "manual",
        ["enabled_categories"] = mode == "disabled" ? new JsonArray() : new JsonArray("emerging-malware", "botcc"),
        ["enabled_networks"] = new JsonArray([.. networks.Select(n => (JsonNode?)n)]),
        ["memory_optimized"] = false,
        ["honeypot_enabled"] = false,
    };

    private static ConfigState Live(JsonObject ips, params JsonObject[] extraNetworks)
    {
        var s = new ConfigState();
        s.Collections["networkconf"] = [Net("net-home", "Home", null), Net("net-iot", "IoT", 20), Net("net-guest", "Guest", 30, "guest"),
            Net("net-wan", "Internet", null, "wan"), .. extraNetworks];
        s.Collections["setting"] = [new JsonObject { ["_id"] = "setting-mgmt", ["key"] = "mgmt" }, ips];
        return s;
    }

    private static JsonObject Defaults() => new()
    {
        ["key"] = "ips", ["ips_mode"] = "ids", ["advanced_filtering_preference"] = "manual", ["memory_optimized"] = true,
        ["enabled_categories"] = new JsonArray("emerging-malware", "botcc", "tor"),
        ["enabled_networks"] = new JsonArray("net-home", "net-iot", "net-guest"),
    };

    private static JsonObject IpsOf(IpsFix fix) => fix.Desired.Get("setting").Single(s => s["key"]!.GetValue<string>() == "ips");

    private static PlanDocument Plan(IpsFix fix, ConfigState live) =>
        PlanBuilder.Build(fix.Desired, live, new PlanOptions
        {
            Collections = new HashSet<string> { "setting" },
            OnlyObjects = new HashSet<(string, string)> { ("setting", fix.SettingId) },
            DeleteMissing = false,
        });

    #region Notify Only

    [Fact]
    public void NotifyOnly_MovesToNotifyAndBlock_OneSettingUpdate()
    {
        var live = Live(Ips("ids", "net-home", "net-iot"));

        var fix = IpsFixes.Build(live, IssueTypes.IpsNotifyOnly, null, null, null);

        IpsOf(fix)["ips_mode"]!.GetValue<string>().Should().Be("ips");
        IpsOf(fix)["enabled_networks"]!.AsArray().Should().HaveCount(2);
        live.Get("setting")[1]["ips_mode"]!.GetValue<string>().Should().Be("ids", "the live state is never edited");
        var plan = Plan(fix, live);
        plan.Errors.Should().BeEmpty();
        plan.Operations.Should().ContainSingle().Which.Should().Match<PlanOperation>(o =>
            o.Collection == "setting" && o.Action == PlanAction.Update && o.ObjectId == SettingId);
        plan.Operations[0].ChangeText.Should().Be("Detection Mode: Notify (IDS) to Notify and Block (IPS)");
    }

    [Theory]
    [InlineData("ips")]
    [InlineData("disabled")]
    public void NotifyOnly_ModeChangedSinceAudit_Refused(string mode)
    {
        var act = () => IpsFixes.Build(Live(Ips(mode, "net-home")), IssueTypes.IpsNotifyOnly, null, null, null);

        act.Should().Throw<InvalidOperationException>().WithMessage("Detection Mode is no longer Notify.*");
    }

    #endregion

    #region Network Excluded

    [Fact]
    public void Excluded_AddsOnlyThatNetwork()
    {
        var live = Live(Ips("ips", "net-home"));

        var fix = IpsFixes.Build(live, IssueTypes.IpsNetworkExcluded, "net-iot", null, Udr7);

        IpsOf(fix)["enabled_networks"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal("net-home", "net-iot");
        IpsOf(fix)["ips_mode"]!.GetValue<string>().Should().Be("ips");
        IpsOf(fix)["enabled_categories"]!.AsArray().Should().HaveCount(2);
        Plan(fix, live).Operations.Should().ContainSingle().Which.Collection.Should().Be("setting");
    }

    [Fact]
    public void Excluded_AtModelLimit_Refused()
    {
        var extra = Enumerable.Range(1, 3).Select(i => Net($"net-x{i}", $"X{i}", 40 + i)).ToArray();
        var live = Live(Ips("ips", "net-home", "net-guest", "net-x1", "net-x2", "net-x3"), extra);

        var act = () => IpsFixes.Build(live, IssueTypes.IpsNetworkExcluded, "net-iot", null, Udr7);

        act.Should().Throw<InvalidOperationException>().WithMessage("Selected Networks is at this gateway's limit of 5 networks, so UniFi Network does not allow adding IoT.");
    }

    [Fact]
    public void Excluded_AlreadySelected_Refused()
    {
        var act = () => IpsFixes.Build(Live(Ips("ips", "net-home", "net-iot")), IssueTypes.IpsNetworkExcluded, "net-iot", null, Udr7);

        act.Should().Throw<InvalidOperationException>().WithMessage("*already in Selected Networks.");
    }

    [Theory]
    [InlineData("net-gone")]
    [InlineData("net-wan")]
    [InlineData("net-off")]
    [InlineData(null)]
    public void Excluded_NetworkGoneOrNotSelectable_Refused(string? networkId)
    {
        var live = Live(Ips("ips", "net-home"), Net("net-off", "Old", 70, enabled: false));

        var act = () => IpsFixes.Build(live, IssueTypes.IpsNetworkExcluded, networkId, null, Udr7);

        act.Should().Throw<InvalidOperationException>().WithMessage("This network no longer exists*");
    }

    [Fact]
    public void Excluded_IpsTurnedOffSinceAudit_Refused()
    {
        var act = () => IpsFixes.Build(Live(Ips("disabled")), IssueTypes.IpsNetworkExcluded, "net-iot", null, Udr7);

        act.Should().Throw<InvalidOperationException>().WithMessage("Intrusion Prevention is no longer on.*");
    }

    #endregion

    #region Off

    [Fact]
    public void Off_AppliesConsoleDefaultsWithNotifyAndBlock()
    {
        var live = Live(Ips("disabled"));

        var fix = IpsFixes.Build(live, IssueTypes.IpsOff, null, Defaults(), null);

        var ips = IpsOf(fix);
        ips["ips_mode"]!.GetValue<string>().Should().Be("ips");
        ips["advanced_filtering_preference"]!.GetValue<string>().Should().Be("manual");
        ips["memory_optimized"]!.GetValue<bool>().Should().BeTrue();
        ips["enabled_categories"]!.AsArray().Select(c => c!.GetValue<string>()).Should().Equal("emerging-malware", "botcc", "tor");
        ips["enabled_networks"]!.AsArray().Should().HaveCount(3);
        ips["_id"]!.GetValue<string>().Should().Be(SettingId);
        ips["honeypot_enabled"]!.GetValue<bool>().Should().BeFalse("fields the defaults do not name are kept");
        fix.Notes.Should().Equal(IpsFixes.Copy.ThroughputNote, IpsFixes.Copy.DefaultsNote);
        Plan(fix, live).Operations.Should().ContainSingle().Which.ObjectId.Should().Be(SettingId);
    }

    [Fact]
    public void Off_OnWithNoNetworks_TreatedAsOff()
    {
        IpsOf(IpsFixes.Build(Live(Ips("ids")), IssueTypes.IpsOff, null, Defaults(), null))["enabled_networks"]!.AsArray().Should().HaveCount(3);
    }

    [Fact]
    public void Off_TurnedOnSinceAudit_Refused()
    {
        var act = () => IpsFixes.Build(Live(Ips("ips", "net-home")), IssueTypes.IpsOff, null, Defaults(), null);

        act.Should().Throw<InvalidOperationException>().WithMessage("Intrusion Prevention is already on.*");
    }

    public static TheoryData<string?> BadDefaults => new()
    {
        null,
        "[]",
        """{"data":[{"key":"ips"}]}""",
        """{"key":"ips","advanced_filtering_preference":"disabled","enabled_categories":["botcc"],"enabled_networks":["net-home"]}""",
        """{"key":"ips","advanced_filtering_preference":"manual","enabled_categories":[],"enabled_networks":["net-home"]}""",
        """{"key":"ips","advanced_filtering_preference":"manual","enabled_categories":["botcc"],"enabled_networks":[]}""",
        """{"key":"ips","advanced_filtering_preference":"manual","enabled_categories":["botcc",""],"enabled_networks":["net-home"]}""",
        """{"key":"ips","advanced_filtering_preference":"manual","enabled_categories":"botcc","enabled_networks":["net-home"]}""",
        """{"key":"dpi","advanced_filtering_preference":"manual","enabled_categories":["botcc"],"enabled_networks":["net-home"]}""",
    };

    [Theory]
    [MemberData(nameof(BadDefaults))]
    public void Off_DefaultsMissingOrUnexpected_RefusedNeverGuessed(string? defaults)
    {
        var act = () => IpsFixes.Build(Live(Ips("disabled")), IssueTypes.IpsOff, null, defaults == null ? null : JsonNode.Parse(defaults), null);

        act.Should().Throw<InvalidOperationException>().WithMessage("The UniFi Console did not return its Intrusion Prevention defaults*");
    }

    #endregion

    [Theory]
    [InlineData("someFutureMode")]
    [InlineData(null)]
    public void UnknownMode_RefusedForEveryFix(string? mode)
    {
        var ips = Ips("disabled");
        ips["ips_mode"] = mode;

        foreach (var type in IpsFixes.Types)
        {
            var act = () => IpsFixes.Build(Live((JsonObject)ips.DeepClone()), type, "net-iot", Defaults(), Udr7);
            act.Should().Throw<InvalidOperationException>().WithMessage("Could not read the Intrusion Prevention setting*");
        }
    }

    [Fact]
    public void NoIpsSetting_Refused()
    {
        var live = Live(Ips("ids"));
        live.Collections["setting"] = [new JsonObject { ["_id"] = "setting-mgmt", ["key"] = "mgmt" }];

        var act = () => IpsFixes.Build(live, IssueTypes.IpsNotifyOnly, null, null, null);

        act.Should().Throw<InvalidOperationException>().WithMessage("Could not read the Intrusion Prevention setting*");
    }
}
