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
/// An outbound IPS alert reaches the gateway agents of the origin and the sites sharing its blocks at once,
/// as an outbound entry, and never the WAF or Cloudflare.
/// </summary>
public class IpsOutboundBlockingTests
{
    private const string DefaultKey = "default";
    private const string Remote = "203.0.113.10";

    private sealed class FakeSites(IReadOnlyList<string> keys) : IScheduleSiteContext
    {
        public string DefaultKey => IpsOutboundBlockingTests.DefaultKey;
        public Task<IReadOnlyList<string>> GetSiteKeysAsync(CancellationToken ct) => Task.FromResult(keys);
        public void PinScope(IServiceScope scope, string siteKey) { }
    }

    private sealed class SiteAgents : IGatewayAgentBlocklist
    {
        public Dictionary<string, IReadOnlyList<GatewayAgentEntry>> Outbound { get; } = new();
        public Dictionary<string, IReadOnlyList<GatewayAgentEntry>> Entries { get; } = new();
        public int Pushes { get; private set; }

        public bool Push(string? site, bool enabled, IReadOnlyList<GatewayAgentEntry> entries, IReadOnlyList<GatewayAgentEntry> outbound,
            string fingerprint, IReadOnlyList<GatewayAgentEntry>? feeds = null, IReadOnlyList<BlockingException>? exceptions = null)
        {
            Pushes++;
            Outbound[site ?? ""] = outbound;
            Entries[site ?? ""] = entries;
            return true;
        }

        public bool IsEnforcing(string? site, string fingerprint) => true;
        public string? Problem(string? site, string fingerprint) => null;
        public bool HasGatewayAgent(string? site) => true;
        public bool EnforcesExceptions(string? site) => true;
    }

    private sealed class Distance : IRemoteDistanceProbe
    {
        // The harness has no ASN database, so every address is judged by distance.
        public double? ExtraRttMs { get; set; } = 200;
        public int Measured { get; private set; }
        public Task<double?> ExtraRttMsAsync(string? site, string address, int port, string protocol, CancellationToken ct)
        {
            Measured++;
            return Task.FromResult(ExtraRttMs);
        }
    }

    private sealed class Harness
    {
        public Distance Distance { get; } = new();
        public List<System.Net.IPAddress> Probed { get; } = [];
        public FakeSettings Settings { get; } = new();
        public SiteAgents Agents { get; } = new();
        public List<ThreatBlock> Blocks { get; } = [];
        public List<string> WafOrCloudflare { get; } = [];
        public bool SaveFails { get; set; }
        public ThreatBlockingService Service { get; }

