using System.Text.Json.Nodes;
using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services.ChangeControl;
using Xunit;
using static NetworkOptimizer.Web.Tests.ChangeControl.ConfigDiffEngineTests;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

/// <summary>
/// The Network 10.6 to 11 upgrade: every ID becomes a UUID, PostgreSQL writes every column, and
/// same-named policies only differ by their references. None of that is a change.
/// </summary>
public class NetworkUpgradeDiffTests
{
    private static ConfigState Versioned(string version, params (string Collection, string Json)[] objects)
    {
        var s = State(objects);
        s.NetworkAppVersion = version;
        return s;
    }

    // Two zones and two same-named policies told apart only by their source group.
    private static ConfigState Before() => Versioned("10.6.109",
        ("firewall_zone", """{"_id":"z1","name":"Internal","zone_key":"internal"}"""),
        ("firewall_zone", """{"_id":"z2","name":"External","zone_key":"external"}"""),
        ("firewallgroup", """{"_id":"g1","name":"Blocked A","group_type":"address-group","group_members":["192.0.2.1"]}"""),
        ("firewallgroup", """{"_id":"g2","name":"Blocked B","group_type":"address-group","group_members":["192.0.2.2"]}"""),
        ("firewall_policy", """{"_id":"p1","index":10000,"name":"Block","action":"BLOCK","source":{"zone_id":"z2","ip_group_id":"g1"},"destination":{"zone_id":"z1"}}"""),
        ("firewall_policy", """{"_id":"p2","index":10001,"name":"Block","action":"BLOCK","source":{"zone_id":"z2","ip_group_id":"g2"},"destination":{"zone_id":"z1"}}"""),
        ("networkconf", """{"_id":"n1","name":"IoT","vlan":30,"vlan_enabled":true,"firewall_zone_id":"z1"}"""),
        ("routing", """{"_id":"r1","name":"Modem Admin","static-route_network":"192.0.2.0/32"}"""),
        ("channelplan", """{"_id":"c1","date":"2026-03-14T03:57:12Z","method":"ISOLATE_NEIGHBOURS"}"""));

    private static ConfigState After() => Versioned("11.0.97",
        ("firewall_zone", """{"_id":"u-z1","name":"Internal","zone_key":"internal"}"""),
        ("firewall_zone", """{"_id":"u-z2","name":"External","zone_key":"external"}"""),
        ("firewallgroup", """{"_id":"u-g1","name":"Blocked A","group_type":"address-group","group_members":["192.0.2.1"],"short_id":1}"""),
        ("firewallgroup", """{"_id":"u-g2","name":"Blocked B","group_type":"address-group","group_members":["192.0.2.2"],"short_id":2}"""),
        ("firewall_policy", """{"_id":"u-p2","index":10001,"name":"Block","action":"BLOCK","source":{"zone_id":"u-z2","ip_group_id":"u-g2"},"destination":{"zone_id":"u-z1"},"report_flow":true}"""),
        ("firewall_policy", """{"_id":"u-p1","index":10000,"name":"Block","action":"BLOCK","source":{"zone_id":"u-z2","ip_group_id":"u-g1"},"destination":{"zone_id":"u-z1"},"report_flow":true}"""),
        ("networkconf", """{"_id":"u-n1","legacy_id":"n1","name":"IoT","vlan":30,"vlan_enabled":true,"firewall_zone_id":"u-z1","mdns_enabled":false,"dpi_enabled":false}"""),
        ("channelplan", """{"_id":"u-c1","date":"2026-03-14T03:57:12Z","method":"ISOLATE_NEIGHBOURS"}"""));

    [Fact]
    public void Upgrade_RecordsOnlyWhatUniFiDeleted()
    {
        var diff = ConfigDiffEngine.Compare(Before(), After());

        diff.Objects.Should().ContainSingle()
            .Which.Should().Match<ObjectDiff>(o => o.Collection == "routing" && o.Action == ConfigChangeAction.Deleted && o.Name == "Modem Admin");
    }

    [Fact]
    public void Upgrade_ReportsAddedColumnsOnce()
    {
        ConfigDiffEngine.Compare(Before(), After()).SchemaAdditions["firewall_policy"].Should().Equal("report_flow");
    }

