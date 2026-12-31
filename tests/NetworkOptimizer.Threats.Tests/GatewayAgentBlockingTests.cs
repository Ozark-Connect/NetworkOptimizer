using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Alerts.Interfaces;
using NetworkOptimizer.Threats.Blocking;
using NetworkOptimizer.Threats.Interfaces;
using NetworkOptimizer.Threats.Models;
using Xunit;

namespace NetworkOptimizer.Threats.Tests;

/// <summary>
/// Gateway blocking through a gateway agent: the agent gets every change, and the UniFi Console
/// group waits for the daily window while the agent confirms it holds the set.
/// </summary>
public class GatewayAgentBlockingTests
{
    private const string DefaultKey = "default";
    // Two hours after a daily window, so a few minutes later is still the same window.
    private static readonly DateTime T0 = ThreatBlockingService.LastConsoleWindow(3, new DateTime(2026, 10, 11, 12, 0, 0, DateTimeKind.Utc)).AddHours(2);

    private sealed class FakeSites(IReadOnlyList<string> keys) : IScheduleSiteContext
    {
        public string DefaultKey => GatewayAgentBlockingTests.DefaultKey;
        public Task<IReadOnlyList<string>> GetSiteKeysAsync(CancellationToken ct) => Task.FromResult(keys);
        public void PinScope(IServiceScope scope, string siteKey) { }
    }

    private sealed class RecordingGateway : IGatewayBlocklistWriter
    {
        public List<IReadOnlyList<string>> Syncs { get; } = [];
        public List<string?> SyncedSites { get; } = [];
        public bool Fail { get; set; }
        public Task<BlockTargetResult> SyncMembersAsync(string? site, IReadOnlyList<string> ips, CancellationToken ct)
        {
            Syncs.Add(ips);
            SyncedSites.Add(site);
            return Task.FromResult(Fail ? BlockTargetResult.Failure("unreachable") : BlockTargetResult.Success(ips.Count));
        }
        public List<(IReadOnlyList<string> Ips, bool Keep)> OutboundSyncs { get; } = [];
        public bool FailOutbound { get; set; }
        public Task<BlockTargetResult> SyncOutboundAsync(string? site, IReadOnlyList<string> ips, bool keep, CancellationToken ct)
        {
            OutboundSyncs.Add((ips, keep));
            return Task.FromResult(FailOutbound ? BlockTargetResult.Failure("refused") : BlockTargetResult.Success(ips.Count));
        }
        public List<(IReadOnlyList<string> Entries, IReadOnlyList<string> Outbound)> FeedSyncs { get; } = [];
        public Task<BlockTargetResult> SyncFeedsAsync(string? site, IReadOnlyList<string> entries, IReadOnlyList<string> outbound, CancellationToken ct)
        {
            FeedSyncs.Add((entries, outbound));
            return Task.FromResult(BlockTargetResult.Success(entries.Count));
        }
        public Task<int> EnsureSourcePoliciesNewOnlyAsync(string? site, CancellationToken ct) => Task.FromResult(0);
        public int ZoneChecks { get; private set; }
        public bool ZonesChanged { get; set; }
        public Task<bool> EnsureZonePoliciesAsync(string? site, CancellationToken ct)
        {
            ZoneChecks++;
            return Task.FromResult(ZonesChanged);
        }
        public List<IReadOnlyList<BlockingException>> ExceptionSyncs { get; } = [];
        public Task<BlockTargetResult> SyncExceptionsAsync(string? site, IReadOnlyList<BlockingException> exceptions, bool outbound,
            CancellationToken ct)
        {
            ExceptionSyncs.Add(exceptions);
            return Task.FromResult(BlockTargetResult.Success(exceptions.Count));
        }
    }

    private sealed class FakeAgents : IGatewayAgentBlocklist
    {
        public bool Connected { get; set; } = true;
        public bool Enforcing { get; set; } = true;
        public HashSet<string?> Offline { get; } = [];
        public List<(bool Enabled, IReadOnlyList<GatewayAgentEntry> Entries)> Pushes { get; } = [];
        public IReadOnlyList<GatewayAgentEntry> LastOutbound { get; private set; } = [];
        public IReadOnlyList<GatewayAgentEntry> LastOwn { get; private set; } = [];
        public IReadOnlyList<BlockingException> LastExceptions { get; private set; } = [];
        public List<string> Fingerprints { get; } = [];

        public bool Push(string? site, bool enabled, IReadOnlyList<GatewayAgentEntry> entries, IReadOnlyList<GatewayAgentEntry> outbound,
            string fingerprint, IReadOnlyList<GatewayAgentEntry>? feeds = null, IReadOnlyList<BlockingException>? exceptions = null)
        {
            // Recorded as an older agent receives it: own blocks and public list entries in one list.
            Pushes.Add((enabled, [.. entries, .. feeds ?? []]));
            LastOwn = entries;
            LastOutbound = outbound;
            LastExceptions = exceptions ?? [];
            Fingerprints.Add(fingerprint);
            return Connected && !Offline.Contains(site);
        }

        public bool IsEnforcing(string? site, string fingerprint) => Connected && Enforcing && !Offline.Contains(site);
        public DateTime? Since { get; set; } = T0.AddDays(-1);
        public DateTime? EnforcingSince(string? site, string fingerprint) => IsEnforcing(site, fingerprint) ? Since : null;
        public string? Problem(string? site, string fingerprint) => Connected && !Enforcing ? "Rules not in place" : null;
        public bool HasGatewayAgent(string? site) => Connected;
        public bool EnforcesExceptions(string? site) => true;
    }

    private sealed class Harness
    {
        public FakeSettings Settings { get; } = new();
        public RecordingGateway Console { get; } = new();
        public FakeAgents Agents { get; } = new();
        public List<ThreatBlock> Blocks { get; } = [];
        public ThreatBlockingService Service { get; }

