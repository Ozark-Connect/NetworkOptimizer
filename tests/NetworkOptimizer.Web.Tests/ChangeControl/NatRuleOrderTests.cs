using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetworkOptimizer.Storage.Interfaces;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.Storage.Repositories;
using NetworkOptimizer.Storage.Services;
using NetworkOptimizer.Web.Services.ChangeControl;
using Xunit;

namespace NetworkOptimizer.Web.Tests.ChangeControl;

/// <summary>NAT rule_index: Network 11.2 cannot read a NAT list holding a rule without one.</summary>
public sealed class NatRuleOrderTests : IDisposable
{
    private static JsonObject Net(string id, string name, string subnet) => new()
    {
        ["_id"] = id,
        ["name"] = name,
        ["ip_subnet"] = subnet,
        ["purpose"] = "corporate",
        ["enabled"] = true,
        ["internet_access_enabled"] = true,
    };

    private static JsonObject Redirect(string id, string name, string network, int? index)
    {
        var r = new JsonObject
        {
            ["_id"] = id,
            ["description"] = name,
            ["type"] = "DNAT",
            ["enabled"] = true,
            ["protocol"] = "tcp_udp",
            ["ip_version"] = "IPV4",
            ["in_interface"] = network,
            ["ip_address"] = "10.0.1.1",
            ["source_filter"] = new JsonObject { ["filter_type"] = "NETWORK_CONF", ["network_conf_id"] = network, ["firewall_group_ids"] = new JsonArray(), ["invert_address"] = false },
            ["destination_filter"] = new JsonObject { ["filter_type"] = "ADDRESS_AND_PORT", ["address"] = "10.0.1.1", ["port"] = "53", ["invert_address"] = true, ["firewall_group_ids"] = new JsonArray() },
        };
        if (index != null) r["rule_index"] = index.Value;
        return r;
    }

    private static JsonObject PortForward(string id, int? index)
    {
        var r = new JsonObject
        {
            ["_id"] = id,
            ["description"] = "Web server",
            ["type"] = "DNAT",
            ["enabled"] = true,
            ["protocol"] = "tcp",
            ["ip_version"] = "IPV4",
            ["in_interface"] = "wan",
            ["ip_address"] = "10.0.1.20",
            ["destination_filter"] = new JsonObject { ["filter_type"] = "ADDRESS_AND_PORT", ["port"] = "443", ["firewall_group_ids"] = new JsonArray() },
        };
        if (index != null) r["rule_index"] = index.Value;
        return r;
    }

    private static ConfigState Site(params JsonObject[] nat)
    {
        var s = new ConfigState();
        s.Collections["networkconf"] = [Net("n-home", "Home", "10.0.1.1/24"), Net("n-iot", "IoT", "10.0.30.1/24"), Net("n-cam", "Cams", "10.0.40.1/24")];
        s.Collections["firewall_zone"] = [];
        s.Collections["firewall_policy"] = [];
        s.Collections["firewallgroup"] = [];
        s.Collections["nat"] = [.. nat];
        return s;
    }

    [Fact]
    public void Next_FollowsTheHighest_AndStartsAtZero()
    {
        NatRuleOrder.Next([]).Should().Be(0);
        NatRuleOrder.Next([Redirect("a", "A", "n-home", null)]).Should().Be(0, "a rule without an index counts as none");
        NatRuleOrder.Next([Redirect("a", "A", "n-home", 4), Redirect("b", "B", "n-iot", 2), Redirect("c", "C", "n-cam", null)]).Should().Be(5);
    }

    [Fact]
    public void SeveralCreates_TakeConsecutiveIndexes()
    {
        var live = Site(Redirect("d-home", "Home", "n-home", 7));
        var desired = live.Clone();
        desired.Collections["nat"].Add(Redirect("new-iot", "IoT", "n-iot", null));
        desired.Collections["nat"].Add(Redirect("new-cam", "Cams", "n-cam", null));

        var doc = PlanBuilder.Build(desired, live, new PlanOptions { Collections = new HashSet<string> { "nat" }, DeleteMissing = false });

        doc.Operations.Where(o => o.Collection == "nat" && o.Action == PlanAction.Create)
            .Select(o => o.Body!["rule_index"]!.GetValue<int>()).Should().BeEquivalentTo([8, 9]);
    }

    [Fact]
    public void UnnumberedRedirects_OnlyDnsRedirectsWithoutAnIndex()
    {
        var site = Site(Redirect("d-home", "Home", "n-home", 1), Redirect("d-iot", "IoT", "n-iot", null), PortForward("pf", null));

        NatRuleOrder.UnnumberedRedirects(site).Select(ConfigState.IdOf).Should().Equal("d-iot");
    }

    [Fact]
    public void UnnumberedRedirects_IncludesADisabledOne()
    {
        // Network 11.2 fails the NAT read on any rule without an index, enabled or not.
        var off = Redirect("d-cam", "Cams", "n-cam", null);
        off["enabled"] = false;

        NatRuleOrder.UnnumberedRedirects(Site(off)).Select(ConfigState.IdOf).Should().Equal("d-cam");
    }