    [Fact]
    public void SameVersion_NewFieldIsAChange()
    {
        var before = Versioned("11.0.97", ("firewall_policy", """{"_id":"p1","name":"Allow","source":{"zone_id":"z"},"destination":{"zone_id":"z"}}"""));
        var after = Versioned("11.0.97", ("firewall_policy", """{"_id":"p1","name":"Allow","source":{"zone_id":"z"},"destination":{"zone_id":"z"},"logging":true}"""));
        ConfigDiffEngine.Compare(before, after).Objects.Should().ContainSingle().Which.Fields.Should().ContainSingle(f => f.Path == "logging");
    }

    [Fact]
    public void ReferenceToAnotherObject_StillCounts()
    {
        var after = After();
        after.Get("networkconf")[0]["firewall_zone_id"] = "u-z2";
        ConfigDiffEngine.Compare(Before(), after).Objects
            .Should().Contain(o => o.Collection == "networkconf" && o.Fields.Any(f => f.Path == "firewall_zone_id"));
    }

    [Fact]
    public void AbsentEqualsFalseAndZero_ButNotTrue()
    {
        var before = State(("networkconf", """{"_id":"n1","name":"IoT","vlan":30,"vlan_enabled":true}"""));
        var quiet = State(("networkconf", """{"_id":"n1","name":"IoT","vlan":30,"vlan_enabled":true,"igmp_snooping":false,"dhcpd_dns_count":0}"""));
        var loud = State(("networkconf", """{"_id":"n1","name":"IoT","vlan":30,"vlan_enabled":true,"igmp_snooping":true}"""));

        ConfigDiffEngine.Compare(before, quiet).IsEmpty.Should().BeTrue();
        ConfigDiffEngine.Compare(before, loud).IsEmpty.Should().BeFalse();
    }