        public Harness(params string[] otherSites) : this(null, otherSites)
        {
        }

        /// <param name="listBodies">Download bodies by URL; when given, the public lists are fetched from them.</param>
        public Harness(Dictionary<string, string>? listBodies, params string[] otherSites)
        {
            var services = new ServiceCollection();
            services.AddScoped<IThreatRepository>(_ => Repo());
            services.AddSingleton<IThreatSettingsAccessor>(Settings);
            services.AddSingleton<IGatewayBlocklistWriter>(Console);
            var provider = services.BuildServiceProvider();
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new ScriptedHandler((req, _) =>
                listBodies != null && listBodies.TryGetValue(req.RequestUri!.ToString(), out var body)
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) }
                    : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound))));
            var lists = listBodies == null ? null : new PublicBlockListCache(factory.Object, NullLogger<PublicBlockListCache>.Instance);
            Service = new ThreatBlockingService(provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<ThreatBlockingService>.Instance, factory.Object, new FakeSites([DefaultKey, .. otherSites]), lists: lists, agents: Agents);

            foreach (var site in otherSites.Prepend(null))
            {
                Settings.Values[BlockingSettingKeys.ForSite(BlockingSettingKeys.Mode, site)] = "Enforce";
                Settings.Values[BlockingSettingKeys.ForSite(BlockingSettingKeys.TargetGateway, site)] = "true";
                Settings.Values[BlockingSettingKeys.ForSite(BlockingSettingKeys.Feeds, site)] = "";
            }
        }

        private IThreatRepository Repo()
        {
            var repo = new Mock<IThreatRepository>();
            repo.Setup(r => r.GetNoiseFiltersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
            repo.Setup(r => r.GetWafEventCountsBySourceAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, int>());
            repo.Setup(r => r.GetPatternsSeenAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
            repo.Setup(r => r.GetBlocksAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((DateTime now, DateTime since, CancellationToken _) => Blocks.Where(b => b.IsActive(now) || b.CreatedAt >= since).ToList());
            repo.Setup(r => r.GetBlockCountsBySourceAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, int>());
            return repo.Object;
        }

        public void Block(string ip) => Blocks.Add(new ThreatBlock
        {
            SourceIp = ip,
            Trigger = BlockTrigger.Manual,
            Reason = "test",
            Enforced = true,
            CreatedAt = T0.AddDays(-1),
            ExpiresAt = T0.AddDays(5),
        });

        public Task Cycle(DateTime at) => Service.RunCycleAsync(at, CancellationToken.None);
    }

    [Fact]
    public async Task ListsBlockedOutbound_CountsFromWhenTheAgentHasConfirmed()
    {
        var h = new Harness();
        h.Settings.Values[BlockingSettingKeys.FeedsOutbound] = "true";
        await h.Cycle(T0);
        await h.Cycle(T0.AddMinutes(1));

        h.Service.BlockedOutboundSince(null, T0.AddMinutes(1)).Should().BeCloseTo(T0.AddMinutes(2), TimeSpan.FromSeconds(30));

        // An agent that dropped out and came back counts from its return, without waiting for a cycle.
        h.Agents.Since = T0.AddMinutes(3);
        h.Service.BlockedOutboundSince(null, T0.AddMinutes(4)).Should().BeCloseTo(T0.AddMinutes(3), TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ListsBlockedOutbound_LooksUpAnAddedEntry_AndNothingWhenOneGoes()
    {
        var urls = PublicBlockLists.All.First(l => l.Id == PublicBlockLists.SpamhausDrop).Urls;
        var url = urls[0];
        var bodies = new Dictionary<string, string> { [url] = SpamhausBody("203.0.112.0/24"), [urls[1]] = SpamhausBody("2a00:1450::/32") };
        var h = new Harness(bodies);
        h.Settings.Values[BlockingSettingKeys.Feeds] = PublicBlockLists.SpamhausDrop;
        h.Settings.Values[BlockingSettingKeys.FeedsOutbound] = "true";
        await h.Cycle(T0);
        await h.Cycle(T0.AddMinutes(1));
        h.Service.For(null).Count.Should().Be(2);
        h.Service.BlockedOutboundSince(null, T0.AddMinutes(1)).Should().BeCloseTo(T0.AddMinutes(2), TimeSpan.FromSeconds(30));

        bodies[url] = SpamhausBody("203.0.112.0/24", "198.51.99.0/24");
        var grown = 2;
        for (; h.Service.For(null).Count == 2 && grown <= 120; grown++) await h.Cycle(T0.AddMinutes(grown));
        h.Service.For(null).Count.Should().Be(3);
        var added = T0.AddMinutes(grown - 1);
        h.Service.ContactReads(null, h.Service.For(null), added.AddMinutes(-5), added)!.SelectMany(r => r.DestinationIps!)
            .Should().HaveCount(256).And.OnlyContain(a => a.StartsWith("198.51.99."));
        h.Service.ContactReads(null, h.Service.For(null), added.AddMinutes(5), added).Should().BeEmpty();
        for (var m = grown; m <= 120; m++) await h.Cycle(T0.AddMinutes(m));

        bodies[url] = SpamhausBody("203.0.112.0/24");
        for (var m = 121; m <= 240; m++) await h.Cycle(T0.AddMinutes(m));
        h.Service.For(null).Count.Should().Be(2);
        h.Service.ContactReads(null, h.Service.For(null), T0.AddMinutes(200), T0.AddMinutes(240)).Should().BeEmpty();
    }

    private static string SpamhausBody(params string[] ranges) =>
        string.Join('\n', ranges.Select(r => $$"""{"cidr":"{{r}}","sblid":"SBL1","rir":"arin"}"""));

    [Fact]
    public async Task ListsBlockedOutbound_StartsOver_AfterMissedCycles()
    {
        var h = new Harness();
        h.Settings.Values[BlockingSettingKeys.FeedsOutbound] = "true";
        await h.Cycle(T0);
        h.Service.BlockedOutboundSince(null, T0.AddMinutes(6)).Should().BeNull("no cycle has checked for that long");

        await h.Cycle(T0.AddMinutes(6));

        h.Service.BlockedOutboundSince(null, T0.AddMinutes(6)).Should().BeCloseTo(T0.AddMinutes(8), TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData(BlockingSettingKeys.FeedsOutbound, "false")]
    [InlineData(BlockingSettingKeys.TargetGateway, "false")]
    [InlineData(BlockingSettingKeys.Mode, "DryRun")]
    public async Task ListsBlockedOutbound_EndsWithTheSetting(string key, string value)
    {
        var h = new Harness();
        h.Settings.Values[BlockingSettingKeys.FeedsOutbound] = "true";
        await h.Cycle(T0);
        h.Settings.Values[key] = value;
        await h.Cycle(T0.AddMinutes(1));

        h.Service.BlockedOutboundSince(null, T0.AddMinutes(1)).Should().BeNull();
    }

    [Fact]
    public async Task ListsBlockedOutbound_EndsWhenTheAgentStopsConfirming()
    {
        var h = new Harness();
        h.Settings.Values[BlockingSettingKeys.FeedsOutbound] = "true";
        await h.Cycle(T0);
        h.Agents.Enforcing = false;
        h.Service.BlockedOutboundSince(null, T0.AddSeconds(30)).Should().BeNull("the agent is asked, not the last cycle");

        await h.Cycle(T0.AddMinutes(1));
        h.Agents.Enforcing = true;

        h.Service.BlockedOutboundSince(null, T0.AddMinutes(1)).Should().BeCloseTo(T0.AddMinutes(3), TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData(ExceptionDirection.Outbound, 1)]
    [InlineData(ExceptionDirection.Inbound, 0)]
    public async Task ListsBlockedOutbound_LooksUpWhatAnExceptionLetsOut(ExceptionDirection direction, int reads)
    {
        var h = new Harness();
        h.Settings.Values[BlockingSettingKeys.FeedsOutbound] = "true";
        await BlockingExceptions.SaveAsync(h.Settings, null, [new BlockingException { Direction = direction, Address = "203.0.113.9" }], default);
        await h.Cycle(T0);

        h.Service.ContactReads(null, h.Service.For(null), T0.AddMinutes(5), T0).Should().HaveCount(reads);
    }

    [Fact]
    public async Task Loaded_CompletesWithTheFirstCycle()
    {
        var h = new Harness();
        h.Service.Loaded.IsCompleted.Should().BeFalse("the collector's first read waits for the lists");
        await h.Cycle(T0);
        h.Service.Loaded.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task ContactReads_ReadEverything_BeforeBlockingBegan_AndForListsTheCycleReplaced()
    {
        var h = new Harness();
        h.Settings.Values[BlockingSettingKeys.FeedsOutbound] = "true";
        await h.Cycle(T0);
        var lists = h.Service.For(null);

        h.Service.ContactReads(null, lists, T0.AddMinutes(-1), T0).Should().BeNull("blocking began inside the range");
        h.Service.ContactReads(null, lists, T0.AddMinutes(5), T0).Should().BeEmpty();
        h.Agents.Since = T0.AddMinutes(6);
        h.Service.ContactReads(null, lists, T0.AddMinutes(5), T0).Should().BeNull("the agent's rules lapsed inside the range");
        h.Agents.Since = T0.AddDays(-1);

        await h.Cycle(T0.AddMinutes(1));

        h.Service.ContactReads(null, new PublicListMatcher([]), T0.AddMinutes(5), T0.AddMinutes(1)).Should().BeNull("those are not the lists blocked");
        h.Service.ContactReads(null, h.Service.For(null), T0.AddMinutes(5), T0.AddMinutes(1)).Should().BeEmpty();
    }

    [Fact]
    public async Task OwnOutboundBlock_ReachesTheConsoleAtOnce_WithNoPublicLists_EvenWhenAlreadyBlockedInbound()
    {
        var h = new Harness();
        h.Agents.Connected = false;
        h.Block("203.0.113.7");
        await h.Cycle(T0);

        h.Block("203.0.113.7");
        h.Blocks.Last().Direction = BlockDirection.Outbound;
        await h.Cycle(T0.AddMinutes(1));
        h.Console.OutboundSyncs.Last().Ips.Should().Equal("203.0.113.7");
        h.Console.OutboundSyncs.Last().Keep.Should().BeTrue();

        var sent = h.Console.OutboundSyncs.Count;
        await h.Cycle(T0.AddMinutes(2));
        h.Console.OutboundSyncs.Count.Should().Be(sent, "an unchanged set is not sent again");

        h.Blocks.Remove(h.Blocks.Last());
        await h.Cycle(T0.AddMinutes(3));
        h.Console.OutboundSyncs.Last().Ips.Should().BeEmpty("a block gone before its time leaves at once");
    }

    [Theory]
    [InlineData(BlockingSettingKeys.IpsOutbound, "false", 1)]
    [InlineData(BlockingSettingKeys.TargetGateway, "false", 0)]
    [InlineData(BlockingSettingKeys.Mode, "DryRun", 0)]
    [InlineData(BlockingSettingKeys.Mode, "Off", 0)]
    public async Task OwnOutbound_SettingTurnedOff_LetsThePoliciesGo_AfterTheLastBlock(string key, string value, int stillBlocked)
    {
        var h = new Harness();
        h.Agents.Connected = false;
        h.Block("203.0.113.7");
        h.Blocks.Last().Direction = BlockDirection.Outbound;
        h.Blocks.Last().Trigger = BlockTrigger.IpsOutbound;
        await h.Cycle(T0);

        h.Settings.Values[key] = value;
        await h.Cycle(T0.AddMinutes(1));

        h.Console.OutboundSyncs.Last().Ips.Should().HaveCount(stillBlocked);
        h.Console.OutboundSyncs.Last().Keep.Should().BeFalse();
    }

    [Fact]
    public async Task OwnOutbound_AFailedWrite_ShowsOnTheGateway_AndIsRetried()
    {
        var h = new Harness();
        h.Agents.Connected = false;
        h.Console.FailOutbound = true;
        h.Block("203.0.113.7");
        h.Blocks.Last().Direction = BlockDirection.Outbound;
        await h.Cycle(T0);
        h.Service.TargetStatus(null).Single(s => s.Kind == BlockTargetKind.Gateway).Should().Match<BlockTargetStatus>(s => !s.Ok && s.Error == "refused");

        h.Console.FailOutbound = false;
        await h.Cycle(T0.AddMinutes(1));
        h.Console.OutboundSyncs.Should().HaveCount(1);
        await h.Cycle(T0.AddMinutes(5));
        h.Console.OutboundSyncs.Should().HaveCount(2);
        h.Service.TargetStatus(null).Single(s => s.Kind == BlockTargetKind.Gateway).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task OwnOutbound_WaitsLikeTheRest_WhileTheAgentEnforces()
    {
        var h = new Harness();
        h.Block("203.0.113.7");
        h.Blocks.Last().Direction = BlockDirection.Outbound;
        await h.Cycle(T0);
        h.Agents.LastOutbound.Should().ContainSingle();
        h.Console.OutboundSyncs.Should().BeEmpty("the agent already blocks it, with no reprovision");
    }

    [Fact]
    public async Task ZonePolicies_AreCheckedEveryFewMinutes_AndAtOnceOnRequest()
    {
        var h = new Harness();
        await h.Cycle(T0);
        h.Console.ZoneChecks.Should().Be(1);

        await h.Cycle(T0.AddMinutes(1));
        h.Console.ZoneChecks.Should().Be(1, "a zone added in UniFi Network is picked up within five minutes, not every cycle");

        await h.Cycle(T0.AddMinutes(5));
        h.Console.ZoneChecks.Should().Be(2);

        // Change Control asks once the gateway settles after a zone plan.
        h.Service.TriggerConsoleSyncFor(null);
        await h.Cycle(T0.AddMinutes(6));
        h.Console.ZoneChecks.Should().Be(3);
        await h.Cycle(T0.AddMinutes(7));
        h.Console.ZoneChecks.Should().Be(3, "the request is spent");
    }

    [Fact]
    public async Task ZonePolicies_Rewritten_ResendTheExceptionsInTheSameCycle()
    {
        var h = new Harness();
        await h.Cycle(T0);
        var sent = h.Console.ExceptionSyncs.Count;
        await h.Cycle(T0.AddMinutes(5));
        h.Console.ExceptionSyncs.Count.Should().Be(sent, "nothing changed");

        h.Console.ZonesChanged = true;
        await h.Cycle(T0.AddMinutes(10));

        h.Console.ExceptionSyncs.Count.Should().Be(sent + 1, "the exceptions' Allow policies are per zone too");
    }

    [Fact]
    public async Task ZonePolicies_NotCheckedWithoutTheGatewayTarget()
    {
        var h = new Harness();
        h.Settings.Values[BlockingSettingKeys.TargetGateway] = "false";

        await h.Cycle(T0);

        h.Console.ZoneChecks.Should().Be(0);
    }

    [Fact]
    public async Task AgentEnforcing_GetsEveryChange_ConsoleWaitsForTheDailyWindow()
    {
        var h = new Harness();
        h.Block("203.0.113.7");
        await h.Cycle(T0);
        h.Console.Syncs.Should().BeEmpty("a restart with a gateway agent connected does not rewrite the console");

        h.Block("203.0.113.8");
        await h.Cycle(T0.AddMinutes(1));
        h.Agents.Pushes.Last().Entries.Select(e => e.Address).Should().BeEquivalentTo("203.0.113.7", "203.0.113.8");
        h.Console.Syncs.Should().BeEmpty("the console waits while the agent holds the set");

        await h.Cycle(T0.AddHours(24).AddMinutes(1));
        h.Console.Syncs.Should().ContainSingle().Which.Should().BeEquivalentTo("203.0.113.7", "203.0.113.8");
        h.Service.GatewayAgentEnforcing(null).Should().BeTrue();
    }

    [Fact]
    public async Task FailedConsoleWrite_IsRetriedWhileTheAgentEnforces()
    {
        var h = new Harness();
        h.Agents.Connected = false;
        h.Console.Fail = true;
        h.Block("203.0.113.7");
        await h.Cycle(T0);
        h.Console.Syncs.Should().ContainSingle();

        h.Agents.Connected = true;
        h.Console.Fail = false;
        await h.Cycle(T0.AddMinutes(1));
        h.Console.Syncs.Should().HaveCount(2);
    }

    [Fact]
    public async Task NoAgent_ConsoleGetsEveryChange()
    {
        var h = new Harness();
        h.Agents.Connected = false;
        h.Block("203.0.113.7");
        await h.Cycle(T0);
        h.Block("203.0.113.8");
        await h.Cycle(T0.AddMinutes(1));

        h.Console.Syncs.Should().HaveCount(2);
    }

    [Fact]
    public async Task AttackerLists_BlockInboundOnly_AndRaiseNoContactMatch()
    {
        var h = new Harness(new Dictionary<string, string>
        {
            ["https://www.spamhaus.org/drop/drop_v4.json"] = "{\"cidr\":\"203.0.113.0/24\"}\n",
            ["https://www.spamhaus.org/drop/drop_v6.json"] = "",
            ["https://cinsscore.com/list/ci-badguys.txt"] = "198.51.100.9\n",
        });
        h.Settings.Values[BlockingSettingKeys.Feeds] = $"{PublicBlockLists.SpamhausDrop},{PublicBlockLists.CinsArmy}";
        h.Settings.Values[BlockingSettingKeys.FeedsOutbound] = "true";

        await h.Cycle(T0);

        h.Agents.Pushes.Last().Entries.Select(e => e.Address).Should().BeEquivalentTo("203.0.113.0/24", "198.51.100.9");
        h.Agents.LastOutbound.Select(e => e.Address).Should().Equal("203.0.113.0/24");
        h.Service.For(null).Find("203.0.113.5")!.Id.Should().Be(PublicBlockLists.SpamhausDrop);
        h.Service.For(null).Find("198.51.100.9").Should().BeNull();
    }

    [Fact]
    public async Task Exceptions_GoToTheAgent_WithThePublicListsApartFromOwnBlocks()
    {
        var h = new Harness(new Dictionary<string, string>
        {
            ["https://www.spamhaus.org/drop/drop_v4.json"] = "{\"cidr\":\"203.0.113.0/24\"}\n",
            ["https://www.spamhaus.org/drop/drop_v6.json"] = "",
        });
        h.Settings.Values[BlockingSettingKeys.Feeds] = PublicBlockLists.SpamhausDrop;
        h.Block("198.51.100.7");
        var exception = BlockingExceptions.Validate(new BlockingException
        {
            Direction = ExceptionDirection.Outbound, Device = "192.168.1.50", Protocol = ExceptionProtocol.Tcp, PortFrom = 443, PortTo = 443,
        });
        var expired = exception with { Id = "gone", ExpiresAt = T0.AddMinutes(-1) };
        await BlockingExceptions.SaveAsync(h.Settings, null, [exception, expired], CancellationToken.None);

        await h.Cycle(T0);

        h.Agents.LastOwn.Select(e => e.Address).Should().Equal("198.51.100.7");
        h.Agents.LastExceptions.Should().ContainSingle().Which.Id.Should().Be(exception.Id);
        h.Console.ExceptionSyncs.Should().BeEmpty("the console waits while the agent holds the set");

        // A save marks the site's console write urgent, as SaveExceptionAsync does.
        h.Service.TriggerConsoleSyncFor(null);
        await h.Cycle(T0.AddMinutes(1));
        h.Console.ExceptionSyncs.Should().ContainSingle().Which.Should().ContainSingle();
    }

    [Fact]
    public async Task Exceptions_ChangeTheFingerprint_AndDetectionOnlySendsNone()
    {
        var h = new Harness();
        await h.Cycle(T0);
        var before = h.Agents.Fingerprints.Last();

        await BlockingExceptions.SaveAsync(h.Settings, null, [BlockingExceptions.Validate(new BlockingException
        {
            Direction = ExceptionDirection.Inbound, Protocol = ExceptionProtocol.Udp, PortFrom = 51820, PortTo = 51820,
        })], CancellationToken.None);
        await h.Cycle(T0.AddMinutes(1));
        h.Agents.Fingerprints.Last().Should().NotBe(before);
        h.Agents.LastExceptions.Should().ContainSingle();

        h.Settings.Values[BlockingSettingKeys.Mode] = "DryRun";
        await h.Cycle(T0.AddMinutes(2));
        h.Agents.LastExceptions.Should().BeEmpty("the public lists are not enforced in Detection Only");
    }

    [Fact]
    public async Task PublicLists_AreCapped_LeastUsefulListsCutFirst()
    {
        static string Ips(int first, int count) =>
            string.Join("\n", Enumerable.Range(first, count).Select(i => $"{11 + i / 65536}.{i / 256 % 256}.{i % 256}.1"));
        var h = new Harness(new Dictionary<string, string>
        {
            ["https://www.spamhaus.org/drop/drop_v4.json"] = "",
            ["https://www.spamhaus.org/drop/drop_v6.json"] = "",
            ["https://feodotracker.abuse.ch/downloads/ipblocklist_recommended.txt"] = Ips(0, 60_000),
            ["https://cinsscore.com/list/ci-badguys.txt"] = Ips(60_000, 70_000),
        });
        h.Settings.Values[BlockingSettingKeys.Feeds] = $"{PublicBlockLists.CinsArmy},{PublicBlockLists.Feodo}";
        h.Settings.Values[BlockingSettingKeys.FeedsOutbound] = "true";

        await h.Cycle(T0);

        h.Agents.LastOutbound.Should().HaveCount(ThreatBlockingService.MaxOutboundFeedEntries);
        h.Agents.Pushes.Last().Entries.Should().HaveCount(ThreatBlockingService.MaxFeedEntries);
        h.Service.FeedEntriesCapped(null).Should().Be(130_000 - ThreatBlockingService.MaxFeedEntries);
    }

    [Fact]
    public async Task ConsoleNetworkList_HoldsAnEvenShareOfEachList_AfterTheSitesOwnBlocks()
    {
        static string Ips(int first, int count) =>
            string.Join("\n", Enumerable.Range(first, count).Select(i => $"{11 + i / 65536}.{i / 256 % 256}.{i % 256}.1"));
        var h = new Harness(new Dictionary<string, string>
        {
            ["https://www.spamhaus.org/drop/drop_v4.json"] = "",
            ["https://www.spamhaus.org/drop/drop_v6.json"] = "",
            ["https://feodotracker.abuse.ch/downloads/ipblocklist_recommended.txt"] = Ips(0, 30_000),
            ["https://cinsscore.com/list/ci-badguys.txt"] = Ips(30_000, 100),
        });
        h.Settings.Values[BlockingSettingKeys.Feeds] = $"{PublicBlockLists.CinsArmy},{PublicBlockLists.Feodo}";
        h.Settings.Values[BlockingSettingKeys.FeedsOutbound] = "true";
        h.Agents.Connected = false;
        h.Block("203.0.113.7");

        await h.Cycle(T0);

        var (entries, outbound) = h.Console.FeedSyncs.Last();
        entries.Should().HaveCount(ThreatBlockingService.MaxConsoleEntries - 1);
        // CINS Army fits whole; Feodo Tracker gets the rest, and only it is outbound.
        entries.Should().Contain(Ips(30_000, 100).Split('\n'));
        outbound.Should().HaveCount(ThreatBlockingService.MaxConsoleEntries - 1 - 100);
        h.Agents.Pushes.Last().Entries.Should().HaveCount(30_101);
        h.Service.FeedEntriesNotInConsole(null).Should().Be(30_100 - (ThreatBlockingService.MaxConsoleEntries - 1));
    }

    [Theory]
    [InlineData(new[] { 100, 30_000 }, 10_000, new[] { 100, 9_900 })]
    [InlineData(new[] { 8_000, 8_000 }, 10_000, new[] { 5_000, 5_000 })]
    [InlineData(new[] { 3, 3, 3 }, 10, new[] { 3, 3, 3 })]
    [InlineData(new[] { 5, 5, 5 }, 10, new[] { 4, 3, 3 })]
    [InlineData(new[] { 5 }, 0, new[] { 0 })]
    public void ConsoleShare_SplitsEvenly_SmallListsKeptWhole(int[] sizes, int budget, int[] expected)
    {
        ThreatBlockingService.ConsoleShare(sizes, budget).Should().Equal(expected);
    }

    [Fact]
    public async Task AgentRestart_ConsoleWaits()
    {
        var h = new Harness();
        h.Block("203.0.113.7");
        await h.Cycle(T0);
        h.Agents.Connected = false;
        h.Block("203.0.113.8");
        await h.Cycle(T0.AddMinutes(1));
        h.Console.Syncs.Should().BeEmpty("a restarting agent's rules are still on the gateway");

        h.Agents.Connected = true;
        await h.Cycle(T0.AddMinutes(2));
        h.Console.Syncs.Should().BeEmpty();
        h.Agents.Pushes.Last().Entries.Select(e => e.Address).Should().BeEquivalentTo("203.0.113.7", "203.0.113.8");
    }

    [Fact]
    public async Task AgentGone_ConsoleTakesOverAfterTheDisconnectGrace()
    {
        var h = new Harness();
        h.Block("203.0.113.7");
        await h.Cycle(T0);
        h.Agents.Connected = false;
        h.Block("203.0.113.8");

        await h.Cycle(T0.AddMinutes(1));
        await h.Cycle(T0.AddMinutes(2));
        h.Console.Syncs.Should().BeEmpty();

        await h.Cycle(T0.AddMinutes(3));
        h.Console.Syncs.Should().ContainSingle().Which.Should().BeEquivalentTo("203.0.113.7", "203.0.113.8");
        h.Service.GatewayAgentEnforcing(null).Should().BeFalse();
    }

    [Fact]
    public async Task AgentStopsConfirming_ConsoleWritesAfterTheGrace()
    {
        var h = new Harness();
        h.Block("203.0.113.7");
        await h.Cycle(T0);
        h.Agents.Enforcing = false;
        h.Block("203.0.113.8");

        await h.Cycle(T0.AddMinutes(1));
        h.Console.Syncs.Should().BeEmpty();
        h.Service.TargetStatus(null).Should().NotContain(s => !s.Ok);

        await h.Cycle(T0.AddMinutes(6));
        h.Console.Syncs.Should().ContainSingle();
        h.Service.TargetStatus(null).Should().ContainSingle(s => s.Kind == BlockTargetKind.GatewayAgent && !s.Ok)
            .Which.Error.Should().Be("Rules not in place. Updating UniFi Network instead.");
    }

    [Fact]
    public async Task ConsoleSyncRequested_WritesAtOnce()
    {
        var h = new Harness();
        h.Block("203.0.113.7");
        h.Block("203.0.113.8");
        await h.Cycle(T0);
        h.Blocks.RemoveAt(1);

        h.Service.TriggerConsoleSync();
        await h.Cycle(T0.AddMinutes(1));

        h.Console.Syncs.Should().ContainSingle().Which.Should().Equal("203.0.113.7");
    }

    private static ThreatBlock Outbound(string ip, DateTime created, DateTime expires) => new()
    {
        SourceIp = ip, Trigger = BlockTrigger.IpsOutbound, Direction = BlockDirection.Outbound, Reason = "test", Enforced = true,
        CreatedAt = created, ExpiresAt = expires,
    };

    [Fact]
    public async Task NoAgent_AnEndedBlock_LeavesWithTheNextNewOne_InOneWrite()
    {
        var h = new Harness();
        h.Agents.Connected = false;
        h.Blocks.Add(Outbound("203.0.113.7", T0, T0.AddMinutes(60)));
        await h.Cycle(T0);

        await h.Cycle(T0.AddMinutes(61));
        await h.Cycle(T0.AddMinutes(90));
        h.Console.Syncs.Should().ContainSingle("the end of a block alone does not reprovision the gateway");
        h.Console.OutboundSyncs.Should().ContainSingle();

        // An inbound block writes only the attacker list, and the outbound list rides with it.
        h.Block("203.0.113.8");
        await h.Cycle(T0.AddMinutes(91));
        h.Console.Syncs.Should().HaveCount(2);
        h.Console.Syncs.Last().Should().Equal("203.0.113.8");
        h.Console.OutboundSyncs.Should().HaveCount(2);
        h.Console.OutboundSyncs.Last().Ips.Should().BeEmpty();
    }

    [Fact]
    public async Task NoAgent_AnEndedBlock_LeavesWithinTwoHours()
    {
        var h = new Harness();
        h.Agents.Connected = false;
        h.Blocks.Add(Outbound("203.0.113.7", T0, T0.AddMinutes(60)));
        await h.Cycle(T0);
        await h.Cycle(T0.AddMinutes(179));
        h.Console.Syncs.Should().ContainSingle();

        await h.Cycle(T0.AddMinutes(180));
        h.Console.Syncs.Last().Should().BeEmpty();
        h.Console.OutboundSyncs.Last().Ips.Should().BeEmpty();
    }

    [Fact]
    public async Task NoAgent_ABlockRenewedWhileWaiting_WritesNothing_AndCountsFromItsNewEnd()
    {
        var h = new Harness();
        h.Agents.Connected = false;
        h.Blocks.Add(Outbound("203.0.113.7", T0, T0.AddMinutes(10)));
        await h.Cycle(T0);
        await h.Cycle(T0.AddMinutes(11));
        h.Blocks.Add(Outbound("203.0.113.7", T0.AddMinutes(20), T0.AddMinutes(50)));
        await h.Cycle(T0.AddMinutes(21));

        // Two hours after the first block's end, but not after the second's.
        await h.Cycle(T0.AddMinutes(131));
        h.Console.Syncs.Should().ContainSingle();
        h.Console.OutboundSyncs.Should().ContainSingle();

        await h.Cycle(T0.AddMinutes(170));
        h.Console.Syncs.Last().Should().BeEmpty();
        h.Console.OutboundSyncs.Last().Ips.Should().BeEmpty();
    }

    [Fact]
    public async Task NoAgent_AReleasedBlock_LeavesAtOnce_AlongWithAnEndedOne()
    {
        var h = new Harness();
        h.Agents.Connected = false;
        h.Blocks.Add(Outbound("203.0.113.7", T0, T0.AddMinutes(60)));
        h.Blocks.Add(Outbound("203.0.113.8", T0, T0.AddDays(1)));
        await h.Cycle(T0);
        await h.Cycle(T0.AddMinutes(61));
        h.Console.Syncs.Should().ContainSingle();

        h.Blocks.Last().ReleasedAt = T0.AddMinutes(62);
        await h.Cycle(T0.AddMinutes(62));
        h.Console.Syncs.Last().Should().BeEmpty();
        h.Console.OutboundSyncs.Last().Ips.Should().BeEmpty();
    }

    [Fact]
    public async Task AgentEnforcing_TheDailyWrite_NeverWaitsForAnEndedBlock()
    {
        var h = new Harness();
        var window = T0.AddHours(22);
        h.Blocks.Add(Outbound("203.0.113.7", T0, window.AddMinutes(-5)));
        h.Agents.Connected = false;
        await h.Cycle(T0);
        h.Agents.Connected = true;
        await h.Cycle(window.AddMinutes(-1));
        h.Console.Syncs.Should().ContainSingle();

        await h.Cycle(window.AddMinutes(1));

        h.Console.Syncs.Should().HaveCount(2);
        h.Console.Syncs.Last().Should().BeEmpty();
        h.Console.OutboundSyncs.Last().Ips.Should().BeEmpty();
    }

    [Fact]
    public async Task Release_OfABlockNoConsoleHolds_WritesNone_WhileTheAgentsEnforce()
    {
        var h = new Harness("b");
        await h.Cycle(T0);
        var block = Outbound("203.0.113.7", T0.AddMinutes(1), T0.AddDays(1));
        h.Blocks.Add(block);
        await h.Cycle(T0.AddMinutes(1));
        h.Agents.LastOutbound.Should().ContainSingle();

        block.ReleasedAt = T0.AddMinutes(2);
        h.Service.Released("203.0.113.7");
        await h.Cycle(T0.AddMinutes(2));

        h.Agents.LastOutbound.Should().BeEmpty("the agents drop it at once");
        h.Console.Syncs.Should().BeEmpty();
        h.Console.OutboundSyncs.Should().BeEmpty("creating the outbound policies for a released block is a wasted provision");
    }

    [Theory]
    [InlineData("203.0.113.7", 1)]
    [InlineData("203.0.113.8", 0)]
    public async Task Release_BeforeThisProcessWroteTheConsole_WritesWhenItMayHoldTheAddress(string blockedBefore, int writes)
    {
        var h = new Harness();
        h.Blocks.Add(Outbound(blockedBefore, T0.AddDays(-3), T0.AddDays(-2)));
        var block = Outbound("203.0.113.7", T0.AddMinutes(1), T0.AddDays(1));
        await h.Cycle(T0);
        h.Blocks.Add(block);
        await h.Cycle(T0.AddMinutes(1));

        block.ReleasedAt = T0.AddMinutes(2);
        h.Service.Released("203.0.113.7");
        await h.Cycle(T0.AddMinutes(2));

        h.Console.Syncs.Should().HaveCount(writes, "an earlier block of the address may still be on the console");
    }

    [Fact]
    public async Task Release_WritesOnlyTheConsoleThatHoldsTheAddress_Once()
    {
        var h = new Harness("b");
        h.Agents.Offline.Add("b");
        await h.Cycle(T0);
        var block = Outbound("203.0.113.7", T0.AddMinutes(1), T0.AddDays(1));
        h.Blocks.Add(block);
        await h.Cycle(T0.AddMinutes(1));
        h.Console.SyncedSites.Should().NotBeEmpty().And.OnlyContain(s => s == "b");
        h.Agents.Offline.Clear();
        await h.Cycle(T0.AddMinutes(2));
        var sent = h.Console.SyncedSites.Count;

        block.ReleasedAt = T0.AddMinutes(3);
        h.Service.Released("203.0.113.7");
        await h.Cycle(T0.AddMinutes(3));

        h.Console.SyncedSites.Skip(sent).Should().Equal("b");
        h.Console.Syncs.Last().Should().BeEmpty();
        h.Console.OutboundSyncs.Last().Ips.Should().BeEmpty();

        h.Blocks.Add(Outbound("203.0.113.8", T0.AddMinutes(4), T0.AddDays(1)));
        await h.Cycle(T0.AddMinutes(4));
        h.Console.SyncedSites.Count.Should().Be(sent + 1, "the release is answered; the next block waits for the daily write again");
    }

    [Fact]
    public async Task SiteConsoleSync_WritesOnlyThatSite()
    {
        var h = new Harness("b");
        h.Block("203.0.113.7");
        await h.Cycle(T0);
        h.Console.Syncs.Should().BeEmpty();

        h.Service.TriggerConsoleSyncFor("b");
        await h.Cycle(T0.AddMinutes(1));

        h.Console.SyncedSites.Should().Equal("b");
    }

    [Fact]
    public async Task ConsoleSync_WritesEverySite()
    {
        var h = new Harness("b");
        h.Block("203.0.113.7");
        await h.Cycle(T0);

        h.Service.TriggerConsoleSync();
        await h.Cycle(T0.AddMinutes(1));

        h.Console.SyncedSites.Should().BeEquivalentTo(new string?[] { null, "b" });
    }

    [Fact]
    public async Task Off_DisablesTheAgent()
    {
        var h = new Harness();
        h.Settings.Values[BlockingSettingKeys.Mode] = "Off";
        await h.Cycle(T0);

        h.Agents.Pushes.Should().ContainSingle().Which.Enabled.Should().BeFalse();
    }

    [Fact]
    public void AgentFingerprint_ChangesWithAnExtendedBan()
    {
        var block = new ThreatBlock { SourceIp = "203.0.113.7", ExpiresAt = T0 };
        var a = ThreatBlockingService.AgentFingerprint(true, [block], []);
        var b = ThreatBlockingService.AgentFingerprint(true, [new ThreatBlock { SourceIp = "203.0.113.7", ExpiresAt = T0.AddHours(4) }], []);
        a.Should().NotBe(b);
        ThreatBlockingService.AgentFingerprint(false, [block], []).Should().NotBe(a);
        ThreatBlockingService.AgentFingerprint(true, [block], [], outbound: true).Should().NotBe(a);
    }

    [Fact]
    public void WafFingerprint_ChangesWithABan_TheLists_OrAWafRestart()
    {
        var started = new DateTimeOffset(2026, 10, 16, 9, 0, 0, TimeSpan.Zero);
        var block = new ThreatBlock { SourceIp = "203.0.113.7", ExpiresAt = T0 };
        var a = ThreatBlockingService.WafFingerprint([block], ["198.51.100.0/24"], started);

        ThreatBlockingService.WafFingerprint([block], ["198.51.100.0/24"], started).Should().Be(a);
        ThreatBlockingService.WafFingerprint([new ThreatBlock { SourceIp = "203.0.113.7", ExpiresAt = T0.AddHours(4) }], ["198.51.100.0/24"], started)
            .Should().NotBe(a, "an extended ban must reach the WAF");
        ThreatBlockingService.WafFingerprint([block], ["198.51.100.0/24", "192.0.2.0/24"], started).Should().NotBe(a);
        ThreatBlockingService.WafFingerprint([block], ["198.51.100.0/24"], started.AddMinutes(5))
            .Should().NotBe(a, "a restarted WAF has lost its list");
    }

    [Fact]
    public void LastConsoleWindow_IsTheMostRecentLocalHour()
    {
        var utc = TimeZoneInfo.Utc;
        ThreatBlockingService.LastConsoleWindow(3, new DateTime(2026, 10, 11, 12, 0, 0, DateTimeKind.Utc), utc)
            .Should().Be(new DateTime(2026, 10, 11, 3, 0, 0));
        ThreatBlockingService.LastConsoleWindow(3, new DateTime(2026, 10, 11, 2, 0, 0, DateTimeKind.Utc), utc)
            .Should().Be(new DateTime(2026, 10, 10, 3, 0, 0));
    }

    [Fact]
    public void LastConsoleWindow_InASpringForwardGap_StartsAfterIt()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(-6), "Test", "Test", "Test Daylight",
        [
            TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday))
        ]);
        // 2026-03-08 is the second Sunday of March: 02:00-03:00 local does not exist.
        var window = ThreatBlockingService.LastConsoleWindow(2, new DateTime(2026, 3, 8, 12, 0, 0, DateTimeKind.Utc), zone);
        TimeZoneInfo.ConvertTimeFromUtc(window, zone).Should().Be(new DateTime(2026, 3, 8, 3, 0, 0));
    }

    [Theory]
    [InlineData(new[] { "203.0.113.7", "198.51.100.0/24" }, new[] { "198.51.100.0/24", "203.0.113.7/32" }, true)]
    [InlineData(new[] { "2001:DB8::1" }, new[] { "2001:db8::1/128" }, true)]
    [InlineData(new[] { "203.0.113.7" }, new[] { "203.0.113.8" }, false)]
    [InlineData(new string[0], new string[0], true)]
    public void SameMembers_IgnoresSpelling(string[] a, string[] b, bool same)
    {
        GatewayBlocklist.SameMembers(a, b).Should().Be(same);
    }
}
