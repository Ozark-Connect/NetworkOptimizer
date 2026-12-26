using System.Text.Json.Nodes;
using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Threats.Blocking;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services.ChangeControl;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

public class PlanOrderTests
{
    private static JsonObject Device(string profile) => new()
    {
        ["_id"] = "dev1", ["mac"] = "aa:bb:cc:00:00:01", ["name"] = "Switch", ["type"] = "usw",
        ["port_overrides"] = new JsonArray(new JsonObject { ["port_idx"] = 5, ["portconf_id"] = profile }),
    };

    [Fact]
    public void ProfileDelete_RunsAfterTheDeviceUpdateThatReleasesIt()
    {
        // Rolling back a change that created a profile and put a port on it.
        var live = new ConfigState();
        live.Collections["portconf"] = [new JsonObject { ["_id"] = "p-old", ["name"] = "Default" }, new JsonObject { ["_id"] = "p-new", ["name"] = "Cameras" }];
        live.Collections["device"] = [Device("p-new")];
        var desired = new ConfigState();
        desired.Collections["portconf"] = [new JsonObject { ["_id"] = "p-old", ["name"] = "Default" }];
        desired.Collections["device"] = [Device("p-old")];

        var doc = PlanBuilder.Build(desired, live, new PlanOptions { Collections = new HashSet<string> { "portconf", "device" } });

        var update = doc.Operations.FindIndex(o => o.Collection == "device" && o.Action == PlanAction.Update);
        var delete = doc.Operations.FindIndex(o => o.Collection == "portconf" && o.Action == PlanAction.Delete);
        update.Should().BeGreaterThanOrEqualTo(0);
        delete.Should().BeGreaterThan(update);
        doc.Operations[update].ManagementPath.Should().BeTrue();
    }

    private static JsonObject Policy(string id, long index, string src = "z-ext", string dst = "z-vpn", string? name = null) => new()
    {
        ["_id"] = id, ["name"] = name ?? id, ["action"] = "BLOCK", ["enabled"] = true, ["predefined"] = false, ["index"] = index,
        ["source"] = new JsonObject { ["zone_id"] = src, ["matching_target"] = "ANY" },
        ["destination"] = new JsonObject { ["zone_id"] = dst, ["matching_target"] = "ANY" },
    };

    private static JsonObject Predefined(long index) => new()
    {
        ["_id"] = $"pre-{index}", ["name"] = "Block All Traffic", ["action"] = "BLOCK", ["predefined"] = true, ["index"] = index,
        ["source"] = new JsonObject { ["zone_id"] = "z-ext" }, ["destination"] = new JsonObject { ["zone_id"] = "z-vpn" },
    };

    private static ConfigState Policies(params JsonObject[] policies)
    {
        var state = new ConfigState();
        state.Collections["firewall_zone"] = [new JsonObject { ["_id"] = "z-ext", ["name"] = "External" }, new JsonObject { ["_id"] = "z-vpn", ["name"] = "Vpn" }];
        state.Collections["firewall_policy"] = [.. policies];
        return state;
    }

    private static List<string> Before(PlanDocument doc) =>
        doc.Operations.Single(o => o.Action == PlanAction.Reorder).Body!["before_predefined_ids"]!.AsArray().Select(n => n!.ToString()).ToList();

    /// <summary>The Baseline's site after its first outbound block: its own Network List and policies, ahead of the user's.</summary>
    private static (ConfigState Baseline, ConfigState Live) FirstOutboundBlock(params JsonObject[] liveUserPolicies)
    {
        var baseline = Policies(Policy("a", 10000, "z-vpn", "z-ext"), Policy("b", 10001, "z-vpn", "z-ext"));
        baseline.Collections["firewallgroup"] = [];
        var live = Policies([Policy("own4", 9998, "z-vpn", "z-ext", ManagedFirewallPolicies.BlocklistOutbound),
            Policy("own6", 9999, "z-vpn", "z-ext", ManagedFirewallPolicies.BlocklistOutbound), .. liveUserPolicies]);
        live.Collections["firewallgroup"] = [new JsonObject { ["_id"] = "g4", ["name"] = GatewayBlocklist.OwnOutNameV4, ["group_type"] = "address-group",
            ["group_members"] = new JsonArray("203.0.113.7") }];
        return (baseline, live);
    }

    [Fact]
    public void ThreatIntelligencesFirstOutboundBlock_IsNoDrift_AndNoPlanDeletesOrMovesIt()
    {
        var (baseline, live) = FirstOutboundBlock(Policy("a", 10000, "z-vpn", "z-ext"), Policy("b", 10001, "z-vpn", "z-ext"));
        var options = new PlanOptions { SameSite = true, DeleteMissing = true };

        DriftCalculator.DriftObjects(baseline, live, options).Objects.Should().BeEmpty();
        PlanBuilder.Build(baseline, live, options).Operations.Should().BeEmpty();
        // Gone again once the last block ends: a Snapshot that has them does not bring them back.
        DriftCalculator.DriftObjects(live, baseline, options).Objects.Should().BeEmpty();
        PlanBuilder.Build(live, baseline, options).Operations.Should().BeEmpty();
    }