    [Fact]
    public void NumberStoredAsString_IsTheSameValue()
    {
        var before = State(("user", """{"_id":"u1","mac":"aa:bb:cc:dd:ee:ff","name":"Laptop","dev_id_override":"4109"}"""));
        var after = State(("user", """{"_id":"u1","mac":"aa:bb:cc:dd:ee:ff","name":"Laptop","dev_id_override":4109}"""));
        ConfigDiffEngine.Compare(before, after).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void Attribution_OwnedObjectDuringUpgrade_IsUniFi()
    {
        var owned = new ObjectDiff
        {
            Collection = "firewall_policy", ObjectId = "p1", Name = "Net. Opt. Blocklist", Action = ConfigChangeAction.Updated,
            OwnedBy = "Threat Intelligence",
        };
        var now = new DateTime(2026, 10, 26, 20, 0, 0, DateTimeKind.Utc);

        ChangeAttributor.Attribute([owned], [], [], now, inUpgradeWindow: true)
            .Should().ContainSingle().Which.ActorKind.Should().Be(ConfigChangeActorKind.LikelyUniFi);
        ChangeAttributor.Attribute([owned], [], [], now, inUpgradeWindow: false)
            .Should().ContainSingle().Which.ActorKind.Should().Be(ConfigChangeActorKind.NetworkOptimizer);
    }

    [Fact]
    public void ReferenceUnchangedWhileItsTargetWasRenumbered_IsNotAChange()
    {
        // Network 11 gave the Default WLAN group a new ID; the AP kept the old one.
        var before = Versioned("10.6.109",
            ("wlangroup", """{"_id":"old-default","name":"Default"}"""),
            ("device", """{"_id":"d1","mac":"aa:bb:cc:dd:ee:01","name":"AP","wlangroup_id_na":"old-default"}"""));
        var after = Versioned("11.0.97",
            ("wlangroup", """{"_id":"000000000000000000000001","name":"Default"}"""),
            ("device", """{"_id":"u-d1","mac":"aa:bb:cc:dd:ee:01","name":"AP","wlangroup_id_na":"old-default"}"""));
        ConfigDiffEngine.Compare(before, after).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void DnsFilter_NoneEntryDropped_IsNotAChange_ButARealFilterIs()
    {
        var before = State(("setting", """{"_id":"s1","key":"ips","dns_filters":[{"network_id":"n1","filter":"none","allowed_sites":[],"blocked_sites":[]},{"network_id":"n2","filter":"security"}]}"""));
        var none = State(("setting", """{"_id":"s1","key":"ips","dns_filters":[{"network_id":"n2","filter":"security"}]}"""));
        var real = State(("setting", """{"_id":"s1","key":"ips","dns_filters":[{"network_id":"n1","filter":"none","allowed_sites":[],"blocked_sites":[]}]}"""));

        ConfigDiffEngine.Compare(before, none).IsEmpty.Should().BeTrue();
        ConfigDiffEngine.Compare(before, real).Objects.Single().Fields.Should().ContainSingle(f => f.Path == "dns_filters[network_id=n2]");
    }

    [Fact]
    public void ClientGroupReference_FollowsTheGroupAcrossTheUpgrade()
    {
        var before = Versioned("10.6.109",
            ("network_members_group", """{"_id":"g-old","name":"PC Gaming","type":"CLIENTS","members":["aa:bb:cc:dd:ee:01"]}"""),
            ("user", """{"_id":"u1","mac":"aa:bb:cc:dd:ee:01","name":"Rig","network_members_group_ids":["g-old"]}"""));
        var after = Versioned("11.0.97",
            ("network_members_group", """{"id":"g-new","name":"PC Gaming","type":"CLIENTS","members":["aa:bb:cc:dd:ee:01"]}"""),
            ("user", """{"_id":"u-u1","mac":"aa:bb:cc:dd:ee:01","name":"Rig","network_members_group_ids":["g-new"]}"""));
        ConfigDiffEngine.Compare(before, after).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void BeforeStateInAfterIds_ReferencesTheUpgradedObjects()
    {
        var mapped = ConfigDiffEngine.InAfterIds(Before(), After());
        mapped.Get("networkconf")[0]["_id"]!.ToString().Should().Be("u-n1");
        mapped.Get("networkconf")[0]["firewall_zone_id"]!.ToString().Should().Be("u-z1");
        mapped.Get("routing")[0]["_id"]!.ToString().Should().Be("r1");
    }

    [Fact]
    public void RestoreOfPreUpgradeSnapshot_KeepsReferencesItNeverCaptured_AndLeavesGeneratedPolicies()
    {
        // The 10.6 snapshot predates client groups, so the client's old group ID resolves to nothing.
        var before = Versioned("10.6.109",
            ("user", """{"_id":"u1","mac":"aa:bb:cc:dd:ee:01","name":"Rig","network_members_group_ids":["0123456789abcdef01234567"],"external_id":"0123456789abcdef01234599"}"""),
            ("firewall_policy", """{"_id":"p1","index":10000,"name":"Allow","action":"ALLOW","source":{"zone_id":"z"},"destination":{"zone_id":"z"}}"""));
        var after = Versioned("11.0.97",
            ("user", """{"_id":"u-u1","mac":"aa:bb:cc:dd:ee:01","name":"Rig","network_members_group_ids":["2cb64e2c-eb5f-4af9-bb9f-44750f948594"]}"""),
            ("firewall_policy", """{"_id":"u-p1","index":10000,"name":"Allow","action":"ALLOW","source":{"zone_id":"z"},"destination":{"zone_id":"z"}}"""),
            ("firewall_policy", """{"_id":"u-r1","index":30000,"name":"Allow (Return)","action":"ALLOW","predefined":true,"origin_type":"custom_firewall_rule","origin_id":"u-p1","source":{"zone_id":"z"},"destination":{"zone_id":"z"}}"""));

        var doc = PlanBuilder.Build(before, after, new PlanOptions());

        doc.Errors.Should().BeEmpty();
        doc.Operations.Should().BeEmpty();
        doc.KeptReferences.Should().ContainKey("Clients");
        doc.KeptReferences.Values.SelectMany(v => v).Should().NotContain("External");
    }

    [Fact]
    public void NestedIdListOrder_IsNotAChange()
    {
        var before = State(("wlanconf", """{"_id":"w1","name":"IoT","mdns_proxy_custom":[{"services_mode":"all","networkconf_ids":["n1","n2","n3"]}]}"""));
        var after = State(("wlanconf", """{"_id":"w1","name":"IoT","mdns_proxy_custom":[{"services_mode":"all","networkconf_ids":["n3","n1","n2"]}]}"""));
        ConfigDiffEngine.Compare(before, after).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void NestedEmptyFieldNetwork11Added_IsNotAChange_ButANestedValueIs()
    {
        var before = State(("wlanconf", """{"_id":"w1","name":"IoT","mdns_proxy_custom":[{"services_mode":"all","networkconf_ids":["n1"]}]}"""));
        var quiet = State(("wlanconf", """{"_id":"w1","name":"IoT","mdns_proxy_custom":[{"services_mode":"all","networkconf_ids":["n1"],"isolation_enabled":false,"ap_macs":[],"custom_services":[]}]}"""));
        var loud = State(("wlanconf", """{"_id":"w1","name":"IoT","mdns_proxy_custom":[{"services_mode":"specific","networkconf_ids":["n1"]}]}"""));

        ConfigDiffEngine.Compare(before, quiet).IsEmpty.Should().BeTrue();
        ConfigDiffEngine.Compare(before, loud).Objects.Single().Fields
            .Should().ContainSingle(f => f.Path == "mdns_proxy_custom[entry=1].services_mode");
        ChangeDescriber.LabelFor("mdns_proxy_custom[entry=1].services_mode").Should().StartWith("mDNS Proxy Custom 1");
    }

    [Fact]
    public void RestoreOfPreUpgradeSnapshot_DropsADanglingReferenceLiveNoLongerHas()
    {
        // 10.6 kept an override pointing at a network that no longer exists; Network 11 dropped the field.
        var before = Versioned("10.6.109",
            ("user", """{"_id":"u1","mac":"aa:bb:cc:dd:ee:01","name":"Rig","virtual_network_override_enabled":false,"virtual_network_override_id":"695c50bebdb4d8de9a282311"}"""));
        var after = Versioned("11.0.97",
            ("user", """{"_id":"u-u1","mac":"aa:bb:cc:dd:ee:01","name":"Rig","virtual_network_override_enabled":false}"""));
        PlanBuilder.Build(before, after, new PlanOptions()).Operations.Should().BeEmpty();
    }

    [Fact]
    public void SameVersionRollBack_StillRestoresAChangedReference()
    {
        var before = Versioned("11.0.97",
            ("network_members_group", """{"id":"g1","name":"Gaming","type":"CLIENTS","members":[]}"""),
            ("network_members_group", """{"id":"g2","name":"Servers","type":"CLIENTS","members":[]}"""),
            ("user", """{"_id":"u1","mac":"aa:bb:cc:dd:ee:01","name":"Rig","network_members_group_ids":["g1"]}"""));
        var after = Versioned("11.0.97",
            ("network_members_group", """{"id":"g1","name":"Gaming","type":"CLIENTS","members":[]}"""),
            ("network_members_group", """{"id":"g2","name":"Servers","type":"CLIENTS","members":[]}"""),
            ("user", """{"_id":"u1","mac":"aa:bb:cc:dd:ee:01","name":"Rig","network_members_group_ids":["g2"]}"""));

        var doc = PlanBuilder.Build(before, after, new PlanOptions());

        doc.Operations.Should().ContainSingle(o => o.Collection == "user" && o.Action == PlanAction.Update);
        doc.KeptReferences.Should().BeEmpty();
    }

    [Fact]
    public void UntickedCreate_LeavesOutWhatUsesIt_AndAckIsNoLongerNeeded()
    {
        var doc = new PlanDocument();
        doc.Operations.Add(new PlanOperation { Key = "create-net", Collection = "networkconf", Action = PlanAction.Create });
        doc.Operations.Add(new PlanOperation { Key = "wlan", Collection = "wlanconf", Action = PlanAction.Update,
            Body = new JsonObject { ["networkconf_id"] = PlanBuilder.RefPrefix + "create-net" } });
        doc.Operations.Add(new PlanOperation { Key = "secret", Collection = "networkconf", Action = PlanAction.Update, Tier = PlanTiers.Acknowledge });
        var acks = new PlanAcknowledgements { Excluded = ["create-net", "secret"] };

        PlanReadiness.LeftOut(doc, acks.Excluded).Should().BeEquivalentTo(["create-net", "wlan", "secret"]);
        PlanReadiness.Remaining(doc, acks, isSiteAdmin: true).Should().Equal("every item unticked");

        acks.Excluded = ["secret"];
        PlanReadiness.Remaining(doc, acks, isSiteAdmin: true).Should().BeEmpty();
        PlanReadiness.Exclude(doc, acks.Excluded);
        doc.Operations.Select(o => o.Key).Should().Equal("create-net", "wlan");
    }

    [Fact]
    public void CreateWithAReferenceToNothing_IsLeftOutWithANote_NotSentToTheConsole()
    {
        // Two disabled routes pointed at a WAN network deleted before the snapshot.
        var before = Versioned("10.6.109",
            ("networkconf", """{"_id":"0123456789abcdef01234500","name":"Main","vlan":1,"purpose":"corporate"}"""),
            ("routing", """{"_id":"r1","name":"Old WAN Admin","static-route_interface":"0123456789abcdef01234567"}"""),
            ("routing", """{"_id":"r2","name":"Main Admin","static-route_interface":"0123456789abcdef01234500"}"""),
            ("wlanconf", """{"_id":"w1","name":"Home","networkconf_id":"0123456789abcdef01234500","ap_group_ids":["0123456789abcdef01234511"]}"""));
        var after = Versioned("11.0.97",
            ("networkconf", """{"_id":"2cb64e2c-eb5f-4af9-bb9f-44750f948594","legacy_id":"0123456789abcdef01234500","name":"Main","vlan":1,"purpose":"corporate"}"""));

        var doc = PlanBuilder.Build(before, after, new PlanOptions());

        doc.Operations.Should().NotContain(o => o.ObjectName == "Old WAN Admin");
        doc.Notes.Should().Contain(n => n.Contains("Old WAN Admin: not created"));
        doc.Operations.Single(o => o.ObjectName == "Main Admin").Body!["static-route_interface"]!.ToString()
            .Should().Be("2cb64e2c-eb5f-4af9-bb9f-44750f948594");
        doc.Operations.Single(o => o.ObjectName == "Home").Body!["ap_group_ids"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public void SecretFromAnotherVersion_KeepsTheLiveValue_SameVersionWritesIt()
    {
        static ConfigState Wan(string version, string secret) => Versioned(version,
            ("networkconf", "{\"_id\":\"n1\",\"name\":\"LTE\",\"purpose\":\"wan\",\"x_uplink_password\":\"" + secret + "\"}"));

        var cross = PlanBuilder.Build(Wan("10.6.109", "old"), Wan("11.0.97", "new"), new PlanOptions());
        cross.Operations.Should().BeEmpty();
        cross.KeptSecrets.Should().ContainSingle(s => s.Contains("LTE"));

        var same = PlanBuilder.Build(Wan("11.0.97", "old"), Wan("11.0.97", "new"), new PlanOptions());
        same.Operations.Should().ContainSingle();
        same.KeptSecrets.Should().BeEmpty();

        // Network 11 no longer returns x_uplink_password at all.
        var hidden = Versioned("11.0.97", ("networkconf", """{"_id":"n1","name":"LTE","purpose":"wan"}"""));
        var plan = PlanBuilder.Build(Wan("10.6.109", "old"), hidden, new PlanOptions());
        plan.Operations.Should().BeEmpty();
        plan.KeptSecrets.Should().ContainSingle();
        ConfigDiffEngine.Compare(Wan("10.6.109", "old"), hidden).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void VoiceNetworkOnANativeProfile_IsUniFisToDrop()
    {
        PlanExecutor.IsNormalizedHere("portconf", "voice_networkconf_id", new JsonObject { ["forward"] = "native" }).Should().BeTrue();
        PlanExecutor.IsNormalizedHere("portconf", "voice_networkconf_id", new JsonObject { ["forward"] = "customize" }).Should().BeFalse();
    }

    [Fact]
    public void DeletedClientGroup_IsRecreated_AndItsClientsPointAtIt()
    {
        var before = Versioned("11.0.97",
            ("network_members_group", """{"id":"2cb64e2c-eb5f-4af9-bb9f-44750f948594","name":"Gaming","type":"CLIENTS","members":["aa:bb:cc:dd:ee:01"]}"""),
            ("user", """{"_id":"u1","mac":"aa:bb:cc:dd:ee:01","name":"Rig","network_members_group_ids":["2cb64e2c-eb5f-4af9-bb9f-44750f948594"]}"""));
        var after = Versioned("11.0.97",
            ("network_members_group", """{"id":"00000000-0000-0000-0000-000000000000","name":"Other","type":"CLIENTS","members":[]}"""),
            ("user", """{"_id":"u1","mac":"aa:bb:cc:dd:ee:01","name":"Rig","network_members_group_ids":[]}"""));

        var doc = PlanBuilder.Build(before, after, new PlanOptions());

        var create = doc.Operations.Single(o => o.Collection == "network_members_group" && o.Action == PlanAction.Create);
        doc.Operations.Single(o => o.Collection == "user").Body!.ToJsonString().Should().Contain(PlanBuilder.RefPrefix + create.Key);
    }

    [Fact]
    public void RadiusV2_IsAMirror_V1RecordsAndWritesTheChange()
    {
        var before = State(
            ("radiusprofile", """{"_id":"r1","name":"Corp","vlan_enabled":true}"""),
            ("radius_profile_v2", """{"_id":"r1","name":"Corp","vlan_enabled":true}"""),
            ("radius_profile_v2", """{"_id":"uid1","name":"UID","attr_no_edit":true,"attr_hidden_id":"Uid"}"""));
        var after = State(
            ("radiusprofile", """{"_id":"r1","name":"Corp","vlan_enabled":false}"""),
            ("radius_profile_v2", """{"_id":"r1","name":"Corp","vlan_enabled":false}"""));

        ConfigDiffEngine.Compare(before, after).Objects.Where(o => !o.Generated).Should().ContainSingle(o => o.Collection == "radiusprofile");
        var doc = PlanBuilder.Build(before, after, new PlanOptions());
        doc.Operations.Should().ContainSingle(o => o.Collection == "radiusprofile");
        doc.Notes.Should().NotContain(n => n.Contains("RADIUS profiles (v2)"));
    }

    [Fact]
    public void BuiltInWlanGroups_AddNoNote()
    {
        var before = Versioned("10.6.109", ("wlangroup", """{"_id":"g1","name":"Off","attr_hidden_id":"Off"}"""));
        var after = Versioned("11.0.97", ("wlangroup", """{"_id":"000000000000000000000001","name":"Default","attr_hidden_id":"Default"}"""));
        PlanBuilder.Build(before, after, new PlanOptions()).Notes.Should().NotContain(n => n.StartsWith("WLAN groups"));
        ConfigDiffEngine.Compare(before, after).Objects.Should().OnlyContain(o => o.Generated);
    }

    [Fact]
    public void BeforeNames_FallBackToTheAfterSide()
    {
        var ctx = ConfigIdentityContext.ForBefore(Before(), After());
        ctx.NameOf("u-z1").Should().Be("Internal");
    }

    [Fact]
    public void RestoreOfPreUpgradeSnapshot_DropsTheReferenceToANetworkItDeletes()
    {
        // 11.0 omits an empty tagged_networkconf_ids on a WAN; on 11.1 it holds the Passthrough VLANs, here a
        // VLAN Only Network added after the snapshot. The plan deletes that network, so the WAN must let go of it.
        var before = Versioned("11.0.104",
            ("networkconf", """{"_id":"wan2","name":"Starlink","purpose":"wan","wan_networkgroup":"WAN2"}"""));
        var after = Versioned("11.1.58",
            ("networkconf", """{"_id":"wan2","name":"Starlink","purpose":"wan","wan_networkgroup":"WAN2","tagged_networkconf_ids":["vo1"]}"""),
            ("networkconf", """{"_id":"vo1","name":"Passthrough VLAN","purpose":"vlan-only","vlan":690,"vlan_enabled":true}"""));

        var doc = PlanBuilder.Build(before, after, new PlanOptions());

        doc.Errors.Should().BeEmpty();
        doc.Operations.Should().ContainSingle(o => o.Action == PlanAction.Delete && o.ObjectName == "Passthrough VLAN");
        doc.Operations.Single(o => o.Action == PlanAction.Update && o.ObjectName == "Starlink")
            .Body!["tagged_networkconf_ids"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public void RestoreOfPreUpgradeSnapshot_KeepsAFilledReferenceToAKeptObject()
    {
        // The fill still keeps what the source never carried, when the plan keeps its target.
        var before = Versioned("11.0.104",
            ("networkconf", """{"_id":"wan2","name":"Starlink","purpose":"wan","wan_networkgroup":"WAN2"}"""),
            ("networkconf", """{"_id":"vo1","name":"Passthrough VLAN","purpose":"vlan-only","vlan":690,"vlan_enabled":true}"""));
        var after = Versioned("11.1.58",
            ("networkconf", """{"_id":"wan2","name":"Starlink","purpose":"wan","wan_networkgroup":"WAN2","tagged_networkconf_ids":["vo1"]}"""),
            ("networkconf", """{"_id":"vo1","name":"Passthrough VLAN","purpose":"vlan-only","vlan":690,"vlan_enabled":true}"""));

        var doc = PlanBuilder.Build(before, after, new PlanOptions());

        doc.Errors.Should().BeEmpty();
        doc.Operations.Should().BeEmpty();
    }

    // Network 11.2 dropped identity_certificate_all_users from the ssl_inspection setting.
    private static ConfigState SslBaseline() => Versioned("11.1.65",
        ("setting", """{"_id":"s1","key":"ssl_inspection","enabled":false,"identity_certificate_all_users":"on"}"""));

    private static ConfigState SslUpgraded(string version = "11.2.48") => Versioned(version,
        ("setting", """{"_id":"s1","key":"ssl_inspection","enabled":false}"""));

    [Fact]
    public void FieldTheUpgradeRemoved_IsNotDrift_ButStaysInChangeHistory()
    {
        DriftCalculator.Drift(SslBaseline(), SslUpgraded(), new PlanOptions()).Should().BeEmpty();
        ConfigDiffEngine.Compare(SslBaseline(), SslUpgraded()).Objects.Should().ContainSingle()
            .Which.Fields.Should().ContainSingle(f => f.Path == "identity_certificate_all_users");
    }

    [Fact]
    public void ReturnToBaseline_LeavesOutAFieldTheUpgradeRemoved_WithANote()
    {
        var doc = PlanBuilder.Build(SslBaseline(), SslUpgraded(), new PlanOptions());

        doc.Operations.Should().BeEmpty();
        doc.RemovedFieldsVersion.Should().Be("11.2.48");
        doc.RemovedFields.Should().ContainSingle().Which.Value.Fields.Should().ContainSingle();
        doc.Notes.Should().NotContain(n => n.Contains("no longer has"), "the field shows once, in the Kept row");
    }

    [Fact]
    public void ReturnToBaseline_SettingsRemovedFrom_GetALineEach()
    {
        var baseline = Versioned("11.1.65",
            ("setting", """{"_id":"s1","key":"ssl_inspection","enabled":false,"identity_certificate_all_users":"on"}"""),
            ("setting", """{"_id":"s2","key":"ips","enabled":true,"honeypot":[]}"""));
        var upgraded = Versioned("11.2.48",
            ("setting", """{"_id":"s1","key":"ssl_inspection","enabled":false}"""),
            ("setting", """{"_id":"s2","key":"ips","enabled":true,"honeypots":[]}"""));

        var doc = PlanBuilder.Build(baseline, upgraded, new PlanOptions());

        doc.RemovedFields.Keys.Should().BeEquivalentTo("Settings ssl_inspection", "Settings ips");
        doc.RemovedFields.Values.Should().OnlyContain(s => s.Objects == 1 && s.Fields.Count == 1);
    }

    [Fact]
    public void ReturnToBaseline_AColumnRemovedFromEveryObject_IsOneRowForItsCollection()
    {
        var baseline = Versioned("11.1.65",
            ("portconf", """{"_id":"p1","name":"Trunk","egress_rate_limit_kbps":100}"""),
            ("portconf", """{"_id":"p2","name":"Cameras","egress_rate_limit_kbps":200}"""),
            ("portconf", """{"_id":"p3","name":"Lab","egress_rate_limit_kbps":300}"""));
        var upgraded = Versioned("11.2.48",
            ("portconf", """{"_id":"p1","name":"Trunk"}"""),
            ("portconf", """{"_id":"p2","name":"Cameras"}"""),
            ("portconf", """{"_id":"p3","name":"Lab"}"""));

        var doc = PlanBuilder.Build(baseline, upgraded, new PlanOptions());

        doc.Operations.Should().BeEmpty();
        var set = doc.RemovedFields.Should().ContainSingle().Which.Value;
        set.Objects.Should().Be(3);
        set.Fields.Should().ContainSingle();
    }

    [Fact]
    public void FieldMissingOnTheSameVersion_StillDrifts_AndIsWritten()
    {
        var baseline = SslBaseline();
        DriftCalculator.Drift(baseline, SslUpgraded("11.1.65"), new PlanOptions()).Should().ContainSingle();
        PlanBuilder.Build(baseline, SslUpgraded("11.1.65"), new PlanOptions()).Operations.Should().ContainSingle();
    }

    [Fact]
    public void FieldAnotherObjectStillCarries_IsNotRemoved()
    {
        // Network 11 leaves a null override network out; another client still has the field, so it exists.
        var baseline = Versioned("11.1.65",
            ("networkconf", """{"_id":"n2","name":"IoT","vlan":30,"vlan_enabled":true}"""),
            ("user", """{"_id":"u1","mac":"aa:bb:cc:dd:ee:01","name":"Cam","virtual_network_override_enabled":true,"virtual_network_override_id":"n2"}"""),
            ("user", """{"_id":"u2","mac":"aa:bb:cc:dd:ee:02","name":"TV","virtual_network_override_enabled":true,"virtual_network_override_id":"n2"}"""));
        var current = Versioned("11.2.48",
            ("networkconf", """{"_id":"n2","name":"IoT","vlan":30,"vlan_enabled":true}"""),
            ("user", """{"_id":"u1","mac":"aa:bb:cc:dd:ee:01","name":"Cam","virtual_network_override_enabled":false}"""),
            ("user", """{"_id":"u2","mac":"aa:bb:cc:dd:ee:02","name":"TV","virtual_network_override_enabled":true,"virtual_network_override_id":"n2"}"""));

        var op = PlanBuilder.Build(baseline, current, new PlanOptions()).Operations.Should().ContainSingle().Subject;
        op.Body!["virtual_network_override_id"]!.ToString().Should().Be("n2");
    }

    [Fact]
    public void BeforeNetwork11_AMissingFieldIsNeverRemoved()
    {
        var def = ConfigCollections.Get("setting")!;
        var other = SslBaseline().Get("setting")[0];
        var mongo = SslUpgraded("10.6.109").Get("setting");
        ConfigDiffEngine.RemovedFields(def, other, mongo[0], mongo, "10.6.109").Should().BeEmpty();
        ConfigDiffEngine.RemovedFields(def, other, mongo[0], mongo, "11.2.48").Should().Equal("identity_certificate_all_users");
    }

    [Fact]
    public void RestoreOfPreUpgradeSnapshot_RecreatesOnlyTheDeletedRoute()
    {
        var doc = PlanBuilder.Build(Before(), After(), new PlanOptions());

        doc.Errors.Should().BeEmpty();
        doc.Operations.Should().ContainSingle()
            .Which.Should().Match<PlanOperation>(o => o.Collection == "routing" && o.Action == PlanAction.Create);
    }
}
