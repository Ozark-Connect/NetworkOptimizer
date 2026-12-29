using System.Text.Json.Nodes;
using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web.Services.ChangeControl;
using Xunit;
using static NetworkOptimizer.Web.Tests.ChangeControl.ConfigDiffEngineTests;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

/// <summary>
/// Removing a client from Edit forgets it in UniFi (cmd/stamgr forget-sta; DELETE rest/user/{id} is a 404). Nothing
/// else ever forgets one: a Roll Back or Restore would forget every client that joined after its snapshot.
/// </summary>
public class ClientForgetTests
{
    private static readonly DateTime Now = new(2026, 11, 1, 23, 0, 0, DateTimeKind.Utc);

    private static ConfigState Site() => State(
        ("user", """{"_id":"u1","mac":"aa:bb:cc:dd:ee:01","name":"Printer"}"""),
        ("user", """{"_id":"u2","mac":"aa:bb:cc:dd:ee:02","name":"Rig"}"""));

    private static ConfigState WithoutPrinter()
    {
        var desired = Site();
        desired.Collections["user"].RemoveAll(u => u["_id"]!.ToString() == "u1");
        return desired;
    }

    private static readonly HashSet<string> Clients = ["user"];

    [Fact]
    public void Edit_AClientRemoved_IsForgottenByMac_AsAnItemToAcknowledge()
    {
        var doc = PlanBuilder.Build(WithoutPrinter(), Site(), new PlanOptions { Collections = Clients, ForgetClients = true });

        var op = doc.Operations.Should().ContainSingle().Subject;
        op.Action.Should().Be(PlanAction.Delete);
        op.ObjectId.Should().Be("u1");
        op.Body!["mac"]!.ToString().Should().Be("aa:bb:cc:dd:ee:01");
        op.Tier.Should().Be(PlanTiers.Acknowledge, "each forget is reviewed, and can be unticked");
        op.Reasons.Should().Contain("Forgets the client in UniFi Network");
    }

    [Fact]
    public void Edit_AClientWithNoConfig_IsNeverForgotten_NorCutFromLists()
    {
        // The Clients file lists only clients with config, so every plain device is absent from it.
        var live = Site();
        live.Collections["user"].Add(new JsonObject { ["_id"] = "u3", ["mac"] = "aa:bb:cc:dd:ee:03" });
        live.Collections["network_members_group"] = [new JsonObject { ["_id"] = "g1", ["name"] = "Kids", ["members"] = new JsonArray("u3", "u2") }];
        var desired = live.Clone();
        desired.Collections["user"].RemoveAll(u => u["_id"]!.ToString() == "u3");

        DeleteCascade.Removed(ConfigCollections.Get("user")!, live, desired).Should().BeEmpty();
        DeleteCascade.Apply(live, desired, ["user"]).Should().BeEmpty();
        desired.Get("network_members_group")[0]["members"]!.AsArray().Should().HaveCount(2);
        PlanBuilder.Build(desired, live, new PlanOptions { Collections = Clients, ForgetClients = true }).Operations.Should().BeEmpty();
    }

    [Fact]
    public void ClearingAClientsOnlySetting_IsANameUpdate_NotAForget_AndRollingItBackIsNotACreate()
    {
        // The record stays in UniFi with an empty name, so it has no config left on one side.
        var cleared = Site();
        cleared.Collections["user"].Single(u => u["_id"]!.ToString() == "u1")["name"] = "";

        var clear = PlanBuilder.Build(cleared, Site(), new PlanOptions { Collections = Clients, ForgetClients = true });
        clear.Operations.Should().ContainSingle().Which.Action.Should().Be(PlanAction.Update);

        var rollBack = PlanBuilder.Build(Site(), cleared, new PlanOptions { Collections = Clients });
        var op = rollBack.Operations.Should().ContainSingle().Subject;
        op.Action.Should().Be(PlanAction.Update, "the client is still in UniFi; creating it is refused as a taken MAC");
        op.ObjectId.Should().Be("u1");
    }

