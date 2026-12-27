using System.Text.Json.Nodes;
using FluentAssertions;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.Web.Services.ChangeControl;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

/// <summary>Fix it for me for exposed modem management, checked on the config the plan leaves, by the audit's own answer.</summary>
public class ModemAccessFixTests
{
    private const string Modem = "192.168.100.1";
    private static readonly PlanOptions Options = new() { Collections = new HashSet<string> { "firewall_policy" }, DeleteMissing = false };

    private static JsonObject Net(string id, string name, int vlan, string subnet) => new()
    {
        ["_id"] = id, ["name"] = name, ["ip_subnet"] = subnet, ["purpose"] = "corporate", ["enabled"] = true,
        ["internet_access_enabled"] = true, ["vlan"] = vlan, ["vlan_enabled"] = true,
    };

    private static JsonObject Zone(string id, string name, string? key, params string[] networks) => new()
    {
        ["_id"] = id, ["name"] = name, ["zone_key"] = key, ["network_ids"] = new JsonArray(networks.Select(n => (JsonNode?)n).ToArray()),
    };

    private static JsonObject Side(string zone, string[]? ips = null, string? mac = null)
    {
        var side = new JsonObject { ["zone_id"] = zone, ["matching_target"] = ips != null ? "IP" : mac != null ? "CLIENT" : "ANY", ["port_matching_type"] = "ANY" };
        if (ips != null) side["ips"] = new JsonArray(ips.Select(i => (JsonNode?)i).ToArray());
        if (mac != null) side["client_macs"] = new JsonArray(mac);
        return side;
    }

    private static JsonObject Policy(string id, string action, JsonObject source, JsonObject destination, long index, bool predefined = false) => new()
    {
        ["_id"] = id, ["name"] = id, ["action"] = action, ["enabled"] = true, ["predefined"] = predefined, ["index"] = index, ["protocol"] = "all",
        ["ip_version"] = "BOTH", ["connection_state_type"] = "ALL", ["schedule"] = new JsonObject { ["mode"] = "ALWAYS" }, ["source"] = source, ["destination"] = destination,
    };

    /// <summary>Home and IoT share Internal, Guest sits in Hotspot; UniFi's defaults let all of them out.</summary>
    private static ConfigState Site(params JsonObject[] policies)
    {
        var s = new ConfigState();
        s.Collections["networkconf"] = [Net("n-home", "Home", 10, "10.0.1.1/24"), Net("n-iot", "IoT", 30, "10.0.30.1/24"), Net("n-guest", "Guest", 40, "10.0.40.1/24")];
        s.Collections["firewall_zone"] =
        [
            Zone("z-int", "Internal", "internal", "n-home", "n-iot"), Zone("z-hot", "Hotspot", "hotspot", "n-guest"),
            Zone("z-ext", "External", "external"), Zone("z-gw", "Gateway", "gateway"),
        ];
        s.Collections["firewall_policy"] =
        [
            .. policies,
            Policy("int-ext", "ALLOW", Side("z-int"), Side("z-ext"), 2147483647, predefined: true),
            Policy("hot-ext", "ALLOW", Side("z-hot"), Side("z-ext"), 2147483647, predefined: true),
        ];
        s.Collections["nat"] = [];
        s.Collections["firewallgroup"] = [];
        return s;
    }

    private static readonly JsonObject GuestBlocked = Policy("guest-block", "BLOCK", Side("z-hot"), Side("z-ext", [Modem]), 10000);

    private static ModemAccessFix.Equipment Equipment(params ManagementHost[] hosts) => new([new(Modem, "Dish", 9200)], [], hosts);

    private static (ConfigState Planned, PlanDocument Doc, List<string> Notes) Fix(ConfigState live, ModemAccessFix.Equipment equipment)
    {
        var fix = ModemAccessFix.Build(live, Modem, equipment)!;
        var doc = PlanBuilder.Build(fix.Desired, live, Options);
        return (PlanBuilder.PlannedState(live, doc), doc, fix.Notes);
    }

