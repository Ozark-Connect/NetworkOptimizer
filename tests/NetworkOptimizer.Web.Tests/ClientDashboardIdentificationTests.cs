using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.UniFi.Models;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.ApAgent;
using NetworkOptimizer.Web.Services.Ssh;
using NetworkOptimizer.Web.Services.WiredPortPresence;
using Xunit;

namespace NetworkOptimizer.Web.Tests;

public class ClientDashboardIdentificationTests
{
    private const string Owner = "00:11:22:33:44:55";
    private const string Previous = "00:11:22:33:44:66";
    private const string Ip = "192.0.2.42";

    [Fact]
    public async Task V2OnlyAddressIdentifiesOnlineIpv4Client()
    {
        using var fixture = new Fixture();
        fixture.Api.Active.Add(Detail(Owner, Ip, "Current owner"));

        var identity = await fixture.Service.IdentifyClientAsync(Ip);

        Assert.NotNull(identity);
        Assert.Equal(Owner, identity.Mac);
        Assert.Equal(Ip, identity.Ip);
        Assert.Equal("Current owner", identity.Name);
        Assert.False(identity.IsOffline);
    }

    [Fact]
    public async Task ExpandedIpv6JoinsCanonicalNeighborAndCachesGatewayReadAcrossPolls()
    {
        using var fixture = new Fixture();
        fixture.Api.Active.Add(Detail(Owner, "192.0.2.10", "IPv6 device"));
        fixture.Ssh.Setup(s => s.RunCommandAsync("ip -6 neigh show", It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, "fd00::42 dev br0 lladdr 00:11:22:33:44:55 REACHABLE"));
        const string expanded = "fd00:0000:0000:0000:0000:0000:0000:0042";

        var first = await fixture.Service.IdentifyClientAsync(expanded);
        var second = await fixture.Service.IdentifyClientAsync(expanded);

        Assert.Equal(Owner, first?.Mac);
        Assert.Equal(Owner, second?.Mac);
        Assert.Equal(IPAddress.Parse(expanded).ToString(), first?.Ip);
        fixture.Ssh.Verify(s => s.RunCommandAsync("ip -6 neigh show", It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CurrentV2OwnerBeatsAnotherClientsLastIpAndHistory()
    {
        using var fixture = new Fixture();
        fixture.Api.Stats.Add(new UniFiClientResponse { Mac = Previous, LastIp = Ip, Name = "Old owner" });
        fixture.Api.Active.Add(Detail(Owner, Ip, "New owner"));
        fixture.Api.History.Add(Detail(Previous, null, "Old owner", lastIp: Ip));

        var identity = await fixture.Service.IdentifyClientAsync(Ip);

        Assert.NotNull(identity);
        Assert.Equal(Owner, identity.Mac);
        Assert.Equal("New owner", identity.Name);
        Assert.False(identity.IsOffline);
    }

    [Fact]
    public async Task CachedMacIsRecheckedWhenCurrentAddressMoves()
    {
        using var fixture = new Fixture();
        fixture.Api.Stats.Add(new UniFiClientResponse { Mac = Previous, Ip = Ip, Name = "First" });
        Assert.Equal(Previous, (await fixture.Service.IdentifyClientAsync(Ip))?.Mac);

        fixture.Api.Stats[0].Ip = "192.0.2.99";
        fixture.Api.Active.Add(Detail(Owner, Ip, "Second"));
        fixture.Api.History.Add(Detail(Previous, null, "First", lastIp: Ip));

        var identity = await fixture.Service.IdentifyClientAsync(Ip);

        Assert.NotNull(identity);
        Assert.Equal(Owner, identity.Mac);
        Assert.Contains(fixture.Api.Requests, p => p.EndsWith($"/stat/sta/{Previous}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task V2AddressJoinsAddresslessStatStaAndRetainsSignalAndAp()
    {
        using var fixture = new Fixture();
        const string apMac = "aa:bb:cc:dd:ee:ff";
        fixture.Api.Stats.Add(new UniFiClientResponse
        {
            Mac = Owner, Ip = "", Name = "Raw name", Signal = -57, Channel = 149,
            ApMac = apMac, Network = "Trusted"
        });
        fixture.Api.Active.Add(Detail(Owner, Ip, "Console name"));

        var identity = await fixture.Service.IdentifyClientAsync(Ip);

        Assert.NotNull(identity);
        Assert.Equal(Owner, identity.Mac);
        Assert.Equal("Console name", identity.Name);
        Assert.Equal(-57, identity.SignalDbm);
        Assert.Equal(149, identity.Channel);
        Assert.Equal(apMac, identity.ApMac);
        Assert.Equal("Trusted", identity.NetworkName);
    }

    [Fact]
    public async Task V2AddressJoinedToWiredStatStaHonorsLinkDown()
    {
        using var fixture = new Fixture();
        fixture.Api.Stats.Add(new UniFiClientResponse
        {
            Mac = Owner, IsWired = true, SwMac = "aa:bb:cc:dd:ee:ff", SwPort = 8
        });
        fixture.Api.Active.Add(Detail(Owner, Ip, "Wired", wired: true));
        fixture.Ports.Setup(p => p.ListLinkDownAsync())
            .ReturnsAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Owner });

        var identity = await fixture.Service.IdentifyClientAsync(Ip);

        Assert.NotNull(identity);
        Assert.Equal(Owner, identity.Mac);
        Assert.True(identity.IsOffline);
        Assert.Equal(8, identity.SwitchPort);
    }

    [Fact]
    public async Task V2OnlyWiredClientHonorsLinkDown()
    {
        using var fixture = new Fixture();
        fixture.Api.Active.Add(Detail(Owner, Ip, "V2 wired", wired: true));
        fixture.Ports.Setup(p => p.ListLinkDownAsync())
            .ReturnsAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Owner });

        var identity = await fixture.Service.IdentifyClientAsync(Ip);

        Assert.NotNull(identity);
        Assert.Equal(Owner, identity.Mac);
        Assert.True(identity.IsWired);
        Assert.True(identity.IsOffline);
    }

    [Fact]
    public async Task OfflineCacheDoesNotResurrectMacNowAtAnotherCurrentAddress()
    {
        using var fixture = new Fixture();
        fixture.Api.History.Add(Detail(Previous, null, "Departed", lastIp: Ip));
        var old = await fixture.Service.IdentifyClientAsync(Ip);
        Assert.NotNull(old);
        Assert.True(old.IsOffline);

        fixture.Api.Stats.Add(new UniFiClientResponse { Mac = Previous, Ip = "192.0.2.99", LastIp = Ip });

        Assert.Null(await fixture.Service.IdentifyClientAsync(Ip));
    }

    [Fact]
    public async Task OfflineIdentityTakesRenameOnceNamesAreInvalidated()
    {
        using var fixture = new Fixture();
        fixture.Api.History.Add(Detail(Previous, null, "Old name", lastIp: Ip));
        Assert.Equal("Old name", (await fixture.Service.IdentifyClientAsync(Ip))?.Name);

        fixture.Api.History[0].DisplayName = "New name";
        Assert.Equal("Old name", (await fixture.Service.IdentifyClientAsync(Ip))?.Name);

        ClientDisplayNameCache.Invalidate(fixture.Client);
        var renamed = await fixture.Service.IdentifyClientAsync(Ip);

        Assert.Equal("New name", renamed?.Name);
        Assert.True(renamed?.IsOffline);
    }

    [Fact]
    public async Task UnavailableV2StillUsesLegacyAddressAndOfflineHistory()
    {
        using var fixture = new Fixture();
        fixture.Api.ThrowActive = true;
        fixture.Api.Stats.Add(new UniFiClientResponse { Mac = Owner, LastIp = Ip, Name = "Legacy" });
        fixture.Api.History.Add(Detail(Previous, null, "Departed", lastIp: "192.0.2.88"));

        var legacy = await fixture.Service.IdentifyClientAsync(Ip);
        var offline = await fixture.Service.IdentifyClientAsync("192.0.2.88");

        Assert.NotNull(legacy);
        Assert.Equal(Owner, legacy.Mac);
        Assert.False(legacy.IsOffline);
        Assert.NotNull(offline);
        Assert.Equal(Previous, offline.Mac);
        Assert.True(offline.IsOffline);
    }

    [Fact]
    public async Task FailedNeighborLookupStillFallsThroughToIpv6History()
    {
        using var fixture = new Fixture();
        const string ipv6 = "fd00::88";
        fixture.Api.Active.Add(Detail(Owner, "192.0.2.10", "Other active"));
        fixture.Api.History.Add(Detail(Previous, null, "Historical", lastIp: ipv6));
        fixture.Ssh.Setup(s => s.RunCommandAsync("ip -6 neigh show", It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((false, "unavailable"));

        var identity = await fixture.Service.IdentifyClientAsync(ipv6);

        Assert.NotNull(identity);
        Assert.Equal(Previous, identity.Mac);
        Assert.True(identity.IsOffline);
    }

    // --- ?mac= links: the page is pinned to one client, whatever its old address now belongs to ---

    [Fact]
    public async Task ByMacAListedClientAnswersAtItsCurrentAddress()
    {
        using var fixture = new Fixture();
        fixture.Api.Stats.Add(new UniFiClientResponse { Mac = Owner, Ip = "192.0.2.50", Name = "Laptop" });

        var identity = await fixture.Service.IdentifyClientByMacAsync("00-11-22-33-44-55");

        Assert.NotNull(identity);
        Assert.Equal(Owner, identity.Mac);
        Assert.Equal("192.0.2.50", identity.Ip);
        Assert.False(identity.IsOffline);
    }

    [Fact]
    public async Task ByMacAnOfflineClientAnswersFromHistoryWithItsLastAddress()
    {
        using var fixture = new Fixture();
        fixture.Api.History.Add(Detail(Previous, null, "Living Room TV", lastIp: Ip));

        var identity = await fixture.Service.IdentifyClientByMacAsync(Previous);

        Assert.NotNull(identity);
        Assert.Equal(Previous, identity.Mac);
        Assert.Equal("Living Room TV", identity.Name);
        Assert.Equal(Ip, identity.Ip);
        Assert.True(identity.IsOffline);
    }

    [Fact]
    public async Task ByMacAListedClientNeverTakesALastAddressAnotherClientHolds()
    {
        // A TV in standby is listed with no ip; its last one is another client's now.
        using var fixture = new Fixture();
        fixture.Api.Stats.Add(new UniFiClientResponse { Mac = Previous, LastIp = Ip, Name = "TV" });
        fixture.Api.Stats.Add(new UniFiClientResponse { Mac = Owner, Ip = Ip, Name = "Laptop" });

        var identity = await fixture.Service.IdentifyClientByMacAsync(Previous);
        var poll = await fixture.Service.PollSignalAsync(Ip, persist: false, pinnedMac: Previous);

        Assert.Equal(Previous, identity?.Mac);
        Assert.Equal("", identity?.Ip);
        // Answered as the TV with no address, so nothing is traced or stored at the laptop's.
        Assert.Equal(Previous, poll?.Client.Mac);
        Assert.Equal("", poll?.Client.Ip);
        Assert.Null(poll?.PathAnalysis);
    }

    [Fact]
    public async Task ByMacAListedClientTakesItsLastAddressWhileNoOneElseHoldsIt()
    {
        using var fixture = new Fixture();
        fixture.Api.Stats.Add(new UniFiClientResponse { Mac = Previous, LastIp = Ip, Name = "TV" });

        Assert.Equal(Ip, (await fixture.Service.IdentifyClientByMacAsync(Previous))?.Ip);
    }

    [Fact]
    public async Task ByMacAnUnknownClientIsNull()
    {
        using var fixture = new Fixture();
        Assert.Null(await fixture.Service.IdentifyClientByMacAsync(Previous));
    }

    [Fact]
    public async Task APinnedClientWhoseAddressMovedOnStaysItselfNotTheNewOwner()
    {
        using var fixture = new Fixture();
        fixture.Api.Active.Add(Detail(Owner, Ip, "New owner"));
        fixture.Api.History.Add(Detail(Previous, null, "Old owner", lastIp: Ip));

        var pinned = await fixture.Service.IdentifyClientAsync(Ip, Previous);
        var byAddress = await fixture.Service.IdentifyClientAsync(Ip);

        Assert.Equal(Previous, pinned?.Mac);
        Assert.True(pinned?.IsOffline);
        Assert.Equal(Owner, byAddress?.Mac);
    }

    [Fact]
    public async Task APinnedClientBackAtANewAddressIsFollowedThere()
    {
        using var fixture = new Fixture();
        fixture.Api.Stats.Add(new UniFiClientResponse { Mac = Previous, Ip = "192.0.2.99", Name = "Back" });

        var identity = await fixture.Service.IdentifyClientAsync(Ip, Previous);

        Assert.Equal(Previous, identity?.Mac);
        Assert.Equal("192.0.2.99", identity?.Ip);
        Assert.False(identity?.IsOffline);
    }

    [Fact]
    public async Task APinnedLivePollNeverReadsAnAddressAnotherClientHolds()
    {
        using var fixture = new Fixture();
        fixture.Api.Active.Add(Detail(Owner, Ip, "New owner"));
        fixture.Api.History.Add(Detail(Previous, null, "Old owner", lastIp: Ip));
        await fixture.Service.IdentifyClientAsync(Ip, Previous);
        fixture.Api.Requests.Clear();

        Assert.Null(await fixture.Service.PollLiveClientAsync(Ip, Previous));
        Assert.DoesNotContain(fixture.Api.Requests, p => p.Contains("/wifiman/", StringComparison.Ordinal));

        // Unpinned, the same address is the new owner's, and its live signal is asked for.
        await fixture.Service.PollLiveClientAsync(Ip);
        Assert.Contains(fixture.Api.Requests, p => p.Contains("/wifiman/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AllClients_ListsTunnelClientsAsOnline_AndKeepsThemWhenTheyCannotBeRead()
    {
        using var fixture = new Fixture();
        fixture.Ports.Setup(p => p.ListAsync()).ReturnsAsync([]);
        fixture.Api.Stats.Add(new UniFiClientResponse { Mac = "aa:bb:cc:dd:ee:01", Ip = "192.0.2.20", Name = "Laptop" });
        fixture.Api.Active.Add(new() { Mac = "", Ip = "198.51.100.8", DisplayName = "Phone", Type = "TELEPORT", Status = "online" });
        fixture.Api.Active.Add(new() { Mac = "", Ip = "198.51.100.9", DisplayName = "Admin", Type = "VPN", Status = "online" });
        fixture.Api.History.Add(new() { Mac = "", Ip = "198.51.100.8", DisplayName = "Phone", Type = "TELEPORT", Status = "offline" });
        fixture.Api.History.Add(new() { Mac = "", Ip = "198.51.100.10", DisplayName = "Tablet", Type = "TELEPORT", Status = "offline" });
        static string Tunnels(IEnumerable<ClientDashboardService.SelectableClient> clients) => string.Join(",", clients
            .Where(c => c.Vpn != null).OrderBy(c => c.Name).Select(c => $"{c.Name}:{c.Vpn}:{(c.IsOnline ? "on" : "off")}"));

        var clients = await fixture.Service.GetSelectableClientsAsync(everyClient: true);
        Assert.Equal("Admin:Vpn:on,Phone:Teleport:on,Tablet:Teleport:off", Tunnels(clients));

        fixture.Api.ThrowActive = true;
        Assert.Equal("Admin:Vpn:on,Phone:Teleport:on,Tablet:Teleport:off", Tunnels(await fixture.Service.RefreshSelectableClientsAsync(clients, everyClient: true)));

        fixture.Api.ThrowActive = false;
        fixture.Api.Active.RemoveAt(0);
        Assert.Equal("Admin:Vpn:on,Phone:Teleport:off,Tablet:Teleport:off", Tunnels(await fixture.Service.RefreshSelectableClientsAsync(clients, everyClient: true)));

        // The selector's own list is unchanged by any of this.
        Assert.DoesNotContain(await fixture.Service.GetSelectableClientsAsync(), c => c.Name == "Admin");
    }

    [Fact]
    public async Task AllClients_ListsVpnServerClientsTheConsoleKeepsOutOfItsActiveList()
    {
        using var fixture = new Fixture();
        fixture.Ports.Setup(p => p.ListAsync()).ReturnsAsync([]);
        fixture.Api.Stats.Add(new UniFiClientResponse { Mac = "aa:bb:cc:dd:ee:01", Ip = "192.0.2.20", Name = "Laptop" });
        fixture.Api.Active.Add(new() { Mac = "", Ip = "198.51.100.8", DisplayName = "Phone", Type = "TELEPORT", Status = "online" });
        fixture.Api.VpnUsers = [new() { Mac = "", Ip = "198.51.100.9", DisplayName = "Admin", Type = "VPN", VpnType = "wireguard-server", Status = "online" }];
        static string Tunnels(IEnumerable<ClientDashboardService.SelectableClient> clients) => string.Join(",", clients
            .Where(c => c.Vpn != null).OrderBy(c => c.Name).Select(c => $"{c.Name}:{c.Vpn}:{(c.IsOnline ? "on" : "off")}"));

        var clients = await fixture.Service.GetSelectableClientsAsync(everyClient: true);
        Assert.Equal("Admin:Vpn:on,Phone:Teleport:on", Tunnels(clients));

        Assert.Equal("WireGuard", clients.Single(c => c.Name == "Admin").VpnProtocol);

        // A console error says nothing about who left.
        fixture.Api.VpnUsersStatus = HttpStatusCode.InternalServerError;
        Assert.Equal("Admin:Vpn:on,Phone:Teleport:on", Tunnels(await fixture.Service.RefreshSelectableClientsAsync(clients, everyClient: true)));

        // A console without the endpoint still lists its Teleport clients.
        fixture.Api.VpnUsersStatus = HttpStatusCode.NotFound;
        Assert.Equal("Phone:Teleport:on", Tunnels(await fixture.Service.GetSelectableClientsAsync(everyClient: true)));
    }

    [Fact]
    public async Task AllClients_ListsWireGuardClientsThatAreNotConnected_AsOffline()
    {
        using var fixture = new Fixture();
        fixture.Ports.Setup(p => p.ListAsync()).ReturnsAsync([]);
        fixture.Api.Stats.Add(new UniFiClientResponse { Mac = "aa:bb:cc:dd:ee:01", Ip = "192.0.2.20", Name = "Laptop" });
        var on = new UniFiClientDetailResponse { Mac = "", Ip = "198.51.100.9", DisplayName = "Admin", Type = "VPN", VpnType = "wireguard-server", Status = "online" };
        fixture.Api.VpnUsers = [on];
        fixture.Api.Networks = [new { _id = "lan", vpn_type = (string?)null }, new { _id = "wg", vpn_type = (string?)"wireguard-server" }];
        fixture.Api.Peers = [new { name = "Admin", interface_ip = "198.51.100.9" }, new { name = "Tablet", interface_ip = "198.51.100.10" }];
        static string Tunnels(IEnumerable<ClientDashboardService.SelectableClient> clients) => string.Join(",", clients
            .Where(c => c.Vpn != null).OrderBy(c => c.Name).Select(c => $"{c.Name}:{c.VpnProtocol}:{(c.IsOnline ? "on" : "off")}"));

        var clients = await fixture.Service.GetSelectableClientsAsync(everyClient: true);
        Assert.Equal("Admin:WireGuard:on,Tablet:WireGuard:off", Tunnels(clients));

        // One connects and the other leaves; both stay listed, and the peers are not read again.
        fixture.Api.Requests.Clear();
        fixture.Api.VpnUsers = [new() { Mac = "", Ip = "198.51.100.10", DisplayName = "Tablet", Type = "VPN", VpnType = "wireguard-server", Status = "online" }];
        Assert.Equal("Admin:WireGuard:off,Tablet:WireGuard:on", Tunnels(await fixture.Service.RefreshSelectableClientsAsync(clients, everyClient: true)));
        Assert.DoesNotContain(fixture.Api.Requests, p => p.Contains("/wireguard/", StringComparison.Ordinal));

        // The client selector never asks for them.
        Assert.DoesNotContain(await fixture.Service.GetSelectableClientsAsync(), c => c.Vpn != null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheFullPollAsksWiFiman_OnlyWhenNoApAgentAnswers(bool agentHoldsTheClient)
    {
        const string ap = "aa:bb:cc:11:22:01";
        var reader = new AgentReader();
        if (agentHoldsTheClient) reader.Held[Owner] = ap;
        using var fixture = new Fixture(reader);
        fixture.Api.Stats.Add(new UniFiClientResponse { Mac = Owner, Ip = Ip, Name = "Laptop", ApMac = ap, Radio = "na" });

        var identity = await fixture.Service.IdentifyClientAsync(Ip);

        // Each WiFiman call makes UniFi Network pull fast informs from the access point serving the client.
        Assert.Equal(agentHoldsTheClient, identity?.HasApAgentData);
        Assert.Equal(!agentHoldsTheClient, fixture.Api.Requests.Any(p => p.Contains("/wifiman/", StringComparison.Ordinal)));
        if (agentHoldsTheClient) Assert.Equal(-48, identity?.SignalDbm);
    }

    private static UniFiClientDetailResponse Detail(string mac, string? ip, string name,
        string? lastIp = null, bool wired = false) => new()
    {
        Mac = mac, Ip = ip, LastIp = lastIp, DisplayName = name,
        Status = "online", Type = wired ? "WIRED" : "WIRELESS"
    };

    private sealed class Fixture : IDisposable
    {
        public FakeApi Api { get; } = new();
        public Mock<IGatewaySshService> Ssh { get; } = new(MockBehavior.Strict);
        public Mock<IWiredPortPresenceService> Ports { get; } = new(MockBehavior.Strict);
        public ClientDashboardService Service { get; }
        public UniFiApiClient Client => _client;
        private readonly UniFiApiClient _client;

        public Fixture(IApAgentClientReader? agentReader = null)
        {
            Ssh.Setup(s => s.RunCommandAsync("ip -6 neigh show", It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((false, ""));
            Ports.Setup(p => p.ListLinkDownAsync())
                .ReturnsAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            _client = new UniFiApiClient(NullLogger<UniFiApiClient>.Instance,
                "https://console.invalid", "", "", apiKey: "fixture-key");
            var oldTransport = (HttpClient?)GetField(_client, "_httpClient");
            SetField(_client, "_httpClient", new HttpClient(Api));
            oldTransport?.Dispose();
            SetField(_client, "_isAuthenticated", true);

            // The concrete connection starts a background initialization in its constructor.
            // Only its already-connected read path is needed by IdentifyClientAsync.
            var connection = (UniFiConnectionService)RuntimeHelpers.GetUninitializedObject(typeof(UniFiConnectionService));
            SetField(connection, "_logger", NullLogger<UniFiConnectionService>.Instance);
            SetField(connection, "_client", _client);
            SetField(connection, "_isConnected", true);
            SetField(connection, "_cachedDevices", new List<DiscoveredDevice>());
            SetField(connection, "_deviceCacheTime", DateTime.UtcNow);

            var site = new SiteContextService(new HttpContextAccessor(), new SiteDatabasePaths("/tmp/test.sqlite"));
            site.OverrideSite("default");
            var registry = new SpeedTestServiceRegistry(null!, null!);
            var instances = (ConcurrentDictionary<string, SpeedTestServiceRegistry.SiteSpeedTestServices>)GetField(registry, "_instances")!;
            instances[site.Slug] = new(null!, null!, null!, null!, null!, null!);
            Service = new ClientDashboardService(NullLogger<ClientDashboardService>.Instance,
                null!, connection, registry, new ConfigurationBuilder().Build(), null!, site,
                new MonitoringLiveStatsRegistry(null!),
                new GatewayNeighborTable(Ssh.Object, NullLogger<GatewayNeighborTable>.Instance),
                apAgentLive: agentReader == null ? null : new ApAgentClientLiveService(agentReader,
                    new MonitoringLiveStatsRegistry(new EmptyProvider()), NullLogger<ApAgentClientLiveService>.Instance),
                portPresence: Ports.Object);
        }

        public void Dispose() => _client.Dispose();
    }

    /// <summary>One AP Agent access point, holding whichever clients the test placed on it.</summary>
    private sealed class AgentReader : IApAgentClientReader
    {
        public Dictionary<string, string> Held { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyList<string>> ListAgentApsAsync(string siteSlug, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(["aa:bb:cc:11:22:01"]);

        public Task<ApAgentClientLookup> ReadClientAsync(string siteSlug, string apMac, string clientMac, CancellationToken ct = default)
            => Task.FromResult(Held.TryGetValue(clientMac, out var at) && string.Equals(at, apMac, StringComparison.OrdinalIgnoreCase)
                ? new ApAgentClientLookup(ApAgentClientLookupStatus.Found, new ApAgentClientPayload
                {
                    Client = new ApAgentClient
                    {
                        Key = clientMac, Mac = clientMac, Band = "5", Channel = 44, Bandwidth = 80, Signal = -48,
                        TxRateKbps = 800_000, RxRateKbps = 600_000,
                        Links = { new ApAgentClientLink { Mac = clientMac, Active = true, Band = "5", Signal = -48 } },
                    },
                })
                : new ApAgentClientLookup(ApAgentClientLookupStatus.NotOnAp, null));

        public Task<string?> ReadPeerHintAsync(string siteSlug, string apMac, string clientMac, DateTime sinceUtc, CancellationToken ct = default)
            => Task.FromResult<string?>(null);
    }

    private sealed class EmptyProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public List<UniFiClientResponse> Stats { get; } = new();
        public List<UniFiClientDetailResponse> Active { get; } = new();
        public List<UniFiClientDetailResponse> History { get; } = new();
        public List<string> Requests { get; } = new();
        public bool ThrowActive { get; set; }
        public List<UniFiClientDetailResponse> VpnUsers { get; set; } = new();
        public object[] Networks { get; set; } = [];
        public object[] Peers { get; set; } = [];
        public HttpStatusCode VpnUsersStatus { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.PathAndQuery ?? throw new InvalidOperationException("Missing request URI");
            Requests.Add(path);
            object body;
            if (path == "/api/s/default/stat/sta")
                body = new { meta = new { rc = "ok" }, data = Stats };
            else if (path.StartsWith("/api/s/default/stat/sta/", StringComparison.Ordinal))
                body = new { meta = new { rc = "ok" }, data = Stats.Where(c => path.EndsWith(c.Mac, StringComparison.OrdinalIgnoreCase)).ToList() };
            else if (path == "/v2/api/site/default/clients/active")
            {
                if (ThrowActive) throw new InvalidOperationException("v2 unavailable");
                body = Active;
            }
            else if (path == "/v2/api/site/default/vpn/users")
            {
                if (VpnUsersStatus != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(VpnUsersStatus));
                body = VpnUsers;
            }
            else if (path == "/api/s/default/rest/networkconf")
                body = new { meta = new { rc = "ok" }, data = Networks };
            else if (path == "/v2/api/site/default/wireguard/wg/users")
                body = Peers;
            else if (path.StartsWith("/v2/api/site/default/clients/history?withinHours=", StringComparison.Ordinal))
                body = History;
            else if (path.StartsWith("/v2/api/site/default/wifiman/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            else
                throw new InvalidOperationException($"Unexpected console route: {path}");

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            });
        }
    }

    private static object? GetField(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);

    private static void SetField(object target, string name, object? value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
}
