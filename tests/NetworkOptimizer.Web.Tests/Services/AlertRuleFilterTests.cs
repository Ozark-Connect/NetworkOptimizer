using FluentAssertions;
using NetworkOptimizer.Alerts.Models;
using NetworkOptimizer.Web.Services;
using Xunit;

namespace NetworkOptimizer.Web.Tests.Services;

public class AlertRuleFilterTests
{
    private static AlertRule Rule(string name, string pattern, bool enabled = true) =>
        new() { Name = name, EventTypePattern = pattern, IsEnabled = enabled };

    [Theory]
    [InlineData("cable_modem.ds_power_out_of_range", "Cable Modem")]
    [InlineData("rollout.stage_failed", "Firmware Rollout")]
    [InlineData("change.applied", "Change Control")]
    [InlineData("ont.rx_power_low", "External ONT")]
    [InlineData("wan.speed_degradation", "WAN")]
    [InlineData("audit.*", "Security Audit")]
    [InlineData("*", AlertRuleFilter.OtherCategory)]
    [InlineData("", AlertRuleFilter.OtherCategory)]
    [InlineData("custom.thing", AlertRuleFilter.OtherCategory)]
    public void CategoryOf_NamesThePrefix(string pattern, string expected) =>
        AlertRuleFilter.CategoryOf(pattern).Should().Be(expected);

    [Fact]
    public void Categories_ListsMostRulesFirst_ThenByName()
    {
        var rules = new[]
        {
            Rule("A", "starlink.obstructed"),
            Rule("B", "cable_modem.ds_snr_low"),
            Rule("C", "cable_modem.channel_loss"),
            Rule("D", "audit.score_dropped"),
        };

        AlertRuleFilter.Categories(rules).Should().Equal(
            ("Cable Modem", 2), ("Security Audit", 1), ("Starlink", 1));
    }

    [Theory]
    [InlineData("power", true)]
    [InlineData("POWER", true)]
    [InlineData("ds_power", true)]
    [InlineData("snr", false)]
    [InlineData("  ", true)]
    [InlineData(null, true)]
    public void Matches_SearchesTheNameAndThePattern(string? search, bool expected) =>
        AlertRuleFilter.Matches(Rule("Cable Modem: DS Power Out of Range", "cable_modem.ds_power_out_of_range"), search, null, false)
            .Should().Be(expected);

    [Fact]
    public void Matches_KeepsOnlyTheChosenCategory()
    {
        var rule = Rule("Channel Loss", "cable_modem.channel_loss");

        AlertRuleFilter.Matches(rule, null, "Cable Modem", false).Should().BeTrue();
        AlertRuleFilter.Matches(rule, null, "Starlink", false).Should().BeFalse();
    }

    [Fact]
    public void Matches_DisabledOnly_DropsEnabledRules()
    {
        AlertRuleFilter.Matches(Rule("On", "wan.down"), null, null, true).Should().BeFalse();
        AlertRuleFilter.Matches(Rule("Off", "wan.down", enabled: false), null, null, true).Should().BeTrue();
    }
}
