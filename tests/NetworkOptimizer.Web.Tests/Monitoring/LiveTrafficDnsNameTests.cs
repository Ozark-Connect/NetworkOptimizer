using FluentAssertions;
using NetworkOptimizer.AgentProtocol;
using NetworkOptimizer.Web.Services.Monitoring.LiveTraffic;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Monitoring;

/// <summary>Which DNS name a flow goes by when one address serves several: a reverse proxy, or a CDN.</summary>
public class LiveTrafficDnsNameTests
{
    private const string Tv = "aa:bb:cc:dd:ee:01";
    private const string Laptop = "aa:bb:cc:dd:ee:02";
    private const string TvIp = "192.0.2.20";
    private const string LaptopIp = "192.0.2.30";
    private const string Proxy = "192.0.2.10";
    private const string Cdn = "203.0.113.70";

    private readonly DateTime _t0 = DateTime.UtcNow;

    private static LiveTrafficStore Store()
    {
        var store = new LiveTrafficStore();
        store.SetServerHosts(new HashSet<string>(["optimizer.example.com"], StringComparer.OrdinalIgnoreCase));
        return store;
    }

    private static LiveFlow Flow(string mac, string ip, string remote, long age, bool lan = true, long total = 1000, bool predates = false) => new()
    {
        Key = $"{ip}-{remote}", Proto = "tcp", ClientIp = ip, ClientMac = mac, ClientPort = 50000, RemoteIp = remote, RemotePort = 443,
        Lan = lan, WanIfname = lan ? "" : "eth4", DownBytes = 1000, UpBytes = 10, TotalDownBytes = total, TotalUpBytes = total,
        AgeSeconds = age, AgeIsLowerBound = predates,
    };

    private static LiveDnsEvent Lookup(string mac, string ip, string name, string address)
    {
        var e = new LiveDnsEvent
        {
            AtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ClientIp = ip, ClientMac = mac, ServerIp = "192.0.2.1",
            Name = name, Qtype = "A", Rcode = "NOERROR", Answered = true,
        };
        e.Answers.Add(new LiveDnsAnswer { Type = "A", Data = address, Ttl = 300 });
        return e;
    }

    private void Ingest(LiveTrafficStore store, int second, LiveFlow[] flows, params LiveDnsEvent[] dns)
    {
        var batch = new LiveTrafficBatch { WindowSeconds = 2, TotalFlows = flows.Length };
        batch.Flows.AddRange(flows);
        batch.Dns.AddRange(dns);
        store.Ingest(batch, _t0.AddSeconds(second));
    }

    private static LiveFlowRow Row(LiveTrafficStore store, string ip) =>
        store.BuildView(new LiveTrafficQuery { ViewerId = "test" }, LiveTrafficState.Live).Flows.Single(f => f.ClientIp == ip);

    [Fact]
    public void AnotherClientOpeningNetworkOptimizerDoesNotRenameAStreamToTheSameProxy()
    {
        var store = Store();
        Ingest(store, 0, [Flow(Tv, TvIp, Proxy, 0)], Lookup(Tv, TvIp, "media.example.com", Proxy));
        Ingest(store, 2, [Flow(Tv, TvIp, Proxy, 2, total: 2000), Flow(Laptop, LaptopIp, Proxy, 0)],
            Lookup(Laptop, LaptopIp, "optimizer.example.com", Proxy));

        Row(store, TvIp).App.Should().NotBe("Network Optimizer");
        Row(store, TvIp).Destination.Should().Be("media.example.com");
        Row(store, LaptopIp).App.Should().Be("Network Optimizer");
    }

    [Fact]
    public void AStreamOlderThanThePageTakesNoOtherClientsNameOnTheLan()
    {
        var store = Store();
        Ingest(store, 0, [Flow(Tv, TvIp, Proxy, 1800)], Lookup(Laptop, LaptopIp, "optimizer.example.com", Proxy));

        Row(store, TvIp).App.Should().NotBe("Network Optimizer", "the only name seen for the proxy is another client's");
    }

    [Theory]
    [InlineData(1800, false)]
    [InlineData(0, true)]
    public void AClientsLaterLookupDoesNotRenameItsOwnOlderStream(long age, bool predates)
    {
        var store = Store();
        Ingest(store, 0, [Flow(Tv, TvIp, Proxy, age, predates: predates)], Lookup(Tv, TvIp, "optimizer.example.com", Proxy));

        Row(store, TvIp).App.Should().NotBe("Network Optimizer");
    }

    [Fact]
    public void AFlowKeepsItsNameAfterTheClientLooksUpAnother()
    {
        var store = Store();
        Ingest(store, 0, [Flow(Tv, TvIp, Proxy, 0)], Lookup(Tv, TvIp, "media.example.com", Proxy));
        Ingest(store, 8, [Flow(Tv, TvIp, Proxy, 8, total: 2000)], Lookup(Tv, TvIp, "optimizer.example.com", Proxy));

        Row(store, TvIp).Destination.Should().Be("media.example.com");
    }