        public Harness(params string[] otherSites)
        {
            var sites = new FakeSites([DefaultKey, .. otherSites]);
            var services = new ServiceCollection();
            services.AddScoped<IThreatRepository>(_ => Repo());
            services.AddSingleton<IThreatSettingsAccessor>(Settings);
            services.AddSingleton<IBlockSharingScope>(new InstanceBlockSharingScope(Settings, sites));
            services.AddSingleton<IRemoteDistanceProbe>(Distance);
            var probed = new Mock<IProbedAddressProvider>();
            probed.Setup(p => p.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Probed);
            services.AddSingleton(probed.Object);
            var gateway = new Mock<IGatewayBlocklistWriter>();
            gateway.Setup(g => g.SyncMembersAsync(It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string? _, IReadOnlyList<string> ips, CancellationToken _) => BlockTargetResult.Success(ips.Count));
            gateway.Setup(g => g.SyncFeedsAsync(It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(BlockTargetResult.Success(0));
            gateway.Setup(g => g.SyncExceptionsAsync(It.IsAny<string?>(), It.IsAny<IReadOnlyList<BlockingException>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(BlockTargetResult.Success(0));
            services.AddSingleton(gateway.Object);
            var provider = services.BuildServiceProvider();
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new ScriptedHandler((req, body) =>
            {
                WafOrCloudflare.Add($"{req.RequestUri} {body}");
                // Failing keeps the WAF due every cycle, so each cycle shows what it would be sent.
                return new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
            })));
            Service = new ThreatBlockingService(provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<ThreatBlockingService>.Instance, factory.Object, sites, agents: Agents);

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
            repo.Setup(r => r.AddBlocksAsync(It.IsAny<List<ThreatBlock>>(), It.IsAny<CancellationToken>()))
                .Callback((List<ThreatBlock> added, CancellationToken _) =>
                {
                    if (SaveFails) throw new InvalidOperationException("database is locked");
                    Blocks.AddRange(added);
                })
                .Returns(Task.CompletedTask);
            return repo.Object;
        }
    }

    private static IpsOutboundAlert C2(bool fromAgent = true) => new()
    {
        ClientIp = "192.168.1.50",
        RemoteIp = Remote,
        RemotePort = 443,
        SignatureId = 2023764,
        Signature = "ET MALWARE Example Checkin",
        Category = "Malware Command and Control Activity Detected",
        UbntCategory = "MALWARE",
        Severity = 1,
        Confidence = "High",
        Timestamp = DateTime.UtcNow,
        FromAgent = fromAgent,
    };

    [Fact]
    public async Task Alert_ReachesEverySharingSitesAgent_AsAnOutboundEntry_WithoutWaitingForACycle()
    {
        var h = new Harness("branch");
        await h.Service.RunCycleAsync(DateTime.UtcNow, CancellationToken.None);
        var before = h.Agents.Pushes;

        var outcome = await h.Service.OnIpsOutboundAlertAsync(null, C2(), CancellationToken.None);

        outcome!.Block.Should().NotBeNull();
        h.Agents.Pushes.Should().BeGreaterThan(before);
        h.Agents.Outbound[""].Select(e => e.Address).Should().Contain(Remote);
        h.Agents.Outbound["branch"].Select(e => e.Address).Should().Contain(Remote);
        // Blocked as a source too, once.
        h.Agents.Entries[""].Count(e => e.Address == Remote).Should().Be(1);
    }

    [Fact]
    public async Task OutboundEntry_CarriesTheListsTimeToLive_NotItsOwnExpiry()
    {
        // The agent gives every outbound entry one timeout and counts them exactly.
        var h = new Harness();
        await h.Service.RunCycleAsync(DateTime.UtcNow, CancellationToken.None);
        var alert = C2() with { Category = "A Network Trojan was detected" };
        await h.Service.OnIpsOutboundAlertAsync(null, alert, CancellationToken.None);

        h.Agents.Outbound[""].Single().ExpiresAt.Should().BeCloseTo(DateTime.UtcNow.AddHours(24), TimeSpan.FromMinutes(1));
        h.Agents.Entries[""].Single().ExpiresAt.Should().Be(h.Blocks.Single().ExpiresAt);

        // Ended: the next cycle takes it out.
        h.Blocks.Single().ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        await h.Service.RunCycleAsync(DateTime.UtcNow, CancellationToken.None);
        h.Agents.Outbound[""].Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(20.0)]
    public async Task NearOrUnmeasuredHosting_IsNotBlocked(double? extraRttMs)
    {
        var h = new Harness();
        h.Distance.ExtraRttMs = extraRttMs;
        await h.Service.RunCycleAsync(DateTime.UtcNow, CancellationToken.None);

        var outcome = await h.Service.OnIpsOutboundAlertAsync(null, C2(), CancellationToken.None);

        outcome!.Block.Should().BeNull();
        h.Distance.Measured.Should().Be(1);
        h.Blocks.Should().BeEmpty();
    }

    [Fact]
    public async Task AnAlertThatFailedToSave_IsNotTakenAsHandled()
    {
        var h = new Harness { SaveFails = true };
        await h.Service.Invoking(s => s.OnIpsOutboundAlertAsync(null, C2(), CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
        h.SaveFails = false;

        (await h.Service.OnIpsOutboundAlertAsync(null, C2(fromAgent: false), CancellationToken.None))!.Block.Should().NotBeNull();
    }

    [Fact]
    public async Task LatencyTarget_IsNotBlockedOrMeasured()
    {
        var h = new Harness();
        h.Probed.Add(System.Net.IPAddress.Parse(Remote));
        (await h.Service.OnIpsOutboundAlertAsync(null, C2(), CancellationToken.None))!.Block.Should().BeNull();
        h.Distance.Measured.Should().Be(0);
    }

    [Fact]
    public async Task WithoutAGatewayTarget_NothingIsRecorded_UnlessASharingSiteHasOne()
    {
        var alone = new Harness();
        alone.Settings.Values[BlockingSettingKeys.TargetGateway] = "false";
        (await alone.Service.OnIpsOutboundAlertAsync(null, C2(), CancellationToken.None))!.Block.Should().BeNull();

        var shared = new Harness("branch");
        shared.Settings.Values[BlockingSettingKeys.TargetGateway] = "false";
        (await shared.Service.OnIpsOutboundAlertAsync(null, C2(), CancellationToken.None))!.Block.Should().NotBeNull();
    }

    [Fact]
    public async Task LaterAlert_AfterTheBlockEnded_BlocksAgain_ButOneItAnsweredDoesNot()
    {
        var h = new Harness();
        await h.Service.RunCycleAsync(DateTime.UtcNow, CancellationToken.None);
        var first = C2() with { Timestamp = DateTime.UtcNow.AddMinutes(-2), Category = "A Network Trojan was detected" };
        h.Settings.Values[BlockingSettingKeys.BanMinutes] = "1";
        await h.Service.OnIpsOutboundAlertAsync(null, first, CancellationToken.None);
        var block = h.Blocks.Single();
        // Long enough ago that the release itself no longer holds the address open.
        block.ReleasedAt = DateTime.UtcNow - IpsOutboundDecision.ReleasedFor - TimeSpan.FromMinutes(1);

        // Another device's copy from before the block, as a restart re-reads it: a released block is not undone.
        (await h.Service.OnIpsOutboundAlertAsync(null, first with { ClientIp = "192.168.1.51" }, CancellationToken.None))!
            .Skipped.Should().Be("Already blocked");
        // The same device, after the block ended.
        (await h.Service.OnIpsOutboundAlertAsync(null, first with { Timestamp = block.ExpiresAt.AddSeconds(1) }, CancellationToken.None))!
            .Block.Should().NotBeNull();
    }

    [Fact]
    public async Task ReleasedBlock_IsNotBroughtBackByTheDevicesNextAttempt()
    {
        var h = new Harness();
        await h.Service.OnIpsOutboundAlertAsync(null, C2(), CancellationToken.None);
        h.Blocks.Single().ReleasedAt = DateTime.UtcNow;

        (await h.Service.OnIpsOutboundAlertAsync(null, C2() with { Timestamp = DateTime.UtcNow.AddSeconds(1) }, CancellationToken.None))
            .Should().BeNull();
        h.Blocks.Should().ContainSingle();
    }

    [Fact]
    public async Task ReleasedBlock_KeepsItsAddressOpenForAnotherDevice_UntilSevenDaysPass()
    {
        var h = new Harness();
        await h.Service.OnIpsOutboundAlertAsync(null, C2(), CancellationToken.None);
        var block = h.Blocks.Single();
        block.ReleasedAt = DateTime.UtcNow;

        // Another device, so the hour's memory of the first device's alert does not answer it.
        var other = C2() with { ClientIp = "192.168.1.51", Timestamp = DateTime.UtcNow.AddSeconds(1) };
        (await h.Service.OnIpsOutboundAlertAsync(null, other, CancellationToken.None))!
            .Skipped.Should().Be("Released by a user in the last 7 days");
        h.Blocks.Should().ContainSingle();

        block.ReleasedAt = DateTime.UtcNow - IpsOutboundDecision.ReleasedFor - TimeSpan.FromMinutes(1);
        (await h.Service.OnIpsOutboundAlertAsync(null, other with { ClientIp = "192.168.1.52" }, CancellationToken.None))!
            .Block.Should().NotBeNull();
    }

    [Fact]
    public async Task LeftOpenReason_IsKeptForTheAlert_OnlyWhenTheAddressStaysReachableForWhatItIs()
    {
        var h = new Harness();
        h.Distance.ExtraRttMs = 10;
        await h.Service.OnIpsOutboundAlertAsync(null, C2(), CancellationToken.None);

        h.Service.LeftOpenReason(null, "192.168.1.50", Remote, 2023764).Should().Be("it is near the site and its network is unknown");
        h.Service.LeftOpenReason(null, "192.168.1.51", Remote, 2023764).Should().BeNull();

        var blocked = new Harness();
        await blocked.Service.OnIpsOutboundAlertAsync(null, C2(), CancellationToken.None);
        blocked.Service.LeftOpenReason(null, "192.168.1.50", Remote, 2023764).Should().BeNull();
    }

    [Fact]
    public async Task IsBlockedOutbound_NamesOnlyIpsBlocks()
    {
        var h = new Harness();
        await h.Service.RunCycleAsync(DateTime.UtcNow, CancellationToken.None);
        h.Service.IsBlockedOutbound(null, Remote).Should().BeFalse();
        await h.Service.OnIpsOutboundAlertAsync(null, C2(), CancellationToken.None);
        h.Service.IsBlockedOutbound(null, Remote).Should().BeTrue();
        h.Service.IsBlockedOutbound(null, "203.0.113.99").Should().BeFalse();
    }

    [Fact]
    public async Task SiteThatDoesNotShare_DoesNotGetIt()
    {
        var h = new Harness("branch");
        h.Settings.Values[BlockingSettingKeys.ForSite(BlockingSettingKeys.Share, "branch")] = "false";
        await h.Service.RunCycleAsync(DateTime.UtcNow, CancellationToken.None);

        await h.Service.OnIpsOutboundAlertAsync(null, C2(), CancellationToken.None);

        h.Agents.Outbound[""].Select(e => e.Address).Should().Contain(Remote);
        h.Agents.Outbound["branch"].Select(e => e.Address).Should().NotContain(Remote);
    }

    [Fact]
    public async Task SameAlertFromTheConsole_ActsOnce()
    {
        var h = new Harness();
        await h.Service.RunCycleAsync(DateTime.UtcNow, CancellationToken.None);

        (await h.Service.OnIpsOutboundAlertAsync(null, C2(), CancellationToken.None)).Should().NotBeNull();
        (await h.Service.OnIpsOutboundAlertAsync(null, C2(fromAgent: false), CancellationToken.None)).Should().BeNull();
        h.Blocks.Should().ContainSingle();
    }

    [Fact]
    public async Task GatewayAgent_IsCappedPerHour_AndTheConsoleStillDecidesPastIt()
    {
        var h = new Harness();
        await h.Service.RunCycleAsync(DateTime.UtcNow, CancellationToken.None);
        for (var i = 1; i <= ThreatBlockingService.MaxAgentIpsBlocksPerHour + 1; i++)
            await h.Service.OnIpsOutboundAlertAsync(null, C2() with { RemoteIp = $"203.0.113.{i}" }, CancellationToken.None);
        h.Blocks.Should().HaveCount(ThreatBlockingService.MaxAgentIpsBlocksPerHour);

        var last = $"203.0.113.{ThreatBlockingService.MaxAgentIpsBlocksPerHour + 1}";
        (await h.Service.OnIpsOutboundAlertAsync(null, C2(fromAgent: false) with { RemoteIp = last }, CancellationToken.None))!
            .Block.Should().NotBeNull();
    }

    [Fact]
    public async Task OutboundBlock_StaysOffTheWafAndCloudflare()
    {
        var h = new Harness();
        h.Settings.Values[BlockingSettingKeys.TargetWaf] = "true";
        h.Settings.Values[Waf.WafSettingKeys.Url] = "https://waf.test";
        h.Settings.Values[Waf.WafSettingKeys.Token] = "t";
        await h.Service.RunCycleAsync(DateTime.UtcNow, CancellationToken.None);
        await h.Service.OnIpsOutboundAlertAsync(null, C2(), CancellationToken.None);
        h.WafOrCloudflare.Clear();

        await h.Service.RunCycleAsync(DateTime.UtcNow, CancellationToken.None);

        h.WafOrCloudflare.Should().Contain(r => r.StartsWith("https://waf.test"),
            string.Join("; ", h.Service.TargetStatus(null).Select(s => $"{s.Kind} {s.Ok} {s.Error}")));
        h.WafOrCloudflare.Should().NotContain(r => r.Contains(Remote));
    }
}