    private static int Exposed(ConfigState s, ModemAccessFix.Equipment equipment) =>
        ModemAccessFix.Exposures(s, ZonePaths.Parse(s, s.Get("firewall_policy")).Keys.ToList(), "z-ext", equipment).Count;

    private static List<string> Order(ConfigState s, string zone) => s.Get("firewall_policy")
        .Where(p => p["source"]!["zone_id"]!.ToString() == zone).OrderBy(p => p["index"]!.GetValue<long>()).Select(p => p["name"]!.ToString()).ToList();

    [Theory]
    [InlineData(false, false, 1)] // isolated with internet and no device location: classed as IoT, so untrusted
    [InlineData(true, false, 0)]  // the switches are there: Management, as the audit classes it
    [InlineData(true, true, 1)]   // set to IoT in Network Reference: that wins over the switches
    public void ClassesNetworksAsTheAuditDoes(bool switchesThere, bool setToIot, int exposed)
    {
        var live = Site((JsonObject)GuestBlocked.DeepClone());
        var annex = live.Get("networkconf").Single(n => n["_id"]!.ToString() == "n-iot");
        annex["name"] = "Example Annex";
        annex["network_isolation_enabled"] = true;
        var equipment = Equipment() with
        {
            PurposeOverrides = setToIot ? new() { ["n-iot"] = "IoT" } : null,
            Devices = System.Text.Json.JsonDocument.Parse(switchesThere ? """[{ "type": "usw", "name": "Switch", "ip": "10.0.30.2" }]""" : "[]").RootElement,
        };

        Exposed(live, equipment).Should().Be(exposed);
    }

    [Fact]
    public void BlocksOnlyTheUntrustedNetwork_OnEveryPort()
    {
        var live = Site((JsonObject)GuestBlocked.DeepClone());
        Exposed(live, Equipment()).Should().Be(1);

        var (planned, doc, _) = Fix(live, Equipment());

        Exposed(planned, Equipment()).Should().Be(0, "the audit no longer finds it");
        var body = doc.Operations.Single(o => o.Action == PlanAction.Create).Body!;
        body["action"]!.ToString().Should().Be("BLOCK");
        body["protocol"]!.ToString().Should().Be("all");
        body["source"]!["network_ids"]!.AsArray().Select(n => n!.ToString()).Should().Equal("n-iot");
        body["destination"]!["ips"]!.AsArray().Select(n => n!.ToString()).Should().Equal(Modem);
        body["destination"]!["port_matching_type"]!.ToString().Should().Be("ANY");
        ZonePaths.Allows(planned, "n-iot", Modem, "udp", 12345).Should().BeFalse("no port is left open");
        ((JsonObject)body).ContainsKey("index").Should().BeFalse("the console sets it from the reorder");
        ZonePaths.Allows(planned, "n-home", Modem, "tcp", 443).Should().BeTrue("Home is trusted");
        ZonePaths.Allows(planned, "n-iot", "192.0.2.10", "tcp", 443).Should().BeTrue("IoT keeps the internet");
    }

    [Fact]
    public void OnePolicyPerSourceZone()
    {
        var (planned, doc, _) = Fix(Site(), Equipment());

        Exposed(planned, Equipment()).Should().Be(0);
        doc.Operations.Where(o => o.Action == PlanAction.Create).Select(o => o.Body!["source"]!["zone_id"]!.ToString()).Should().BeEquivalentTo("z-int", "z-hot");
    }