    [Fact]
    public void Edit_AnEntryAddedForAClientUniFiKnows_RenamesThatRecord_NotCreatesOne()
    {
        // The client is in UniFi with no config, so it is not in the Clients file; the edit adds it by MAC alone.
        var live = Site();
        live.Collections["user"].Add(new JsonObject { ["_id"] = "u9", ["mac"] = "aa:bb:cc:dd:ee:09", ["name"] = "", ["hostname"] = "PC-09" });
        var desired = Site();
        desired.Collections["user"].Add(new JsonObject { ["mac"] = "aa:bb:cc:dd:ee:09", ["name"] = "PC" });

        var op = PlanBuilder.Build(desired, live, new PlanOptions { Collections = Clients, ForgetClients = true })
            .Operations.Should().ContainSingle().Subject;
        op.Action.Should().Be(PlanAction.Update);
        op.ObjectId.Should().Be("u9");
    }

    [Fact]
    public void Edit_ANameLineRemoved_ClearsTheNameWithAnEmptyString()
    {
        // rest/user refuses "name": null (api.err.InvalidPayload); "" clears it.
        var desired = Site();
        desired.Collections["user"].Single(u => u["_id"]!.ToString() == "u1").Remove("name");

        var op = PlanBuilder.Build(desired, Site(), new PlanOptions { Collections = Clients, ForgetClients = true })
            .Operations.Should().ContainSingle().Subject;
        op.Action.Should().Be(PlanAction.Update);
        op.Body!["name"]!.GetValue<string>().Should().BeEmpty();

        // "name:" with no value parses to null: the same clear.
        var bare = Site();
        bare.Collections["user"].Single(u => u["_id"]!.ToString() == "u1")["name"] = null;
        PlanBuilder.Build(bare, Site(), new PlanOptions { Collections = Clients, ForgetClients = true })
            .Operations.Should().ContainSingle().Which.Body!["name"]!.GetValue<string>().Should().BeEmpty();

        // Verified after the write, the cleared name reads back "" against the file's missing line: no difference.
        var def = ConfigCollections.Get("user")!;
        ConfigDiffEngine.CompareObjects(def, new JsonObject { ["_id"] = "u1", ["mac"] = "aa:bb:cc:dd:ee:01" },
            new JsonObject { ["_id"] = "u1", ["mac"] = "aa:bb:cc:dd:ee:01", ["name"] = "" }).Should().BeNull();
    }

    private const string ApMac = "00:11:22:33:44:55";

    private static ConfigState ClientWith(string fields) =>
        State(("user", $$"""{"_id":"u1","mac":"aa:bb:cc:dd:ee:01","name":"TV"{{fields}}}"""));

    [Theory]
    [InlineData("")]
    [InlineData(",\"fixed_ap_enabled\":null,\"fixed_ap_mac\":null")]
    [InlineData(",\"fixed_ap_enabled\":false")]
    [InlineData(",\"fixed_ap_enabled\":false,\"fixed_ap_mac\":\"00:11:22:33:44:66\"")]
    public void RollBack_AnApLock_TurnsItOff_AndLeavesTheMacUniFiKeeps(string unlocked)
    {
        var live = ClientWith($",\"fixed_ap_enabled\":true,\"fixed_ap_mac\":\"{ApMac}\"");
        var target = ClientWith(unlocked);

        var doc = PlanBuilder.Build(target, live, new PlanOptions { Collections = Clients });
        var body = doc.Operations.Should().ContainSingle().Subject.Body!.AsObject();
        body["fixed_ap_enabled"]!.GetValue<bool>().Should().BeFalse("null is refused with api.err.InvalidPayload");
        body.ContainsKey("fixed_ap_mac").Should().BeFalse("UniFi accepts only a MAC address there");

        // UniFi keeps the MAC with the lock off: verified as landed, and no drift afterward.
        var after = ClientWith($",\"fixed_ap_enabled\":false,\"fixed_ap_mac\":\"{ApMac}\"");
        PlanCoordinator.VerifyAgainst(doc, live, after).Should().BeEmpty();
        ConfigDiffEngine.Compare(target, after).IsEmpty.Should().BeTrue();
        PlanCoordinator.VerifyAgainst(doc, live, live).Should().ContainSingle("the lock is still on");
    }

    [Fact]
    public void RollBack_ToAnotherAp_WritesItsMac_AndAWrongMacDoesNotLand()
    {
        var live = ClientWith($",\"fixed_ap_enabled\":true,\"fixed_ap_mac\":\"{ApMac}\"");
        var target = ClientWith(",\"fixed_ap_enabled\":true,\"fixed_ap_mac\":\"00:11:22:33:44:66\"");

        var doc = PlanBuilder.Build(target, live, new PlanOptions { Collections = Clients });
        doc.Operations.Should().ContainSingle().Subject.Body!["fixed_ap_mac"]!.ToString().Should().Be("00:11:22:33:44:66");
        PlanCoordinator.VerifyAgainst(doc, live, target).Should().BeEmpty();
        PlanCoordinator.VerifyAgainst(doc, live, live).Should().ContainSingle();
    }

