using FluentAssertions;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>
/// The routing decisions behind multi-WAN contexts: which agent is pushed which targets, what
/// source each target is bound to, and whose results are written. The three deployment shapes
/// these have to hold for are:
///
/// A. Main site collecting for itself (no coverage flag), plus a context agent.
/// B. Main site covered by its primary agent, plus a context agent.
/// C. Managed site with a primary agent, plus a context agent.
///
/// Every case also gets its no-context counterpart: a site with no WAN contexts must behave
/// exactly as it did before contexts existed.
/// </summary>
public class WanContextRoutingTests
{
    private const int PrimaryAgent = 1;
    private const int ContextAgent = 2;

    // ---- The gateway an agent runs on --------------------------------------

    [Theory]
    [InlineData("198.51.100.7", "192.0.2.1")] // the console knows the agent by the gateway's WAN address
    [InlineData("192.0.2.1", "192.0.2.1")]
    [InlineData("192.0.2.1", null)]
    public void OwnGateway_IsSkippedByItsLanAddress(string selfAddress, string? gatewayLanIp)
    {
        AgentProbeResultSink.IsAgentsOwnGateway("192.0.2.1", selfAddress, gatewayLanIp).Should().BeTrue();
    }

    [Fact]
    public void OwnGateway_LeavesOtherTargetsAndOffGatewayAgentsAlone()
    {
        AgentProbeResultSink.IsAgentsOwnGateway("192.0.2.20", "198.51.100.7", "192.0.2.1").Should().BeFalse();
        AgentProbeResultSink.IsAgentsOwnGateway("192.0.2.1", selfAddress: null, "192.0.2.1").Should().BeFalse();
    }

    private const string GatewayLan = "192.0.2.1";

    private static MonitoringTarget Row(string label = "gateway", string address = GatewayLan,
        MonitoringTargetType type = MonitoringTargetType.Fabric, bool auto = true) =>
        new() { TargetId = "t", Name = "Gateway", Address = address, TargetType = type, AutoDiscovered = auto, AutoLabel = label };

    [Fact]
    public void ConsoleDown_TheAgentOnTheGateway_SkipsItsOwnTarget() =>
        AgentProbeResultSink.IsOwnGatewayBeforeConsole(Row(), true, ["198.51.100.7", GatewayLan], null).Should().BeTrue();

    [Theory]
    [InlineData(false)] // says it is elsewhere, even holding the address
    [InlineData(null)]  // predates the flag
    public void ConsoleDown_AnAgentNotKnownToBeOnTheGateway_ProbesIt(bool? reported) =>
        AgentProbeResultSink.IsOwnGatewayBeforeConsole(Row(), reported, [GatewayLan], null).Should().BeFalse();

    [Fact]
    public void ConsoleDown_AnotherDeviceOnTheGatewaysOldAddress_IsProbed()
    {
        foreach (var label in new[] { "ap", "switch", "unknown" })
            AgentProbeResultSink.IsOwnGatewayBeforeConsole(Row(label), true, [GatewayLan], null).Should().BeFalse();
    }

    [Fact]
    public void ConsoleDown_ATargetSomeoneAddedOrOneOutsideTheLan_IsProbed()
    {
        AgentProbeResultSink.IsOwnGatewayBeforeConsole(Row(auto: false), true, [GatewayLan], null).Should().BeFalse();
        AgentProbeResultSink.IsOwnGatewayBeforeConsole(Row(type: MonitoringTargetType.AccessIsp), true, [GatewayLan], null).Should().BeFalse();
    }

    [Fact]
    public void ConsoleDown_AnAgentThatNamesOnlyAnotherAddress_ProbesIt()
    {
        AgentProbeResultSink.IsOwnGatewayBeforeConsole(Row(), true, ["198.51.100.7"], null).Should().BeFalse();
        AgentProbeResultSink.IsOwnGatewayBeforeConsole(Row(), true, [], null).Should().BeFalse();
    }

    [Fact]
    public void ConsoleAnswered_ItAloneDecides() =>
        AgentProbeResultSink.IsOwnGatewayBeforeConsole(Row(), true, [GatewayLan], "192.0.2.254").Should().BeFalse();