    [Fact]
    public void ThreatIntelligencesFirstOutboundBlock_IsCreditedToIt_InChanges()
    {
        var (baseline, live) = FirstOutboundBlock(Policy("a", 10000, "z-vpn", "z-ext"), Policy("b", 10001, "z-vpn", "z-ext"));

        var change = ChangeAttributor.Attribute(ConfigDiffEngine.Compare(baseline, live).Objects, [], [], DateTime.UtcNow, false)
            .Should().ContainSingle().Which;

        change.ActorKind.Should().Be(ConfigChangeActorKind.NetworkOptimizer);
        change.ActorName.Should().Be("Threat Intelligence");
        change.Objects.Should().HaveCount(3);
    }

    [Fact]
    public void Reorder_OfTheUsersPolicies_KeepsTheOutboundBlocksAhead()
    {
        var (baseline, live) = FirstOutboundBlock(Policy("b", 10000, "z-vpn", "z-ext"), Policy("a", 10001, "z-vpn", "z-ext"));

        Before(PlanBuilder.Build(baseline, live, new PlanOptions { SameSite = true, DeleteMissing = true }))
            .Should().Equal("own4", "own6", "a", "b");
    }

    [Fact]
    public void Reorder_MatchesAThreatIntelligencePolicyReCreatedSinceTheBaseline_ByName()
    {
        // Return to Baseline: a Threat Intelligence policy re-created since the Baseline (a new ID) matches the Baseline's
        // by name, so it takes the Baseline's spot (after the exception) and is listed: nothing is left out of the reorder.
        var baseline = Policies(Policy("bl", 10001, name: "Net. Opt. Blocklist"), Policy("exc", 10005, name: "Net. Opt. Exception"),
            Policy("pl-old", 10006, name: "Net. Opt. Public Lists"), Predefined(30000));
        var live = Policies(Policy("bl", 10001, name: "Net. Opt. Blocklist"), Policy("pl-new", 10002, name: "Net. Opt. Public Lists"),
            Policy("exc", 10003, name: "Net. Opt. Exception"), Predefined(30000));

        var doc = PlanBuilder.Build(baseline, live, new PlanOptions { Collections = new HashSet<string> { "firewall_policy" } });

        doc.Errors.Should().BeEmpty();
        doc.Operations.Should().NotContain(o => o.Action == PlanAction.Delete);
        Before(doc).Should().Equal("bl", "exc", "pl-new");
    }

    [Fact]
    public void Reorder_CarriesItsMovesByName_ForReviewPlan()
    {
        // Two live policies share a name; the moves are worked out on IDs and shown by name.
        var desired = Policies(Policy("c", 10001, name: "Gamma"), Policy("d1", 10002, name: "Same"), Policy("a", 10003, name: "Alpha"),
            Policy("b", 10004, name: "Beta"), Policy("d2", 10005, name: "Same"), Predefined(30000));
        var live = Policies(Policy("d1", 10001, name: "Same"), Policy("a", 10002, name: "Alpha"), Policy("b", 10003, name: "Beta"),
            Policy("c", 10004, name: "Gamma"), Policy("d2", 10005, name: "Same"), Predefined(30000));

        var doc = PlanBuilder.Build(desired, live, new PlanOptions { Collections = new HashSet<string> { "firewall_policy" } });

        var move = doc.Operations.Single(o => o.Action == PlanAction.Reorder).OrderMoves.Should().ContainSingle().Subject;
        move.Name.Should().Be("Gamma");
        (move.From, move.To).Should().Be((4, 1));
        move.Before.Select(n => n.Name).Should().Equal("Alpha", "Beta", "Gamma", "Same");
        move.After.Select(n => n.Name).Should().Equal("Gamma", "Same", "Alpha");
    }

    [Fact]
    public void Reorder_CarriesANewPolicyAsAdded_AndSurvivesStorage()
    {
        var live = Policies(Policy("a", 10001, name: "Alpha"), Predefined(30000));
        var desired = Policies(Policy("a", 10001, name: "Alpha"), Predefined(30000));
        desired.Collections["firewall_policy"].Add(new JsonObject
        {
            ["name"] = "Test", ["action"] = "BLOCK", ["enabled"] = true, ["predefined"] = false,
            ["source"] = new JsonObject { ["zone_id"] = "z-ext", ["matching_target"] = "ANY" },
            ["destination"] = new JsonObject { ["zone_id"] = "z-vpn", ["matching_target"] = "ANY" },
        });

        var doc = PlanBuilder.Build(desired, live, new PlanOptions { Collections = new HashSet<string> { "firewall_policy" } });
        var stored = System.Text.Json.JsonSerializer.Deserialize<PlanDocument>(System.Text.Json.JsonSerializer.Serialize(doc))!;

        var added = stored.Operations.Single(o => o.Action == PlanAction.Reorder).OrderMoves.Should().ContainSingle().Subject;
        (added.Name, added.From, added.To).Should().Be(("Test", 0, 2));
        added.After.Select(n => n.Name).Should().Equal("Alpha", "Test", "end of list");
    }