    [Theory]
    [InlineData("use_fixedip")]
    [InlineData("local_dns_record_enabled")]
    [InlineData("virtual_network_override_enabled")]
    [InlineData("blocked")]
    public void RollBack_ASwitchTheSnapshotNeverHad_IsSentAsFalse(string field)
    {
        var doc = PlanBuilder.Build(ClientWith(""), ClientWith($",\"{field}\":true"), new PlanOptions { Collections = Clients });
        doc.Operations.Should().ContainSingle().Subject.Body![field]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public void Restore_AClientMissing_IsLeftInPlace_AndSaysHowToForgetIt()
    {
        // DeleteMissing alone never forgets a client: Restore, and a revert, which can apply unreviewed.
        var doc = PlanBuilder.Build(WithoutPrinter(), Site(), new PlanOptions { Collections = Clients, KeptClientsBy = "Restore" });

        doc.Operations.Should().BeEmpty();
        doc.Notes.Should().Contain("Client Printer: not in the source; Restore never forgets clients. Remove it in Edit to forget it.");
    }

    [Fact]
    public void Revert_AClientMissing_IsLeftInPlace()
    {
        var doc = PlanBuilder.Build(WithoutPrinter(), Site(), new PlanOptions { Collections = Clients });

        doc.Operations.Should().BeEmpty();
        doc.Notes.Should().Contain("Client Printer: not in the source; this plan never forgets clients. Remove it in Edit to forget it.");
    }

    [Fact]
    public void Editor_OffersRemoveOnClients()
    {
        var schema = YamlConverter.EditSchema(Site(), [ConfigCollections.Get("user")!]);
        var name = YamlConverter.YamlName(ConfigCollections.Get("user")!);

        schema["collections"]![name]!["readOnly"].Should().BeNull("a client can be forgotten from Edit");
    }

    [Fact]
    public void Journal_FilesAForgetUnderClients()
    {
        ChangeControlSiteEngine.MapJournalPath(UniFiApiScope.SiteV1, "cmd/stamgr").Should().Be(("user", (string?)null));
    }

    private static ObjectDiff ForgottenPrinter() => new()
    {
        Collection = "user",
        ObjectId = "u1",
        Name = "Printer",
        Action = ConfigChangeAction.Deleted,
    };

    private static ConfigWriteJournalEntry ForgetWrite() => new()
    {
        At = Now.AddSeconds(-20),
        Method = "POST",
        Path = "cmd/stamgr",
        Collection = "user",
        ObjectId = "u1",
        FieldsJson = """["cmd","macs"]""",
        Source = "change-control:plan:160",
    };

    [Fact]
    public void Attribution_AForget_WithItsRemovedEntity_IsThePlans()
    {
        // UniFi audits a forget as REMOVED_ENTITY in CLIENT, naming the client by MAC only (main console, 2026-11-01).
        var removed = new AuditLogEvent
        {
            Id = "e1",
            Key = "REMOVED_ENTITY",
            AdminName = "Network Optimizer",
            ObjectId = "aa:bb:cc:dd:ee:01",
            ObjectName = "aa:bb:cc:dd:ee:01",
            Section = "CLIENT",
            Timestamp = new DateTimeOffset(Now.AddSeconds(-19)).ToUnixTimeMilliseconds(),
        };

        var g = ChangeAttributor.Attribute([ForgottenPrinter()], [removed], [ForgetWrite()], Now, false, beforeReadAt: Now.AddSeconds(-30)).Single();
        g.ActorKind.Should().Be(ConfigChangeActorKind.NetworkOptimizer);
        g.PlanId.Should().Be(160);
    }

    [Fact]
    public void Attribution_AForget_BeforeItsAuditEntryArrives_IsThePlans()
    {
        var g = ChangeAttributor.Attribute([ForgottenPrinter()], [], [ForgetWrite()], Now, false, beforeReadAt: Now.AddSeconds(-30)).Single();
        g.ActorKind.Should().Be(ConfigChangeActorKind.NetworkOptimizer);
        g.PlanId.Should().Be(160);
    }
}