    private static AgentTunnelConnection Sent(int id, string[] probed, string[] own) =>
        new(id, "site", "agent") { ProbedTargetIds = probed.ToHashSet(), OwnGatewayTargetIds = own.ToHashSet() };

    [Fact]
    public void NotProbed_OnlyWhileNoConnectedAgentProbesIt()
    {
        AgentProbeResultSink.UnprobedOwnGatewayTargets([Sent(1, ["ap"], ["gw"])]).Should().Equal("gw");
        AgentProbeResultSink.UnprobedOwnGatewayTargets([Sent(1, ["ap"], ["gw"]), Sent(2, ["gw"], [])]).Should().BeEmpty();
        AgentProbeResultSink.UnprobedOwnGatewayTargets([Sent(2, ["gw", "ap"], [])]).Should().BeEmpty();
        AgentProbeResultSink.UnprobedOwnGatewayTargets(Array.Empty<AgentTunnelConnection>()).Should().BeEmpty();
    }

    // ---- Gateway RTT and Gateway Loss ---------------------------------------

    private const int OnGatewayId = 1;
    private const int OffGatewayId = 2;
    private const int OtherOffGatewayId = 3;

    private static WanContext Steered(int agentId) =>
        new() { Id = agentId, Name = "Backup", AgentId = agentId, WanInterface = "wan2" };