    [Fact]
    public void ALookupThatArrivesABatchLateStillNamesItsFlow()
    {
        var store = Store();
        Ingest(store, 0, [Flow(Tv, TvIp, Proxy, 0)]);
        Ingest(store, 2, [], Lookup(Tv, TvIp, "media.example.com", Proxy));

        Row(store, TvIp).Destination.Should().Be("media.example.com");
    }

    [Fact]
    public void ANewConnectionOnTheSamePortsIsNamedAgain()
    {
        var store = Store();
        Ingest(store, 0, [Flow(Tv, TvIp, Proxy, 0, total: 9000)], Lookup(Tv, TvIp, "media.example.com", Proxy));
        Ingest(store, 8, [Flow(Tv, TvIp, Proxy, 0, total: 1000)], Lookup(Tv, TvIp, "optimizer.example.com", Proxy));

        Row(store, TvIp).App.Should().Be("Network Optimizer");
    }

    [Fact]
    public void ALookupOverIpv4NamesTheSameDevicesIpv6Flow()
    {
        var store = Store();
        Ingest(store, 0, [Flow(Tv, "2001:db8::20", "2001:db8::10", 0)], Lookup(Tv, TvIp, "media.example.com", "2001:db8::10"));

        Row(store, "2001:db8::20").Destination.Should().Be("media.example.com");
    }

    [Fact]
    public void OnTheInternetTheOnlyNameSeenIsUsedAndTwoNamesAreNot()
    {
        var one = Store();
        Ingest(one, 0, [Flow(Tv, TvIp, Cdn, 1800, lan: false)], Lookup(Laptop, LaptopIp, "a.example.com", Cdn));
        Row(one, TvIp).Destination.Should().Be("a.example.com");

        var two = Store();
        Ingest(two, 0, [Flow(Tv, TvIp, Cdn, 1800, lan: false)], Lookup(Laptop, LaptopIp, "a.example.com", Cdn), Lookup(Laptop, LaptopIp, "b.example.com", Cdn));
        Row(two, TvIp).Destination.Should().Be(Cdn);
    }

    [Fact]
    public void AnEndedFlowKeepsItsName()
    {
        var store = Store();
        Ingest(store, 0, [Flow(Tv, TvIp, Proxy, 0)], Lookup(Tv, TvIp, "media.example.com", Proxy));
        var ending = new LiveTrafficBatch { WindowSeconds = 2 };
        ending.Ended.Add(Flow(Tv, TvIp, Proxy, 4, total: 2000));
        ending.Dns.Add(Lookup(Tv, TvIp, "optimizer.example.com", Proxy));
        store.Ingest(ending, _t0.AddSeconds(4));

        store.BuildView(new LiveTrafficQuery { ViewerId = "test", Ended = true }, LiveTrafficState.Live).Flows.Single()
            .Destination.Should().Be("media.example.com");
    }

    [Fact]
    public void TwoNamesFromOneClientNameAFlowOnlyRightAfterALookup()
    {
        var names = new FlowDnsNames(100);
        void Note(string name, int at) => names.Note(TvIp, Tv, Proxy, new DnsLookup(name, "A", "192.0.2.1", 1, _t0.AddSeconds(at), _t0.AddSeconds(at + 300)));
        Note("media.example.com", 0);
        Note("optimizer.example.com", 20);

        names.Own(TvIp, Tv, Proxy, _t0.AddSeconds(22), _t0.AddSeconds(23))!.Name.Should().Be("optimizer.example.com");
        names.Own(TvIp, Tv, Proxy, _t0.AddSeconds(90), _t0.AddSeconds(91)).Should().BeNull("either name could be the one it kept");
        names.Own(TvIp, Tv, Proxy, _t0.AddSeconds(310), _t0.AddSeconds(311))!.Name.Should().Be("optimizer.example.com", "the first name has expired");
    }

    [Theory]
    [InlineData(LiveFlowSort.Download, true, true)]
    [InlineData(LiveFlowSort.Upload, true, true)]
    [InlineData(LiveFlowSort.RecentDown, true, true)]
    [InlineData(LiveFlowSort.RecentUp, true, true)]
    [InlineData(LiveFlowSort.Upload, false, false)]
    [InlineData(LiveFlowSort.Total, true, false)]
    [InlineData(LiveFlowSort.Started, true, false)]
    [InlineData(LiveFlowSort.Client, false, false)]
    public void OnlyBusiestFirstSortsAreKept(LiveFlowSort sort, bool descending, bool kept) =>
        LiveFlowSorts.Kept(sort, descending).Should().Be(kept);

    [Theory]
    [InlineData("Upload", LiveFlowSort.Upload)]
    [InlineData("Started", null)]
    [InlineData("nonsense", null)]
    [InlineData(null, null)]
    public void AStoredSortIsReadOnlyWhenItIsAKeptOne(string? saved, LiveFlowSort? expected) =>
        LiveFlowSorts.ParseKept(saved).Should().Be(expected);
}