    // The engine against a fake console and a real repository.
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    private sealed class SqliteAccessor(SqliteConnection connection) : IChangeControlRepositoryAccessor
    {
        private NetworkOptimizerDbContext Context() =>
            new(new DbContextOptionsBuilder<NetworkOptimizerDbContext>().UseSqlite(connection).Options);

        public async Task<T> UseAsync<T>(Func<IChangeControlRepository, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default)
        {
            await using var ctx = Context();
            return await work(new ChangeControlRepository(ctx, NullLogger<ChangeControlRepository>.Instance), cancellationToken);
        }

        public async Task UseAsync(Func<IChangeControlRepository, CancellationToken, Task> work, CancellationToken cancellationToken = default)
        {
            await using var ctx = Context();
            await work(new ChangeControlRepository(ctx, NullLogger<ChangeControlRepository>.Instance), cancellationToken);
        }
    }

    private sealed class MemoryBlobs : IConfigBlobStore
    {
        private readonly Dictionary<string, string> _blobs = [];
        public string HashOf(string content) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
        public Task<string> PutAsync(string siteSlug, string content, CancellationToken cancellationToken = default) { var h = HashOf(content); _blobs[h] = content; return Task.FromResult(h); }
        public Task<string?> GetAsync(string siteSlug, string hash, CancellationToken cancellationToken = default) => Task.FromResult(_blobs.GetValueOrDefault(hash));
        public IReadOnlyList<string> ListHashes(string siteSlug) => [.. _blobs.Keys];
        public void Delete(string siteSlug, IEnumerable<string> hashes) { foreach (var h in hashes) _blobs.Remove(h); }
        public Task<string> PutFileAsync(string siteSlug, string name, byte[] content, CancellationToken cancellationToken = default) => Task.FromResult("");
        public Task<byte[]?> GetFileAsync(string siteSlug, string name, CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);
        public void DeleteFile(string siteSlug, string name) { }
        public (long BlobBytes, long FileBytes) GetStorageBytes(string siteSlug) => (0, 0);
    }

    public NatRuleOrderTests()
    {
        _connection.Open();
        using var ctx = new NetworkOptimizerDbContext(new DbContextOptionsBuilder<NetworkOptimizerDbContext>().UseSqlite(_connection).Options);
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task FirstPoll_NumbersAnUnnumberedRedirect_AndLeavesTheRestAlone()
    {
        var console = new FakeConsole(Site(Redirect("d-home", "Home", "n-home", 2), Redirect("d-iot", "IoT", "n-iot", null), PortForward("pf", null)));
        var engine = new ChangeControlSiteEngine("default", console, new SqliteAccessor(_connection), new MemoryBlobs(), NullLogger.Instance);
        await engine.PollNowAsync(CancellationToken.None);

        var put = console.Requests.Should().ContainSingle(r => r.Path.StartsWith("nat/")).Subject;
        put.Method.Should().Be(HttpMethod.Put);
        put.Path.Should().Be("nat/d-iot");
        var body = JsonNode.Parse(put.Body!)!.AsObject();
        body["rule_index"]!.GetValue<int>().Should().Be(3);
        body["description"]!.ToString().Should().Be("IoT", "the update carries the whole rule");
        console.State.Get("nat").Single(r => ConfigState.IdOf(r) == "pf").ContainsKey("rule_index").Should().BeFalse("a rule that is not a DNS redirect is left as it is");

        // The stored snapshot still shows the rule unnumbered; the console's own rules decide, so nothing is written twice.
        await engine.NumberNatRedirectsAsync(CancellationToken.None);
        console.Requests.Where(r => r.Path.StartsWith("nat/")).Should().ContainSingle();
    }

    [Fact]
    public async Task RefusedWrite_IsNotRetriedEveryPoll()
    {
        var console = new FakeConsole(Site(Redirect("d-iot", "IoT", "n-iot", null)));
        console.Refuse["nat/d-iot"] = 400;
        var engine = new ChangeControlSiteEngine("default", console, new SqliteAccessor(_connection), new MemoryBlobs(), NullLogger.Instance);
        await engine.PollNowAsync(CancellationToken.None);

        await engine.NumberNatRedirectsAsync(CancellationToken.None);

        console.Requests.Where(r => r.Path == "nat/d-iot").Should().ContainSingle();
    }

    [Fact]
    public async Task OneRefusedRule_TheOthersAreStillNumbered()
    {
        var console = new FakeConsole(Site(Redirect("d-home", "Home", "n-home", 4), Redirect("d-iot", "IoT", "n-iot", null), Redirect("d-cam", "Cams", "n-cam", null)));
        console.Refuse["nat/d-iot"] = 400;
        var engine = new ChangeControlSiteEngine("default", console, new SqliteAccessor(_connection), new MemoryBlobs(), NullLogger.Instance);

        await engine.PollNowAsync(CancellationToken.None);

        NatRuleOrder.Index(console.State.Get("nat").Single(r => ConfigState.IdOf(r) == "d-cam")).Should().Be(5, "the refused rule takes no number");
        NatRuleOrder.Index(console.State.Get("nat").Single(r => ConfigState.IdOf(r) == "d-iot")).Should().BeNull();
    }

    [Fact]
    public async Task FirstPoll_NothingToNumber_WritesNothing()
    {
        var console = new FakeConsole(Site(Redirect("d-home", "Home", "n-home", 2)));
        var engine = new ChangeControlSiteEngine("default", console, new SqliteAccessor(_connection), new MemoryBlobs(), NullLogger.Instance);
        await engine.PollNowAsync(CancellationToken.None);

        console.Requests.Should().NotContain(r => r.Path.StartsWith("nat/"));
    }
}