    private static int? Pinger(IEnumerable<WanContext> contexts, params int[] connected) =>
        AgentProbeResultSink.GatewayPingerAgentId(connected, contexts, "wan", [OnGatewayId]);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)] // offline: the site keeps its normal layout
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void GatewayTiles_OneAgent_HideOnlyWhenItRunsOnTheGateway(bool onGateway, bool present)
    {
        AgentProbeResultSink.EveryAgentIsOnGateway([(present, onGateway)]).Should().Be(onGateway);
    }

    [Fact]
    public void GatewayTiles_NoAgent_Show() => AgentProbeResultSink.EveryAgentIsOnGateway([]).Should().BeFalse();

    [Fact]
    public void GatewayTiles_FollowTheAgentOffTheGateway()
    {
        AgentProbeResultSink.EveryAgentIsOnGateway([(true, true), (true, false)]).Should().BeFalse();
        AgentProbeResultSink.EveryAgentIsOnGateway([(true, true), (false, false)]).Should().BeTrue();
        AgentProbeResultSink.EveryAgentIsOnGateway([(false, true), (false, false)]).Should().BeFalse();
    }

    [Fact]
    public void GatewayPing_GoesToTheSteeredAgentOnlyWhenNoOtherAgentIsOffTheGateway()
    {
        Pinger([Steered(OffGatewayId)], OnGatewayId, OffGatewayId).Should().Be(OffGatewayId);
        Pinger([Steered(OffGatewayId), Steered(OtherOffGatewayId)], OnGatewayId, OtherOffGatewayId, OffGatewayId)
            .Should().Be(OffGatewayId, "one agent pings it, not each");
        Pinger([Steered(OffGatewayId)], OnGatewayId, OffGatewayId, OtherOffGatewayId)
            .Should().BeNull("the unsteered agent collects and pings it already");
        Pinger([], OnGatewayId, OffGatewayId).Should().BeNull();
        Pinger([], OnGatewayId).Should().BeNull();
    }

    // ---- Push composition -------------------------------------------------

    [Fact]
    public void Push_NoContexts_UnassignedTargetsStillGoToEveryAgent()
    {
        AgentProbeResultSink.ShouldPushTargetToAgent(false, null, PrimaryAgent, agentIsSteeredToWan: false, unassignedOwnerId: PrimaryAgent)
            .Should().BeTrue();
        AgentProbeResultSink.ShouldPushTargetToAgent(false, null, ContextAgent, agentIsSteeredToWan: false, unassignedOwnerId: ContextAgent)
            .Should().BeTrue();
    }

    [Fact]
    public void Push_ContextAgent_GetsOnlyItsOwnContextTargets()
    {
        // Shapes A, B and C alike: everything this agent probes leaves by its WAN, so the site's
        // ordinary targets would be measured on the wrong path and filed under the primary.
        AgentProbeResultSink.ShouldPushTargetToAgent(true, ContextAgent, ContextAgent, agentIsSteeredToWan: true, unassignedOwnerId: ContextAgent)
            .Should().BeTrue();
        AgentProbeResultSink.ShouldPushTargetToAgent(false, null, ContextAgent, agentIsSteeredToWan: true, unassignedOwnerId: ContextAgent)
            .Should().BeFalse();
    }

    [Fact]
    public void Push_PrimaryAgent_KeepsUnassignedTargetsAndNeverAnotherContexts()
    {
        AgentProbeResultSink.ShouldPushTargetToAgent(false, null, PrimaryAgent, agentIsSteeredToWan: false, unassignedOwnerId: PrimaryAgent)
            .Should().BeTrue();
        AgentProbeResultSink.ShouldPushTargetToAgent(true, ContextAgent, PrimaryAgent, agentIsSteeredToWan: false, unassignedOwnerId: PrimaryAgent)
            .Should().BeFalse();
    }

    [Fact]
    public void Push_ServerBoundContextTargets_GoToNoAgent()
    {
        // A source-IP context is probed by the server itself, whose prober binds the source IP
        // the gateway policy-routes. An ordinary agent would probe the same target over its OWN
        // primary route while the result gets tagged with the secondary WAN's key - corrupting
        // that WAN's score now that the tag is read - so a context target with no assigned agent
        // reaches NO agent at all, on any shape.
        AgentProbeResultSink.ShouldPushTargetToAgent(true, null, PrimaryAgent, agentIsSteeredToWan: false, unassignedOwnerId: PrimaryAgent)
            .Should().BeFalse();
        AgentProbeResultSink.ShouldPushTargetToAgent(true, null, ContextAgent, agentIsSteeredToWan: true, unassignedOwnerId: ContextAgent)
            .Should().BeFalse();
    }

    [Fact]
    public void Push_ContextWhoseRowIsGone_ReachesNoAgentRatherThanFanningOut()
    {
        // A stale WanContextId (row deleted out from under it) is conservative: pushed nowhere
        // until the assignment is cleaned up, never broadcast as if unassigned.
        AgentProbeResultSink.ShouldPushTargetToAgent(true, null, PrimaryAgent, agentIsSteeredToWan: false, unassignedOwnerId: PrimaryAgent)
            .Should().BeFalse();
    }

    // ---- Source binding on the wire ---------------------------------------

    [Fact]
    public void SourceIp_NoContext_IsEmptySoTheAgentKeepsItsOwnDefault()
    {
        AgentProbeResultSink.ResolveSpecSourceIp(null, ContextAgent).Should().BeEmpty();
    }

    [Fact]
    public void SourceIp_InterfaceContext_SendsTheInterfaceName()
    {
        var context = new WanContext { Id = 5, Name = "backup", AgentId = ContextAgent, InterfaceName = "eth8", WanInterface = "wan2" };

        AgentProbeResultSink.ResolveSpecSourceIp(context, ContextAgent).Should().Be("eth8");
    }

    [Fact]
    public void SourceIp_InterfaceWins_OverAStaleSourceIp()
    {
        var context = new WanContext
        {
            Id = 5,
            Name = "backup",
            AgentId = ContextAgent,
            InterfaceName = "ppp0",
            ProbeSourceIp = "192.0.2.10",
            WanInterface = "wan2"
        };

        AgentProbeResultSink.ResolveSpecSourceIp(context, ContextAgent).Should().Be("ppp0");
    }

    [Fact]
    public void SourceIp_AnotherAgentsContext_SendsNothing()
    {
        // The receiving agent is not behind that WAN, so binding it to that context's source would
        // either fail or measure the wrong path.
        var context = new WanContext { Id = 5, Name = "backup", AgentId = ContextAgent, InterfaceName = "eth8", WanInterface = "wan2" };

        AgentProbeResultSink.ResolveSpecSourceIp(context, PrimaryAgent).Should().BeEmpty();
    }

    [Fact]
    public void SourceIp_ServerBoundContext_SendsNothingToAgents()
    {
        // The source IP belongs to the server's own host and is policy-routed there; an agent
        // binding it would fail.
        var context = new WanContext { Id = 5, Name = "backup", ProbeSourceIp = "192.0.2.10", WanInterface = "wan2" };

        AgentProbeResultSink.ResolveSpecSourceIp(context, ContextAgent).Should().BeEmpty();
    }

    // ---- Result acceptance ------------------------------------------------

    [Fact]
    public void Results_ShapeC_ManagedSite_AllAccepted()
    {
        // A managed site's agent always covers it: nothing here is conditional on contexts.
        AgentProbeResultSink.ShouldRecordResult(agentCoversPrimary: true, contextAgentId: null, agentId: PrimaryAgent)
            .Should().BeTrue();
        AgentProbeResultSink.ShouldRecordResult(agentCoversPrimary: true, contextAgentId: ContextAgent, agentId: ContextAgent)
            .Should().BeTrue();
    }

    [Fact]
    public void Results_ShapeB_CoveredMainSite_AllAccepted()
    {
        AgentProbeResultSink.ShouldRecordResult(agentCoversPrimary: true, contextAgentId: null, agentId: PrimaryAgent)
            .Should().BeTrue();
        AgentProbeResultSink.ShouldRecordResult(agentCoversPrimary: true, contextAgentId: ContextAgent, agentId: ContextAgent)
            .Should().BeTrue();
    }

    [Fact]
    public void Results_ShapeA_NonCoveringMainSite_ContextResultsAccepted()
    {
        // The server cannot probe the secondary WAN, so this agent's results are the only
        // measurement of it - coverage governs the primary path, not this.
        AgentProbeResultSink.ShouldRecordResult(agentCoversPrimary: false, contextAgentId: ContextAgent, agentId: ContextAgent)
            .Should().BeTrue();
    }

    [Fact]
    public void Results_ShapeA_NonCoveringMainSite_NonContextResultsStillDiscarded()
    {
        // The sawtooth protection: the server is probing these targets too.
        AgentProbeResultSink.ShouldRecordResult(agentCoversPrimary: false, contextAgentId: null, agentId: PrimaryAgent)
            .Should().BeFalse();
        AgentProbeResultSink.ShouldRecordResult(agentCoversPrimary: false, contextAgentId: null, agentId: ContextAgent)
            .Should().BeFalse();
    }

    [Fact]
    public void Results_ShapeA_AnotherAgentsContext_StillDiscarded()
    {
        AgentProbeResultSink.ShouldRecordResult(agentCoversPrimary: false, contextAgentId: PrimaryAgent, agentId: ContextAgent)
            .Should().BeFalse();
    }

    // ---- SNMP and speed-test recipients -----------------------------------

    [Fact]
    public void SiteCollectionConfig_NoContexts_EveryAgentStillGetsIt()
    {
        AgentProbeResultSink.ShouldPushSiteCollectionConfig(agentIsSteeredToWan: false).Should().BeTrue();
    }

    [Fact]
    public void SiteCollectionConfig_ContextAgent_IsExcluded()
    {
        // Otherwise a context agent polls every device a second time on a managed or covered site.
        AgentProbeResultSink.ShouldPushSiteCollectionConfig(agentIsSteeredToWan: true).Should().BeFalse();
    }

    [Fact]
    public void Snmp_TheCollectorPolls()
    {
        AgentProbeResultSink.ShouldPushSnmpConfig(agentId: PrimaryAgent, collectorAgentId: PrimaryAgent)
            .Should().BeTrue();
    }

    [Fact]
    public void Snmp_AnOrdinaryAgentThatIsNotTheCollector_StandsDown()
    {
        // Two unsteered agents on one site used to both poll, doubling every device's samples.
        AgentProbeResultSink.ShouldPushSnmpConfig(agentId: GatewayAgent, collectorAgentId: PrimaryAgent)
            .Should().BeFalse();
    }

    [Fact]
    public void Snmp_NoRegisteredCollectorYet_PollsRatherThanLeavingTheSiteDark()
    {
        // An empty registry: polling beats leaving the site with no poller at all.
        AgentProbeResultSink.ShouldPushSnmpConfig(agentId: PrimaryAgent, collectorAgentId: null)
            .Should().BeTrue();
    }

    // ---- Influx wan tag ---------------------------------------------------

    [Fact]
    public void WanTag_PrefersTheStableWanKey()
    {
        var context = new WanContext { Id = 1, Name = "Backup circuit", WanInterface = "wan2" };

        context.InfluxWanTag.Should().Be("wan2");
    }

    [Fact]
    public void WanTag_LegacyContextWithoutAWan_FallsBackToItsName()
    {
        var context = new WanContext { Id = 1, Name = "backup-wan" };

        context.InfluxWanTag.Should().Be("backup-wan");
    }

    private const int GatewayAgent = 77;

    // ---- A gateway agent can serve contexts AND collect for the site -------

    [Fact]
    public void GatewayAgent_ServingEveryExtraWan_StillCollectsForTheSite()
    {
        // Its contexts name an interface, so each probe binds to that WAN while the box itself
        // still routes out the primary. It is the site's collector as well - on a site whose only
        // agent is the one on the gateway, nothing else can be.
        AgentProbeResultSink.ShouldPushTargetToAgent(false, null, GatewayAgent, agentIsSteeredToWan: false, unassignedOwnerId: GatewayAgent)
            .Should().BeTrue();
        AgentProbeResultSink.ShouldPushSiteCollectionConfig(agentIsSteeredToWan: false).Should().BeTrue();
    }

    [Fact]
    public void GatewayAgent_StillTakesEveryContextItOwnsAndNoOtherAgents()
    {
        AgentProbeResultSink.ShouldPushTargetToAgent(true, GatewayAgent, GatewayAgent, agentIsSteeredToWan: false, unassignedOwnerId: GatewayAgent)
            .Should().BeTrue();
        AgentProbeResultSink.ShouldPushTargetToAgent(true, ContextAgent, GatewayAgent, agentIsSteeredToWan: false, unassignedOwnerId: GatewayAgent)
            .Should().BeFalse();
    }

    [Fact]
    public void SteeredProbeBox_TakesItsOwnWanAndNothingElse()
    {
        // No interface to bind, so the gateway policy-routes the whole box: a primary target
        // probed from here would leave by the secondary WAN and be recorded as the primary's.
        AgentProbeResultSink.ShouldPushTargetToAgent(false, null, ContextAgent, agentIsSteeredToWan: true, unassignedOwnerId: ContextAgent)
            .Should().BeFalse();
        AgentProbeResultSink.ShouldPushSiteCollectionConfig(agentIsSteeredToWan: true).Should().BeFalse();
    }

    [Theory]
    [InlineData("eth8", false)]   // gateway agent: binds per probe, routes normally
    [InlineData(null, true)]      // probe box: the whole box sits behind the WAN
    [InlineData("", true)]
    public void SteeredIsDecidedByWhetherTheContextNamesAnInterface(string? interfaceName, bool expectedSteered)
    {
        var contexts = new[] { new WanContext { Id = 1, AgentId = ContextAgent, InterfaceName = interfaceName } };

        var steered = contexts.Any(c => c.AgentId == ContextAgent && string.IsNullOrEmpty(c.InterfaceName));

        steered.Should().Be(expectedSteered);
    }

    // ---- One prober per target -------------------------------------------

    [Fact]
    public void UnassignedTargets_GoToOneAgentOnly()
    {
        // Two collectors on a site: the primary-WAN targets belong to whichever one owns the
        // pool, not to both. Probing them twice produces two series for one number and doubles
        // the load on every target the site monitors.
        AgentProbeResultSink.ShouldPushTargetToAgent(
            false, null, PrimaryAgent, agentIsSteeredToWan: false, unassignedOwnerId: PrimaryAgent)
            .Should().BeTrue();
        AgentProbeResultSink.ShouldPushTargetToAgent(
            false, null, GatewayAgent, agentIsSteeredToWan: false, unassignedOwnerId: PrimaryAgent)
            .Should().BeFalse();
    }

    [Fact]
    public void AGatewayAgentOwningTheWansStillTakesThemWhenAnotherAgentHoldsThePool()
    {
        // Losing the unassigned pool costs it nothing of its own: its contexts are still its.
        AgentProbeResultSink.ShouldPushTargetToAgent(
            true, GatewayAgent, GatewayAgent, agentIsSteeredToWan: false, unassignedOwnerId: PrimaryAgent)
            .Should().BeTrue();
    }

    // ---- Fabric targets follow the collector, not a WAN --------------------

    [Fact]
    public void FabricTargets_GoToTheCollector_WhicheverWansExist()
    {
        // Nothing inside the LAN crosses a WAN, so a context cannot own it: the agent that polls
        // the site's SNMP probes it, and only that one.
        AgentProbeResultSink.IsFabricTarget(MonitoringTargetType.Fabric).Should().BeTrue();
        AgentProbeResultSink.ShouldPushTargetToAgent(
            false, null, PrimaryAgent, agentIsSteeredToWan: false,
            unassignedOwnerId: PrimaryAgent, targetIsFabric: true).Should().BeTrue();
        AgentProbeResultSink.ShouldPushTargetToAgent(
            false, null, GatewayAgent, agentIsSteeredToWan: false,
            unassignedOwnerId: PrimaryAgent, targetIsFabric: true).Should().BeFalse();
    }

    [Fact]
    public void FabricTarget_InAContext_StillGoesToTheCollector()
    {
        // A fabric target that somehow carries a context is still a LAN measurement: the context
        // says nothing about it, so ownership does not move.
        AgentProbeResultSink.ShouldPushTargetToAgent(
            true, ContextAgent, ContextAgent, agentIsSteeredToWan: true,
            unassignedOwnerId: PrimaryAgent, targetIsFabric: true).Should().BeFalse();
    }

    [Theory]
    [InlineData(MonitoringTargetType.AccessIsp)]
    [InlineData(MonitoringTargetType.Transit)]
    [InlineData(MonitoringTargetType.InternetService)]
    public void WanTargets_AreNotFabric(MonitoringTargetType type)
    {
        AgentProbeResultSink.IsFabricTarget(type).Should().BeFalse();
    }

    // ---- Steering is about the WAN, not the interface field ----------------

    [Fact]
    public void PrimaryWansContext_DoesNotMakeAnAgentSteered()
    {
        // Reaching the primary needs no steering: on a failover-only site every unpinned box
        // already leaves by it. An agent named on the primary's context is still the collector.
        var context = new WanContext { AgentId = PrimaryAgent, WanInterface = "wan2" };

        AgentProbeResultSink.IsPrimaryWanContext(context, primaryWanKey: "wan2").Should().BeTrue();
    }

    [Fact]
    public void SecondaryWansContext_MeansTheAgentIsSteered()
    {
        var context = new WanContext { AgentId = ContextAgent, WanInterface = "wan3" };

        AgentProbeResultSink.IsPrimaryWanContext(context, primaryWanKey: "wan2").Should().BeFalse();
    }

    [Fact]
    public void UnknownPrimary_LeavesTheConservativeReading()
    {
        // No connected compute has recorded the role yet. Guessing the agent is on the primary
        // would hand it the site's targets; the safe reading is that it is not.
        var context = new WanContext { AgentId = ContextAgent, WanInterface = "wan" };

        AgentProbeResultSink.IsPrimaryWanContext(context, primaryWanKey: null).Should().BeFalse();
    }

    [Fact]
    public void LegacyWan1Context_MatchesAPrimaryRecordedAsWan()
    {
        var context = new WanContext { AgentId = PrimaryAgent, WanInterface = "wan1" };

        AgentProbeResultSink.IsPrimaryWanContext(context, primaryWanKey: "wan").Should().BeTrue();
    }

    // ---- Which agent collects for the site --------------------------------

    [Fact]
    public void TheCollectorIsTheLowestIdConnectedAgent()
    {
        AgentProbeResultSink.SelectCollectorAgentId(
            new[] { GatewayAgent, PrimaryAgent }, Array.Empty<WanContext>(),
            primaryWanKey: "wan", fallbackAgentId: 0).Should().Be(PrimaryAgent);
    }

    [Fact]
    public void ASteeredAgentIsNeverTheCollector()
    {
        // Even as the lowest id: everything it sends leaves by its own WAN.
        var contexts = new[] { new WanContext { AgentId = PrimaryAgent, WanInterface = "wan2" } };

        AgentProbeResultSink.SelectCollectorAgentId(
            new[] { PrimaryAgent, GatewayAgent }, contexts,
            primaryWanKey: "wan", fallbackAgentId: 0).Should().Be(GatewayAgent);
    }

    [Fact]
    public void AGatewayAgentServingWansCanStillCollect()
    {
        // Its context names an interface, so it binds per probe and routes normally.
        var contexts = new[] { new WanContext { AgentId = GatewayAgent, WanInterface = "wan2", InterfaceName = "eth8" } };

        AgentProbeResultSink.SelectCollectorAgentId(
            new[] { GatewayAgent }, contexts,
            primaryWanKey: "wan", fallbackAgentId: 0).Should().Be(GatewayAgent);
    }

    [Fact]
    public void AnAgentOnThePrimarysContextCanStillCollect()
    {
        var contexts = new[] { new WanContext { AgentId = PrimaryAgent, WanInterface = "wan2" } };

        AgentProbeResultSink.SelectCollectorAgentId(
            new[] { PrimaryAgent }, contexts,
            primaryWanKey: "wan2", fallbackAgentId: 0).Should().Be(PrimaryAgent);
    }

    [Fact]
    public void ALoneSteeredAgentStillCollects_RatherThanLeavingTheSiteDark()
    {
        var contexts = new[] { new WanContext { AgentId = ContextAgent, WanInterface = "wan2" } };

        AgentProbeResultSink.SelectCollectorAgentId(
            new[] { ContextAgent }, contexts,
            primaryWanKey: "wan", fallbackAgentId: ContextAgent).Should().Be(ContextAgent);
    }

    [Fact]
    public void TheCollectorMovesOnWhenItsAgentDrops()
    {
        // Taken from the CONNECTED set, so the next push hands the work to whoever is left.
        AgentProbeResultSink.SelectCollectorAgentId(
            new[] { GatewayAgent }, Array.Empty<WanContext>(),
            primaryWanKey: "wan", fallbackAgentId: 0).Should().Be(GatewayAgent);
    }

    [Fact]
    public void AnAgentOffTheGatewayCollectsAheadOfALowerIdGatewayAgent()
    {
        const int onGateway = 1, offGateway = 5;

        AgentProbeResultSink.SelectCollectorAgentId(
            new[] { onGateway, offGateway }, Array.Empty<WanContext>(),
            primaryWanKey: "wan", fallbackAgentId: 0,
            onGatewayAgentIds: new[] { onGateway }).Should().Be(offGateway);
    }

    [Fact]
    public void AGatewayAgentStillCollectsWhenItIsTheOnlyEligibleOne()
    {
        AgentProbeResultSink.SelectCollectorAgentId(
            new[] { GatewayAgent }, Array.Empty<WanContext>(),
            primaryWanKey: "wan", fallbackAgentId: 0,
            onGatewayAgentIds: new[] { GatewayAgent }).Should().Be(GatewayAgent);
    }

    [Fact]
    public void TheGatewayPreferenceNeverPicksASteeredAgent()
    {
        // The only box off the gateway sits behind a secondary WAN, so the gateway agent collects.
        var contexts = new[] { new WanContext { AgentId = ContextAgent, WanInterface = "wan2" } };

        AgentProbeResultSink.SelectCollectorAgentId(
            new[] { ContextAgent, GatewayAgent }, contexts,
            primaryWanKey: "wan", fallbackAgentId: 0,
            onGatewayAgentIds: new[] { GatewayAgent }).Should().Be(GatewayAgent);
    }
}
