using System.Text.Json.Nodes;
using FluentAssertions;
using NetworkOptimizer.Web.Services.ChangeControl;
using NetworkOptimizer.Web.Services.Monitoring.LiveTraffic;
using Xunit;
using Q = NetworkOptimizer.Web.Services.Monitoring.LiveTraffic.LiveTrafficPolicyResolver.FlowQuery;
using V = NetworkOptimizer.Web.Services.Monitoring.LiveTraffic.LiveTrafficPolicyResolver.PolicyVerdict;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>Which evaluated rule a live flow shows, given the verdicts for it (and its reverse, for LAN to LAN).</summary>
public class LiveTrafficPolicyResolverTests
{
    private static readonly Q Out = new("192.0.2.20", null, 50000, "192.0.2.10", 445, "tcp");
    private static readonly Q Back = new("192.0.2.10", null, 445, "192.0.2.20", 50000, "tcp");

    [Theory]
    [InlineData("Block Non-Permitted Networks Out WAN 5G", true, "Allow All Traffic")]
    [InlineData("Block Non-Permitted Networks Out WAN 5G", false, "Block Non-Permitted Networks Out WAN 5G")]
    [InlineData("Block Internet Access", true, "Block Internet Access")]
    public void ABlockOnOneCellularWan_DoesNotDecideAFlow_AndAnyOtherBlockDoes(string name, bool predefined, string decidedBy)
    {
        static JsonObject Policy(string name, string action, long index, bool predefined) => new()
        {
            ["_id"] = name, ["name"] = name, ["action"] = action, ["enabled"] = true, ["predefined"] = predefined, ["index"] = index, ["protocol"] = "all",
            ["ip_version"] = "BOTH", ["connection_state_type"] = "ALL",
            ["source"] = new JsonObject { ["zone_id"] = "z-int", ["matching_target"] = "ANY" },
            ["destination"] = new JsonObject { ["zone_id"] = "z-ext", ["matching_target"] = "ANY" },
        };
        var state = new ConfigState();
        state.Collections["networkconf"] = [new JsonObject { ["_id"] = "n-home", ["name"] = "Home", ["ip_subnet"] = "192.0.2.1/24" }];
        state.Collections["firewall_zone"] =
        [
            new JsonObject { ["_id"] = "z-int", ["zone_key"] = "internal", ["network_ids"] = new JsonArray("n-home") },
            new JsonObject { ["_id"] = "z-ext", ["zone_key"] = "external", ["network_ids"] = new JsonArray() },
        ];
        state.Collections["firewall_policy"] = [Policy(name, "BLOCK", 30001, predefined), Policy("Allow All Traffic", "ALLOW", 2147483647, true)];
        var site = new LiveTrafficPolicyResolver.SiteRules(DateTime.UtcNow, state, ZonePaths.Parse(state, state.Get("firewall_policy")), ZonePaths.ZoneOfNetwork(state));

        var (verdict, _, _) = LiveTrafficPolicyResolver.Decide(site, new Q("192.0.2.20", null, 50000, "198.51.100.7", 443, "tcp"), (_, _) => null, _ => null);

        verdict!.Name.Should().Be(decidedBy);
    }

    [Fact]
    public void AnAllowingRuleNamesTheFlow() =>
        LiveTrafficPolicyResolver.Name(new Dictionary<Q, V> { [Out] = new("[NAS] Upstream DoH", true) }, Out, null)
            .Should().Be("[NAS] Upstream DoH");

    [Fact]
    public void ABlockVerdictForALiveFlowNamesNothing() =>
        LiveTrafficPolicyResolver.Name(new Dictionary<Q, V> { [Out] = new("Block DoH", false) }, Out, null)
            .Should().BeNull("the flow got through, so our model of the config is off");

    [Fact]
    public void TheOneAllowedDirectionNamesALanFlow() =>
        LiveTrafficPolicyResolver.Name(new Dictionary<Q, V> { [Out] = new("Block IoT", false), [Back] = new("Allow Server to IoT", true) }, Out, Back)
            .Should().Be("Allow Server to IoT");

    [Fact]
    public void TwoDifferentAllowedDirectionsNameNothing() =>
        LiveTrafficPolicyResolver.Name(new Dictionary<Q, V> { [Out] = new("Allow A", true), [Back] = new("Allow B", true) }, Out, Back)
            .Should().BeNull("which end opened the flow is unknown");

    [Fact]
    public void BothDirectionsOnOneRuleNameIt() =>
        LiveTrafficPolicyResolver.Name(new Dictionary<Q, V> { [Out] = new("Allow All Traffic", true), [Back] = new("Allow All Traffic", true) }, Out, Back)
            .Should().Be("Allow All Traffic");
}