    [Fact]
    public void GoesAboveTheOperatorsOwnAllow_AndAppliesInThatOrder()
    {
        var live = Site((JsonObject)GuestBlocked.DeepClone(), Policy("early", "ALLOW", Side("z-int", ["10.0.30.5"]), Side("z-ext"), 10000),
            Policy("open", "ALLOW", Side("z-int"), Side("z-ext"), 10001));

        var (planned, doc, _) = Fix(live, Equipment());

        Exposed(planned, Equipment()).Should().Be(0);
        Order(planned, "z-int").Should().Equal("Block Access to Dish", "early", "open", "int-ext");
        var reorder = doc.Operations.Single(o => o.Action == PlanAction.Reorder);
        reorder.Body!["before_predefined_ids"]!.AsArray().Should().HaveCount(3, "the block goes ahead of UniFi's own policies, with every custom one listed");
        doc.Operations.Single(o => o.Action == PlanAction.Create).WriteFields.Should().NotContain("index", "the reorder sets it");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMonitoringHostOnTheBlockedNetwork_KeepsItsAccess(bool customAllow)
    {
        var agent = new ManagementHost("10.0.30.9", "Agent");
        JsonObject[] extra = customAllow ? [Policy("open", "ALLOW", Side("z-int"), Side("z-ext"), 10001)] : [];
        var live = Site([(JsonObject)GuestBlocked.DeepClone(), .. extra]);

        var (planned, _, notes) = Fix(live, Equipment(agent));

        Order(planned, "z-int").Take(2).Should().Equal("Allow Agent to Dish", "Block Access to Dish");
        Exposed(planned, Equipment(agent)).Should().Be(0);
        notes.Should().ContainSingle(n => n.StartsWith("Agent (10.0.30.9)"));
    }

    [Fact]
    public void AMonitoringHostElsewhere_OrAlreadyAllowedAbove_GetsNoPolicy()
    {
        var allowed = Policy("mine", "ALLOW", Side("z-int", ["10.0.30.9"]), Side("z-ext", [Modem]), 10000);

        Fix(Site((JsonObject)GuestBlocked.DeepClone()), Equipment(new ManagementHost("10.0.1.9", "Server"))).Doc.Operations
            .Count(o => o.Action == PlanAction.Create).Should().Be(1);
        Fix(Site((JsonObject)GuestBlocked.DeepClone(), allowed), Equipment(new ManagementHost("10.0.30.9", "Agent"))).Doc.Operations
            .Count(o => o.Action == PlanAction.Create).Should().Be(1);
    }

    [Fact]
    public void AnExceptionBelowTheNewBlock_IsNamed_AndOneAboveIsNot()
    {
        var open = Policy("open", "ALLOW", Side("z-int"), Side("z-ext"), 10001);
        var phone = Side("z-int", mac: "aa:bb:cc:dd:ee:ff");

        Fix(Site((JsonObject)GuestBlocked.DeepClone(), open, Policy("phone", "ALLOW", phone, Side("z-ext", [Modem]), 10002)), Equipment())
            .Notes.Should().ContainSingle(n => n.StartsWith("phone:"));
        Fix(Site((JsonObject)GuestBlocked.DeepClone(), (JsonObject)open.DeepClone(),
                Policy("phone", "ALLOW", (JsonObject)phone.DeepClone(), Side("z-ext", [Modem]), 10000)), Equipment())
            .Notes.Should().BeEmpty();
    }

    private const string Mac = "00:11:22:33:44:55";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GoesAboveASingleDevicesOwnAllow(bool byMac)
    {
        var allow = Policy("nvr-out", "ALLOW", byMac ? Side("z-int", mac: Mac) : Side("z-int", ["10.0.30.5"]), Side("z-ext"), 10000);
        var live = Site((JsonObject)GuestBlocked.DeepClone(), allow);
        var equipment = Equipment() with { Clients = new Dictionary<string, KnownClient> { [Mac] = new() { Mac = Mac, Name = "NVR", NetworkId = "n-iot", Ip = "10.0.30.5" } } };

        var (planned, _, _) = Fix(live, equipment);

        Order(planned, "z-int").Should().Equal("Block Access to Dish", "nvr-out", "int-ext");
        planned.Get("firewall_policy").Single(p => p["name"]?.ToString() == "Block Access to Dish")["description"]?.ToString()
            .Should().Be("Created by Network Optimizer's Fix it for me feature");
        Exposed(planned, equipment).Should().Be(0);
    }

    /// <summary>What the fix wrote when it covered the management ports only.</summary>
    private static JsonObject PortsOnly(string name, string action, JsonObject source, long index, string description = "Fix it for me")
    {
        var destination = Side("z-ext", [Modem]);
        destination["port_matching_type"] = "SPECIFIC";
        destination["port"] = "22,80,443,9200";
        var policy = Policy(name, action, source, destination, index);
        policy["protocol"] = "tcp";
        policy["description"] = description;
        return policy;
    }

    private static JsonObject FromIot() => new() { ["zone_id"] = "z-int", ["matching_target"] = "NETWORK", ["network_ids"] = new JsonArray("n-iot"), ["port_matching_type"] = "ANY" };

    [Fact]
    public void AnEarlierFixOnThePortsOnly_StillStands() =>
        ModemAccessFix.Build(Site((JsonObject)GuestBlocked.DeepClone(), PortsOnly("Block Access to Dish", "BLOCK", FromIot(), 10000)), Modem, Equipment())
            .Should().BeNull("the management ports are blocked");

    [Theory]
    [InlineData("Fix it for me")]
    [InlineData("Created by Network Optimizer's Fix it for me feature")]
    public void AnEarlierFixOnThePortsOnly_IsWidened_ForAPortTheDeviceAnswersOn(string description)
    {
        var live = Site((JsonObject)GuestBlocked.DeepClone(), PortsOnly("Block Access to Dish", "BLOCK", FromIot(), 10000, description));
        var equipment = Equipment() with { Modems = [new(Modem, "Dish", 9200), new(Modem, null, 5510)] };

        var (planned, doc, _) = Fix(live, equipment);

        doc.Operations.Should().ContainSingle(o => o.Action == PlanAction.Update).And.NotContain(o => o.Action == PlanAction.Create);
        Exposed(planned, equipment).Should().Be(0);
    }

    [Fact]
    public void WhatTheAuditFoundByDialing_ReachesTheFix()
    {
        const string unmonitored = "192.168.18.1";
        var live = Site((JsonObject)GuestBlocked.DeepClone(), PortsOnly("Block Access to Dish", "BLOCK", FromIot(), 10000));

        ModemAccessFix.Build(live, Modem, Equipment() with { Modems = ModemAccessFix.WithAudited(Equipment().Modems, Modem) })
            .Should().NotBeNull("the audit raised it for a port only this device opens");
        ModemAccessFix.Build(live, unmonitored, Equipment() with { Modems = ModemAccessFix.WithAudited(Equipment().Modems, unmonitored) }).Should().NotBeNull();
        ModemAccessFix.Build(live, unmonitored, Equipment()).Should().BeNull("monitoring does not know it");
        ModemAccessFix.WithAudited(Equipment().Modems, null).Should().Equal(Equipment().Modems);
    }

    [Fact]
    public void AnEarlierFix_BelowADevicesAllow_IsMovedAndWidened_NotRepeated()
    {
        var agent = new ManagementHost("10.0.30.9", "Agent");
        var live = Site([(JsonObject)GuestBlocked.DeepClone(), Policy("nvr-out", "ALLOW", Side("z-int", ["10.0.30.5"]), Side("z-ext"), 10000),
            PortsOnly("Allow Agent to Dish", "ALLOW", Side("z-int", ["10.0.30.9"]), 10001), PortsOnly("Block Access to Dish", "BLOCK", FromIot(), 10002)]);
        Exposed(live, Equipment(agent)).Should().Be(1, "the device gets past the block");

        var (planned, doc, _) = Fix(live, Equipment(agent));

        doc.Errors.Should().BeEmpty();
        doc.Operations.Should().NotContain(o => o.Action == PlanAction.Create || o.Action == PlanAction.Delete);
        Order(planned, "z-int").Should().Equal("Allow Agent to Dish", "Block Access to Dish", "nvr-out", "int-ext");
        Exposed(planned, Equipment(agent)).Should().Be(0);
        ZonePaths.Allows(planned, "n-iot", Modem, "udp", 12345).Should().BeFalse();
        planned.Get("firewall_policy").Single(p => p["name"]!.ToString() == "Allow Agent to Dish")["protocol"]!.ToString().Should().Be("all", "the agent still pings the device");
        ModemAccessFix.Build(planned, Modem, Equipment(agent)).Should().BeNull("a second run has nothing to do");
    }

    [Fact]
    public void AnAllowForSomePorts_DoesNotCountAsTheHostsAccess()
    {
        var some = Policy("mine", "ALLOW", Side("z-int", ["10.0.30.9"]), Side("z-ext", [Modem]), 10000);
        some["protocol"] = "tcp";

        var (planned, _, _) = Fix(Site((JsonObject)GuestBlocked.DeepClone(), some), Equipment(new ManagementHost("10.0.30.9", "Agent")));

        Order(planned, "z-int").Should().Equal("mine", "Allow Agent to Dish", "Block Access to Dish", "int-ext");
    }

    [Fact]
    public void NothingExposed_NoTarget_OrAnotherAddress_IsNoFix()
    {
        var blocked = Site((JsonObject)GuestBlocked.DeepClone(), Policy("iot-block", "BLOCK", Side("z-int"), Side("z-ext", [Modem]), 10001));

        ModemAccessFix.Build(blocked, Modem, Equipment()).Should().BeNull();
        ModemAccessFix.Build(Site(), null, Equipment()).Should().BeNull();
        ModemAccessFix.Build(Site(), "192.0.2.77", Equipment()).Should().BeNull();
    }

    [Theory]
    [InlineData("198.51.100.0/24", true)]
    [InlineData("192.168.100.0/24", false)]
    public void AnOwnBlockListAhead_IsJudgedByItsLiveMembers(string member, bool exposed)
    {
        // The config read keeps Network Optimizer's own groups without their members.
        var list = Policy("Net. Opt. Public Lists (Outbound)", "BLOCK", Side("z-int"), new JsonObject
        {
            ["zone_id"] = "z-ext", ["matching_target"] = "IP", ["matching_target_type"] = "OBJECT", ["ip_group_id"] = "g-own", ["port_matching_type"] = "ANY",
        }, 10000);
        var live = Site((JsonObject)GuestBlocked.DeepClone(), list);
        live.Collections["firewallgroup"] = [new JsonObject { ["_id"] = "g-own", ["name"] = "Net. Opt. Public Lists Outbound (IPv4)", ["group_type"] = "address-group" }];
        var equipment = Equipment() with
        {
            LiveGroups = [new() { Id = "g-own", Name = "Net. Opt. Public Lists Outbound (IPv4)", GroupType = "address-group", GroupMembers = [member] }],
        };

        ModemAccessFix.Build(live, Modem, Equipment()).Should().BeNull("a block whose addresses are unknown may already cover the device");
        (ModemAccessFix.Build(live, Modem, equipment) != null).Should().Be(exposed);
        if (exposed) Order(Fix(live, equipment).Planned, "z-int").Should().Equal("Net. Opt. Public Lists (Outbound)", "Block Access to Dish", "int-ext");
    }

    [Fact]
    public void PurposeOverrides_AreTheAudits()
    {
        var trusted = Equipment() with { PurposeOverrides = new() { ["n-iot"] = "Home", ["n-guest"] = "Home" } };

        ModemAccessFix.Build(Site(), Modem, trusted).Should().BeNull("the operator marked both networks as trusted");
    }
}