    [Fact]
    public void Reorder_SurvivesAConsoleThatRepeatsAPolicyId()
    {
        // Seen on a UDM Pro: the console listed one policy id twice (issue #1333).
        static JsonObject Derived() => new()
        {
            ["_id"] = "repeated-id", ["name"] = "Derived", ["action"] = "ALLOW", ["predefined"] = true,
            ["index"] = 30001, ["source"] = new JsonObject { ["zone_id"] = "z-ext" }, ["destination"] = new JsonObject { ["zone_id"] = "z-vpn" },
        };
        var desired = Policies(Policy("a", 10001), Policy("b", 10002), Predefined(30000), Derived(), Derived());
        var live = Policies(Policy("b", 10001), Policy("a", 10002), Predefined(30000), Derived(), Derived());

        var doc = PlanBuilder.Build(desired, live, new PlanOptions { Collections = new HashSet<string> { "firewall_policy" } });

        doc.Errors.Should().BeEmpty();
        Before(doc).Should().Equal("a", "b");
    }

    [Fact]
    public void Reorder_LeavesOutAThreatIntelligencePolicyTheConsoleDoesNotHaveYet()
    {
        // Return to Baseline mid-provision: Threat Intelligence has not re-created its policy yet. The plan never creates it
        // (Threat Intelligence does), so the reorder must not name it: it would wait on a create that never comes.
        var baseline = Policies(Policy("a", 10001), Policy("bl", 10002, name: "Net. Opt. Blocklist"), Policy("b", 10003), Predefined(30000));
        var live = Policies(Policy("b", 10001), Policy("a", 10002), Predefined(30000));

        var doc = PlanBuilder.Build(baseline, live, new PlanOptions { Collections = new HashSet<string> { "firewall_policy" } });

        doc.Operations.Should().NotContain(o => o.Action == PlanAction.Create);
        doc.Operations.Should().NotContain(o => o.Body != null && o.Body.ToJsonString().Contains(PlanBuilder.RefPrefix));
        Before(doc).Should().Equal("a", "b");
    }

    [Fact]
    public void Reorder_IsNotWritten_WhenOnlyAThreatIntelligencePolicyTheConsoleLacksDiffers()
    {
        var baseline = Policies(Policy("a", 10001), Policy("bl", 10002, name: "Net. Opt. Blocklist"), Policy("b", 10003), Predefined(30000));
        var live = Policies(Policy("a", 10001), Policy("b", 10002), Predefined(30000));

        var doc = PlanBuilder.Build(baseline, live, new PlanOptions { Collections = new HashSet<string> { "firewall_policy" } });

        doc.Operations.Should().BeEmpty("the order the plan writes is already the console's");
    }

    [Fact]
    public void Reorder_InARollBack_ListsPoliciesOutsideItsObjects()
    {
        var before = Policies(Policy("a", 10001), Policy("b", 10002), Predefined(30000));
        var live = Policies(Policy("x", 10001), Policy("b", 10002), Policy("a", 10003), Predefined(30000));

        var doc = PlanBuilder.Build(before, live, new PlanOptions
        {
            Collections = new HashSet<string> { "firewall_policy" },
            OnlyObjects = new HashSet<(string, string)> { ("firewall_policy", "a"), ("firewall_policy", "b") },
        });

        // x was first and stays first: the Roll Back never wrote it.
        Before(doc).Should().Equal("x", "a", "b");
    }

    [Fact]
    public void Reorder_LeavesOutAPolicyTheEditMovesToAnotherPair()
    {
        var live = Policies(Policy("a", 10001), Policy("b", 10002), Policy("c", 10003), Predefined(30000));
        live.Collections["firewall_zone"].Add(new JsonObject { ["_id"] = "z-iot", ["name"] = "IoT" });
        var desired = live.Clone();
        var list = desired.Collections["firewall_policy"];
        list[0]["index"] = 10003L;
        list[2]["index"] = 10001L;
        list[1]["destination"]!["zone_id"] = "z-iot";

        var doc = PlanBuilder.Build(desired, live, new PlanOptions { Collections = new HashSet<string> { "firewall_policy", "firewall_zone" } });

        doc.Operations.Where(o => o.Action == PlanAction.Reorder && o.Key.EndsWith("z-ext>z-vpn")).Should().ContainSingle()
            .Which.Body!["before_predefined_ids"]!.AsArray().Select(n => n!.ToString()).Should().Equal("c", "a");
    }

    [Fact]
    public void Reorder_StillListsAPolicyAboutToBeDeleted()
    {
        var desired = Policies(Policy("b", 10001), Policy("a", 10002), Predefined(30000));
        var live = Policies(Policy("a", 10001), Policy("gone", 10002), Policy("b", 10003), Predefined(30000));

        var doc = PlanBuilder.Build(desired, live, new PlanOptions { Collections = new HashSet<string> { "firewall_policy" } });

        doc.Operations.Should().Contain(o => o.Action == PlanAction.Delete && o.ObjectId == "gone");
        Before(doc).Should().BeEquivalentTo(["b", "a", "gone"]);
    }
}
