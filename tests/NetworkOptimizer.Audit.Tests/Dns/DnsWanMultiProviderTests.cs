using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using NetworkOptimizer.Audit.Dns;
using NetworkOptimizer.Audit.Models;
using NetworkOptimizer.UniFi.Models;
using Xunit;

namespace NetworkOptimizer.Audit.Tests.Dns;

/// <summary>
/// WAN DNS against every enabled DoH provider, not only the first one listed (#1497), over IPv4 and IPv6.
/// </summary>
[Collection("ThirdPartyDns")]
public class DnsWanMultiProviderTests : IDisposable
{
    private readonly DnsSecurityAnalyzer _analyzer;

    public DnsWanMultiProviderTests()
    {
        DohProviderRegistry.DnsResolver = _ => Task.FromResult<string?>(null);

        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage { StatusCode = HttpStatusCode.NotFound });
        var detector = new ThirdPartyDnsDetector(Mock.Of<ILogger<ThirdPartyDnsDetector>>(), new HttpClient(handler.Object));
        _analyzer = new DnsSecurityAnalyzer(Mock.Of<ILogger<DnsSecurityAnalyzer>>(), detector);
    }

    public void Dispose() => DohProviderRegistry.ResetDnsResolver();

    [Theory]
    [InlineData("google", "cloudflare")]
    [InlineData("cloudflare", "google")]
    public async Task EveryConfiguredProvider_IsAccepted_WhateverTheOrder(params string[] doh)
    {
        var result = await Analyze(Names(doh), [["1.1.1.1", "8.8.8.8"], ["8.8.4.4"]], ["2606:4700:4700::1111", "2001:4860:4860::8888"]);

        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsWanMismatch || i.Type == IssueTypes.DnsWanOrder);
        result.WanDnsMatchesDoH.Should().BeTrue();
        result.HardeningNotes.Should().Contain("WAN DNS correctly configured for Cloudflare, Google");
        ConfigAuditEngine.BuildDnsSecurityInfo(result)!.MismatchedDnsServers.Should().BeEmpty();
    }

    [Fact]
    public async Task IpFamilyVariantsOfOneProvider_AreThatProviderOnce()
    {
        var result = await Analyze(Names("google", "cloudflare", "cloudflare-ipv6", "google-ipv6"), [["9.9.9.9"]]);

        result.ExpectedDnsProvider.Should().Be("Google or Cloudflare");
    }

    [Fact]
    public async Task AServerOfNoConfiguredProvider_IsFlagged_AndOnlyThatServerIsIncorrect()
    {
        var result = await Analyze(Names("google", "cloudflare"), [["8.8.8.8", "9.9.9.9"]]);

        var issue = result.Issues.Where(i => i.Type == IssueTypes.DnsWanMismatch).Should().ContainSingle().Subject;
        issue.Message.Should().EndWith("uses 9.9.9.9 (Quad9) instead of Google or Cloudflare");
        issue.RecommendedAction.Should().Be("Set DNS to Google (8.8.8.8, 8.8.4.4) or Cloudflare (1.1.1.1, 1.0.0.1) servers");
        issue.ScoreImpact.Should().Be(4);
        result.WanDnsMatchesDoH.Should().BeFalse();
        ConfigAuditEngine.BuildDnsSecurityInfo(result)!.MismatchedDnsServers.Should().Equal("9.9.9.9");
    }

    [Fact]
    public async Task OneProvider_StillFlagsAnother_InTheSameWords()
    {
        var result = await Analyze(Names("google"), [["1.1.1.1"]], ["2606:4700:4700::1111"]);

        var issues = result.Issues.Where(i => i.Type == IssueTypes.DnsWanMismatch).ToList();
        issues.Should().HaveCount(2);
        issues[0].Message.Should().EndWith("uses 1.1.1.1 (Cloudflare) instead of Google");
        issues[0].RecommendedAction.Should().Be("Set DNS to Google servers: 8.8.8.8, 8.8.4.4");
        issues[1].Message.Should().EndWith("uses 2606:4700:4700::1111 (Cloudflare) instead of Google over IPv6");
        issues[1].RecommendedAction.Should().Be("Set IPv6 DNS to Google servers: 2001:4860:4860::8888, 2001:4860:4860::8844");
    }

    [Fact]
    public async Task ADisabledProvider_IsNotAccepted()
    {
        var result = await Analyze("""{ "key": "doh", "state": "custom", "custom_servers": [""" + Custom("dns.google", true) + "," + Custom("cloudflare-dns.com", false) + "] }", [["1.1.1.1"]]);

        result.ConfiguredServers.Select(s => s.Enabled).Should().Equal(true, false);
        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsWanMismatch && i.Message.EndsWith("instead of Google"));
    }

    [Fact]
    public async Task AnIspServer_IsStillFlagged_WithTwoProviders()
    {
        var result = await Analyze(Names("google", "cloudflare"), [["203.0.113.53"]]);

        result.Issues.Should().Contain(i => i.Type == IssueTypes.DnsWanMismatch && i.Message.EndsWith("uses 203.0.113.53 (Unknown) instead of Google or Cloudflare"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADohServerNobodyRecognizes_LeavesItsPossibleServersAlone_InEitherOrder(bool unknownFirst)
    {
        var servers = new[] { Custom("doh.example.net", true), Custom("dns.google", true) };
        if (!unknownFirst) Array.Reverse(servers);

        var result = await Analyze("""{ "key": "doh", "state": "custom", "custom_servers": [""" + string.Join(",", servers) + "] }", [["203.0.113.53", "8.8.8.8"]]);

        result.ConfiguredServers.Should().HaveCount(2);
        result.ExpectedDnsProvider.Should().Be("Google");
        result.WanDnsMatchesDoH.Should().BeTrue();
        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsWanMismatch);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NextDnsOrder_IsChecked_OnlyBetweenTwoNextDnsServers(bool secondIsNextDns)
    {
        DohProviderRegistry.DnsResolver = ip => Task.FromResult<string?>(ip.ToString() switch
        {
            "45.90.30.1" => "dns2.nextdns.io",
            "45.90.28.1" => "dns1.nextdns.io",
            _ => null,
        });

        var result = await Analyze(Names("google", "nextdns"), [["45.90.30.1", secondIsNextDns ? "45.90.28.1" : "8.8.8.8"]]);

        result.Issues.Any(i => i.Type == IssueTypes.DnsWanOrder).Should().Be(secondIsNextDns);
        result.Issues.Should().NotContain(i => i.Type == IssueTypes.DnsWanMismatch);
    }

    private static string Names(params string[] names) =>
        $$"""{ "key": "doh", "state": "auto", "server_names": [{{string.Join(",", names.Select(n => $"\"{n}\""))}}] }""";

    /// <summary>A custom DoH server with a real stamp: protocol 2, no properties, no address, no hash, host, path.</summary>
    private static string Custom(string host, bool enabled)
    {
        static byte[] Lp(string text) => [(byte)text.Length, .. System.Text.Encoding.ASCII.GetBytes(text)];
        byte[] stamp = [2, .. new byte[8], 0, 0, .. Lp(host), .. Lp("/dns-query")];
        var encoded = Convert.ToBase64String(stamp).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $$"""{ "enabled": {{(enabled ? "true" : "false")}}, "server_name": "{{host}}", "sdns_stamp": "sdns://{{encoded}}" }""";
    }

    private Task<DnsSecurityResult> Analyze(string doh, string[][] wans, string[]? ipv6 = null)
    {
        var configs = wans.Select((dns, i) => new UniFiNetworkConfig
        {
            Id = $"wan{i}", Name = $"WAN{i}", Purpose = "wan", WanNetworkgroup = i == 0 ? "WAN" : $"WAN{i + 1}",
            WanDns1 = dns[0], WanDns2 = dns.ElementAtOrDefault(1),
            WanTypeV6 = i == 0 && ipv6 != null ? "dhcpv6" : "disabled",
            WanIpv6DnsPreference = i == 0 && ipv6 != null ? "manual" : "auto",
            WanIpv6Dns1 = i == 0 ? ipv6?[0] ?? "" : "", WanIpv6Dns2 = i == 0 ? ipv6?.ElementAtOrDefault(1) ?? "" : "",
        }).ToList();
        var ports = string.Join(",", configs.Select(w => $$"""{ "name": "{{w.WanNetworkgroup}}", "network_name": "{{w.WanNetworkgroup!.ToLowerInvariant()}}", "up": true }"""));
        var devices = JsonDocument.Parse($$"""[{ "type": "uxg", "name": "Gateway", "port_table": [{{ports}}] }]""").RootElement;
        var network = new NetworkInfo { Id = "home", Name = "Home", VlanId = 10, Subnet = "192.0.2.0/24", Gateway = "192.0.2.1", DhcpEnabled = true };
        return _analyzer.AnalyzeAsync(JsonDocument.Parse($"[{doh}]").RootElement, [], null, [network], devices, null, null, networkConfigs: configs);
    }
}
