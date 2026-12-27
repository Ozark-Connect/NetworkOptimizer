using FluentAssertions;
using NetworkOptimizer.WiFi.Models;
using NetworkOptimizer.WiFi.Rules;
using Xunit;

namespace NetworkOptimizer.WiFi.Tests;

public class DhcpIssuesRuleTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private readonly DhcpIssuesRule _rule;

    public DhcpIssuesRuleTests() => _rule = new DhcpIssuesRule(_clock);

    private static WirelessClientSnapshot Client(string mac, string? ip) => new() { Mac = mac, Name = mac, Ip = ip };

    private static WiFiOptimizerContext Context(params WirelessClientSnapshot[] clients) => new()
    {
        AccessPoints = [], Clients = clients.ToList(), Wlans = [], Networks = [], LegacyClients = [], SteerableClients = []
    };

    [Fact]
    public void A_client_just_seen_without_an_ip_is_not_reported()
    {
        _rule.Evaluate(Context(Client("aa:bb:cc:dd:ee:01", null))).Should().BeNull();
    }

    [Fact]
    public void A_client_still_without_an_ip_after_the_grace_period_is_reported()
    {
        _rule.Evaluate(Context(Client("aa:bb:cc:dd:ee:01", null)));
        _clock.Now += DhcpIssuesRule.Grace;

        var issue = _rule.Evaluate(Context(Client("aa:bb:cc:dd:ee:01", null), Client("aa:bb:cc:dd:ee:02", "192.0.2.10")));

        issue.Should().NotBeNull();
        issue!.AffectedClientMac.Should().Be("aa:bb:cc:dd:ee:01");
        issue.AffectedLinks.Should().ContainSingle().Which.Url.Should().StartWith("./client-dashboard?mac=aa%3Abb%3Acc%3Add%3Aee%3A01");
    }

    [Fact]
    public void Getting_an_ip_restarts_the_clock()
    {
        _rule.Evaluate(Context(Client("aa:bb:cc:dd:ee:01", null)));
        _clock.Now += TimeSpan.FromMinutes(3);
        _rule.Evaluate(Context(Client("aa:bb:cc:dd:ee:01", "192.0.2.10")));
        _clock.Now += TimeSpan.FromMinutes(3);

        _rule.Evaluate(Context(Client("aa:bb:cc:dd:ee:01", null))).Should().BeNull();
    }

    [Fact]
    public void A_stale_sighting_restarts_the_clock()
    {
        _rule.Evaluate(Context(Client("aa:bb:cc:dd:ee:01", null)));
        _clock.Now += DhcpIssuesRule.StaleAfter + TimeSpan.FromMinutes(1);

        _rule.Evaluate(Context(Client("aa:bb:cc:dd:ee:01", null))).Should().BeNull();
    }

    [Fact]
    public void An_unauthorized_client_never_counts()
    {
        var guest = Client("aa:bb:cc:dd:ee:01", null);
        guest.IsAuthorized = false;
        _rule.Evaluate(Context(guest));
        _clock.Now += DhcpIssuesRule.Grace;

        _rule.Evaluate(Context(guest)).Should().BeNull();
    }
}
