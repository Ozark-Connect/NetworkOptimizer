using System.Text.Json;
using FluentAssertions;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.UniFi.Tests;

public class DynamicFirewallGroupsTests
{
    private const string Url = "https://example.com/lists/doh.txt";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Preview
    {
        public int Calls { get; private set; }
        public Func<IReadOnlyList<string>?> Answer { get; set; } = () => ["192.0.2.1", "198.51.100.1"];

        public Task<IReadOnlyList<string>?> Invoke(string url, string type, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Answer());
        }
    }

    private static UniFiFirewallGroup Dynamic(string type = "address-group", string url = Url) =>
        new() { Id = "g1", Name = "DoH", GroupType = type, Source = "dynamic", Url = url };

    [Fact]
    public void ConsoleShape_ReadsAsDynamic()
    {
        // As GET rest/firewallgroup returns a URL-sourced Network List: no group_members at all.
        var group = JsonSerializer.Deserialize<UniFiFirewallGroup>("""
            {"_id":"g1","short_id":30,"name":"DoH","group_type":"address-group","external_id":"x",
             "site_id":"s","update_interval_seconds":86400,"description":"","source":"dynamic",
             "url":"https://example.com/lists/doh.txt"}
            """)!;

        group.IsDynamic.Should().BeTrue();
        group.Url.Should().Be(Url);
        group.GroupMembers.Should().BeEmpty();
        DynamicFirewallGroups.NeedsMembers(group).Should().BeTrue();
    }

    [Theory]
    [InlineData("static", Url)]
    [InlineData(null, null)]
    [InlineData("dynamic", null)]
    public void StaticOrUrlLessGroup_IsNotDynamic(string? source, string? url) =>
        new UniFiFirewallGroup { GroupType = "address-group", Source = source, Url = url }.IsDynamic.Should().BeFalse();

    [Fact]
    public async Task Resolve_FillsDynamicAddressLists_LeavesOthersAlone()
    {
        var preview = new Preview();
        var dynamicV4 = Dynamic();
        var dynamicV6 = Dynamic("ipv6-address-group", "https://example.com/v6.txt");
        var staticGroup = new UniFiFirewallGroup { GroupType = "address-group", Source = "static", GroupMembers = ["203.0.113.5"] };
        var portGroup = Dynamic("port-group", "https://example.com/ports.txt");

        var unresolved = await new DynamicFirewallGroups(preview.Invoke)
            .ResolveAsync([dynamicV4, dynamicV6, staticGroup, portGroup]);

        unresolved.Should().BeEmpty();
        dynamicV4.GroupMembers.Should().Equal("192.0.2.1", "198.51.100.1");
        dynamicV6.GroupMembers.Should().NotBeEmpty();
        staticGroup.GroupMembers.Should().Equal("203.0.113.5");
        portGroup.GroupMembers.Should().BeEmpty();
        preview.Calls.Should().Be(2);
    }

    [Fact]
    public async Task Resolve_ReusesAListForAnHour_ThenAsksAgain()
    {
        var preview = new Preview();
        var clock = new Clock();
        var resolver = new DynamicFirewallGroups(preview.Invoke, clock);

        await resolver.ResolveAsync([Dynamic()]);
        clock.Now += TimeSpan.FromMinutes(59);
        await resolver.ResolveAsync([Dynamic()]);
        preview.Calls.Should().Be(1);

        clock.Now += TimeSpan.FromMinutes(2);
        await resolver.ResolveAsync([Dynamic()]);
        preview.Calls.Should().Be(2);
    }

    [Fact]
    public async Task Resolve_FailedPreview_ReturnsTheListUnresolved_AndRetriesAfterFiveMinutes()
    {
        var preview = new Preview { Answer = () => null };
        var clock = new Clock();
        var resolver = new DynamicFirewallGroups(preview.Invoke, clock);
        var group = Dynamic();

        (await resolver.ResolveAsync([group])).Should().ContainSingle().Which.Should().BeSameAs(group);
        group.GroupMembers.Should().BeEmpty();

        preview.Answer = () => ["192.0.2.1"];
        clock.Now += TimeSpan.FromMinutes(4);
        (await resolver.ResolveAsync([group])).Should().ContainSingle("a failure is reused briefly, so each config read does not ask again");
        preview.Calls.Should().Be(1);

        clock.Now += TimeSpan.FromMinutes(2);
        (await resolver.ResolveAsync([group])).Should().BeEmpty();
        group.GroupMembers.Should().Equal("192.0.2.1");
    }

    [Fact]
    public void PreviewPost_IsNotJournaledAsAWrite()
    {
        UniFiApiClient.ClassifyWrite(HttpMethod.Post,
            new Uri("https://console.example/proxy/network/v2/api/site/default/firewall-groups/preview"), "default")
            .Should().BeNull("the preview reads a list; it changes nothing");
        UniFiApiClient.ClassifyWrite(HttpMethod.Post,
            new Uri("https://console.example/proxy/network/api/s/default/rest/firewallgroup"), "default")
            .Should().NotBeNull();
    }

    [Fact]
    public async Task Resolve_ThrowingPreview_LeavesTheListUnresolved()
    {
        var resolver = new DynamicFirewallGroups((_, _, _) => throw new HttpRequestException("down"));
        (await resolver.ResolveAsync([Dynamic()])).Should().ContainSingle();
    }

    [Fact]
    public void ParsePreview_ReadsEntries()
    {
        UniFiApiClient.ParseFirewallGroupPreview("""{"entries":["192.0.2.1"," 198.51.100.1 ","",7]}""")
            .Should().Equal("192.0.2.1", "198.51.100.1");
    }

    [Theory]
    [InlineData("""{"meta":{"rc":"error","msg":"api.err.FirewallGroupPreviewFetchFailed"}}""")]
    [InlineData("""["192.0.2.1"]""")]
    [InlineData("not json")]
    public void ParsePreview_OtherShapes_AreNull(string json) =>
        UniFiApiClient.ParseFirewallGroupPreview(json).Should().BeNull();
}
