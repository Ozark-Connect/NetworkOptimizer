using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using NetworkOptimizer.AgentProtocol;
using NetworkOptimizer.Threats.Blocking;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class GatewayAgentBlocklistTests
{
    private const string NotInPlace = "its rules are not in place";

    [Fact]
    public void OnStatus_SiteSentOff_NoHooks_DoesNotWarn()
    {
        var (blocklist, logger, agent) = Build(enabled: false);

        blocklist.OnStatus(agent, new GatewayBlocklistStatus { Fingerprint = "off", Ok = true, HookPresent = false });

        VerifyWarning(logger, NotInPlace, Times.Never());
    }

    [Fact]
    public void OnStatus_SiteSentOn_NoHooks_Warns()
    {
        var (blocklist, logger, agent) = Build(enabled: true);

        blocklist.OnStatus(agent, new GatewayBlocklistStatus { Fingerprint = "on", Ok = true, HookPresent = false });

        VerifyWarning(logger, NotInPlace, Times.Once());
    }

    [Fact]
    public void OnStatus_SiteSentOff_Failed_StillWarns()
    {
        var (blocklist, logger, agent) = Build(enabled: false);

        blocklist.OnStatus(agent, new GatewayBlocklistStatus { Fingerprint = "off", Ok = false, Error = "teardown failed" });

        VerifyWarning(logger, "failed", Times.Once());
    }

    [Fact]
    public void EnforcingSince_NeedsEveryGatewayAgent_AndStartsOverAfterALapse()
    {
        var registry = new AgentTunnelRegistry(new AgentTunnelOptions(Enabled: true, Port: 0));
        var agents = new[] { registry.Register(1, "site", "a"), registry.Register(2, "site", "b") };
        foreach (var agent in agents)
        {
            agent.OnGateway = true;
            agent.Capabilities = [GatewayAgentBlocklist.Capability];
        }
        var blocklist = new GatewayAgentBlocklist(registry, Mock.Of<ILogger<GatewayAgentBlocklist>>(), Mock.Of<IServiceProvider>());
        var good = new GatewayBlocklistStatus { Fingerprint = "fp", Ok = true, HookPresent = true };

        blocklist.OnStatus(agents[0], good);
        blocklist.IsEnforcing("site", "fp").Should().BeTrue();
        blocklist.EnforcingSince("site", "fp").Should().BeNull("the other gateway agent has confirmed nothing");

        blocklist.OnStatus(agents[1], good);
        var since = blocklist.EnforcingSince("site", "fp");
        since.Should().NotBeNull();
        Thread.Sleep(20);
        blocklist.Push("site", true, [], [], "fp");
        blocklist.OnStatus(agents[0], good);
        blocklist.OnStatus(agents[1], good);
        blocklist.EnforcingSince("site", "fp").Should().Be(since, "the agents only confirmed what they were sent");
        blocklist.Push("site", true, [], [], "fp2");
        blocklist.EnforcingSince("site", "fp2").Should().Be(since, "a change is awaited for a while");
        foreach (var agent in agents) blocklist.OnStatus(agent, new GatewayBlocklistStatus { Fingerprint = "fp2", Ok = true, HookPresent = true });
        blocklist.EnforcingSince("site", "fp2").Should().Be(since);

        blocklist.OnStatus(agents[0], new GatewayBlocklistStatus { Fingerprint = "fp2", Ok = true, HookPresent = true });
        blocklist.EnforcingSince("site", "fp2").Should().BeAfter(since!.Value, "an unasked report means the rules had gone");
        blocklist.OnStatus(agents[1], new GatewayBlocklistStatus { Fingerprint = "fp2", Ok = true, HookPresent = false });
        blocklist.EnforcingSince("site", "fp2").Should().BeNull();
        blocklist.OnStatus(agents[1], new GatewayBlocklistStatus { Fingerprint = "fp2", Ok = true, HookPresent = true });
        blocklist.EnforcingSince("site", "fp2").Should().BeAfter(since!.Value);
    }

    [Fact]
    public void LastSent_CountsEntriesAsTheAgentAppliesThem()
    {
        var registry = new AgentTunnelRegistry(new AgentTunnelOptions(Enabled: true, Port: 0));
        var agent = registry.Register(1, "site", "gateway");
        agent.OnGateway = true;
        agent.Capabilities = [GatewayAgentBlocklist.Capability, GatewayAgentBlocklist.ExceptionsCapability];
        var blocklist = new GatewayAgentBlocklist(registry, Mock.Of<ILogger<GatewayAgentBlocklist>>(), Mock.Of<IServiceProvider>());
        var expires = DateTime.UtcNow.AddHours(1);
        GatewayAgentEntry[] feeds =
        [
            new("::ffff:198.51.100.7", expires), // mapped IPv4: the agent files it as IPv4
            new("10.0.0.0/8", expires),          // not public: the agent refuses it
            new("2001:4860::/0", expires),       // wider than /16: the agent refuses it
            new("2a00:1450::/32", expires),
        ];

        blocklist.Push("site", true, [], [], "fp", feeds);

        var sent = blocklist.LastSent("site");
        sent.Should().NotBeNull();
        sent!.FeedV4.Should().Be(1);
        sent.FeedV6.Should().Be(1);
    }

    private static readonly DateTime Expires = DateTime.UtcNow.AddHours(24);

    private static GatewayAgentEntry[] Feeds(params string[] addresses) => addresses.Select(a => new GatewayAgentEntry(a, Expires)).ToArray();

    private static (GatewayAgentBlocklist Blocklist, AgentTunnelConnection Agent) DeltaAgent(bool delta = true)
    {
        var registry = new AgentTunnelRegistry(new AgentTunnelOptions(Enabled: true, Port: 0));
        var agent = registry.Register(1, "site", "gateway");
        agent.OnGateway = true;
        agent.Capabilities = delta
            ? [GatewayAgentBlocklist.Capability, GatewayAgentBlocklist.ExceptionsCapability, GatewayAgentBlocklist.DeltaCapability]
            : [GatewayAgentBlocklist.Capability, GatewayAgentBlocklist.ExceptionsCapability];
        return (new GatewayAgentBlocklist(registry, Mock.Of<ILogger<GatewayAgentBlocklist>>(), Mock.Of<IServiceProvider>()), agent);
    }

    private static List<GatewayBlocklistSet> Sent(AgentTunnelConnection agent)
    {
        var sent = new List<GatewayBlocklistSet>();
        while (agent.Outbound.TryRead(out var message))
            if (message.GatewayBlocklist != null) sent.Add(message.GatewayBlocklist);
        return sent;
    }

    private static GatewayBlocklistStatus Applied(string fingerprint) =>
        new() { Fingerprint = fingerprint, Ok = true, HookPresent = true };

    [Fact]
    public void Changes_AddedAndRemovedByAddress()
    {
        var (added, removed) = GatewayAgentBlocklist.Changes(Feeds("198.51.100.1", "198.51.100.2"), Feeds("198.51.100.2", "203.0.113.9"));

        added.Select(e => e.Address).Should().Equal("203.0.113.9");
        removed.Should().Equal("198.51.100.1");
    }

    [Fact]
    public void OnAgentConnected_DeltaAgent_WaitsForItsReport()
    {
        var (blocklist, agent) = DeltaAgent();
        blocklist.Push("site", true, [], [], "fp1", Feeds("198.51.100.1"));
        Sent(agent);

        blocklist.OnAgentConnected(agent);

        Sent(agent).Should().BeEmpty();
    }

    [Fact]
    public void OnAgentConnected_OlderAgent_GetsTheWholeSetAtOnce()
    {
        var (blocklist, agent) = DeltaAgent(delta: false);
        blocklist.Push("site", true, [], [], "fp1", Feeds("198.51.100.1"));
        Sent(agent);

        blocklist.OnAgentConnected(agent);

        Sent(agent).Should().ContainSingle().Which.BaseFingerprint.Should().BeEmpty();
    }

    [Fact]
    public void Reconnect_HoldingTheCurrentSet_GetsAChangeWithNoEntries()
    {
        // A server or agent restart: the agent reports the set the server wants, so the lists are not resent.
        var (blocklist, agent) = DeltaAgent();
        blocklist.Push("site", true, [], Feeds("198.51.100.5"), "fp1", Feeds("198.51.100.1", "198.51.100.2"));
        blocklist.OnAgentConnected(agent);
        Sent(agent);

        blocklist.OnStatus(agent, Applied("fp1"));

        var sent = Sent(agent).Should().ContainSingle().Subject;
        sent.BaseFingerprint.Should().Be("fp1");
        sent.Feeds.Should().BeEmpty();
        sent.Outbound.Should().BeEmpty();
        sent.FeedsRemoved.Should().BeEmpty();
        sent.ListTtlSeconds.Should().BeInRange(86000, 86400);
    }

    [Fact]
    public void Reconnect_HoldingAnOldSet_GetsTheWholeSet()
    {
        var (blocklist, agent) = DeltaAgent();
        blocklist.Push("site", true, [], [], "fp2", Feeds("198.51.100.1"));
        blocklist.OnAgentConnected(agent);
        Sent(agent);

        blocklist.OnStatus(agent, Applied("fp1"));

        var sent = Sent(agent).Should().ContainSingle().Subject;
        sent.BaseFingerprint.Should().BeEmpty();
        sent.Feeds.Should().ContainSingle();
    }

    [Fact]
    public void Push_AfterTheAgentConfirms_SendsOnlyTheChange()
    {
        var (blocklist, agent) = DeltaAgent();
        blocklist.Push("site", true, [], [], "fp1", Feeds("198.51.100.1", "198.51.100.2"));
        Sent(agent).Should().ContainSingle().Which.BaseFingerprint.Should().BeEmpty();
        blocklist.OnStatus(agent, Applied("fp1"));

        blocklist.Push("site", true, [new GatewayAgentEntry("203.0.113.7", Expires)], [], "fp2", Feeds("198.51.100.2", "198.51.100.3"));

        var sent = Sent(agent).Should().ContainSingle().Subject;
        sent.BaseFingerprint.Should().Be("fp1");
        sent.Fingerprint.Should().Be("fp2");
        sent.Entries.Select(e => e.Address).Should().Equal("203.0.113.7");
        sent.Feeds.Select(e => e.Address).Should().Equal("198.51.100.3");
        sent.FeedsRemoved.Should().Equal("198.51.100.1");
    }

    [Fact]
    public void Push_AgentStillOnAnOlderSet_GetsTheWholeSet()
    {
        // The change before was never confirmed: the next one cannot build on it.
        var (blocklist, agent) = DeltaAgent();
        blocklist.Push("site", true, [], [], "fp1", Feeds("198.51.100.1"));
        blocklist.OnStatus(agent, Applied("fp1"));
        blocklist.Push("site", true, [], [], "fp2", Feeds("198.51.100.2"));
        Sent(agent);

        blocklist.Push("site", true, [], [], "fp3", Feeds("198.51.100.3"));

        Sent(agent).Should().ContainSingle().Which.BaseFingerprint.Should().BeEmpty();
    }

    [Fact]
    public void Push_SiteTurnedOff_SendsTheWholeSet()
    {
        var (blocklist, agent) = DeltaAgent();
        blocklist.Push("site", true, [], [], "fp1", Feeds("198.51.100.1"));
        blocklist.OnStatus(agent, Applied("fp1"));
        Sent(agent);

        blocklist.Push("site", false, [], [], "off");

        var sent = Sent(agent).Should().ContainSingle().Subject;
        sent.Enabled.Should().BeFalse();
        sent.BaseFingerprint.Should().BeEmpty();
    }

    [Fact]
    public void Push_OlderAgent_AlwaysGetsTheWholeSet()
    {
        var (blocklist, agent) = DeltaAgent(delta: false);
        blocklist.Push("site", true, [], [], "fp1", Feeds("198.51.100.1"));
        blocklist.OnStatus(agent, Applied("fp1"));
        Sent(agent);

        blocklist.Push("site", true, [], [], "fp2", Feeds("198.51.100.1", "198.51.100.2"));

        var sent = Sent(agent).Should().ContainSingle().Subject;
        sent.BaseFingerprint.Should().BeEmpty();
        sent.Feeds.Should().HaveCount(2);
    }

    [Fact]
    public void Change_StatesTheListCountsAfterIt()
    {
        var (blocklist, agent) = DeltaAgent();
        blocklist.Push("site", true, [], Feeds("198.51.100.5"), "fp1", Feeds("198.51.100.1", "198.51.100.2"));
        blocklist.OnStatus(agent, Applied("fp1"));
        Sent(agent);

        blocklist.Push("site", true, [], Feeds("198.51.100.5"), "fp2", Feeds("198.51.100.2", "198.51.100.3", "198.51.100.4"));

        var sent = Sent(agent).Should().ContainSingle().Subject;
        sent.FeedsCount.Should().Be(3);
        sent.OutboundCount.Should().Be(1);
    }

    [Fact]
    public void OnStatus_NoFingerprintOnConnect_GetsTheWholeSetAtOnce()
    {
        // An agent with no cache: it says it holds nothing instead of waiting for the next cycle.
        var (blocklist, agent) = DeltaAgent();
        blocklist.Push("site", true, [], [], "fp1", Feeds("198.51.100.1"));
        blocklist.OnAgentConnected(agent);
        Sent(agent);

        blocklist.OnStatus(agent, new GatewayBlocklistStatus { Ok = true });

        var sent = Sent(agent).Should().ContainSingle().Subject;
        sent.BaseFingerprint.Should().BeEmpty();
        sent.Feeds.Should().ContainSingle();
        blocklist.Problem("site", "fp1").Should().BeNull();
    }

    [Fact]
    public void OnStatus_NoFingerprintAfterAChange_GetsTheWholeSetNotAnotherChange()
    {
        // The agent's lists did not match the change's count: it disowns the set it had confirmed.
        var (blocklist, agent) = DeltaAgent();
        blocklist.Push("site", true, [], [], "fp1", Feeds("198.51.100.1"));
        blocklist.OnStatus(agent, Applied("fp1"));
        blocklist.Push("site", true, [], [], "fp2", Feeds("198.51.100.1", "198.51.100.2"));
        Sent(agent).Last().BaseFingerprint.Should().Be("fp1");

        blocklist.OnStatus(agent, new GatewayBlocklistStatus { Ok = true, HookPresent = true });

        var sent = Sent(agent).Should().ContainSingle().Subject;
        sent.BaseFingerprint.Should().BeEmpty();
        sent.Feeds.Should().HaveCount(2);
    }

    private static (GatewayAgentBlocklist, Mock<ILogger<GatewayAgentBlocklist>>, AgentTunnelConnection) Build(bool enabled)
    {
        var registry = new AgentTunnelRegistry(new AgentTunnelOptions(Enabled: true, Port: 0));
        var logger = new Mock<ILogger<GatewayAgentBlocklist>>();
        var blocklist = new GatewayAgentBlocklist(registry, logger.Object, Mock.Of<IServiceProvider>());
        blocklist.Push("site", enabled, [], [], enabled ? "on" : "off");
        return (blocklist, logger, new AgentTunnelConnection(1, "site", "gateway") { OnGateway = true });
    }

    private static void VerifyWarning(Mock<ILogger<GatewayAgentBlocklist>> logger, string message, Times times) =>
        logger.Verify(log => log.Log(
            LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((value, _) => value.ToString()!.Contains(message)),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), times);
}
